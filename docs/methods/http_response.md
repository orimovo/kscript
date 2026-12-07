# HTTP responses

An HTTP response is what a route gives back to the browser: a status code such as 200 or 404, headers, and a body. `@response(body)`, `@redirect(to)` and `@view(name)` from `KScript.Http` make one, and middleware gets one back from `$next($request)`. Its fields are `.status`, `.body`, `.type` (the Content-Type), `.headers` and `.is_ok`. `->with()` gives a copy with what you name changed, and `->without()` one with cookies or headers taken away, so they chain: `@response($post)->with(status: 201, headers: { Location: $url })`. [Returning a response](../http.md#returning-a-response) shows them in routes.

## ->header()

`->header(name)` gives one header's value, or `null` when the response doesn't have it. Header names match in any case. Use it in tests and middleware, such as checking where a redirect goes:

```kscript
import KScript.Http

$response = @redirect('/login')
echo $response.status                     // 302 because a redirect is a 302 unless you say otherwise
echo $response->header('location')        // '/login' because names match in any case
echo $response->header('X-Request-Id')    // null because no such header was set
```

## ->with()

`->with(status?, type?, headers?, cookie?, etag?, weak?, etag_from?, cache?)` gives a copy of the response with the things you name changed. Name only what changes, in one call: a status such as 201 after something is created, a Content-Type, headers (replacing ones with the same name), a cookie made with `@cookie()` (or a list of them), an ETag and a Cache-Control header:

```kscript
import KScript.Http

$created = @response({ saved: true })->with(status: 201, headers: { Location: '/orders/42' })
echo $created.status                                        // 201 because the status was changed
echo $created->header('Location')                           // '/orders/42' because headers: sets it
$export = @response('name,email')->with(type: 'text/csv')
echo $export.type                                           // 'text/csv' because type: sets the Content-Type
$page = @response('<h1>Posts</h1>')->with(cache: 300)
echo $page->header('Cache-Control')                         // 'public, max-age=300' because a number is a public max-age in seconds
$saved = @redirect('/')->with(cookie: @cookie('theme', 'dark', expires: 30d))
echo $saved->header('Set-Cookie')->starts_with('theme=dark')    // true because the cookie is sent with the redirect
```

`etag` tags the response with a hash of its body, `etag_from: $value` with a hash of a value you give, such as a record's `updated_at`, and `weak` makes the tag weak. A browser that already has that version gets `304` with no body.

## ->without()

`->without(cookie?, headers?)` gives a copy that deletes cookies in the browser or drops headers. `cookie:` takes a name, a list of names, or `@cookie('theme', path: '/admin')` for one set with a path or domain. Use it when someone signs out or turns a setting off:

```kscript
import KScript.Http

$signed_out = @redirect('/')->without(cookie: 'theme')
echo $signed_out->header('Set-Cookie')->contains('Max-Age=0')    // true because the browser is told the cookie has run out
$plain = @response('ok')->with(headers: { 'X-Debug': 'on' })->without(headers: ['X-Debug'])
echo $plain->header('X-Debug')                                   // null because the header was dropped
```
