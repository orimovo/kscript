# Local JSON streams

A local JSON stream is the way to send and read inside one [transaction](loopback_json_connection.md#-transaction) on a local JSON connection. Each message is one JSON object on one line, up to 256 KiB. You only get a stream inside `->transaction()`, so nothing else on the connection can send or read until the transaction ends.

The examples talk to a service on port 8765 that answers each object it is sent with `{ "status": "ok", "got": <the object> }`.

## ->read()

`->read()` waits for the service's next object and gives it as a map. It stops with a `Timeout` error if nothing comes before the transaction's time limit, so a service that has stopped can't hang the script. Read once for each answer you expect:

```kscript
import KScript.Net

$reply = @with_loopback_json(8765, fn(connection) => $connection->transaction(fn(stream) {
  $stream->send({ command: 'version' })
  return $stream->read()
}))
echo $reply.status        // 'ok' because the service answered
echo $reply->type()       // 'map' because each object comes back as a map
```

## ->send()

`->send(frame)` writes one map to the service as a line of JSON. Send what the service expects, usually a command and its arguments; then [`->read()`](#-read) its answer. Several sends in a row go in order:

```kscript
import KScript.Net

$replies = @with_loopback_json(8765, fn(connection) => $connection->transaction(fn(stream) {
  $stream->send({ command: 'light', on: true })
  $stream->send({ command: 'light', on: false })
  return [$stream->read().got.on, $stream->read().got.on]
}))
echo $replies     // [true, false] because the answers come back in the order the objects were sent
```
