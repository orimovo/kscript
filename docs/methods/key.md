# Signing keys

A `key` value is a private signing key: an ES256 key (elliptic curve P-256), the kind ACME services such as Let's Encrypt, Apple's and Google's APIs, and most JSON Web Token issuers ask for. `@key()` makes a new one. It signs JSON Web Signatures and certificate requests, and checks signatures it made. Like a password, it keeps its secret: it prints as its thumbprint, and [`->pem()`](#-pem) is the only way to its text, so it never ends up in a log or a page by accident. Read [Signing keys](../types.md#signing-keys) for the type itself.

## ->csr()

`->csr(domains)` makes a certificate signing request for the domains, signed with this key, as base64url DER text. It's what a certificate authority is sent to issue a certificate for the key: the certificate then works with this key, and with no other. The first domain is also the request's subject:

```kscript
$site = @key()
$request = $site->csr(domains: ['example.com', 'www.example.com'])
echo $request->count() > 100        // true because a request holds the public key, the names and a signature
echo $request->contains('=')        // false because base64url text has no padding
```

## ->pem()

`->pem()` gives the private key as PEM text (PKCS#8), to keep in a file or a secret store. The text reads back into the same key, so a script can make a key once and use it from then on. Never send it or log it:

```kscript
$account = @key()
$saved = $account->pem()
echo $saved->starts_with('-----BEGIN PRIVATE KEY-----')   // true because PEM text names what it holds
$again: key = $saved
echo $again.thumbprint == $account.thumbprint             // true because it is the same key read back
```

## ->sign()

`->sign(payload, header?, compact?)` signs the payload as a JSON Web Signature with ES256. A map or a list is sent as JSON, text as it is, and `null` as an empty payload. `header` adds to the protected header, such as the `nonce`, the `url` and how the service finds the key: `jwk` (the public key itself, `$key.jwk`) or `kid` (an id the service gave it), never both. It returns the flattened form `{ protected, payload, signature }`, which ACME services want posted as JSON; `compact` gives the `header.payload.signature` text that tokens use:

```kscript
$account = @key()
$signed = $account->sign({ termsOfServiceAgreed: true }, header: { nonce: 'abc', url: 'https://acme.example/new-account', jwk: $account.jwk })
echo $signed->keys()                                       // ['protected', 'payload', 'signature'] because that is the flattened form
echo $account->sign(null, header: { kid: 'https://acme.example/acct/1' }).payload == ''  // true because null signs an empty payload
echo $account->sign({ sub: 'ada' }, compact)->split('.')->count()   // 3 because a compact signature has three parts
```

## ->verify()

`->verify(jws)` is true when the signature, compact text or the flattened map, was made by this key. It is false for another key's signature, or for one whose header or payload was changed after signing:

```kscript
$account = @key()
$token = $account->sign({ sub: 'ada' }, compact)
echo $account->verify($token)          // true because this key signed it
echo @key()->verify($token)            // false because another key didn't
echo $account->verify($token + 'A')    // false because the signature no longer matches
```
