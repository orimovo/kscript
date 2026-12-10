using System.Collections.Concurrent;
using System.Net;
using System.Security;
using System.Text;

using KScript.Storage.Buckets;

namespace KScript.Tests;

/// <summary>
/// An S3-compatible server on loopback, as MinIO answers by path (http://127.0.0.1:port/bucket/key), keeping objects in
/// memory. It checks every request's signature with the key and secret below, so a request signed wrongly fails here as it
/// would on a real server. Lists come a few keys a page, so paging is used.
/// </summary>
public sealed class FakeS3 : IDisposable
{
    public const string Key = "minioadmin";
    public const string Secret = "minioadmin";
    public const int PageSize = 3;

    private readonly HttpListener listener = new();
    private readonly ConcurrentDictionary<string, SortedDictionary<string, (byte[] Body, string Type)>> buckets = new(StringComparer.Ordinal);
    private readonly object gate = new();

    /// <summary>One server for every test that needs one; <see cref="Reset"/> empties it.</summary>
    public static readonly Lazy<FakeS3> Shared = new(() => new FakeS3());

    public FakeS3()
    {
        for (int attempt = 0; ; attempt++)
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            listener.Prefixes.Clear();
            listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            try
            {
                listener.Start();
                break;
            }
            catch (HttpListenerException) when (attempt < 5)
            {
            }
        }
        new Thread(Serve) { IsBackground = true, Name = "fake-s3" }.Start();
        Reset();
    }

    public int Port { get; }

    public string Endpoint => $"http://127.0.0.1:{Port}";

    /// <summary>The requests answered so far, as "METHOD /path?query".</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>Empties the server, leaving these buckets (uploads by default) there and empty.</summary>
    public void Reset(params string[] made)
    {
        lock (gate)
        {
            buckets.Clear();
            foreach (string name in made.Length == 0 ? new[] { "uploads" } : made) buckets[name] = new(StringComparer.Ordinal);
            Requests.Clear();
        }
    }

    public bool Has(string bucket, string key)
    {
        lock (gate) return buckets.TryGetValue(bucket, out var objects) && objects.ContainsKey(key);
    }

    public bool HasBucket(string bucket) => buckets.ContainsKey(bucket);

    public string Text(string bucket, string key)
    {
        lock (gate) return Encoding.UTF8.GetString(buckets[bucket][key].Body);
    }

    public string TypeOf(string bucket, string key)
    {
        lock (gate) return buckets[bucket][key].Type;
    }

    public void Put(string bucket, string key, string text)
    {
        lock (gate) buckets[bucket][key] = (Encoding.UTF8.GetBytes(text), "text/plain");
    }

    /// <summary>The kscript.json config that points @bucket() at this server.</summary>
    public string Config(string bucket = "uploads", string secret = Secret) =>
        $"{{ \"config\": {{ \"storage\": {{ \"s3\": {{ \"endpoint\": \"{Endpoint}\", \"key\": \"{Key}\", \"secret\": \"{secret}\", \"bucket\": \"{bucket}\" }} }} }} }}";

    /// <summary>The address the docs' examples write for MinIO on this machine, which this server stands in for.</summary>
    public const string DocsEndpoint = "http://localhost:9000";

    private void Serve()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = listener.GetContext();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Answer(context);
                }
                catch (Exception e)
                {
                    Reply(context, 500, "InternalError", e.Message);
                }
            });
        }
    }

    private static List<KeyValuePair<string, string>> Query(string raw) =>
        raw.Length == 0 ? new() : raw.Split('&').Select(part => part.Split('=', 2))
            .Select(p => new KeyValuePair<string, string>(Uri.UnescapeDataString(p[0]), p.Length > 1 ? Uri.UnescapeDataString(p[1]) : string.Empty)).ToList();

    private void Answer(HttpListenerContext context)
    {
        HttpListenerRequest request = context.Request;
        string raw = request.RawUrl;
        int q = raw.IndexOf('?');
        string path = q < 0 ? raw : raw[..q];
        var query = Query(q < 0 ? string.Empty : raw[(q + 1)..]);
        Requests.Enqueue(request.HttpMethod + " " + raw);
        byte[] body;
        using (var copy = new MemoryStream())
        {
            request.InputStream.CopyTo(copy);
            body = copy.ToArray();
        }

        // The signature, checked as a server would: the same canonical request, signed with the secret.
        string authorization = request.Headers["Authorization"];
        if (authorization == null || !authorization.StartsWith(S3Signer.Algorithm + " Credential=" + Key + "/", StringComparison.Ordinal))
        {
            Reply(context, 403, "InvalidAccessKeyId", "The access key you gave isn't known here.");
            return;
        }
        string signedNames = authorization.Split("SignedHeaders=")[1].Split(',')[0];
        var signed = signedNames.Split(';').ToDictionary(name => name, name => name == "host" ? request.Headers["Host"] : request.Headers[name]);
        string region = authorization.Split("Credential=")[1].Split('/')[2];
        DateTime at = DateTime.ParseExact(request.Headers["x-amz-date"], "yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        string payload = request.Headers["x-amz-content-sha256"];
        if (payload != S3Signer.Hash(body))
        {
            Reply(context, 400, "XAmzContentSHA256Mismatch", "The body's hash isn't the one signed.");
            return;
        }
        string expected = S3Signer.Authorization(request.HttpMethod, path, query, signed, payload, region, Key, Secret, at);
        if (expected != authorization)
        {
            Reply(context, 403, "SignatureDoesNotMatch", "The request signature we calculated does not match the signature you provided.");
            return;
        }

        string[] parts = path.TrimStart('/').Split('/', 2);
        string bucket = parts[0];
        string key = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        lock (gate)
        {
            if (key.Length == 0)
            {
                Bucket(context, request.HttpMethod, bucket, query);
                return;
            }
            if (!buckets.TryGetValue(bucket, out var objects))
            {
                Reply(context, 404, "NoSuchBucket", "The specified bucket does not exist");
                return;
            }
            switch (request.HttpMethod)
            {
                case "PUT":
                    if (request.Headers["x-amz-copy-source"] is string source)
                    {
                        string from = Uri.UnescapeDataString(source.TrimStart('/').Split('/', 2)[1]);
                        if (!objects.TryGetValue(from, out var found))
                        {
                            Reply(context, 404, "NoSuchKey", "The specified key does not exist.");
                            return;
                        }
                        objects[key] = found;
                        Send(context, 200, "<CopyObjectResult><ETag>\"x\"</ETag></CopyObjectResult>");
                        return;
                    }
                    objects[key] = (body, request.ContentType ?? "application/octet-stream");
                    Send(context, 200, string.Empty);
                    return;
                case "GET" or "HEAD":
                    if (!objects.TryGetValue(key, out var item))
                    {
                        Reply(context, 404, "NoSuchKey", "The specified key does not exist.", head: request.HttpMethod == "HEAD");
                        return;
                    }
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = item.Type;
                    context.Response.ContentLength64 = item.Body.Length;
                    if (request.HttpMethod == "GET") context.Response.OutputStream.Write(item.Body);
                    context.Response.Close();
                    return;
                case "DELETE":
                    objects.Remove(key);
                    context.Response.StatusCode = 204;
                    context.Response.Close();
                    return;
                default:
                    Reply(context, 405, "MethodNotAllowed", "The specified method is not allowed against this resource.");
                    return;
            }
        }
    }

    private void Bucket(HttpListenerContext context, string method, string bucket, List<KeyValuePair<string, string>> query)
    {
        bool there = buckets.TryGetValue(bucket, out var objects);
        switch (method)
        {
            case "HEAD":
                context.Response.StatusCode = there ? 200 : 404;
                context.Response.Close();
                return;
            case "PUT":
                if (there)
                {
                    Reply(context, 409, "BucketAlreadyOwnedByYou", "Your previous request to create the named bucket succeeded and you already own it.");
                    return;
                }
                buckets[bucket] = new(StringComparer.Ordinal);
                Send(context, 200, string.Empty);
                return;
            case "GET" when there:
                string Get(string name) => query.FirstOrDefault(p => p.Key == name).Value;
                string prefix = Get("prefix") ?? string.Empty, delimiter = Get("delimiter"), after = Get("continuation-token");
                var keys = objects.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                    .Where(k => string.IsNullOrEmpty(delimiter) || !k[prefix.Length..].Contains(delimiter, StringComparison.Ordinal))
                    .Where(k => after == null || string.CompareOrdinal(k, after) > 0).ToList();
                var page = keys.Take(PageSize).ToList();
                bool more = keys.Count > PageSize;
                var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">");
                xml.Append("<Name>").Append(bucket).Append("</Name><IsTruncated>").Append(more ? "true" : "false").Append("</IsTruncated>");
                if (more) xml.Append("<NextContinuationToken>").Append(SecurityElement.Escape(page[^1])).Append("</NextContinuationToken>");
                foreach (string k in page) xml.Append("<Contents><Key>").Append(SecurityElement.Escape(k)).Append("</Key><Size>").Append(objects[k].Body.Length).Append("</Size></Contents>");
                xml.Append("</ListBucketResult>");
                Send(context, 200, xml.ToString());
                return;
            default:
                Reply(context, 404, "NoSuchBucket", "The specified bucket does not exist");
                return;
        }
    }

    private static void Reply(HttpListenerContext context, int status, string code, string message, bool head = false)
    {
        if (head)
        {
            context.Response.StatusCode = status;
            context.Response.Close();
            return;
        }
        Send(context, status, $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>{code}</Code><Message>{SecurityElement.Escape(message)}</Message></Error>");
    }

    private static void Send(HttpListenerContext context, int status, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/xml";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.OutputStream.Write(bytes);
        context.Response.Close();
    }

    public void Dispose()
    {
        listener.Close();
        GC.SuppressFinalize(this);
    }
}
