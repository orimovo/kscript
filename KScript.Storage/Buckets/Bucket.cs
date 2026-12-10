using System.Text.RegularExpressions;

using KScript.Metadata;
using KScript.Runtime;

namespace KScript.Storage.Buckets
{
    /// <summary>
    /// A bucket on an S3-compatible server (AWS S3, MinIO, Cloudflare R2 and the like), or a folder inside one, with the
    /// methods an app folder has: <c>@bucket()->write('avatars/ann.png', $upload.bytes)</c>. Names are keys inside the
    /// bucket (or the folder); a name that would leave it is refused.
    /// </summary>
    public sealed class Bucket : IKObject
    {
        internal Bucket(S3Client client, string prefix)
        {
            Client = client;
            Prefix = prefix ?? string.Empty;
        }

        internal S3Client Client { get; }

        /// <summary>The folder inside the bucket, ending in /, or empty for the whole bucket.</summary>
        public string Prefix { get; }

        public string Name => Client.Settings.Bucket;

        public string TypeName => KType.Bucket;

        public string ToText() => "s3://" + Name + "/" + Prefix;

        public override string ToString() => ToText();

        public override bool Equals(object obj) => obj is Bucket b && b.ToText() == ToText() && b.Client.Address(string.Empty) == Client.Address(string.Empty);

        public override int GetHashCode() => ToText().GetHashCode();

        public bool TryGetMember(string name, out object value)
        {
            value = name switch
            {
                "name" => Name,
                "prefix" => Prefix.TrimEnd('/'),
                "endpoint" => Client.Settings.Endpoint?.ToString().TrimEnd('/') ?? $"https://s3.{Client.Settings.Region}.amazonaws.com",
                "region" => Client.Settings.Region,
                _ => null,
            };
            return value != null;
        }

        /// <summary>The key of a name inside the bucket (or folder). Throws when the name would leave it.</summary>
        public string Key(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new KScriptException("The name is empty. Give a name inside the bucket, such as 'avatars/ann.png'.", ErrorTypes.Argument);
            string relative = name.Trim().Replace('\\', '/');
            if (relative.StartsWith('/') || relative.Split('/').Any(part => part is ".." or "."))
                throw new KScriptException($"'{name}' isn't inside the bucket '{Name}'. Use a name such as 'report.pdf' or 'avatars/ann.png'.", ErrorTypes.Permission);
            return Prefix + relative.TrimEnd('/');
        }

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            result = null;
            return false;
        }

        /// <summary>Runs a method with its arguments already bound to their places.</summary>
        internal bool Invoke(CallContext call, string name, out object result)
        {
            result = name switch
            {
                "exists" => call.Has(0) && call.Arg(0) != null ? Exists(Key(call.Str(0))) : Client.BucketExists(),
                "read" => Read(call),
                "write" => Write(call),
                "delete" => Delete(call),
                "list" => List(call),
                "copy" => Transfer(call, move: false),
                "move" => Transfer(call, move: true),
                "folder" => new Bucket(Client, Key(call.Str(0)) + "/"),
                "clear" => Clear(call),
                "url" => Url(call),
                _ => NoMethod,
            };
            if (ReferenceEquals(result, NoMethod))
            {
                result = null;
                return false;
            }
            return true;
        }

        private static readonly object NoMethod = new object();

        private bool Exists(string key) => Client.Head(key) != null || Client.List(key + "/", recursive: true).Count > 0;

        private object Read(CallContext call)
        {
            string name = call.Str(0);
            byte[] bytes = Client.Get(Key(name));
            return bytes == null ? call.Arg(1) : KScript.IO.FileData.Decode(call, name, bytes, 2, call.Bool(3, true));
        }

        private object Write(CallContext call)
        {
            call.Host.CheckWrite("->write()");
            string name = call.Str(0);
            string key = Key(name);
            byte[] bytes = KScript.IO.FileData.Encode(call, name, call.Need(1), call.Has(2) ? call.Arg(2) : null, call.Has(3) ? call.List(3) : null, append: false);
            Client.Put(key, bytes, Values.ToStr(MimeType.ForFile(name)));
            return null;
        }

        /// <summary>Deletes an object, or a folder and everything under it. True if something was deleted.</summary>
        private object Delete(CallContext call)
        {
            call.Host.CheckWrite("->delete()");
            string key = Key(call.Str(0));
            if (Client.Head(key) != null)
            {
                Client.Delete(key);
                return true;
            }
            var under = Client.List(key + "/", recursive: true);
            foreach (var item in under) Client.Delete(item.Key);
            return under.Count > 0;
        }

