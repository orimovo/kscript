using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

using KScript.Metadata;

namespace KScript.Runtime
{
    /// <summary>
    /// <c>jwt</c>: a JSON Web Token, three base64url parts. Its header and claims can be read; its signature isn't
    /// checked. A token is an opaque credential: it takes no operators and has no order, and == compares the token.
    /// </summary>
    public sealed class JwtType : NativeType
    {
        public override string Name => "jwt";

        public override string Description => "A JSON Web Token: three base64url parts. Its claims can be read; its signature isn't checked.";

        public override string Example => "'eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.sig'";

        public override RawText RawText => RawText.Word;

        public override IReadOnlyList<string> StringMethods => NativeTypes.Searchable;

        public override IReadOnlyList<string> Completions => Array.Empty<string>();

        public override Equality Equality => Equality.ByText;

        public override Ordering Ordering => Ordering.None;

        public override Iteration Iteration => Iteration.None;

        protected override void DeclareOperators(NativeOperators o)
        {
        }

        protected override void DeclareListMembers(NativeListMembers l)
        {
        }

        protected override void DeclareMembers(NativeMembers m)
        {
            const string Let = "<let name=\"x\" type=\"jwt\" value=\"'eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJqb2FuIiwiZXhwIjoxNzAwMDAwMDAwfQ.sig'\" />\n";
            m.Field("header", KType.Map, "The token's header: { alg, typ, ... }.", (t, _) => Part(t, "header"), Let + "<echo>{ $x.header }</echo>");
            m.Field("claims", KType.Map, "The token's claims: { sub, exp, ... }. The signature isn't checked, so don't trust them for sign-in.", (t, _) => Part(t, "claims"),
                Let + "<echo>{ $x.claims }</echo>");
            m.Field("expires", KType.Date, "When the token expires (its exp claim), or null if it doesn't say.", (t, _) =>
                ((ScriptMap)Part(t, "claims")).TryGetValue("exp", out object exp) && exp is double seconds ? DateTimeOffset.FromUnixTimeSeconds((long)seconds).LocalDateTime : null,
                Let + "<echo>{ $x.expires }</echo>");
            m.Field("is_expired", KType.Bool, "True when its exp claim is in the past.", (t, _) =>
                Boxes.Of(IsExpired((ScriptMap)Part(t, "claims"))),
                Let + "<echo>{ $x.is_expired }</echo>");
        }

        private static bool IsExpired(ScriptMap claims)
        {
            // Claims are mutable. Read exp and the clock anew, without constructing
            // another date after an expires check. Keep the same range errors.
            if (!claims.TryGetValue("exp", out object exp) || exp is not double seconds) return false;
            long whole = (long)seconds;
            if (whole < DateTimeOffset.MinValue.ToUnixTimeSeconds() || whole > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                return DateTimeOffset.FromUnixTimeSeconds(whole) < DateTimeOffset.UtcNow;
            return whole * TimeSpan.TicksPerSecond < DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks;
        }

        private static object Part(object target, string name) => ((NativeText)target).Part(name);

        private static readonly string[] PartNames = ["header", "claims"];
        // Only retain the last ordered set of standard names for each part. The parser
        // can be used concurrently. A map copies shared names before changing them.
        private string[] headerNames, claimNames;

        public override (object Value, string Reason) Parse(string s)
        {
            ReadOnlySpan<char> token = s.AsSpan().Trim();
            if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) token = token[7..].Trim();
            int first = token.IndexOf('.');
            ReadOnlySpan<char> rest = token[(first + 1)..];
            int separator = rest.IndexOf('.');
            if (separator < 0 || rest[(separator + 1)..].Contains('.'))
                return (null, "it needs three parts separated by dots (header.payload.signature)");
            try
            {
                var header = ParseObject(token[..first], ref headerNames);
                var claims = header == null ? null : ParseObject(rest[..separator], ref claimNames);
                if (claims == null) return (null, "its header and payload must be JSON objects");
                return (new NativeText("jwt", token.Length == s.Length ? s : token.ToString(), ScriptMap.WithInlineRow(PartNames, header, claims)), null);
            }
            catch (Exception e) when (e is FormatException or JsonException)
            {
                return (null, "its header and payload must be base64url JSON");
            }
        }

        private static readonly SearchValues<char> UrlAlphabet = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

        private static object ParseObject(ReadOnlySpan<char> part, ref string[] names)
        {
            // Decode the usual unpadded URL form directly. Preserve the base64 type's
            // handling of standard alphabet, whitespace and padding for other inputs.
            if (part.ContainsAnyExcept(UrlAlphabet)) return ReadObject(Base64Type.Bytes(part.ToString()), ref names);
            Span<byte> buffer = part.Length <= 1024 ? stackalloc byte[part.Length] : new byte[part.Length];
            int written = Base64Url.DecodeFromChars(part, buffer);
            return ReadObject(buffer[..written], ref names);
        }

