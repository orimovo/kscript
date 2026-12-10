using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace KScript.Storage.Buckets
{
    /// <summary>
    /// AWS Signature Version 4 for S3, by hand so KScript needs no AWS SDK (which Native AOT can't trim). Signs a
    /// request's headers, or a URL that works for a while without them (a presigned URL). Every S3-compatible server
    /// (AWS, MinIO, Cloudflare R2, Backblaze B2, DigitalOcean Spaces) checks the same signature.
    /// </summary>
    internal static class S3Signer
    {
        public const string Algorithm = "AWS4-HMAC-SHA256";
        public const string UnsignedPayload = "UNSIGNED-PAYLOAD";
        private const string Service = "s3";

        /// <summary>The hex SHA-256 of some bytes: the x-amz-content-sha256 header of a request with this body.</summary>
        public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes ?? Array.Empty<byte>()));

        /// <summary>
        /// The Authorization header for a request. <paramref name="headers"/> holds every header to sign, host and
        /// x-amz-date and x-amz-content-sha256 included; <paramref name="query"/> is the query's names and values, not yet encoded.
        /// </summary>
        public static string Authorization(string method, string path, IEnumerable<KeyValuePair<string, string>> query,
            IDictionary<string, string> headers, string payloadHash, string region, string key, string secret, DateTime at)
        {
            var sorted = headers.Select(h => (Name: h.Key.ToLowerInvariant(), Value: Trim(h.Value)))
                .OrderBy(h => h.Name, StringComparer.Ordinal).ToList();
            string signedHeaders = string.Join(";", sorted.Select(h => h.Name));
            string canonical = string.Join("\n",
                method,
                path,
                CanonicalQuery(query),
                string.Concat(sorted.Select(h => h.Name + ":" + h.Value + "\n")),
                signedHeaders,
                payloadHash);
            string scope = Scope(at, region);
            return $"{Algorithm} Credential={key}/{scope}, SignedHeaders={signedHeaders}, Signature={Signature(canonical, scope, region, secret, at)}";
        }

        /// <summary>
        /// The query of a presigned URL: anyone with it can make this request until it runs out, with no key of their own.
        /// </summary>
        public static string PresignedQuery(string method, string host, string path, IEnumerable<KeyValuePair<string, string>> query,
            string region, string key, string secret, string token, DateTime at, int seconds)
        {
            string scope = Scope(at, region);
            var all = new List<KeyValuePair<string, string>>(query ?? Enumerable.Empty<KeyValuePair<string, string>>())
            {
                new("X-Amz-Algorithm", Algorithm),
                new("X-Amz-Credential", key + "/" + scope),
                new("X-Amz-Date", Stamp(at)),
                new("X-Amz-Expires", seconds.ToString(CultureInfo.InvariantCulture)),
                new("X-Amz-SignedHeaders", "host"),
            };
            if (!string.IsNullOrEmpty(token)) all.Add(new("X-Amz-Security-Token", token));
            string canonical = string.Join("\n", method, path, CanonicalQuery(all), "host:" + host + "\n", "host", UnsignedPayload);
            // The signature comes last, as AWS writes it, and isn't part of what is signed.
            return CanonicalQuery(all) + "&X-Amz-Signature=" + Signature(canonical, scope, region, secret, at);
        }

        /// <summary>yyyyMMddTHHmmssZ, the x-amz-date of a request.</summary>
        public static string Stamp(DateTime at) => at.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        private static string Scope(DateTime at, string region) =>
            at.ToUniversalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "/" + region + "/" + Service + "/aws4_request";

        private static string Signature(string canonical, string scope, string region, string secret, DateTime at)
        {
            string toSign = string.Join("\n", Algorithm, Stamp(at), scope, Hash(Encoding.UTF8.GetBytes(canonical)));
            byte[] signing = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes("AWS4" + secret),
                at.ToUniversalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture)), region), Service), "aws4_request");
            return Convert.ToHexStringLower(Hmac(signing, toSign));
        }

        private static byte[] Hmac(byte[] key, string text) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));

        /// <summary>The query sorted by encoded name, each name and value encoded, joined with &amp;.</summary>
        public static string CanonicalQuery(IEnumerable<KeyValuePair<string, string>> query) =>
            string.Join("&", (query ?? Enumerable.Empty<KeyValuePair<string, string>>())
                .Select(p => (Name: Encode(p.Key), Value: Encode(p.Value ?? string.Empty)))
                .OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal)
                .Select(p => p.Name + "=" + p.Value));

        /// <summary>
        /// Percent-encodes text as S3 signs it: every byte but A-Z, a-z, 0-9 and - _ . ~ (and / when
        /// <paramref name="keepSlash"/>, for an object's path).
        /// </summary>
        public static string Encode(string text, bool keepSlash = false)
        {
            var sb = new StringBuilder();
            foreach (byte b in Encoding.UTF8.GetBytes(text))
            {
                char ch = (char)b;
                if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.' or '~' || keepSlash && ch == '/') sb.Append(ch);
                else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private static string Trim(string value) => string.Join(" ", (value ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
