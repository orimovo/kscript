# Responses from @api

A response is what `@api()` from `KScript.Net` gets back when it calls a web address: the status code, the headers and the body. A path that starts with `/` calls the project's own routes without a server, which is how tests call an API, and a full address such as `https://api.example.com/orders` goes over the network. Its fields are `.status`, `.body`, `.headers` and `.is_ok`, and `->convert(from: json)` reads a JSON body. [Calling your own API](../http.md#calling-your-own-api) shows more.

The examples call this small project's routes. `kscript.json` serves its folder, and `routes.kscript` answers two paths:

```json file=kscript.json
{ "serve": { "root": "." } }
```

```kscript file=routes.kscript
import KScript.Http

Routes {
  Get(path: /orders/42) {
    return @response({ id: 42, total: 18.5 })->with(headers: { 'X-Order-Status': 'paid' })
  }
  Get(path: /orders/7) {
    return @response({ error: 'No order 7' })->with(status: 404)
  }
}
```

## ->check()

`->check()` gives the response back when its status is 2xx, and otherwise stops with a `Network` error that names the status. Chain it before reading the body, so a missing order fails at once instead of giving a confusing `null` later:

```kscript
import KScript.Net

$order = @api('/orders/42')->check()->convert(from: json)
echo $order.total                                         // 18.5 because 200 passes the check
echo @api('/orders/7')->check() catch => $err.type        // 'Network' because 404 is not a 2xx status
echo @api('/orders/7').status                             // 404 because without check the response comes back as it is
```

## ->header()

`->header(name)` gives one header of the response, or `null` when it wasn't sent. Names match in any case. For a header sent more than once, such as `Set-Cookie`, it gives the first, and `.headers` has them all:

```kscript
import KScript.Net

$response = @api('/orders/42')
echo $response->header('x-order-status')      // 'paid' because names match in any case
echo $response->header('Retry-After')         // null because the route didn't send it
```