        private static object ReadObject(ReadOnlySpan<byte> bytes, ref string[] names)
        {
            if (Utf8.IsValid(bytes))
            {
                if (bytes.Length is > 1 and <= 256 && bytes[0] == (byte)'{' &&
                    !bytes[1..].ContainsAny((byte)'{', (byte)'[') && TryReadFlatObject(bytes, ref names, out var map)) return map;
                return Values.ReadStrictObject(bytes);
            }
            // Preserve replacement characters for invalid UTF-8.
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(bytes));
            return doc.RootElement.ValueKind == JsonValueKind.Object ? Values.FromJson(doc.RootElement) : null;
        }

        private static string AlgorithmName(ReadOnlySpan<byte> name)
        {
            if (name.Length != 5) return null;
            return name[0] switch
            {
                (byte)'H' => name.SequenceEqual("HS256"u8) ? "HS256" : name.SequenceEqual("HS384"u8) ? "HS384" : name.SequenceEqual("HS512"u8) ? "HS512" : null,
                (byte)'R' => name.SequenceEqual("RS256"u8) ? "RS256" : name.SequenceEqual("RS384"u8) ? "RS384" : name.SequenceEqual("RS512"u8) ? "RS512" : null,
                (byte)'E' => name.SequenceEqual("ES256"u8) ? "ES256" : name.SequenceEqual("ES384"u8) ? "ES384" : name.SequenceEqual("ES512"u8) ? "ES512" : null,
                (byte)'P' => name.SequenceEqual("PS256"u8) ? "PS256" : name.SequenceEqual("PS384"u8) ? "PS384" : name.SequenceEqual("PS512"u8) ? "PS512" : null,
                _ => null,
            };
        }

        private static ScriptMap FromPrefix(string[] layout, object[] slots, int matched, object first, object second)
        {
            if (slots != null) return ScriptMap.WithSharedNames(layout, slots, matched);
            if (matched == layout.Length) return ScriptMap.WithInlineRow(layout, first, second);
            // A partial layout must still accept a different next key.
            var map = new ScriptMap(layout.Length);
            if (matched == 1) map[layout[0]] = first;
            return map;
        }

        // Small headers and claim sets usually contain strings and timestamps.
        // Keep the strict JSON tokenizer and parse all values into fresh storage.
        private static bool TryReadFlatObject(ReadOnlySpan<byte> bytes, ref string[] names, out ScriptMap map)
        {
            map = null;
            var reader = new Utf8JsonReader(bytes);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            string[] layout = Volatile.Read(ref names);
            // Fill fresh slots directly while the ordered names match. On a mismatch
            // hand the prefix to ScriptMap so duplicates and reordered keys work as usual.
            object[] slots = layout is { Length: > 2 } ? new object[layout.Length] : null;
            object first = null, second = null;
            int matched = 0;
            if (layout == null) map = new ScriptMap(4);
            bool standard = true;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                ReadOnlySpan<byte> key = reader.ValueSpan;
                string name = key.SequenceEqual("alg"u8) ? "alg" :
                    key.SequenceEqual("typ"u8) ? "typ" :
                    key.SequenceEqual("sub"u8) ? "sub" :
                    key.SequenceEqual("exp"u8) ? "exp" :
                    key.SequenceEqual("iat"u8) ? "iat" :
                    key.SequenceEqual("iss"u8) ? "iss" :
                    key.SequenceEqual("aud"u8) ? "aud" :
                    key.SequenceEqual("kid"u8) ? "kid" :
                    key.SequenceEqual("nbf"u8) ? "nbf" :
                    key.SequenceEqual("jti"u8) ? "jti" : null;
                if (name == null)
                {
                    standard = false;
                    name = reader.GetString();
                }
                if (!reader.Read()) return false;
                object value;
                switch (reader.TokenType)
                {
                    case JsonTokenType.String:
                        // Reuse protocol constants only. A different spelling,
                        // escape or private value still takes the JSON string path.
                        value = name switch
                        {
                            "typ" when reader.ValueSpan.SequenceEqual("JWT"u8) => "JWT",
                            "alg" => AlgorithmName(reader.ValueSpan) ?? reader.GetString(),
                            _ => reader.GetString(),
                        };
                        break;
                    case JsonTokenType.Number when reader.ValueSpan.Length < 16:
                        value = Boxes.Of(reader.GetDouble());
                        break;
                    case JsonTokenType.True:
                    case JsonTokenType.False:
                        value = Boxes.Of(reader.GetBoolean());
                        break;
                    case JsonTokenType.Null:
                        value = null;
                        break;
                    default:
                        return false;
                }
                if (map == null && matched < layout.Length && ReferenceEquals(layout[matched], name))
                {
                    if (slots != null) slots[matched] = value;
                    else if (matched == 0) first = value;
                    else second = value;
                    matched++;
                    continue;
                }
                map ??= FromPrefix(layout, slots, matched, first, second);
                map[name] = value;
            }
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) return false;
            map ??= FromPrefix(layout, slots, matched, first, second);
            if (standard && map.Count > 0 && map.SharedNames?.Length != map.Count)
            {
                map.TrimExcess();
                Volatile.Write(ref names, map.ShareColumnNames());
            }
            return true;
        }
    }
}
