using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using KScript.Metadata;

namespace KScript.Runtime
{
    /// <summary>
    /// <c>key</c>: a private signing key, ES256 (an EC P-256 key), from <c>@key()</c> or PEM text. It signs JSON Web
    /// Signatures (what ACME, as Let's Encrypt speaks, and many APIs ask for) and certificate requests. It is secret:
    /// it prints as its algorithm and thumbprint, and <c>->pem()</c> is the only way to its text. == compares the key;
    /// keys have no order and take no operators.
    /// </summary>
    public sealed class KeyType : NativeType
    {
        public const string TypeName = "key";

        public override string Name => TypeName;

        public override string Description => "A private signing key (ES256): it signs JSON Web Signatures and certificate requests. It prints as its thumbprint; ->pem() gives its text to keep.";

        public override string Example => "@key()->pem()";

        public override bool Secret => true;

        public override RawText RawText => RawText.Word;

        public override IReadOnlyList<string> StringMethods => Array.Empty<string>();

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
            const string Let = "<let name=\"account\" value=\"@key()\" />\n";
            m.Field("jwk", KType.Map, "The public half as a JSON Web Key, { kty, crv, x, y }: what a service is told so it can check signatures. It holds nothing secret.",
                (t, _) => new ScriptMap((ScriptMap)((NativeText)t).Part("jwk")),
                Let + "<echo>{ $account.jwk.crv }</echo>");
            m.Field("thumbprint", KType.String, "The public key's RFC 7638 thumbprint, base64url: a short name for the key that never changes, as ACME's challenge answers use.",
                (t, _) => ((NativeText)t).Part("thumbprint"),
                Let + "<echo>{ $account.thumbprint->count() }</echo>");
            m.Method("pem", "", "The private key as PEM text (PKCS#8), to keep in a file or a secret store and read back into a key. Never send or log it.", KType.String,
                (t, _) => ((NativeText)t).Text,
                Let + "<echo>{ $account->pem()->starts_with('-----BEGIN PRIVATE KEY-----') }</echo>");
            m.Method("sign", "payload: any, header?: map, compact?: bool",
                "A JSON Web Signature (RFC 7515, ES256) of the payload: a map or list is sent as JSON, text as it is, and null as an empty payload. header adds to the protected header (nonce, url, jwk or kid). It returns the flattened form, { protected, payload, signature }, which ACME posts; compact gives header.payload.signature text instead.",
                KType.Any, (t, c) => Sign((NativeText)t, c),
                Let + "<let name=\"signed\" value=\"$account->sign({ hello: 'world' }, header: { nonce: 'abc' })\" />\n<echo>{ $signed.signature->count() }</echo>");
            m.Method("verify", "jws: string|map",
                "True when the JSON Web Signature, compact text or the flattened { protected, payload, signature } map, was signed by this key with ES256.",
                KType.Bool, (t, c) => Verify((NativeText)t, Values.Unwrap(c.Arg(0, "jws"))),
                Let + "<echo>{ $account->verify($account->sign({ hello: 'world' }, compact)) }</echo>");
            m.Method("csr", "domains: string[]",
                "A certificate signing request (PKCS#10) for the domains, signed with this key, as base64url DER: what a certificate authority is sent to issue a certificate for this key. The first domain is also the subject.",
                KType.String, (t, c) => Csr((NativeText)t, c),
                "<let name=\"site\" value=\"@key()\" />\n<echo>{ $site->csr(domains: ['example.com', 'www.example.com'])->count() gt 100 }</echo>");
        }

