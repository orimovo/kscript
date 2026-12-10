using System.Net;
using System.Text;
using System.Xml.Linq;

using KScript.Runtime;

namespace KScript.Storage.Buckets
{
    /// <summary>Where a bucket is and how to sign in to it: storage.s3 in the project's config, else the usual AWS_* variables.</summary>
    internal sealed class S3Settings
    {
        public Uri Endpoint { get; init; }
        public string Region { get; init; } = "us-east-1";
        public string Key { get; init; }
        public string Secret { get; init; }
        public string Token { get; init; }
        public string Bucket { get; init; }
        public bool PathStyle { get; init; }
        public string PublicUrl { get; init; }

        /// <summary>
        /// The settings for a call: each of storage.s3's endpoint, region, key, secret, token, bucket, path_style and url
        /// in the config, else its variable (AWS_ENDPOINT_URL_S3 or AWS_ENDPOINT_URL, AWS_REGION or AWS_DEFAULT_REGION,
        /// AWS_ACCESS_KEY_ID, AWS_SECRET_ACCESS_KEY, AWS_SESSION_TOKEN, AWS_BUCKET, AWS_USE_PATH_STYLE_ENDPOINT, AWS_URL).
        /// </summary>
        public static S3Settings For(CallContext c, string bucket)
        {
            ScriptMap s3 = (ConfigValue.For(c.Host, c.Module?.Directory ?? c.Host.WorkingDirectory).Values.GetValueOrDefault("storage") as ScriptMap)
                ?.GetValueOrDefault("s3") as ScriptMap;
            string Setting(string name, params string[] variables)
            {
                object value = s3?.GetValueOrDefault(name);
                if (value != null && Values.ToStr(value) is string text && text.Length > 0) return text;
                foreach (string variable in variables)
                    if (c.Host.EnvironmentVariable(variable) is string env && !string.IsNullOrWhiteSpace(env)) return env.Trim();
                return null;
            }

            string endpointText = Setting("endpoint", "AWS_ENDPOINT_URL_S3", "AWS_ENDPOINT_URL");
            Uri endpoint = null;
            if (endpointText != null && (!Uri.TryCreate(endpointText, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("http" or "https")))
                throw new KScriptException($"storage.s3.endpoint should be the server's address, such as http://localhost:9000, not '{endpointText}'.", ErrorTypes.Config);
            string key = Setting("key", "AWS_ACCESS_KEY_ID"), secret = Setting("secret", "AWS_SECRET_ACCESS_KEY");
            if (key == null || secret == null)
                throw new KScriptException("A bucket needs a key and secret to sign in with. Add storage.s3 to your config ({ endpoint, region, key, secret, bucket }), or set AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY.", ErrorTypes.Config);
            string name = bucket ?? Setting("bucket", "AWS_BUCKET");
            if (string.IsNullOrWhiteSpace(name))
                throw new KScriptException("Which bucket? Name it, as in @bucket('uploads'), or set storage.s3.bucket in your config (or AWS_BUCKET).", ErrorTypes.Config);
            string pathStyle = Setting("path_style", "AWS_USE_PATH_STYLE_ENDPOINT");
            return new S3Settings
            {
                Endpoint = endpoint,
                Region = Setting("region", "AWS_REGION", "AWS_DEFAULT_REGION") ?? "us-east-1",
                Key = key,
                Secret = secret,
                Token = Setting("token", "AWS_SESSION_TOKEN"),
                Bucket = CheckBucket(name.Trim()),
                // A server of your own (MinIO and the like) is reached by path, AWS by the bucket's own host name.
                PathStyle = pathStyle != null ? pathStyle is "true" or "True" or "1" or "yes" : endpoint != null,
                PublicUrl = Setting("url", "AWS_URL")?.TrimEnd('/'),
            };
        }

        /// <summary>A bucket name as S3 allows it: 3 to 63 lower-case letters, digits, dots and dashes.</summary>
        public static string CheckBucket(string name)
        {
            if (name.Length is < 3 or > 63 || !name.All(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-') || !char.IsLetterOrDigit(name[0]) || !char.IsLetterOrDigit(name[^1]))
                throw new KScriptException($"'{name}' can't be a bucket's name. A bucket is named with 3 to 63 lower-case letters, digits, dots and dashes, such as 'uploads' or 'my-app-files'.", ErrorTypes.Argument);
            return name;
        }
    }

    /// <summary>One answer from the server.</summary>
    internal sealed record S3Reply(int Status, byte[] Body, Dictionary<string, string> Headers)
    {
        public bool Ok => Status is >= 200 and < 300;
        public string Header(string name) => Headers.GetValueOrDefault(name);
    }

    /// <summary>
    /// The S3 calls a bucket needs: get, put, head, delete, copy and list objects, make and check buckets, and presigned
    /// URLs. Requests are signed with <see cref="S3Signer"/>.
    /// </summary>
    internal sealed class S3Client
    {
        private static readonly Lazy<HttpClient> Http = new(() =>
        {
            var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(100) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("kscript");
            return client;
        });

        /// <summary>The time requests are signed at. Tests set it to sign at a known moment.</summary>
        internal static Func<DateTime> Clock = () => DateTime.UtcNow;

        public S3Client(S3Settings settings) => Settings = settings;

        public S3Settings Settings { get; }

        /// <summary>The host name and the encoded path of an object (or, with an empty key, the bucket).</summary>
        private (Uri Base, string Host, string Path) Where(string key)
        {
            string encoded = S3Signer.Encode(key ?? string.Empty, keepSlash: true);
            if (Settings.PathStyle)
            {
                Uri root = Settings.Endpoint ?? new Uri($"https://s3.{Settings.Region}.amazonaws.com");
                string prefix = root.AbsolutePath.TrimEnd('/');
                return (root, root.Authority, prefix + "/" + Settings.Bucket + (key is null or "" ? string.Empty : "/" + encoded));
            }
            Uri server = Settings.Endpoint ?? new Uri($"https://s3.{Settings.Region}.amazonaws.com");
            var host = new UriBuilder(server) { Host = Settings.Bucket + "." + server.Host };
            return (host.Uri, host.Uri.Authority, "/" + encoded);
        }

        /// <summary>Sends one signed request.</summary>
        public S3Reply Send(HttpMethod method, string key, IEnumerable<KeyValuePair<string, string>> query = null, byte[] body = null,
            IDictionary<string, string> extra = null)
        {
            var pairs = query?.ToList() ?? new List<KeyValuePair<string, string>>();
            (Uri baseUri, string host, string path) = Where(key);
            DateTime at = Clock();
            string payload = S3Signer.Hash(body);
            var signed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["host"] = host,
                ["x-amz-date"] = S3Signer.Stamp(at),
                ["x-amz-content-sha256"] = payload,
            };
            if (!string.IsNullOrEmpty(Settings.Token)) signed["x-amz-security-token"] = Settings.Token;
            string contentType = null;
            foreach (var pair in extra ?? new Dictionary<string, string>())
            {
                if (pair.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase)) contentType = pair.Value;
                else signed[pair.Key] = pair.Value;
            }
            string query64 = S3Signer.CanonicalQuery(pairs);
            var uri = new Uri(baseUri.Scheme + "://" + host + path + (query64.Length > 0 ? "?" + query64 : string.Empty));
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.TryAddWithoutValidation("Authorization",
                S3Signer.Authorization(method.Method, path, pairs, signed, payload, Settings.Region, Settings.Key, Settings.Secret, at));
            foreach (var pair in signed.Where(p => !p.Key.Equals("host", StringComparison.OrdinalIgnoreCase)))
                request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            if (body != null || method == HttpMethod.Put || method == HttpMethod.Post)
            {
                request.Content = new ByteArrayContent(body ?? Array.Empty<byte>());
                if (contentType != null) request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
            HttpResponseMessage response;
            try
            {
                response = Http.Value.Send(request);
            }
            catch (HttpRequestException ex)
            {
                throw new KScriptException($"Couldn't reach the bucket '{Settings.Bucket}' at {baseUri.Scheme}://{host}: {ex.Message}", ErrorTypes.Network);
            }
            catch (TaskCanceledException)
            {
                throw new KScriptException($"The bucket '{Settings.Bucket}' at {baseUri.Scheme}://{host} didn't answer within 100 seconds.", ErrorTypes.Network);
            }
            using (response)
            {
                using var stream = response.Content.ReadAsStream();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var h in response.Headers.Concat(response.Content.Headers)) headers[h.Key] = string.Join(",", h.Value);
                return new S3Reply((int)response.StatusCode, copy.ToArray(), headers);
            }
        }

        /// <summary>Throws the server's own error, in words, unless the reply is a success.</summary>
        public S3Reply Check(S3Reply reply, string doing)
        {
            if (reply.Ok) return reply;
            (string code, string message) = ErrorOf(reply);
            string where = $"the bucket '{Settings.Bucket}'";
            throw (reply.Status, code) switch
            {
                (_, "NoSuchBucket") => new KScriptException($"There is no bucket '{Settings.Bucket}' on the server. Make it there, or call @bucket('{Settings.Bucket}', create) to make it when it isn't there.", ErrorTypes.FileNotFound),
                (_, "NoSuchKey") or (404, _) => new KScriptException($"Couldn't {doing}: it isn't in {where}.", ErrorTypes.FileNotFound),
                (_, "SignatureDoesNotMatch") => new KScriptException($"Couldn't {doing}: the server says the secret for key '{Settings.Key}' is wrong. Check storage.s3.secret (or AWS_SECRET_ACCESS_KEY).", ErrorTypes.Permission),
                (_, "InvalidAccessKeyId") => new KScriptException($"Couldn't {doing}: the server doesn't know the key '{Settings.Key}'. Check storage.s3.key (or AWS_ACCESS_KEY_ID).", ErrorTypes.Permission),
                (401 or 403, _) => new KScriptException($"Couldn't {doing}: {where} refused ({code ?? reply.Status.ToString(System.Globalization.CultureInfo.InvariantCulture)}{(message != null ? ": " + message : string.Empty)}).", ErrorTypes.Permission),
                _ => new KScriptException($"Couldn't {doing}: {where} answered {reply.Status}{(code != null ? " " + code : string.Empty)}{(message != null ? ": " + message : string.Empty)}.", ErrorTypes.Network),
            };
        }

        private static (string Code, string Message) ErrorOf(S3Reply reply)
        {
            if (reply.Body.Length == 0) return (reply.Header("x-minio-error-code"), reply.Header("x-minio-error-desc")?.Trim('"'));
            try
            {
                XElement root = XDocument.Parse(Encoding.UTF8.GetString(reply.Body)).Root;
                return (Child(root, "Code"), Child(root, "Message"));
            }
            catch (System.Xml.XmlException)
            {
                return (null, null);
            }
        }

        internal static string Child(XElement element, string name) => element?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;

        /// <summary>The object's bytes, or null when there is no such object.</summary>
        public byte[] Get(string key)
        {
            S3Reply reply = Send(HttpMethod.Get, key);
            if (reply.Status == 404 && ErrorOf(reply).Code is "NoSuchKey" or null) return null;
            return Check(reply, $"read '{key}'").Body;
        }

        /// <summary>The object's headers (size, type, last change), or null when there is no such object.</summary>
        public S3Reply Head(string key)
        {
            S3Reply reply = Send(HttpMethod.Head, key);
            return reply.Status == 404 ? null : Check(reply, $"look at '{key}'");
        }

        public void Put(string key, byte[] body, string contentType) =>
            Check(Send(HttpMethod.Put, key, body: body, extra: new Dictionary<string, string> { ["content-type"] = contentType ?? "application/octet-stream" }), $"write '{key}'");

        public void Delete(string key) => Check(Send(HttpMethod.Delete, key), $"delete '{key}'");

        public void Copy(string from, string to) =>
            Check(Send(HttpMethod.Put, to, extra: new Dictionary<string, string> { ["x-amz-copy-source"] = "/" + Settings.Bucket + "/" + S3Signer.Encode(from, keepSlash: true) }), $"copy '{from}' to '{to}'");

        /// <summary>True when the bucket is there (and this key may reach it).</summary>
        public bool BucketExists()
        {
            S3Reply reply = Send(HttpMethod.Head, null);
            if (reply.Status == 404) return false;
            Check(reply, "find the bucket");
            return true;
        }

        public void CreateBucket()
        {
            byte[] body = Settings.Region == "us-east-1" ? null
                : Encoding.UTF8.GetBytes($"<CreateBucketConfiguration xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><LocationConstraint>{Settings.Region}</LocationConstraint></CreateBucketConfiguration>");
            S3Reply reply = Send(HttpMethod.Put, null, body: body);
            if (reply.Status == 409 && ErrorOf(reply).Code is "BucketAlreadyOwnedByYou") return;
            Check(reply, $"make the bucket");
        }

        /// <summary>
        /// The keys under <paramref name="prefix"/>, page by page. With <paramref name="recursive"/> false, only those
        /// directly under it (S3's delimiter), and none of the folders.
        /// </summary>
        public List<(string Key, long Size)> List(string prefix, bool recursive)
        {
            var keys = new List<(string, long)>();
            string next = null;
            do
            {
                var query = new List<KeyValuePair<string, string>> { new("list-type", "2"), new("prefix", prefix ?? string.Empty) };
                if (!recursive) query.Add(new("delimiter", "/"));
                if (next != null) query.Add(new("continuation-token", next));
                S3Reply reply = Check(Send(HttpMethod.Get, null, query), "list the bucket");
                XElement root = XDocument.Parse(Encoding.UTF8.GetString(reply.Body)).Root;
                foreach (XElement item in root.Elements().Where(e => e.Name.LocalName == "Contents"))
                    keys.Add((Child(item, "Key"), long.TryParse(Child(item, "Size"), out long size) ? size : 0));
                next = Child(root, "IsTruncated") == "true" ? Child(root, "NextContinuationToken") : null;
            }
            while (next != null);
            return keys;
        }

        /// <summary>A URL that reads the object without signing in, for <paramref name="seconds"/> (at most seven days).</summary>
        public string Presign(string key, int seconds)
        {
            (Uri baseUri, string host, string path) = Where(key);
            string query = S3Signer.PresignedQuery("GET", host, path, null, Settings.Region, Settings.Key, Settings.Secret, Settings.Token, Clock(), seconds);
            return baseUri.Scheme + "://" + host + path + "?" + query;
        }

        /// <summary>The object's plain address: the bucket's public url when set, else the server's own address for it.</summary>
        public string Address(string key)
        {
            if (Settings.PublicUrl != null) return Settings.PublicUrl + "/" + S3Signer.Encode(key, keepSlash: true);
            (Uri baseUri, string host, string path) = Where(key);
            return baseUri.Scheme + "://" + host + path;
        }
    }
}
