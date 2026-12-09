# Chat

A chat room over WebSockets. `routes.kscript` has a `Socket` route whose `open:`, `message:` and `close:` functions are in `controllers/chat.kscript`; the page in `views/index.html` connects to it with `chat.js`.

```sh
kscript serve samples/chat     # then open http://localhost:8080 in two windows
kscript test samples/chat      # the tests connect with @connect('/chat/lobby')
```

`/echo`, `/react` and `/invited` are smaller sockets that show answers, typed messages and middleware. See [WebSockets](../../docs/http.md#websockets) in the docs.