        /// <summary>A new ES256 (P-256) key, as @key() gives.</summary>
        public static NativeText New()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return Make(key);
        }

        private static NativeText Make(ECDsa key)
        {
            string pem = key.ExportPkcs8PrivateKeyPem();
            ECParameters p = key.ExportParameters(false);
            var jwk = new ScriptMap { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = Jose.Encode(p.Q.X), ["y"] = Jose.Encode(p.Q.Y) };
            string canonical = $"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{jwk["x"]}\",\"y\":\"{jwk["y"]}\"}}";
            string thumbprint = Jose.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
            return new NativeText(TypeName, pem, new ScriptMap { ["jwk"] = jwk, ["thumbprint"] = thumbprint }, $"ES256 key {thumbprint}");
        }

        private static ECDsa Open(NativeText key)
        {
            var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(key.Text);
            return ecdsa;
        }

        private static object Sign(NativeText key, CallContext c)
        {
            object payload = Values.Unwrap(c.Arg(0, "payload"));
            string payloadText = payload switch
            {
                null => string.Empty,
                string text => text,
                ScriptMap or List<object> => Values.ToJson(payload),
                _ => Values.ToStr(payload),
            };
            var header = new ScriptMap { ["alg"] = "ES256" };
            if (Values.Unwrap(c.Arg(1, "header")) is ScriptMap extra)
                foreach (var pair in extra)
                    if (pair.Key != "alg") header[pair.Key] = pair.Value;
            if (header.ContainsKey("jwk") && header.ContainsKey("kid"))
                throw c.Error("A JWS header names its key with jwk or with kid, not both: give jwk until the service has given you a kid (an account URL), then kid.", ErrorTypes.Argument);

            string protectedPart = Jose.Encode(Encoding.UTF8.GetBytes(Values.ToJson(header)));
            string payloadPart = payloadText.Length == 0 ? string.Empty : Jose.Encode(Encoding.UTF8.GetBytes(payloadText));
            using ECDsa ecdsa = Open(key);
            byte[] signature = ecdsa.SignData(Encoding.ASCII.GetBytes(protectedPart + "." + payloadPart), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            string signaturePart = Jose.Encode(signature);
            if (Values.Truthy(c.Arg(2, "compact"))) return protectedPart + "." + payloadPart + "." + signaturePart;
            return new ScriptMap { ["protected"] = protectedPart, ["payload"] = payloadPart, ["signature"] = signaturePart };
        }

        private static bool Verify(NativeText key, object jws)
        {
            string protectedPart, payloadPart, signaturePart;
            if (jws is ScriptMap flattened)
            {
                protectedPart = flattened.GetValueOrDefault("protected") as string;
                payloadPart = flattened.GetValueOrDefault("payload") as string ?? string.Empty;
                signaturePart = flattened.GetValueOrDefault("signature") as string;
            }
            else
            {
                string[] parts = Values.ToStr(jws)?.Split('.');
                if (parts == null || parts.Length != 3) return false;
                (protectedPart, payloadPart, signaturePart) = (parts[0], parts[1], parts[2]);
            }
            if (protectedPart == null || signaturePart == null) return false;
            try
            {
                if (Values.ParseJson(Encoding.UTF8.GetString(Jose.Decode(protectedPart))) is not ScriptMap header || header.GetValueOrDefault("alg") as string != "ES256")
                    return false;
                byte[] signature = Jose.Decode(signaturePart);
                using ECDsa ecdsa = Open(key);
                return signature.Length == 64 && ecdsa.VerifyData(Encoding.ASCII.GetBytes(protectedPart + "." + payloadPart), signature,
                    HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
            catch (Exception ex) when (ex is FormatException or KScriptException or ArgumentException or DecoderFallbackException)
            {
                return false;
            }
        }

        private static object Csr(NativeText key, CallContext c)
        {
            if (Values.Unwrap(c.Arg(0, "domains")) is not List<object> given || given.Count == 0)
                throw c.Error("->csr() needs the domains the certificate is for: ->csr(domains: ['example.com', 'www.example.com']).", ErrorTypes.Argument);
            var domains = new List<string>();
            foreach (object item in given)
            {
                string domain = Values.ToStr(item)?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(domain) || domain.Contains(' ') || domain.Contains('/'))
                    throw c.Error($"'{Values.ToStr(item)}' isn't a domain name. Give names such as example.com or *.example.com.", ErrorTypes.Argument);
                if (!domains.Contains(domain)) domains.Add(domain);
            }
            using ECDsa ecdsa = Open(key);
            var request = new CertificateRequest(new X500DistinguishedName("CN=" + domains[0]), ecdsa, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            foreach (string domain in domains)
            {
                if (System.Net.IPAddress.TryParse(domain, out System.Net.IPAddress address)) names.AddIpAddress(address);
                else names.AddDnsName(domain);
            }
            request.CertificateExtensions.Add(names.Build());
            return Jose.Encode(request.CreateSigningRequest());
        }

        public override (object Value, string Reason) Parse(string s)
        {
            if (!s.Contains("-----BEGIN", StringComparison.Ordinal))
                return (null, "it needs to be a private key in PEM text (-----BEGIN PRIVATE KEY-----), as ->pem() gives");
            try
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportFromPem(s);
                if (ecdsa.KeySize != 256 || ecdsa.ExportParameters(false).Curve.Oid?.FriendlyName is string curve && curve != "nistP256" && curve != "ECDSA_P256")
                    return (null, "only P-256 (ES256) keys can be used: make one with @key()");
                ecdsa.ExportParameters(true);
                return (Make(ecdsa), null);
            }
            catch (CryptographicException)
            {
                return (null, "it isn't a private key: only P-256 (ES256) keys can be used, and the PEM must hold the private part");
            }
            catch (ArgumentException)
            {
                return (null, "it isn't a private key in PEM text (-----BEGIN PRIVATE KEY-----)");
            }
        }
    }
}
