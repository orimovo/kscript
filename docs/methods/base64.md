# Base64

A `base64` value is binary data or text written in base64, the form that carries files and tokens inside JSON, email and URLs. Declaring a value as `base64` checks it is valid base64 when it is set. Text becomes base64 with `->to_base64()`, and the method below reads it back.

## ->decode()

`->decode()` gives the text the base64 holds, read as UTF-8. Use it on a token or a field that an API sends base64 encoded:

```kscript
$greeting: base64 = 'aGVsbG8gd29ybGQ='
echo $greeting->decode()                  // 'hello world' because that is the text the base64 holds
echo 'tea'->to_base64()->decode()         // 'tea' because decoding gives back what was encoded
```
