# Sessions

`$session` keeps values between one request and the next for the same browser, such as what is in a shopping cart or a message to show after a redirect. It comes with `KScript.Auth` and works while `kscript serve` handles a request. The values are kept on the server, and the browser only holds a random id in a cookie, so people can't read or change them. Keys starting with `_` belong to KScript.Auth. [The session](../auth.md#the-session) covers its settings.

The examples here are routes in a small project, called with `@api()` the way a test calls them. Each one does its steps in one request and answers with what it saw. `kscript.json` serves the folder:

```json file=kscript.json
{ "serve": { "root": "." } }
```

## ->all()

`->all()` gives every value in the session as a map. Use it while you build a page, to see what is kept, or to copy a guest's choices somewhere else when they sign up. `routes.kscript`:

```kscript file=routes.kscript
import KScript.Http
import KScript.Auth

Routes {
  Get(path: /choices) {
    $session->set('theme', 'dark')
    $session->set('language', 'fr')
    return $session->all()
  }
}
```

```kscript
import KScript.Net

$choices = @api('/choices')->convert(from: json)
echo $choices         // { theme: 'dark', language: 'fr' } because both were set in the session
```

## ->clear()

`->clear()` removes every value and gives how many there were. The session itself stays, and so does whoever is signed in: use it to start a fresh checkout without signing someone out. `routes.kscript`:

```kscript file=routes.kscript
import KScript.Http
import KScript.Auth

Routes {
  Get(path: /checkout/restart) {
    $session->set('cart', ['tea', 'milk'])
    $session->set('coupon', 'SPRING')
    $removed = $session->clear()
    return { removed: $removed, left: $session->all() }
  }
}
```

```kscript
import KScript.Net

$answer = @api('/checkout/restart')->convert(from: json)
echo $answer.removed      // 2 because the cart and the coupon were kept
echo $answer.left         // {} because clearing removed both
```

## ->flash()

`->flash(key, value)` keeps a value for this request and the next one only. It is made for a message to show after a redirect, such as "Your profile was saved", or for a form's input to fill it in again after a mistake; after the next page, it is gone. `routes.kscript`:

```kscript file=routes.kscript
import KScript.Http
import KScript.Auth

Routes {
  Get(path: /profile/save) {
    $session->flash('status', 'Your profile was saved.')
    return { status: $session->get('status') }
  }
}
```

```kscript
import KScript.Net

$answer = @api('/profile/save')->convert(from: json)
echo $answer.status       // 'Your profile was saved.' because a flashed value can be read straight away and on the next request
```

## ->get()

`->get(key, default?)` gives the value kept under a key, or `default` (`null` unless you pass one) when there isn't one. A default saves checking first, such as an empty cart for someone who hasn't added anything. `routes.kscript`:

```kscript file=routes.kscript
import KScript.Http
import KScript.Auth

Routes {
  Get(path: /cart) {
    $before = $session->get('cart', default: [])
    $session->set('cart', ['tea'])
    return { before: $before, after: $session->get('cart') }
  }
}
```

```kscript
import KScript.Net

$answer = @api('/cart')->convert(from: json)
echo $answer.before       // [] because nothing was in the cart, so the default was used
echo $answer.after        // ['tea'] because the cart was set before reading it again
```

## ->has()

`->has(key)` is true when a value is kept under the key. Use it to choose what a page shows, such as a "your cart" link only for someone who has one. `routes.kscript`:

```kscript file=routes.kscript
import KScript.Http
import KScript.Auth

Routes {
  Get(path: /menu) {
    $before = $session->has('cart')
    $session->set('cart', ['tea'])
    return { before: $before, after: $session->has('cart') }
  }
}
```

```kscript
import KScript.Net

$answer = @api('/menu')->convert(from: json)
echo $answer.before       // false because nothing was kept under cart yet
echo $answer.after        // true because the cart was just set
```

## ->pull()

`->pull(key, default?)` gives the value under a key and removes it in one step, or `default` when it isn't there. It suits values that may be used only once, such as a sign-in code. `routes.kscript`:

```kscript file=routes.kscript
import KScript.Http
import KScript.Auth

Routes {
  Get(path: /code) {
    $session->set('login_code', 4821)
    $first = $session->pull('login_code')
    $second = $session->pull('login_code', default: 'used')
    return { first: $first, second: $second }
  }
}
```

```kscript
import KScript.Net

$answer = @api('/code')->convert(from: json)
echo $answer.first        // 4821 because the code was there
echo $answer.second       // 'used' because the first pull removed it
```

## ->regenerate()

`->regenerate()` gives the session a new id and keeps its values. Do it whenever someone gets more rights, so an id someone else saw before can't be used to take over the session; `@login()` does it for you. `routes.kscript`:

```kscript file=routes.kscript
import KScript.Http
import KScript.Auth

Routes {
  Get(path: /elevate) {
    $session->set('cart', ['tea'])
    $session->regenerate()
    return { cart: $session->get('cart') }
  }
}
```

```kscript
import KScript.Net

$answer = @api('/elevate')->convert(from: json)
echo $answer.cart         // ['tea'] because a new id keeps the values
```

## ->remove()

`->remove(key)` takes one value out of the session and is true when it was there. Use it when something is done with, such as removing a coupon once the order is paid. `routes.kscript`:

```kscript file=routes.kscript
import KScript.Http
import KScript.Auth

Routes {
  Get(path: /coupon/use) {
    $session->set('coupon', 'SPRING')
    $first = $session->remove('coupon')
    $second = $session->remove('coupon')
    return { first: $first, second: $second }
  }
}
```

```kscript
import KScript.Net

$answer = @api('/coupon/use')->convert(from: json)
echo $answer.first        // true because the coupon was there
echo $answer.second       // false because the first call removed it
```

## ->set()

`->set(key, value)` keeps a value in the session, for this request and the ones after it, and gives the value back. It starts a session, and sends its cookie, if there wasn't one yet. Any value works: text, numbers, lists and maps. `routes.kscript`:

```kscript file=routes.kscript
import KScript.Http
import KScript.Auth

Routes {
  Get(path: /theme/dark) {
    $kept = $session->set('theme', 'dark')
    return { kept: $kept, theme: $session->get('theme') }
  }
}
```

```kscript
import KScript.Net

$answer = @api('/theme/dark')->convert(from: json)
echo $answer.kept         // 'dark' because set gives back the value it kept
echo $answer.theme        // 'dark' because the session now holds it
```
