# Routes, controllers and middleware: KScript.Http

## Introduction

KScript.Http turns `kscript serve` into a server framework. A route file maps HTTP methods and paths to controllers. A controller is an ordinary `fn` that returns a view, JSON or a response. Middleware runs around controllers, for logging, CORS, sign-in, rate limits or checks of your own.

Pages you already have keep working. `kscript serve` sends each request to the routes first, and anything no route matches goes on to the site's pages and files.

```sh
kscript serve samples/http-app      # serve the sample, then open http://localhost:8080/people
kscript routes samples/http-app     # print the route table
kscript openapi samples/http-app    # print the OpenAPI document made from the routes
```

[`samples/http-app`](../samples/http-app) is a complete site with web routes, API routes, a controller, views, custom middleware and a `kscript.json`.

## Basic routing

### Route files

A route file imports KScript.Http and holds a `Routes { }` block (`<KScript.Routes>` in XML), the same way a `Window { }` block makes a desktop app. Its imports go at the top of the file, above the block. The simplest route answers with a body of its own:

```kscript
// routes.kscript
import KScript.Http

Routes {
  Get(path: /ping) {
    return 'pong'
  }
}
```

`kscript serve` loads route files from these places in the site folder:

| File | Routes |
| --- | --- |
| `routes/web.kscript`, or `routes.kscript` at the top (or `.ks.xml`) | Web routes, mounted at `/`. |
| `routes/api.kscript`, or `api.kscript` at the top (or `.ks.xml`) | API routes, mounted under `/api`. Their errors and missing routes are answered with JSON. |