        private object Transfer(CallContext call, bool move)
        {
            call.Host.CheckWrite($"->{call.Name}()");
            string from = Key(call.Str(0)), to = Key(call.Str(1));
            bool overwrite = call.Bool(2);
            if (from == to) return null;
            // One object, or a folder: every object under from/.
            var pairs = new List<(string From, string To)>();
            if (Client.Head(from) != null) pairs.Add((from, to));
            else
            {
                if (to.StartsWith(from + "/", StringComparison.Ordinal))
                    throw new KScriptException($"'{call.Str(0)}' can't be {(move ? "moved" : "copied")} into itself.", ErrorTypes.Argument);
                pairs.AddRange(Client.List(from + "/", recursive: true).Select(item => (item.Key, to + item.Key[from.Length..])));
                if (pairs.Count == 0) throw new KScriptException($"There is no '{call.Str(0)}' in the bucket '{Name}'.", ErrorTypes.FileNotFound);
            }
            if (!overwrite && (Client.Head(to) != null || Client.List(to + "/", recursive: true).Count > 0))
                throw new KScriptException($"'{call.Str(1)}' is already in the bucket '{Name}'. Add overwrite to replace it.", ErrorTypes.IO);
            foreach (var pair in pairs)
            {
                Client.Copy(pair.From, pair.To);
                if (move) Client.Delete(pair.From);
            }
            return null;
        }

        /// <summary>The names under the folder, as an app folder's ->list() gives them: a wildcard on the last part, or a regex on the whole name.</summary>
        private object List(CallContext call)
        {
            RegexValue regex = Values.Unwrap(call.Arg(0)) as RegexValue;
            string pattern = regex == null && call.Has(0) && call.Arg(0) != null ? call.Str(0).Replace('\\', '/') : "*";
            string[] parts = pattern.Split('/');
            if (pattern.StartsWith('/') || parts.Contains(".."))
                throw new KScriptException($"'{pattern}' isn't inside the bucket '{Name}'. Use a pattern such as '*.json' or 'notes/*.txt'.", ErrorTypes.Permission);
            string folder = parts.Length > 1 ? string.Join('/', parts[..^1]) + "/" : string.Empty;
            var wildcard = new Regex("^" + Regex.Escape(parts[^1]).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return Client.List(Prefix + folder, call.Bool(1))
                .Select(item => item.Key[Prefix.Length..])
                .Where(name => name.Length > 0 && !name.EndsWith('/'))
                .Where(name => wildcard.IsMatch(name[(name.LastIndexOf('/') + 1)..]))
                .Where(name => regex == null || RegexValue.Run(regex, r => r.IsMatch(name)))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Cast<object>()
                .ToList();
        }

        private object Clear(CallContext call)
        {
            call.Host.CheckWrite("->clear()");
            var all = Client.List(Prefix, recursive: true);
            foreach (var item in all) Client.Delete(item.Key);
            return (double)all.Count;
        }

        /// <summary>The object's address; with expires:, a signed one that anyone can open until it runs out.</summary>
        private object Url(CallContext call)
        {
            string key = Key(call.Str(0));
            if (!call.Has(1) || call.Arg(1) == null) return Client.Address(key);
            double seconds = Duration.Seconds(call.Arg(1), "expires:");
            if (seconds < 1 || seconds > 7 * 24 * 3600)
                throw new KScriptException("expires: should be between 1s and 7d: a signed address works for a week at most.", ErrorTypes.Argument);
            return Client.Presign(key, (int)Math.Round(seconds));
        }

        internal static readonly (string Name, string Type, string Description)[] Fields =
        {
            ("name", KType.String, "The bucket's name."),
            ("prefix", KType.String, "The folder inside the bucket this value reads and writes, such as 'avatars', or '' for the whole bucket."),
            ("endpoint", KType.String, "The server's address, such as http://localhost:9000 for MinIO."),
            ("region", KType.String, "The region the bucket is in, such as eu-west-2. MinIO uses us-east-1."),
        };

        internal static readonly (string Name, string Params, string Description, string Returns)[] Methods =
        {
            ("exists", "name?", "True if the object (or a folder of them) is there. Without a name, true if the bucket itself is there.", KType.Bool),
            ("read", "name, default?, " + KScript.IO.FileData.ReadAs + ", header?: bool", "An object read in the format its name's extension names, decoded as @read() decodes one (settings.json as JSON, notes.txt as text, photo.png as bytes), or default (null) when it isn't there. as: names the format, or a type the data is checked against.", KType.Any),
            ("write", "name, value, " + KScript.IO.FileData.WriteAs + ", headers?: list", "Writes a value to an object as @write() writes a file: text as it is, a base64 value (an upload's .bytes) as its bytes, lists and maps in the format the extension names. The object's type comes from its extension.", KType.Null),
            ("delete", "name", "Deletes an object, or a folder and everything in it. True if something was deleted.", KType.Bool),
            ("list", "pattern?, recursive?: bool", "The names of the objects in the bucket (or folder), such as ['notes/a.txt', 'report.pdf']. pattern is a wildcard like '*.json', or a regex matched against the whole name; recursive looks inside folders too.", KType.List),
            ("copy", "from, to, overwrite?: bool", "Copies an object, or a folder of them, to another name in the bucket. overwrite replaces what is at to.", KType.Null),
            ("move", "from, to, overwrite?: bool", "Moves (renames) an object, or a folder of them, in the bucket. overwrite replaces what is at to.", KType.Null),
            ("folder", "name", "A folder inside the bucket (a key prefix), with the same methods.", KType.Bucket),
            ("clear", "", "Deletes every object in the bucket (or folder). Returns how many were deleted.", KType.Number),
            ("url", "name, expires?: duration", "The object's address: the bucket's url setting (a CDN or public domain) when there is one, else the server's own. With expires:, a signed address that anyone can open for that long (at most 7d), even in a private bucket.", KType.String),
        };
    }
}
