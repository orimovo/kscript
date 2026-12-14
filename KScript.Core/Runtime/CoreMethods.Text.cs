using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

using KScript.Metadata;

namespace KScript.Runtime
{
    public sealed partial class CorePackage
    {
        /// <summary>The words of an identifier or a phrase: userId, user_id, User ID and user-id all give user and id. Acronyms stay together (HTMLParser is HTML, Parser).</summary>
        [GeneratedRegex(@"(?:\p{Lu}+(?=\p{Lu}\p{Ll})|\p{Lu}?[\p{Ll}\p{Lo}\p{Lm}\p{Mn}]+|\p{Lu}+|\p{Nd}+)\p{Nd}*", RegexOptions.CultureInvariant, 1000)]
        private static partial Regex IdentifierWords { get; }

        /// <summary>Words as a reader sees them: letters, marks and digits, with an apostrophe or hyphen inside (don't, well-known).</summary>
        [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}]+(?:['’\-][\p{L}\p{M}\p{Nd}]+)*", RegexOptions.CultureInvariant, 1000)]
        private static partial Regex ReadableWords { get; }

        [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 1000)]
        private static partial Regex Spaces { get; }

        /// <summary>How an ignore_case argument compares text.</summary>
        private static StringComparison CaseOf(CallContext c, int i) => c.Bool(i) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private static List<string> IdentifierParts(string text)
        {
            var parts = new List<string>();
            foreach (var match in IdentifierWords.EnumerateMatches(text))
                parts.Add(text.Substring(match.Index, match.Length));
            return parts;
        }

        private static string Capitalized(string word) =>
            word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word.Substring(1).ToLowerInvariant();

        private static string Hash(string text, string algorithm) => Convert.ToHexString(algorithm switch
        {
            "sha1" => SHA1.HashData(Encoding.UTF8.GetBytes(text)),
            "sha512" => SHA512.HashData(Encoding.UTF8.GetBytes(text)),
            _ => SHA256.HashData(Encoding.UTF8.GetBytes(text)),
        }).ToLowerInvariant();

        internal static bool SecureEquals(string left, string right)
        {
            // Always compare the same width, even for unequal lengths. A length
            // byte distinguishes padding from embedded NULs. Longer inputs use
            // a separate tag so a literal cannot be mistaken for their digest.
            Span<byte> a = stackalloc byte[65];
            try
            {
                WriteCredential(left, a);
                return SecureEquals(a, right);
            }
            finally { CryptographicOperations.ZeroMemory(a); }
        }

        internal static bool SecureEquals(ReadOnlySpan<byte> credential, ReadOnlySpan<char> right)
        {
            Span<byte> b = stackalloc byte[65];
            try
            {
                WriteCredential(right, b);
                return CryptographicOperations.FixedTimeEquals(credential, b);
            }
            finally { CryptographicOperations.ZeroMemory(b); }
        }

        private static void WriteCredential(ReadOnlySpan<char> text, Span<byte> destination)
        {
            destination.Clear();
            if (text.Length < destination.Length && Encoding.UTF8.GetByteCount(text) < destination.Length)
            {
                destination[0] = (byte)Encoding.UTF8.GetBytes(text, destination[1..]);
                return;
            }
            destination[0] = byte.MaxValue;
            // Keep short credentials off the managed heap and bound stack use for large input.
            Span<byte> bytes = text.Length <= 128 ? stackalloc byte[Encoding.UTF8.GetMaxByteCount(text.Length)]
                : new byte[Encoding.UTF8.GetByteCount(text)];
            int length = Encoding.UTF8.GetBytes(text, bytes);
            try { SHA256.HashData(bytes[..length], destination[1..]); }
            finally { CryptographicOperations.ZeroMemory(bytes[..length]); }
        }

        private static string Hmac(CallContext c, string text, string algorithm)
        {
            if (c.Arg(0) == null) throw c.Error("->hmac() needs a key, such as $config.webhooks.secret.", ErrorTypes.Argument);
            return HmacText(text, Values.ToStr(c.Arg(0)), algorithm, c.Str(2, "hex"), c);
        }

        internal static string HmacText(string text, string secret, string algorithm, string format, CallContext c)
        {
            Span<byte> buffer = stackalloc byte[HMACSHA512.HashSizeInBytes];
            int written = ComputeHmac(text, secret, algorithm, buffer, c);
            var digest = buffer[..written];
            return format switch
            {
                "hex" => Convert.ToHexStringLower(digest),
                "base64url" => System.Buffers.Text.Base64Url.EncodeToString(digest),
                _ => throw c.Error("->hmac() format must be hex or base64url.", ErrorTypes.Argument),
            };
        }

        // Use exactly the same length-tagged, zero-padded representation as
        // WriteCredential. Comparing encoded bytes preserves canonical spelling.
        internal static void WriteHmacCredential(ReadOnlySpan<char> text, string secret, Span<byte> destination)
        {
            Span<byte> digest = stackalloc byte[HMACSHA256.HashSizeInBytes];
            try
            {
                ComputeHmac(text, secret, "sha256", digest, null);
                destination.Clear();
                destination[0] = (byte)System.Buffers.Text.Base64Url.EncodeToUtf8(digest, destination[1..]);
            }
            finally { CryptographicOperations.ZeroMemory(digest); }
        }

        private static int ComputeHmac(ReadOnlySpan<char> text, string secret, string algorithm, Span<byte> buffer, CallContext c)
        {
            Span<byte> key = secret.Length <= 128 ? stackalloc byte[Encoding.UTF8.GetMaxByteCount(secret.Length)]
                : new byte[Encoding.UTF8.GetByteCount(secret)];
            Span<byte> data = text.Length <= 256 ? stackalloc byte[Encoding.UTF8.GetMaxByteCount(text.Length)]
                : new byte[Encoding.UTF8.GetByteCount(text)];
            int written;
            try
            {
                key = key[..Encoding.UTF8.GetBytes(secret, key)];
                data = data[..Encoding.UTF8.GetBytes(text, data)];
                written = algorithm switch
                {
                    "sha1" => HMACSHA1.HashData(key, data, buffer),
                    "sha512" => HMACSHA512.HashData(key, data, buffer),
                    "sha256" => HMACSHA256.HashData(key, data, buffer),
                    _ => throw c.Error($"->hmac() algorithm must be sha256, sha1 or sha512, not '{algorithm}'.", ErrorTypes.Argument),
                };
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
            return written;
        }

        /// <summary>Text cut into lines of at most width characters, breaking between words. A word longer than a line keeps its own line. Existing line breaks stay.</summary>
        private static string Wrap(string text, int width)
        {
            var lines = new List<string>();
            foreach (string paragraph in text.Replace("\r\n", "\n").Split('\n'))
            {
                var line = new StringBuilder();
                foreach (string word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.Length > 0 && line.Length + 1 + word.Length > width)
                    {
                        lines.Add(line.ToString());
                        line.Clear();
                    }
                    if (line.Length > 0) line.Append(' ');
                    line.Append(word);
                }
                lines.Add(line.ToString());
            }
            return string.Join("\n", lines);
        }

        private static string Mask(CallContext c, string text)
        {
            string with = Characters(c.Str(0, "*")).FirstOrDefault() ?? "*";
            int keep = Math.Max(0, c.Int(1, 0));
            List<string> characters = Characters(text);
            int hidden = Math.Max(0, characters.Count - keep);
            return string.Concat(Enumerable.Repeat(with, hidden)) + string.Concat(characters.Skip(hidden));
        }

        /// <summary>Where a separator first (or last) occurs, or -1; an empty separator never matches.</summary>
        private static int Find(string text, string separator, bool last) =>
            separator.Length == 0 ? -1 : last ? text.LastIndexOf(separator, StringComparison.Ordinal) : text.IndexOf(separator, StringComparison.Ordinal);

        private static void RegisterTextMethods(PackageBuilder p)
        {
            string s = KType.String;
            p.Method(s, "sha1", "", "The SHA-1 hash of the text, in hex. Use it only where another system asks for SHA-1.", s, (t, c) => Hash(S(t), "sha1"));
            p.Method(s, "sha512", "", "The SHA-512 hash of the text, in hex.", s, (t, c) => Hash(S(t), "sha512"));
            p.Method(s, "hmac", "key, algorithm?: sha256|sha1|sha512, format?: 'hex'|base64url", "The HMAC of the text with a secret key. Defaults to SHA-256 and hex. Use format: base64url for unpadded URL-safe base64. Compare signatures with @secure_equals().", s,
                (t, c) => Hmac(c, S(t), c.Str(1, "sha256")));

            p.Method(s, "case", "style: snake|kebab|camel|pascal", "The text as an identifier in one style: 'User ID'->case(snake) is user_id, kebab gives user-id, camel userId and pascal UserId.", s, (t, c) => c.Str(0) switch
            {
                "snake" => string.Join("_", IdentifierParts(S(t)).Select(w => w.ToLowerInvariant())),
                "kebab" => string.Join("-", IdentifierParts(S(t)).Select(w => w.ToLowerInvariant())),
                "camel" => string.Concat(IdentifierParts(S(t)).Select((w, i) => i == 0 ? w.ToLowerInvariant() : Capitalized(w))),
                "pascal" => string.Concat(IdentifierParts(S(t)).Select(Capitalized)),
                _ => throw c.Error($"{c.Display} takes snake, kebab, camel or pascal, not '{c.Str(0)}'.", ErrorTypes.Argument),
            });

            p.Method(s, "before", "text: string, last?: bool", "The text before the first time text occurs (or the last time, with last), or the whole text when it doesn't: 'a.tar.gz'->before('.', last) is a.tar.", s, (t, c) =>
            {
                int at = Find(S(t), c.Str(0), c.Bool(1));
                return at < 0 ? S(t) : S(t).Substring(0, at);
            });
            p.Method(s, "after", "text: string, last?: bool", "The text after the first time text occurs (or the last time, with last), or the whole text when it doesn't: 'a.tar.gz'->after('.', last) is gz.", s, (t, c) =>
            {
                int at = Find(S(t), c.Str(0), c.Bool(1));
                return at < 0 ? S(t) : S(t).Substring(at + c.Str(0).Length);
            });

            p.Method(s, "squish", "", "The text trimmed, with each run of spaces, tabs and line breaks inside made one space.", s, (t, c) => Spaces.Replace(S(t).Trim(), " "));
            p.Method(s, "words", "", "The words in the text, as a list, without spaces or punctuation. Letters in any script count, and don't or well-known is one word.", "string[]", (t, c) =>
            {
                string text = S(t);
                var words = new List<object>();
                foreach (var match in ReadableWords.EnumerateMatches(text))
                    words.Add(text.Substring(match.Index, match.Length));
                return words;
            });
            p.Method(s, "wrap", "width: number", "The text with line breaks between words so no line is longer than width (unless one word is). Works well with @terminal_width().", s, (t, c) =>
            {
                int width = c.Int(0);
                if (width < 1) throw c.Error($"->wrap() needs a width of at least 1, not {width}.", ErrorTypes.Argument);
                return Wrap(S(t), width);
            });
            p.Method(s, "mask", "char?: string, keep_end?: number", "The text with each character replaced by char (* by default), apart from the last keep_end characters: ->mask('*', keep_end: 4) shows only the last four.", s, (t, c) => Mask(c, S(t)));
            p.Method(s, "is_numeric", "", "True when the whole text is a number, such as '42', '-3.5' or '1e3'. Spaces around it are allowed.", KType.Bool, (t, c) =>
                double.TryParse(S(t).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && double.IsFinite(n));

            p.Command("secure_equals", "a: string, b: string", "True when two secrets, such as a webhook signature and the one you worked out, are the same. Takes the same time however much of them matches, so it gives nothing away.", KType.Bool, c =>
            {
                if (c.Arg(0) == null || c.Arg(1) == null) return false;
                return SecureEquals(Values.ToStr(c.Arg(0)), Values.ToStr(c.Arg(1)));
            }, "@secure_equals('payload'->hmac('secret'), 'payload'->hmac('secret'))");
            p.Command("escape_regex", "text: string", "Text with every character that means something in a regular expression escaped, so it matches only itself: build a pattern from what a user typed.", KType.String,
                c => Regex.Escape(c.Str(0)), "'Price: $5 (each)'->matches(@escape_regex('$5 ('))");
        }
    }
}