If you would like to load other files, list them in `http.routes` in `kscript.json` (see [Settings](#settings-kscriptjson)).

You may generate a route and its controller with `kscript make` (see [Generating files](projects.md#generating-files-kscript-make)):

```sh
kscript make route users                  # a route and its controller
kscript make route "people/{id}" --api    # an API route with a path parameter
kscript make route people --resource      # resource routes and a controller with their functions
```

`kscript make controller`, `request`, `middleware` and `view` make the rest.

### Methods

There is a route for each HTTP method: `Get`, `Post`, `Put`, `Patch`, `Delete` and `Options`. `Get` answers `HEAD` too. `Any` answers every method, and `Route(methods: [get, post])` answers the ones you list:

```kscript
// routes.kscript
import KScript.Http
import "controllers/people.kscript" as people

Routes {
  Get(path: /people, to: @people.index)
  Post(path: /people, to: @people.store)
  Route(path: /search, methods: [get, post], to: @people.index)
}
```

Routes are tried in the order they are written, and the first match wins. A path that matches but has no route for the method gets `405 Method Not Allowed` with an `Allow` header. An `OPTIONS` request gets `204` with `Allow`, which is how CORS preflights are answered (see [cors](#built-in-middleware)).

### How a route answers

Each route has a `path` and one way to answer it:

- `to:` names the controller, a function of an imported script (`@people.show`) or an `fn` in the route file itself (`@show`). In XML it is written `to="people.show"`.
- `view:` renders a [view](#views), with the path parameters as its variables.
- `redirect:` sends the browser somewhere else, with `302` unless you give a `status:`.
- A `{ }` block is the route's own body, like an `fn`.

```kscript
// routes.kscript
import KScript.Http
import "controllers/people.kscript" as people

Routes {
  Get(path: /, view: 'home')
  Get(path: /people/{id}, to: @people.page)
  Get(path: /team, redirect: '/people', status: 301)
}
```

The route files run once for each of the server's workers, not on every request, and run again when a route file, or a script they import, changes. So a route file may use `if` to add routes only in some cases (by `$config`, say), but not by what one request holds. See [How it runs](#how-it-runs).

## Route parameters

A part of the path in braces is a route parameter. Its value reaches the controller as the variable of the same name, so `{id}` becomes `$id`:

```kscript
// routes.kscript
import KScript.Http
import "controllers/people.kscript" as people

Routes {
  Get(path: /people/{id}, to: @people.page)
  Get(path: /archive/{year?}, to: @people.index)
  Get(path: /files/{path*}, to: @people.index)
}
```

`{year?}` is optional, and `{path*}` takes the rest of the path. A path is a [slash path](types.md#slash-paths), so it needs no quotes: `path: /people/{id}` and `path: "/people/{id}"` are the same. Either way, `{id}` is a route parameter and is never filled in from a variable.

### Rules for parameters

`where:` gives a parameter a rule. A request that breaks the rule doesn't match the route, so the next route gets a try:

```kscript
// routes.kscript
import KScript.Http
import "controllers/people.kscript" as people

Routes {
  Get(path: /people/{id}, to: @people.page, where: { id: int })
  Get(path: /posts/{slug}, to: @people.index, where: { slug: slug })
}
```

The rules are `number`, `int`, `alpha`, `alnum`, `slug`, `uuid`, or a regular expression in quotes. In XML the same rules are written `where="id: int, slug: slug"`.

## Named routes

`name:` gives a route a name, so you can make its address with `@route()` instead of writing the path out. Names must be unique:

```kscript
// routes.kscript
import KScript.Http
import "controllers/people.kscript" as people

Routes {
  Get(path: /people/{id}, to: @people.page, name: 'people.page')
}
```

`@route('people.page', id: 3)` then gives `/people/3`. A controller can read the name of the route that matched it from `$request.route`.

## Listing routes

`@routes()` lists the project's routes: the ones its route files declare and the pages its site folder serves. Each is a map with `kind` (`'http'` for a declared route, `'page'` for a page), `path`, `name`, `methods`, `any_method`, `parameters`, `label_key`, `label` and `data`. A page's path is its address pattern, so `posts/[slug].md` is `/posts/{slug}`, with `['slug']` as its `parameters`. `kind: page` or `kind: http` lists only one kind:

```kscript
import KScript.Http

$pages = @routes(kind: page)
$post = $pages->find(fn(entry) => $entry.path == '/posts/{slug}')
echo $post.parameters                  // ['slug']
```

The list follows the same rules as the server: a page a route already answers, a template whose name starts with `_` and a static file aren't listed, and a page has one entry however many addresses reach it. Listing doesn't run a route, a page or middleware. It lists protected routes too, so a menu or a sitemap picks the ones it shows. `kscript routes --output json` prints the same list.

### Labels and data for a route

`label_key:` names a [translation](language.md#translations-t) for a route's label, and `data:` attaches a record of a type you declare, such as a menu's order and icon:

```kscript
// routes/web.kscript
import KScript.Http

type NavigationData {
  order: int
  icon: string
}

Routes {
  Get(path: '/', view: 'home.html', name: 'home', label_key: 'routes.home', data: NavigationData(order: 10, icon: 'home'))
  Get(path: '/about', view: 'about.html', name: 'about', label_key: 'routes.about', data: NavigationData(order: 20, icon: 'info'))
}
```

`@routes()` gives each route its `label` in the current locale, or the one `locale:` names, falling back as `@t()` does, and `null` when there is no translation. `data_type:` lists only the routes whose `data` is that type, so a page can build its menu from them. Another type with the same fields doesn't count:

```html
<nav>
  <for each="entry" in="@routes(data_type: NavigationData)->sort(by: .data.order)">
    <a href="{ @route($entry.name) }" data-icon="{ $entry.data.icon }">{ $entry.label }</a>
  </for>
</nav>
```

A Markdown page sets its key with `label_key:` in its front matter, and an HTML page with `<meta name="kscript:label-key" content="routes.about">`. A route without `data:` has `data: null`. `kscript routes --output json` leaves `data` out, since it belongs to the app.

### Matching a path

`@route_match()` finds what would answer a path without running it. It gives a `status` (200 when something answers, 405 when a route has the path but not the method, 404 when nothing has it), the `route` (as `@routes()` gives it), its `parameters` and the `allowed` methods:

```kscript
import KScript.Http

$match = @route_match('/posts/hello')
echo $match.parameters.slug            // hello
echo @route_match('/notes', method: 'DELETE').allowed
```

While a request is answered, `$request.route_info` is the route that matched it, and `@route_is()` says whether that is the one with this name or path pattern, such as for the link of the page you are on:

```html
<a href="{ @route('about') }" class="{ @route_is('about') ? 'current' : '' }">About</a>
```

### Sitemaps and asset addresses

`@sitemap()` writes the XML of a sitemap for the paths you give it, at an origin. It takes paths rather than reading `@routes()` by itself, because only you know which pages are public and what fills in a pattern such as `/posts/{slug}`:

```kscript
import KScript.Http

Routes {
  Get(path: '/sitemap.xml') {
    $slugs = ['hello', 'second-post']
    $paths = ['/', '/about'] + $slugs->map(fn(slug) => "/posts/{ $slug }")
    return @response(@sitemap($paths, origin: 'https://example.com'), type: 'application/xml')
  }
}
```

`@asset_url()` gives the address of a file in the public folder. With `assets` in the project's `config`, it puts `base` in front and looks the file up in `manifest`, so a page can link to a file whose name carries a hash:

```json
{ "config": { "assets": { "base": "/static", "manifest": { "app.css": "app.3f9a.css" } } } }
```

`@asset_url('app.css')` is then `/static/app.3f9a.css`, and `@asset_url('logo.png')` is `/static/logo.png`.

## Route groups

`Group` shares a path prefix, middleware or a name prefix between the routes inside it. Groups nest:

```kscript
// routes.kscript
import KScript.Http
import "controllers/people.kscript" as people

Routes {
  Group(prefix: /admin, middleware: auth, name: 'admin.') {
    Get(path: /people, to: @people.index, name: 'people')
  }
}
```

That route answers `/admin/people`, only for someone signed in, and is named `admin.people`.

`Middleware(use: [log, cors])` adds middleware for the routes after it, in the same file or group. More on that under [Middleware](#middleware).

## Controllers

### Writing a controller

A controller is a plain `fn`, usually in a script of its own that the route file imports. It returns what the response should be:

```kscript
// controllers/people.kscript
kscript {
  import KScript.IO
  import KScript.Http

  fn all() => @read(./data/people.json)
  fn find(id: int) => @all()->find(fn(p) => $p.id == $id)

  fn index(query: map) {
    // GET /api/people?role=Founder
    return @all() |> filter(fn(p) => $query.role == null or $p.role == $query.role)
  }

  fn page(id: int) {
    // GET /people/2
    $person = @find($id) ?? @abort(404, message: 'Nobody has that id.')
    return @view('people/show', person: $person)
  }
}
```

### What a controller is given

A controller's parameters are filled in by name. Ask only for what it needs:

| Parameter | What it holds |
| --- | --- |
| a path parameter, such as `id` | The value from the path: `{id}` becomes `$id`. |
| `request` | The [page request fields](web.md), including `scheme` and `url`. A matched route also gives `ip`, `json`, `input` and `route` (its name, or `null`). See [The request](#the-request). |
| `json` | The body read as JSON, or `null` if it wasn't JSON. |
| `body` | The JSON if there was any, otherwise the raw text. |
| `input` | The query, form and JSON fields together. |
| `query`, `form`, `headers`, `cookies` | Each part of the request on its own. |
| `files` | The [uploaded files](#uploaded-files), by input name. |

### Typed input

A typed parameter is converted for you, so `id: int` gives a number. Numbers aren't rounded to fit: `1.9` for an `int`, or a number too large to hold, answers `422` (or `404` in the path), while `2` and `2.0` are both 2.

A `type` maps the request's data into a record, so the controller only ever sees data of the right shape:

```kscript
type NewPerson {
  name: string
  age?: int
  role?: string
}

fn store(json: NewPerson) {
  // $json is a NewPerson record
  // …
}
```

Data that doesn't fit is the client's mistake, so the controller doesn't run. A body, query or form that doesn't fit gets `422 Unprocessable Entity`, and API routes answer with JSON that lists every problem:

```json
{ "error": "...", "status": 422, "problems": [{ "path": "$.age", "field": "age", "message": "..." }] }
```

A path parameter that doesn't fit, such as `/people/abc` for `id: int`, gets `404`.

### Uploaded files

A form posted as `multipart/form-data` puts its text fields in `form` and its files in `files`. Each input name holds a list, because one input can send several files. A file has a `name`, a `type`, a `size` in bytes and its `bytes` as a `base64` value, the same shape a live component's `$event.files` has:

```html
<form method="post" action="/avatar" enctype="multipart/form-data">
  <input type="file" name="avatar">
  <button>Upload</button>
</form>
```

```kscript
import KScript.Http
import KScript.Storage

fn store(files: map) {
  $avatar = ($files.avatar ?? [])->first() ?? @abort(422, message: 'Choose a picture.')
  if !$avatar.type->starts_with('image/') => return @redirect_back('/profile')
  @storage(data)->write("avatars/{ @uuid() }.png", $avatar.bytes)
  return @redirect('/profile')
}
```

The file's name and type are what the browser said, so check the content before trusting them, and choose the saved name yourself. The files of one request may be 8 MiB in all; `http.upload_limit` in `kscript.json` changes that, and a bigger request is answered `413`. `$request.files` holds the same map, and an empty file input sends nothing.

### Route model binding

A path parameter typed as a [KScript.Data](data.md) model is the record with that key, so the controller gets the post itself. A key with no record, or one that isn't a key, gets `404`, and the API docs show the key's type:

```kscript
// routes: Get(path: /posts/{post}, to: @posts.show)
fn show(post: Post) => $post
```

Anything the route runs may ask for that record with `@inject()`, so it doesn't have to be handed down. A function the controller calls names the model:

```kscript
fn word_count() => @inject(Post).body->split(' ')->count()
```

A [component](components.md#take-the-routes-record-with-inject) takes it as an input's default, so `<post-card />` in the view needs no `post="..."`:

````kscript
// _components/post-card.kscript
import KScript.Web
import "../models/post.kscript"

type PostCard extends Component {
  construct({ post: Post = @inject() })

  fn render() => ```html
    <h2>{$post.title}</h2>
    ```
}
````

`@inject()` looks for the path parameter with the input's name (`{post}` for `post`), then for the route's one record of that model. If you would like to name the parameter yourself, you may write `@inject(from: article)`.

A route answered with `view:` has only the key, so the record is found when it is first asked for, and a key with no record gets `404` there too. A route with no record of the model, such as `/posts/{id}` with `id: int`, is an error that tells you to pass one: `Post->find($id)`.

### Authorizing a route

A route may ask the model's [policy](auth.md#policies) before its controller runs. `can: update` asks about the one record that the controller's typed path parameters name, and answers `403` when the policy says no:

```kscript
// routes/api.kscript
import KScript.Http
import KScript.Auth
import "../models/post.kscript"
import "../controllers/posts.kscript" as posts

Routes {
  Put(path: /posts/{post}, to: @posts.update, can: update)
}
```

A guest the ability turns away is sent to sign in, or gets `401` on an API route. A route that holds two records can't tell which one is meant, so its controller calls `@authorize(update, $post)` for the one it means. A route answered with `view:` has no controller to type the record, so its components ask with `@inject(can: read)`.

### Returning a response

What a controller returns becomes the response:

| Return | Response |
| --- | --- |
| A map, list, number or true/false | JSON (`application/json`). |
| Text | HTML. |
| `@view('people/show', person: $p)` | The view, rendered with its layout. `status:` sets the status: `@view('auth/login', data: { error: $err.message }, status: 429)`. |
| `@response(body, status: 201, type: 'text/csv', headers: { … })` | Your own status, type and headers. A map or list body is JSON. |
| `@redirect(/people)`, `@redirect(to: '/new', status: 301)` | A redirect. |
| `@redirect_back('/people')` | A redirect to the page the request came from, or to the default when the `Referer` is missing or another site's. |
| nothing (`null`) | `204 No Content`. |

When you need a status or headers of your own, return `@response()`:

```kscript
// controllers/people.kscript
kscript {
  import KScript.Http

  type NewPerson {
    name: string
    age?: int
    role?: string
  }

  fn store(json: NewPerson) {
    // POST /api/people
    if $json.name->trim() == '' {
      return @response({ error: 'A person needs a name.' }, status: 422)
    }
    $person = { id: 3, name: $json.name }
    return @response($person, status: 201, headers: { Location: @route('people.show', id: $person.id) })
  }
}
```

A `base64` body, such as `@response(@read(./logo.png, as: bytes), type: 'image/png')`, sends the original bytes. Its content type is `application/octet-stream` unless you give one.

To stop a request from anywhere, call `@abort()`: `@abort(404)` or `@abort(403, message: 'Admins only')`. It works in a controller, a function it calls, or middleware, and `try` doesn't catch it.

Controllers, and actions in views rendered with `@view()`, may read and write files within the site folder. Set `"write_files": false` to make both read-only. Anything a controller prints with `echo` goes to the server log.

### Errors and status codes

An [error type](handling-errors.md#your-own-error-types) can carry a status. When a controller, or anything it calls, throws one and nothing catches it, the request is answered with that status and the error's message, without the file and line. API routes answer with JSON that has the error's type and fields as well:

```kscript
error PersonNotFound(message: "No person with id {$id}") extends NotFound {
  id: int
}

$people = { 1: { name: 'Ada' } }

fn show(id: int) {
  $person = $people[$id]
  if $person == null {
    throw PersonNotFound(id: $id) // GET /api/people/7 answers 404: { "error": "No person with id 7", "status": 404, "type": "PersonNotFound", "id": 7 }
  }
  return $person
}
```

These error types are built in, so `throw Forbidden "Admins only"` works without a declaration, and an error type that extends one answers with its status:

| Error type | Status |
| --- | --- |
| `BadRequest` | 400 |
| `Unauthorized` | 401 |
| `Forbidden` | 403 |
| `NotFound` | 404 |
| `Conflict` | 409 |
| `Validation` | 422 |
| `TooManyRequests` | 429, with `Retry-After` when the error has a `retry_after` field |

Give an error type a status of its own with `error PaymentFailed(status: 402)`. Unlike `@abort()`, these are ordinary errors, so a `try` in the controller can still catch them. An error without a status answers `500`, with the file and line.

While you work on a site, a `500` shows the error's message, file and line, as JSON on API routes, and the server log shows it too. In production (`kscript serve --env production`, or `KSCRIPT_ENV=production`) the answer is only `Something went wrong on our side. Please try again later.`, or your own [`_500.html`](#your-own-error-page) on a page, and the details go to the server's log. Errors with a status of their own, and `@abort()`, say the same in both. [Staying up](#staying-up) says what else happens when something fails, and how to hear about it.

A request whose body can't be read answers `413` when it is over a size or field limit, and `400` when it is cut short or isn't what its `Content-Type` says, as JSON on API paths.

## Views

`@view('people/show', person: $p)` renders `views/people/show.html` (or `.md`). If that file doesn't exist, it renders `people/show.html` in the site folder. You may leave off the extension. The named values become the view's variables, and `$request` is there too. Views are ordinary pages, so layouts, components, `<include>` and `<live>` all work in them.

```kscript
// controllers/people.kscript
import KScript.Http

fn show(id: int) {
  $person = { id: $id, name: 'Joan Clarke' }
  return @view('people/show', person: $person)
}
```

```html
<!-- views/people/show.html -->
<h1>{ $person.name }</h1>
```

A request for `/people/7` runs `show(7)`, which fills the view in and answers `200` with `<h1>Joan Clarke</h1>`.

The `views` folder is never served as pages, because a view needs its controller's data.

The editor reads every `@view('people/show', ...)` in the project's scripts, so it knows what each view is given. In `views/people/show.html`, typing `$` offers `$person`, `$person.` offers the fields the controller gave it, and a loop over a list it was given knows the fields of each item. Hovering `$person` says which controller passes it, and **Go to Definition** opens that call. A view that names a package with `<import package="KScript.Auth" />` gets that package's variables too, so `$session->` lists the session's methods.

## Middleware

### Writing middleware

Middleware is a function that takes the request and a `next` function. Return a response to stop the request, or call `$next($request)` to carry on, and change the response it gives back if you like:

```kscript
// middleware/security.kscript
kscript {
  import KScript.Http

  fn secure_headers(request: map, next: fn) {
    return $next($request)->with(headers: { 'X-Frame-Options': 'DENY' })
  }

  fn json_only(request: map, next: fn) {
    if $request.method == 'POST' and not ($request.headers['content-type'] ?? '')->contains('json') {
      return @response({ error: 'Send JSON.' }, status: 415)
    }
    return $next($request)
  }
}
```

The two parameters are positional. They may be untyped, and more parameters may follow if they have defaults. KScript checks the signature when it loads the route, and the editor checks every reference to the function.

### Using middleware

Middleware applies at four levels, and the outermost runs first:

1. `http.middleware` in `kscript.json`, for every route.
2. `Routes(middleware: …)`, for every route in the file. `Middleware(use: …)` adds more for the routes after it.
3. `Group(middleware: …)`, for the routes inside the group.
4. `Get(…, middleware: …)`, for one route.

```kscript
// routes.kscript
import KScript.Http
import "middleware/security.kscript"

Routes {
  Middleware(use: [secure_headers, json_only])
}
```

A middleware list is an array of names, such as `[log, secure_headers, throttle:30]`. Each name is a built-in, a function (one from an imported script too), or a group name from `http.groups`. A built-in takes its argument after a colon, as in `throttle:30`. A single name needs no brackets: `middleware: auth`.

In XML, attributes are text, so the same list is written `use="secure_headers, json_only"`. In `.kscript` files, a list written as one string (`use: "log, cors"`) is an error (KS6006), and `kscript check --fix` rewrites it as an array. The same goes for every list of names: `only`, `except`, `methods` and `<llm tools>`.

### Built-in middleware

| Name | What it does |
| --- | --- |
| `log` | Writes each request to the server log: what answered it, the route name, the status and the time. |
| `cors` | Answers browser preflight requests and adds `Access-Control-Allow-Origin`. The allowed origins, methods, headers and credentials come from `http.cors`. |
| `auth` | Lets through someone signed in with [KScript.Auth](auth.md), by the session cookie or an API token, and sets `$request.user`. It also accepts `Authorization: Bearer <token>` matching the `API_TOKEN` environment variable (`http.auth.token_env` names another). Anyone else is sent to `http.auth.login` (`/login`) in a browser, or gets `401` when they want JSON. `auth:session` and `auth:token` accept only one kind of sign-in. `auth:ADMIN_TOKEN` accepts only the token in that variable, and refuses every request (`500`) when it isn't set. Requests that pass have `$request.authenticated` set. |
| `guest` | Lets through only people who aren't signed in, for the sign-in and sign-up pages. Others are sent to `http.auth.home` (`/`), or get `403` when they want JSON. |
| `signed` | Lets through only URLs made by [`@signed_url()`](#signed-urls) that haven't been changed or run out. Others get `403`. |
| `verified` | Lets through only signed-in users who have verified their email with [`@verify_email()`](auth.md#email-verification). Guests are treated as `auth` treats them. Others are sent to the route named `verification.notice` in a browser, or get `403`. |
| `csrf` | Needs the session's CSRF token on every request except `GET`, `HEAD` and `OPTIONS`, as a `_token` form field or an `X-CSRF-Token` header. Without it, `419 Page Expired`. Web routes in a file that imports KScript.Auth get it on their own (see [Forms and CSRF](auth.md#forms-and-csrf)). |
| `throttle` | Allows 60 requests a minute per client address and route (`http.throttle`), or the number you give: `throttle:30`. `throttle:user` (or `throttle:30:user`) counts a signed-in user's requests wherever they come from, and visitors by address. Over the limit gets `429` with `Retry-After`. Every response has `X-RateLimit-Limit` and `X-RateLimit-Remaining`. |
| `etag` | Tags `GET` answers with an ETag, and answers `If-None-Match` with `304 Not Modified` (see [Caching and ETags](#caching-and-etags)). `etag:weak` gives weak tags. |
| `cache_control` | Sets `Cache-Control` on `GET` answers: `cache_control:300` (public for five minutes) or `cache_control:private;max-age=60`. |
| `cache_response` | Keeps whole `GET` answers in memory and answers again from there: `cache_response:5m` (one minute if you don't say). |

A function with the same name as a built-in wins, so you may replace one.

## Signed URLs

A signed URL is a link only your app could have made, for unsubscribe, email verification and download links. `@signed_url()` takes a route's name and parameters, as `@route()` does, or a path, and adds a signature. `expires:` makes the link stop working after that long:

```kscript
// routes.kscript
import KScript.Http
import "controllers/mail.kscript" as mail

Routes {
  Get(path: "/unsubscribe/{user}", to: @mail.unsubscribe, name: 'unsubscribe', middleware: signed)
}
```

```kscript
// controllers/mail.kscript
import KScript.Http

fn link(user: int) => @signed_url('unsubscribe', user: $user, expires: 7d)

fn unsubscribe(user: int) {
  // Only a link from link() gets here: the signed middleware answers 403 to anything else.
  return @view('mail/unsubscribed', user: $user)
}
```

Changing any part of the path or query breaks the signature. Without the middleware, `$request.has_valid_signature` says whether a request's link is good. The signature is an HMAC made with a key from `KSCRIPT_SECRET`, so set that in production: without it, a key made at start-up is used, and links stop working when the server restarts.

### Encrypting values

`@encrypt()` turns a value into text only your app can read, and `@decrypt()` gives it back. Use it for a third party's token kept in the database, or a value in a cookie. It works on text, numbers, maps and lists, and uses AES-GCM with a key made from `KSCRIPT_SECRET`:

```kscript
$stored = @encrypt({ access_token: 'ya29.a0', expires_in: 3600 })
$token = @decrypt($stored).access_token
```

Text that was changed, or encrypted under another `KSCRIPT_SECRET`, is a `Format` error. Keep the secret the same across restarts and servers, or nothing encrypted before can be read.

## Rate limiting

The `throttle` middleware limits whole routes. `@rate_limit()` from [KScript.Cache](cache.md#rate-limits) limits anything else, such as password resets per email:

```kscript
import KScript.Http
import KScript.Auth
import KScript.Cache

fn send_reset(form: map) {
  @rate_limit("reset:{ $form.email }", limit: 5, per: 1h)->attempt(fn() => @reset_token($form.email))
  return @redirect_back('/forgot')
}
```

Past the limit, `->attempt()` throws `TooManyRequests`, which a route answers with `429` and `Retry-After`.

## Caching and ETags

Browsers and proxies can keep an answer and ask again only when it may have changed. KScript.Http helps at three levels, with [KScript.Cache](cache.md) underneath.

### ETags

`etag: true` on a route, or the `etag` middleware, adds an `ETag` header to every `200` answer to `GET` and `HEAD`: a hash of the body. When the browser asks again with `If-None-Match` and the tag still matches, it gets `304 Not Modified` with no body, so nothing is sent twice:

```kscript
import KScript.Http
import "controllers/people.kscript" as people

Routes {
  Get(path: /people, to: @people.index, etag, cache: 60)
  Get(path: /people/{id}, to: @people.show, etag, cache: 'private, max-age=0, must-revalidate')
}
```

The route still runs before its body is hashed. To skip the work as well, a controller may name its version itself with `@etag(value)`. The value can be anything that changes when the answer would, such as the record or its `updated_at`. When the browser already has that version, the request stops right there with `304`:

```kscript
kscript {
  import KScript.Http
  import KScript.IO

  fn show(id: int) {
    $person = @read(./data/people.json)->find(fn(p) => $p.id == $id) ?? @abort(404)
    @etag($person.updated_at)
    return @view('people/show', person: $person)
  }
}
```

`@etag(value, weak: true)` makes a weak tag. You may also tag a response by hand with `->with(etag)` (a hash of its body) or `->with(etag_from: $value)`, adding `weak` for a weak tag.

To tag every route at once, put `etag` in `http.middleware`, or in a group:

```jsonc
{ "http": { "middleware": ["log", "etag"] } }
```

### Cache-Control

`cache:` on a route, or the `cache_control` middleware, sets `Cache-Control` on successful `GET` answers and on `304`s. A number alone is a public max-age in seconds, so `cache: 300` gives `public, max-age=300`. Otherwise, list the directives: `public`, `private`, `no-cache`, `no-store`, `no-transform`, `must-revalidate`, `proxy-revalidate`, `must-understand`, `immutable`, `max-age=`, `s-maxage=`, `stale-while-revalidate=` and `stale-if-error=`. A directive the browser wouldn't understand is an error when the route file loads. A header the controller sets itself, with `->with(cache: 'no-store')`, wins.

```kscript
// routes.kscript
import KScript.Http
import "controllers/menu.kscript" as menu

Routes {
  Get(path: /prices, to: @menu.prices, cache: 300)                     // Cache-Control: public, max-age=300
  Get(path: /basket, to: @menu.basket, cache: 'private, no-cache')     // only the visitor's browser keeps it, and asks again each time
}
```

### Answers kept on the server

`cache_response:5m` keeps whole `200` answers to `GET` in KScript.Cache's memory store for that long, by URL, and answers again from memory without running the controller. Answers carry `X-Cache: HIT` or `MISS`.

```kscript
// routes.kscript
import KScript.Http
import "controllers/menu.kscript" as menu

Routes {
  Get(path: /today, to: @menu.today, middleware: 'cache_response:5m')
}
```

The first request for `/today` runs `today()` and answers with `X-Cache: MISS`. For the next five minutes, the same request is answered from memory with `X-Cache: HIT`, and `today()` doesn't run.

So that one person's answer is never given to another, a request with an `Authorization` header or any cookie (a session, a login) always runs the controller and is never kept. Neither is an answer that sets a cookie, starts a session (a form's CSRF token does) or is marked `private` or `no-store`. That makes `cache_response` right for public pages and API answers read without cookies, while a signed-in visitor's page is always made fresh.

## Resources

`Resource` adds the usual JSON routes for a controller in one line. `Resource(path: /people, to: people)` adds these routes for the controller imported as `people`:

| Method | Path | Function | Name |
| --- | --- | --- | --- |
| GET | /people | `index` | people.index |
| POST | /people | `store` | people.store |
| GET | /people/{id} | `show` | people.show |
| PUT, PATCH | /people/{id} | `update` | people.update |
| DELETE | /people/{id} | `destroy` | people.destroy |

A function the controller doesn't have gets no route. `only: [index, show]` and `except: [destroy]` pick the actions, `name:` changes the name prefix, and `param:` changes `{id}`. For example, you may put the write actions behind `auth`:

```kscript
// routes/api.kscript
import KScript.Http
import "../controllers/people.kscript" as people

Routes {
  Resource(path: /people, to: people, only: [index, show])
  Group(middleware: auth) {
    Resource(path: /people, to: people, only: [store, update, destroy])
  }
}
```

With `model:`, each action asks the model's [policy](auth.md#policies) before the controller runs:

```kscript
// routes/api.kscript
import KScript.Http
import KScript.Auth
import "../models/post.kscript"
import "../controllers/posts.kscript" as posts

Routes {
  Resource(path: /posts, to: posts, model: Post)
}
```

| Action | Ability asked | About |
| --- | --- | --- |
| `index` | None | A list has no single record. |
| `store` | `create` | The model. |
| `show` | `read` | The record `{id}` names. |
| `update` | `update` | The same record. |
| `destroy` | `delete` | The same record. |

A key with no record gets `404` before the policy is asked.

## The request

`$request`, or a controller's `request` parameter, is a map with these keys:

| Key | What it holds |
| --- | --- |
| `method` | The method, in upper case. |
| `path`, `url` | The path, and the path with its query. |
| `query`, `form`, `json`, `input` | The query, the form fields, the JSON body, and all three together. |
| `files` | Uploaded files by input name, each a list of `{ name, type, size, bytes }`. See [Uploaded files](#uploaded-files). |
| `body` | The raw text of the body. |
| `headers` | The headers, with lower-case names. |
| `cookies` | The cookies, by name. |
| `params` | The path parameters. |
| `ip` | The client's address. |
| `route` | The matched route's name, or `null`. |
| `has_valid_signature` | True when the URL carries a signature from [`@signed_url()`](#signed-urls) that matches it and hasn't run out. |

A value in `query` or `form` is text. A name sent more than once (`?tag=a&tag=b`) is a list of texts, so no value is lost. A typed field says which you want: `tags: string[]` takes the name sent once or many times and is always a list, while `tag: string` answers `422` when it is sent twice.

### How big a request may be

A body is held in memory while your code reads it, so the server takes only so much of one. A body with no files, such as a form post, JSON or plain text, may be 1 MiB; a bigger one is answered `413` before any of your code runs, and the rest of it is not read. `http.body_limit` in `kscript.json` changes that:

```json
{
  "http": {
    "body_limit": "4MB"
  }
}
```

A form that uploads files is counted another way: its files may be 8 MiB in all (`http.upload_limit`, see [Uploaded files](#uploaded-files)) and each of its text fields 1 MiB. Raise a limit only as far as the largest request you expect, because every request being read at the same moment can hold that much.

## Responses

`@response()`, `@view()` and `@redirect()` give a response value, and middleware gets one back from `$next($request)`. You may read it and change it:

- Read it with `.status`, `.body`, `.type`, `.headers`, `->header(name)`, `.is_ok` and `->convert(from: json)`.
- Change it with one `->with()`, which takes what to change by name: `status:`, `type:` (the Content-Type), `headers:` (a map), `cookie:`, `etag` (a hash of the body, or `etag_from: $value` for a hash of a value, and `weak` for a weak tag) and `cache:` (Cache-Control). It returns the response, so it chains:

```kscript
import KScript.Http

fn show(report: map) {
  return @response($report)->with(status: 201, headers: { 'X-Frame-Options': 'DENY' }, etag, cache: 300)
}
```

- `@cookie(name, value)` makes a cookie, and `->with(cookie: ...)` sets it: one cookie, or a list of them. A cookie is `HttpOnly` and `SameSite=Lax` unless you say otherwise, `Secure` on https, and lasts until the browser closes unless `expires:` says how long: `->with(cookie: @cookie('theme', 'dark', expires: 30d, not http_only))`. `path:`, `domain:`, `secure` and `same_site: lax|strict|none` are there too.
- `->without(cookie: 'theme')` tells the browser to delete a cookie (a name, a list of names, or `@cookie('theme', path: '/admin')` for one set with a path or domain), and `->without(headers: ['Server'])` drops headers.
- A `Set-Cookie` in `headers:` adds a raw cookie header rather than replacing the last, and each cookie is sent as a `Set-Cookie` header of its own.
- `@response($answer)` given a response returns it as it is, with its status, and `@response($answer, status: 410)` changes the status.

Responses don't say what runs the site unless you ask with [`server_header`](#saying-what-runs-the-site). To send your own `Server` value for a route, use `->with(headers: { Server: 'my-app' })`.

Here a controller saves a visitor's choice of theme, answers `201` with a header of its own, and keeps the choice in a cookie for 30 days that the page's own JavaScript may read:

```kscript
// controllers/settings.kscript
import KScript.Http

fn theme() {
  return @response({ theme: 'dark' })->with(
    status: 201,                                               // .status is 201
    headers: { 'X-Shop': 'tea-room' },                         // ->header('X-Shop') is 'tea-room'
    cookie: @cookie('theme', 'dark', expires: 30d, not http_only),   // Set-Cookie: theme=dark; Path=/; Max-Age=2592000; SameSite=Lax
  )
}
```

## Calling your own API

`@api()` from [KScript.Net](language.md), given a path instead of an address, asks the project's own routes, in the same process and without the network:

```kscript
import KScript.Net

$notes = @api(/api/notes)->check()->convert(from: json)
$added = @api(/api/notes, post: { title: 'Ship it' })
echo $added.status   // 201
```

It works from pages, tests and scripts in the project (the folder with `kscript.json`), and from routes. The arguments and the response are the same as for an address: `post:` and the other methods, `options: { headers: … }`, then `.status`, `->convert(from: json)`, `->header(name)` and the rest. A path with no route is a `404`.

The method and its body are one named argument, and the options people set most have one too:

| Argument | What it does |
| --- | --- |
| `post: { title: 'Ship it' }`, `put: $note`, `patch: $changes` | Sends that method with this body. A map or list is sent as JSON. Without one, the request is a GET. |
| `delete: true` | Sends a DELETE with no body. Anything else is sent as the body. |
| `bearer: $token` | Adds `Authorization: Bearer …` to the headers. |
| `timeout: 5s`, `retries: 3` | The same as those fields in `options`. |
| `as: Note` | The response must succeed, and its JSON becomes `Note` records. |
| `encoding: form`, `encoding: multipart` | Sends a map body as an HTML form (`application/x-www-form-urlencoded`) or as `multipart/form-data` instead of JSON. |
| `query: { page: 2 }` | Adds values to the URL's query string. A list is sent once per item. |

Many APIs want a form rather than JSON, such as an OAuth token endpoint, and file uploads want multipart. In a multipart body a `base64` value is sent as a file, and an uploaded file from `$request.files` keeps its name and type, so a route can pass an upload on:

```kscript
import KScript.Net

$token = @api('https://auth.example.com/token', post: { grant_type: 'client_credentials', client_id: $id }, encoding: form)->convert(from: json)
@api('https://files.example.com/upload', post: { title: 'Avatar', file: $files.avatar[0] }, encoding: multipart, bearer: $token.access_token)
@api('https://api.example.com/search', query: { q: 'cats', tag: ['a', 'b'] })
```

Your own routes take `encoding: form` and JSON; multipart is for addresses on the network.

`post: null` and `delete: false` send nothing, so a helper may pass its own arguments straight on: `@api($url, post: $post, delete: $delete)`. An option given both ways is an error, so a request says each thing once.

`@api()` sends `User-Agent: kscript` by default, to remote and local addresses alike. To name your own client, pass `options: { headers: { 'User-Agent': 'my-app' } }`, which applies to that one request.

### A client for one service

`@http_client()` keeps a base URL and the options every call to one service shares. It gives a function: call it with a path under the base URL, and options of its own if a call needs them. Its headers are added to the client's, and its other options replace the client's. A path that would leave the base URL, such as `../admin`, is an error:

```kscript
import KScript.Net

$github = @http_client('https://api.github.com/', options: { headers: { Accept: 'application/vnd.github+json' }, timeout: 10s, retries: 2 })
$repo = $github('repos/orimovo/kscript')->check()->convert(from: json)
$issues = $github('repos/orimovo/kscript/issues', options: { query: { state: 'open' } })
```

`retries:` tries a request again when the network fails or the answer is 408, 429, 502, 503 or 504, up to 10 more times, waiting `retry_delay:` (0.1 seconds unless you say) between tries. Only GET, HEAD and OPTIONS requests are retried, because sending a POST twice could do its work twice, so `retries:` on another method is an error. Every try shares the one `timeout:`.

A response's `.body` is text, and `.bytes` is the body's bytes as a `base64` value, for a picture or a zip file. `@parse_query()` reads a query string the way `$request.query` does, with a list for a name given more than once:

```kscript
import KScript.Net

echo @parse_query('?tag=a+b&tag=c%2Bd&empty')    // { tag: ['a b', 'c+d'], empty: '' }
```

### Cookies and sign-in

A request made while answering another one, such as a page calling the API or a route calling another route, sends on the `Cookie` and `Authorization` headers of the request being answered, so the API sees the same signed-in person. Give your own `headers` to send others. A `Cookie` header you give is read into the route's `$cookies`, as `kscript serve` reads it. Cookies a response sets are never carried over to a later request:

```kscript
import KScript.Net

// The route reads $cookies.sb_guest as '0f8f'.
$reply = @api(/board, options: { headers: { Cookie: 'sb_guest=0f8f' } })
// The cookies the response set, such as { ks_session: '...', sb_guest: '...' }.
echo $reply.cookies
// A list when the response set more than one.
echo $reply.headers['Set-Cookie']
```

A header sent more than once, such as `Set-Cookie`, is a list in `.headers`, and `->header(name)` gives the first. `.cookies` has the name and value of each cookie the response set. Requests inside one another stop after 8, so a route that calls itself is an error rather than a hang.

The Notes example in the [fullstack project template](projects.md#a-web-app-with-its-api---template-fullstack) works this way: its pages get their notes from `/api/notes`, so the pages and other clients share one API.

## WebSockets

A WebSocket keeps a connection open between the browser and the server, so either side can send a message at any time: a chat, live notifications, a board several people edit together, a game. A `Socket` route answers WebSockets at a path. Instead of one controller, it has a function for each thing that happens to a connection:

```kscript
// routes.kscript
import KScript.Http
import "controllers/chat.kscript" as chat

Routes {
  Socket(
    path: /chat/{room},
    open: @chat.join,
    message: @chat.say,
    close: @chat.leave
  )
}
```

- `open:` runs when a client connects.
- `message:` runs for each text message the client sends.
- `close:` runs once the client has gone, however it went.

Each is an ordinary `fn`, and its parameters are filled by name, as a controller's are: `socket` (the connection), `message` (the text the client sent), `request` (the handshake request, with its headers, cookies and query), and the path's `{parameters}`. In a script that imports KScript.Http, a parameter named `socket` is always the connection, so it needs no type, in a helper you hand it to as well. Whatever `open:` or `message:` returns is sent back to that client, so an echo is one line:

```kscript
// controllers/chat.kscript
import KScript.Http

fn join(socket, room: string) {
  $socket->join($room)
  $socket.data.name = "guest {@sockets()->count()}"
  @broadcast({ joined: $socket.data.name }, to: $room, except: $socket)
  return { room: $room, online: @sockets(room: $room)->count() }
}

fn say(socket, room: string, message: string) {
  @broadcast({ from: $socket.data.name, text: $message }, to: $room)
}

fn leave(socket, room: string) {
  @broadcast({ left: $socket.data.name }, to: $room)
}
```

In the browser, the page connects with the WebSocket every browser has:

```js
const socket = new WebSocket(`ws://${location.host}/chat/lobby`);
socket.onmessage = event => console.log(JSON.parse(event.data));
socket.send('Hello, everyone');
```

A plain request for a Socket route's address, such as a browser opening it as a page, gets `426 Upgrade Required`. [`samples/chat`](../samples/chat) is a whole chat room: its page, its routes and its tests.

### Sockets and rooms

`$socket` is the connection, the same one for every function of that client:

| | What it does |
| --- | --- |
| `$socket->send(value)` | Sends a message to this client. Text goes as it is; a map, list, number, true or false goes as JSON. |
| `$socket->join(room)`, `->leave(room)` | Puts the socket in a room, or takes it out. A room is only a name. |
| `$socket->close(code?, reason?)` | Closes it from the server: 1000 by default, or 4000 to 4999 for codes of your own. `close:` still runs. |
| `$socket.data` | A map kept for as long as the socket is open: what one message learns, the next can read (`$socket.data.name`). |
| `.id`, `.rooms`, `.path`, `.params`, `.is_open` | The socket's own id, its rooms, its address and path parameters, and whether it is still open. |

`@broadcast(value, to: room, except: $socket)` sends a message to every open socket in a room, leaving out the sender when you say so. Without `to:` it goes to every open socket; `to:` takes a list of rooms too. It returns how many sockets it went to. `@sockets(room: 'lobby')` lists the open sockets, of one room or all of them.

`@broadcast()` works from any route, not only a socket's functions. A form post can tell every open page about a new comment:

```kscript
fn store(json: NewComment) {
  $comment = Comment->create($json)
  @broadcast({ comment: $comment }, to: "post-{$comment.post_id}")
  return @response($comment, status: 201)
}
```

Each message is answered on its own, as a request is, with the [request time limit](#limits-for-a-public-server) (`http.timeout`), so between messages an open socket costs no more than its connection. Messages to one client are sent in order, and a client that stops reading for thousands of messages is closed rather than kept waiting. A message can be at most 1 MB of UTF-8 text.

### Typed messages

Give `message` a type and the client's JSON is read into it before the function runs, as a [typed request body](#typed-input) is:

```kscript
// types/reaction.kscript
type Reaction {
  emoji: string(min: 1, max: 8)
  to: int
}
```

```kscript
fn react(message: Reaction) => { reacted: $message.emoji, to: $message.to }
```

A message that doesn't fit gets `{ "error": "...", "status": 422, "problems": [...] }` back, the function doesn't run, and the socket stays open.

### Middleware and errors

The handshake that opens a socket is an ordinary GET request, so the route's middleware (`middleware:`, a `Group`'s, the file's, `http.middleware`) run on it first. `auth` keeps out anyone not signed in, `throttle` limits how often a client may connect, and a function of your own can turn a socket away with `@abort()`: the socket never opens, and the browser sees the status. After that, `$request` in every function is the handshake request, and `@user()` is whoever signed in.

```kscript
Routes {
  Socket(path: /board/{id}, message: @board.change, middleware: auth)
}
```

An error in a socket's function doesn't close the socket: the client gets `{ "error": "...", "status": 500 }` (in production, without the details) and the log has the rest. An error with a status, such as `throw Validation 'Too long'`, sends that status. `@abort(403, message: 'Not yours')` in a socket's function closes the socket with code 4403 and the message as its reason.

### Testing sockets

`@connect(path)` opens a socket to one of your routes from a test, through its middleware, as a browser would. `->send()` answers a message there and then, so `.received` already holds the answer on the next line. See [Testing sockets](testing.md#sockets).

## Settings: kscript.json

The `http` section of `kscript.json` holds the settings for routes and their middleware. Every one is optional:

```jsonc
{
  "http": {
    "routes": ["routes.kscript", { "file": "api/v1.kscript", "prefix": "/api/v1", "api": true }],  // default: routes/web.*, routes/api.*, routes.* and api.*
    "middleware": ["log"],                      // for every route
    "groups": { "api": ["cors", "throttle"] },  // names for lists of middleware
    "views": "views",                           // where @view() looks first; never served
    "api_prefix": "/api",                       // the prefix of api.* files
    "write_files": true,                        // false: controllers and their live actions can only read files
    "cors": { "origins": ["*"], "methods": ["GET", "POST"], "headers": ["Content-Type", "Authorization"], "credentials": false },  // credentials needs listed origins
    "auth": { "token_env": "API_TOKEN", "login": "/login", "lifetime": "2h" },  // and the KScript.Auth settings in auth.md
    "throttle": { "limit": 60, "seconds": 60, "store": "memory" },  // store: memory, file, database or redis (shared by every server)
    "upload_limit": "8MB",                      // the most a request's uploaded files may be, in all
    "body_limit": "1MB",                        // the most a body without files (a form, JSON, text) may be
    "timeout": 30,                              // seconds a request may run before it gets a 503; false for no limit
    "outbound": { "allow": ["search.internal"] },  // private hosts @api may call while answering a request
    "headers": { "X-Frame-Options": "DENY" },   // sent with every response that doesn't set its own; see below for the ones sent anyway
    "server_header": false,                     // true sends Server: kscript, "version" adds the version; or by environment
    "proxy": { "secret_env": "PROXY_SECRET", "header": "X-Proxy-Secret" },  // believe a reverse proxy's X-Forwarded-For
    "openapi": { "routes": "auto", "title": "People API", "version": "1.2.0", "file": "openapi.json" }  // or true / false
  }
}
```

Every setting is also in the [kscript.json reference](/reference/settings).

### Headers on every response

Every response `kscript serve` sends carries three headers without being asked, so a new site starts out safe:

| Header | Value | What it does |
| --- | --- | --- |
| `X-Content-Type-Options` | `nosniff` | The browser uses the type the server gave a file, and never guesses another. |
| `Referrer-Policy` | `strict-origin-when-cross-origin` | Other sites are told only this site's origin, not the page a visitor came from. |
| `X-Frame-Options` | `SAMEORIGIN` | Other sites can't show this one in a frame. Left out when your `Content-Security-Policy` has `frame-ancestors`, which says the same thing more exactly. |

`headers` adds response headers to everything `kscript serve` answers: pages, files, routes, passkeys and the [sign-in provider](auth.md#signing-in-to-other-apps-openid-connect). A response that sets a header itself keeps its own, and a header named here replaces the one above. An empty value sends none: `"X-Frame-Options": ""` lets any site frame this one. It is the place for a site's other security headers:

```json
{
  "http": {
    "headers": {
      "Content-Security-Policy": "default-src 'self'; script-src 'self'; frame-ancestors 'none'; form-action 'self' {client_origins}",
      "X-Content-Type-Options": "nosniff",
      "Referrer-Policy": "same-origin"
    }
  }
}
```

`{client_origins}` is the origins of the apps in the sign-in provider's `clients.json`, separated by spaces, so a form that sends someone back to an app is allowed without listing each one twice.

### Saying what runs the site

Responses don't say that KScript answered them. A `Server` header naming the software, and above all its version, tells anyone probing a site which known bugs to try first, so it is left out unless you ask for it. While you work, though, it helps to see which kscript answered: after an upgrade, or when a proxy sits in front of the app.

`server_header` sends one. `true` sends the name, `"version"` adds the running version, and `false`, the default, sends none:

```json
{ "http": { "server_header": "version" } }
```

Every response then says which kscript answered it:

```text
HTTP/1.1 200 OK
Server: kscript/0.65.3
```

To send it in some environments only, name them. Every environment you don't name, and a run with no environment, sends none, so a new environment starts out quiet:

```json
{
  "http": {
    "server_header": { "local": "version", "staging": true }
  }
}
```

Here `kscript serve --env local` sends `Server: kscript/0.65.3`, `--env staging` sends `Server: kscript`, and `--env production` sends nothing, because it isn't named.

The header goes on everything the server answers: pages, files, routes, live actions and error pages, in compiled programs too. An `@api('/api/...')` call to the project's own routes sees the same header the served site would send, so a test can check it. A `Server` in [`headers`](#headers-on-every-response), or on one response with `->with(headers: { Server: 'my-app' })`, still wins.

### Behind a reverse proxy

Behind a proxy such as Caddy or nginx, every request comes from the proxy, so rate limits and sign-in attempt counts would lump every visitor together. Have the proxy send a secret in a header, and name the environment variable that holds it:

```json
{ "http": { "proxy": { "secret_env": "PROXY_SECRET", "header": "X-Proxy-Secret" } } }
```

A request carrying that secret is counted under the last address in its `X-Forwarded-For`, the one the proxy added; any other request under the address it came from, so nothing that reaches the server another way can pretend to be someone else. `throttle` counts an IPv6 visitor by their /64, since one machine can use any address in it.

### Limits for a public server

A few limits keep one request, or one visitor, from taking the server down or reaching what it shouldn't. They are on without being asked.

**Each request has 30 seconds.** Whatever answers it, a page, a route or a live action, stops when the time runs out, even while it waits for `@api` or a database, and the visitor gets a 503. Slow requests then can't pile up and hold every thread. Give a route that really needs longer more time with `timeout`, in seconds, or `false` for no limit:

```json
{ "http": { "timeout": 120 } }
```

**Requests can't call the server's own network.** While answering a request, `@api` and `@download` refuse addresses inside this computer or its private network: `localhost`, `10.x`, `172.16.x` to `172.31.x`, `192.168.x`, and `169.254.169.254`, where cloud servers keep their keys. Without this, a route that fetches an address a visitor gives it (a link preview, a webhook tester) could be pointed at the database's admin page. Each address is checked as the connection opens, so a redirect or a name that points somewhere else by then is refused too. List the private hosts your app does call:

```json
{ "http": { "outbound": { "allow": ["localhost", "search.internal"] } } }
```

Scripts you run yourself, tests and queue workers can call anything.

**`@api` reads at most 100 MB of an answer**, so a huge or endless response can't fill the memory: give `options: { max_size: ... }` to change it, or save a large file with `@download()`, which stops after 30 minutes unless you give it a `timeout:`.

**CORS with cookies needs a list of sites.** `"credentials": true` with `"origins": ["*"]` (the default) would let any website make requests as the person signed in, so it is a settings error, and `kscript serve` won't start with it. List the sites that may.

`kscript serve` also warns when it listens where other computers can reach it outside production, where visitors see each error's file and line, and when production runs without `KSCRIPT_SECRET`.

## Staying up

A site that a business runs has to keep answering when something goes wrong. `kscript serve` is built so that one failure stays one failure:

- **An error fails only its own request.** Whatever goes wrong while a route, page or live action answers (an error nothing catches, a bug in kscript itself, a request that runs out of time or steps), that visitor gets a `500` (or a `503` for time), the log says what happened, and every other request carries on as before. The request's worker is thrown away, so nothing it changed is seen by the next one.
- **Deep recursion is stopped, not fatal.** A function that calls itself too deeply ends with a `Limit` error at 200 calls deep in a request, on threads with room for far more, so it can't overflow the stack.
- **A request can't run the server out of memory** while it is the one asking for more ([below](#when-memory-runs-low)).
- **If the server stops anyway, it starts again**, in production, by itself ([below](#starting-again-after-a-crash)).

The sections below are what you can add to that: your own error page, somewhere to send errors, and a health check for whatever watches the server.

### Your own error page

In production, a page or route that fails shows `_500.html` from the site folder when there is one, with a `500` status, instead of the plain `500 Internal Server Error` page. It is drawn like any page, so it can use the site's layout, components and `$request`:

```html
<!-- _500.html -->
<layout path="_layout.html" title="Something went wrong">
  <h1>Sorry, that didn't work</h1>
  <p>We have been told, and we are looking at it. <a href="/">Back to the home page</a></p>
</layout>
```

It never shows the error, which is in the log. API routes still answer JSON, and while you work on the site you see the error itself, with its file and line, instead of the page. If drawing `_500.html` fails too (its layout is what broke), the plain page is sent and the log says so. `_404.html` is the page for addresses the site has nothing at, in the same way.

### Hearing about errors

Every failure, in development and production, also goes to the log providers in `$config.logging`, as an `error` entry in the `http` category. Its message is the request and the error (`GET /checkout failed: the payment service didn't answer`), and its fields are the request's `method`, `path` and `status`, the error's `type`, `file` and `line`, and the `calls` it came up through. With no providers in the settings, the server log is the only place it goes.

Give each provider `level: 'error'` to send only errors to it, while scripts' own `$log` entries go wherever they went before:

```jsonc
// kscript.json
{
  "config": {
    "logging": {
      "providers": [
        { "type": "file", "path": "logs/app.log", "format": "json" },                        // everything, as before
        { "type": "sentry", "level": "error", "environment": "production" },                 // each error as a Sentry event
        { "type": "http", "level": "error", "url": "https://hooks.example.com/kscript" },    // a webhook: a JSON array of entries
        { "type": "mail", "level": "error", "to": "ops@example.com" }                         // one email, at most every 5 minutes
      ]
    }
  }
}
```

- **`sentry`** sends each entry as a Sentry event, with the error's type, file and line as its exception and the request as its `request`. The project's DSN comes from the `SENTRY_DSN` environment variable (`dsn_env` names another), so the key isn't in kscript.json. `environment` and `release` tag the events.
- **`http`** posts the entries to a URL as a JSON array, `batch` at a time (20 by default). `headers` adds headers, such as `{ Authorization: 'Bearer ...' }`.
- **`mail`** gathers entries into one email, sent through `config.mail` like `@send_mail`, at most once every `every` (`5m` by default), so a burst of errors is one email rather than hundreds. `to` takes an address or a list, and `subject` replaces the one made from the first error.
- **`file`** and **`console`** work as they do for scripts ([Logging](language.md#logging-log)).

The server only queues each failure. A thread of its own, started by the first one, hands them to the providers, so a slow webhook or mail server never holds a visitor up. At most 1,000 wait to be sent; when errors come faster than that, the rest are counted, and the next entry has a `left_out` field saying how many. What is queued when the server stops is sent before it ends.

### When memory runs low

Each request's interpreter looks at how much it has allocated every 1,024 steps. Each time it has allocated another 64 MB, it checks how full memory was at the last garbage collection. When the machine, or the container's memory limit, is above 90% full, the request still asking for more is stopped with a `Limit` error, which answers `500` and is reported like any other, and what it held is freed:

```text
Limit: The server was nearly out of memory, so this request was stopped while it was still asking for more (it had allocated 1,216 MB).
```

Without this, the system would end the whole server to get its memory back, and every visitor would lose their request. Ordinary requests never come near 64 MB, so they never look, and the check costs a few nanoseconds.

### Starting again after a crash

A few things can still end the server's process: the system ending it to get memory back, a stack overflow inside kscript itself, or a bug in kscript. In production, `kscript serve` starts the site in a process of its own and looks after it, so the site comes back by itself:

```text
   ERROR  The site stopped unexpectedly. Starting it again in 1 second.
          Limit: The system stopped the site, most likely because the machine ran out of memory.
```

The first time it starts again at once (after a second). If it keeps stopping, the wait doubles each time, up to 30 seconds, so a site that can't start doesn't use the machine up trying. Once it has stayed up for a minute, the wait goes back to a second. A site started again doesn't apply migrations a second time (`--migrate`).

Only a crash starts it again. Stopping the server (Ctrl+C, `SIGTERM`, `docker stop`) stops both processes, and a mistake kscript reports before it serves, such as a wrong setting or a port in use, ends `kscript serve` with that error, as it would without the supervisor. When kscript itself crashed, what the runtime said goes into a [crash report](handling-errors.md) instead of the log, and the log names the file.

The process that looks after the site does nothing else: requests never pass through it, it holds a few megabytes, and the site's output and errors come through as before. Outside production it is off, so a crash while you work stops the server where you can see it. `serve.restart` in kscript.json turns it on or off anywhere:

```json
{ "serve": { "restart": "no" } }
```

| `serve.restart` | What it does |
| --- | --- |
| `on_failure` | Starts the site again after a crash. The default in production. |
| `no` | Serves in `kscript serve`'s own process, with nothing to start it again. The default everywhere else. |

`kscript serve` itself ending (the machine restarting, someone ending it) is for what runs it: a [run environment](environments.md)'s `restart:` (which Docker follows), systemd's `Restart=always`, or your platform's own restart setting. Compiled sites (`kscript compile`) look after themselves in the same way.

### Health checks

Every `kscript serve` answers `GET /_health` with `200` and `{"status":"ok"}` while it is up and answering requests, for a load balancer, a container's health check or an uptime monitor. It runs no script, isn't in the request log, and is never cached. A [run environment](environments.md#steps-and-health-checks) names it with `->check()`, and the Docker provider and `kscript deploy` wait for it:

```kscript
import KScript.Run

/// The live shop, which kscript deploy waits for until /_health answers.
environment production {
  fn build(setup: Setup) => $setup
    ->run(in: Docker(read_only), as: site, port: 8080)
    ->check(path: '/_health')
}
```

Like `/_api`, addresses starting with `/_` are kscript's own, so a route can't use `/_health`.

## API docs: OpenAPI

The routes already say everything an API document needs, so KScript writes one for you. While `kscript serve` runs, open `/_api` for a page that lists every endpoint with its parameters, body and answers, with a form to try each one. Tools such as Postman, client generators and gateways read the same document at `/_openapi.json` or `/_openapi.yaml`. `kscript openapi` writes it to the terminal or a file:

```sh
kscript openapi                                    # print the document as JSON
kscript openapi --output yaml --out openapi.yaml   # write it as YAML to openapi.yaml
```

The document is OpenAPI 3.1, and each part comes from your code:

| In the document | From |
| --- | --- |
| paths and methods | The routes. `{id?}` and `{path*}` become `{id}` and `{path}`. A route for any method is listed under GET, POST, PUT, PATCH and DELETE. Redirects are left out. |
| path parameters | The controller's typed parameter (`id: int` is an integer), else the `where` rule (`int`, `number`, `uuid`, or a `pattern` for `slug`, `alpha` and regular expressions). |
| query parameters | `query: Search`: each field of the type is a query parameter, required unless it is optional. |
| request body | `json: NewPerson` or `body: NewPerson` as `application/json`, `form: T` as a form, `input: T` as either. |
| success answer | `/// @returns Person[]` (a type, then any words) for the schema. The status is 200, or the 2xx that a `@response(..., status: 201)` gives. Views are `text/html`. Without `@returns`, an API route's answer is JSON of any shape, and a page route's has no declared body. |
| error answers | `@abort(404)` and `status: 409` in the controller. 422 for typed input that doesn't fit (the body lists the `problems`), 400 for a JSON body that isn't JSON, 404 for a path parameter with a type or rule, 401 for `auth`, 429 for `throttle`, 304 for `etag`. API routes' errors share the `Error` schema, and a page route's errors are `text/html`. |
| summary, description | The controller's `///` doc comment (the first line is the summary, the rest the description), or one on the route itself. `@param id ...` describes a parameter. |
| deprecated | `@deprecated` in the doc comment. |
| security | The `auth` middleware, as a bearer token scheme. Every middleware is also listed under `x-middleware`. |
| schemas | Each `type` and `enum` the routes use, with field descriptions and required fields, in `components.schemas`. Fields a type doesn't name are left out of the record without an error, so a schema says `additionalProperties: false` only for `type T(extra: error)` (which answers `422`), and `true` for `extra: keep`. |
| tags | The controller's import name (`people` for `people.show`). |
| info | `http.openapi.title` and `version`, else the project's `name` and `app.version`. |

Only the API routes (from `api.*` files) are included when there are any, otherwise every route. Set `http.openapi.routes` to `"all"` or `"api"` to choose. In production (`kscript serve --env production`) `/_api`, `/_openapi.json` and `/_openapi.yaml` are off, because they list every route to anyone who asks. A public API that wants them there turns them on with `"openapi": true` (or `"enabled": true` in the object form). `"openapi": false` turns them off everywhere, including while you develop. `kscript openapi` always works.

```json
{ "http": { "openapi": true } }
```

To keep the document in your project, for example to commit it or hand it to a client generator, set `http.openapi.file`:

```json
{ "http": { "openapi": { "file": "openapi.json" } } }
```

`kscript watch`, `kscript serve` and the editor (on save) then rewrite the file whenever the routes, controllers or types change. Name it `openapi.yaml` (or `.yml`) for YAML. The path is relative to `kscript.json`. `kscript watch --check` fails when the file is out of date, so CI can check it was committed.

## In the editor

Route files get the same checking and completion as scripts:

- `to:` completes the functions of imported controllers (`@people.show`). A name that doesn't exist is an error with a did-you-mean.
- `middleware:` and `use:` complete the built-ins too, and accept `http.groups` names.
- Names in a list are checked and completed one by one, inside `[ ]` too.
- Route elements are only offered inside `Routes` or `Group`.
- `{id}` in a `path` isn't read as a `{ }` expression.
- Doc comments on controllers show in hover, and also become the [API docs](#api-docs-openapi).

## How it runs

The server answers routes with warm workers. A worker runs the route files and the scripts they import once, then answers one request after another: for each, it matches the route, runs the middleware and calls the controller. That is what keeps a route fast, because nothing is loaded again for a request. The server answers up to two requests a CPU core at the same moment, each with a worker of its own. More wait their turn, because more at once would only share the cores, unless the busy ones are only waiting (on a database, say): then more start. After a busy spell it keeps two workers per CPU core (at least four), and lets the others go once they have been idle for 30 seconds, so memory isn't held for good.

A worker keeps a script's `const` values from one request to the next, so put anything slow to build, such as data read from a file, in a `const`. Every `$name` at the top of a script is made again for each request, so a value one request changes is never seen by the next:

```kscript
import KScript.IO

// Read once by each worker, and again only when the file changes.
const $people = @read('data/people.json')

// Made fresh for every request.
$visits = 0

fn show(id: int) {
  $visits += 1
  return $people->find(fn(p) => $p.id == $id)
}
```

Each request is still its own: `$request`, `$session`, the route's parameters and what the middleware adds belong to that request alone. A request that fails (a `500`) leaves its worker behind, and the next request gets a new one. When you save a route file, or a script it imports, the workers start again with the new version on the next request.

The route table is also kept between requests and rebuilt when a route file changes, so requests for static files and pages never run the route files. A request may take 5,000,000 evaluation steps, so an endless loop can't hang the server.

With `--env production`, the server looks at the route files, views and pages for changes at most once a second, as PHP's opcache does, rather than on every request. A file you save is served within a second.
