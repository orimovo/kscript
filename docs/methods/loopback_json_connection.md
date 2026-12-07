# Local JSON connections

A local JSON connection talks to a service running on the same computer that reads and writes JSON Lines: one JSON object per line, over a TCP port on loopback (`127.0.0.1`). Desktop apps and SDKs often offer one, such as a hardware helper or a game's mod port. `@with_loopback_json(port, action, timeout?)` from `KScript.Net` connects, gives the connection to `action`, gives back what `action` gives and closes the connection, even when `action` fails. Only loopback can be reached, so a script can't use it to reach another machine.

The examples talk to a service on port 8765 that answers each object it is sent with `{ "status": "ok", "got": <the object> }`.

## ->transaction()

`->transaction(action)` gives `action` the connection's [stream](loopback_json_stream.md) to itself, so one question and its answer can't be mixed up with another's, and gives back what `action` gives. The whole transaction has one time limit, the connection's `timeout:` (2 minutes unless you give one). If `action` fails, the connection is closed, since a half-read answer would confuse the next one:

```kscript
import KScript.Net

$reply = @with_loopback_json(8765, fn(connection) => $connection->transaction(fn(stream) {
  $stream->send({ command: 'ping' })
  return $stream->read()
}))
echo $reply.status            // 'ok' because the service answered the ping
echo $reply.got.command       // 'ping' because it sends back what it was sent
```
