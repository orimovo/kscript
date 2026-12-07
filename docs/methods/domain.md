# Domains

A `domain` is a domain name such as `api.example.co.uk`. Declaring a value as `domain` checks it when it is set, compares it without regard to case, and accepts international names such as `bücher.example`.

## ->ascii()

`->ascii()` gives the form DNS uses, where each international label is written as `xn--` and letters DNS allows. Use it when you pass a domain to a tool or service that only takes plain ASCII:

```kscript
$shop: domain = 'Bücher.example'
echo $shop->ascii()           // 'xn--bcher-kva.example' because ü can't go into DNS as it is
$plain: domain = 'example.com'
echo $plain->ascii()          // 'example.com' because a plain name is already ASCII
```

## ->is_subdomain_of()

`->is_subdomain_of(other)` is true when the domain is the other one or sits under it, as `api.example.com` sits under `example.com`. Use it to accept links and redirects only to your own sites:

```kscript
$api: domain = 'api.example.co.uk'
echo $api->is_subdomain_of('example.co.uk')     // true because api. sits under example.co.uk
echo $api->is_subdomain_of('ample.co.uk')       // false because it has to match whole labels, not the end of one
```
