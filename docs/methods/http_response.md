# HTTP responses

An HTTP response is what a route gives back to the browser: a status code such as 200 or 404, headers, and a body. `@response(body)`, `@redirect(to)` and `@view(name)` from `KScript.Http` make one, and middleware gets one back from `$next($request)`. Its fields are `.status`, `.body`, `.type` (the Content-Type), `.headers` and `.is_ok`. The `with_` methods give a copy with one thing changed, so they chain: `@response($post)->with_status(201)->with_header('Location', $url)`. [Returning a response](../http.md#returning-a-response) shows them in routes.

## ->header()

`->header(name)` gives one header's value, or `null` when the response doesn't have it. Header names match in any case. Use it in tests and middleware, such as checking where a redirect goes:

```kscript
import KScript.Http

$response = @redirect('/login')
echo $response.status                     // 302 because a redirect is a 302 unless you say otherwise
echo $response->header('location')        // '/login' because names match in any case
echo $response->header('X-Request-Id')    // null because no such header was set
```

## ->with_cache()

`->with_cache(directives)` sets the Cache-Control header, which says how long browsers and proxies may keep the response. Pass the header text, or a number of seconds as a short way to write `public, max-age=` that many. Use it on pages that change rarely, such as a list of blog posts:

```kscript
import KScript.Http

$page = @response('<h1>Posts</h1>')->with_cache(300)
echo $page->header('Cache-Control')                                   // 'public, max-age=300' because 300 means five minutes, public
echo @response('Hi')->with_cache('private, no-store')->header('Cache-Control')    // 'private, no-store' because text is used as it is
```

## ->with_cookie()

`->with_cookie(name, value, expires?, path?, domain?, http_only?, secure?, same_site?)` sets a cookie. It is HttpOnly and SameSite=Lax unless you say otherwise, Secure on https, and lasts until the browser closes unless `expires:` gives a time such as `30d`. Use it to remember small choices, such as a theme:

```kscript
import KScript.Http

$response = @redirect('/')->with_cookie('theme', 'dark', expires: 30d)
echo $response->header('Set-Cookie')      // 'theme=dark; Path=/; Max-Age=2592000; HttpOnly; SameSite=Lax' because 30 days is 2592000 seconds
```

## ->with_etag()

`->with_etag(value?, weak?)` sets the ETag header: a hash of the value you give, or of the body without one. With the `etag` middleware, a browser that already has this version gets a short 304 answer instead of the whole body again. `weak` marks it as weak, for bodies that may differ in small ways:

```kscript
import KScript.Http

$post = @response({ id: 1, title: 'Hello' })
echo $post->with_etag('v7')->header('ETag')           // '"IqcGrmcjTp_OifB96tjgPiydLjo"' because it is a hash of v7, in quotes
echo $post->with_etag('v7', weak)->header('ETag')     // 'W/"IqcGrmcjTp_OifB96tjgPiydLjo"' because weak puts W/ in front
```

## ->with_header()

`->with_header(name, value)` sets a header, replacing one with the same name, except `Set-Cookie`, which adds another each time. Middleware uses it to add a header to every page, such as one that stops other sites framing yours:

```kscript
import KScript.Http

$response = @response('<h1>Home</h1>')->with_header('X-Frame-Options', 'DENY')
echo $response->header('X-Frame-Options')     // 'DENY' because the header was just set
```

## ->with_status()

`->with_status(code)` changes the status code. Use 201 after something is created, 202 when work was queued, or 422 when a form has mistakes, so API clients can tell what happened without reading the body:

```kscript
import KScript.Http

$created = @response({ saved: true })->with_status(201)
echo $created.status      // 201 because it was changed from 200
echo $created.is_ok       // true because every 2xx code counts as ok
```

## ->with_type()

`->with_type(type)` changes the Content-Type, which tells the browser what the body is. `@response()` picks one from the body; change it when you send something it can't guess, such as a CSV export:

```kscript
import KScript.Http

$export = @response('name,email')->with_type('text/csv')
echo $export.type         // 'text/csv' because the type was changed
```

## ->without_cookie()

`->without_cookie(name, path?, domain?)` tells the browser to delete a cookie, by setting it again as already run out. Give the same path and domain it was set with, or the browser keeps the old one. Use it on sign-out or to forget a choice:

```kscript
import KScript.Http

$response = @redirect('/')->without_cookie('theme')
echo $response->header('Set-Cookie')->starts_with('theme=;')      // true because the cookie is sent again empty
echo $response->header('Set-Cookie')->contains('Max-Age=0')       // true because Max-Age=0 makes the browser delete it
```
