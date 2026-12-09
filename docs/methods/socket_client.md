# Socket clients

A socket client is a test's own end of a WebSocket, from `@connect(path)` in `KScript.Http`. It connects to one of your project's `Socket` routes as a browser would: the handshake goes through the route's middleware, and its `open:` function runs. Its fields are `.received` (every message the server sent it, oldest first, as text), `.status` (101 once it opened, or the status that refused it, such as 401), `.body` (the refusal's text), `.is_open`, `.close_code` and `.close_reason`. Each method gives the client back, so steps chain. [Testing sockets](../testing.md#sockets) shows it in a test file.

The examples connect to this small project:

`kscript.json` makes the folder a project:

```json file=kscript.json
{ "name": "rooms" }
```

`routes.kscript` has one Socket route, answered by two functions:

```kscript file=routes.kscript
import KScript.Http
import "rooms.kscript" as rooms

Routes {
  Socket(path: /rooms/{room}, open: @rooms.enter, message: @rooms.say)
}
```

`rooms.kscript` puts each socket in the room its address names, and passes what it says on to the rest of the room:

```kscript file=rooms.kscript
import KScript.Http

fn enter(socket, room: string) {
  $socket->join($room)
  $socket->send("Welcome to {$room}")
}

fn say(socket, room: string, message: string) {
  if $message == 'leave' {
    $socket->leave($room)
    return $socket.rooms
  }
  if $message == 'bye' => return $socket->close(code: 4000, reason: 'Goodbye')
  @broadcast($message, to: $room, except: $socket)
}
```

## ->close()

`->close()` closes the socket from the client's side, as a person closing the tab would. The route's `close:` function runs, and the socket leaves its rooms, so a test can check what the others were told:

```kscript
import KScript.Http

$ann = @connect('/rooms/garden')
echo $ann.is_open             // true because the handshake went through
echo $ann->close().is_open    // false because ->close() ended the socket
echo $ann.close_code          // 1000 because a client's own close is a normal one
```

## ->send()

`->send(value)` sends a message to the server as the browser would (text as it is, anything else as JSON), and the route's `message:` function answers it there and then. So what the server sent back is in `.received` on the next line, with no waiting. Use it to drive a conversation step by step:

```kscript
import KScript.Http

$ann = @connect('/rooms/garden')
$bob = @connect('/rooms/garden')->send('Hello, garden')
echo $ann.received->count()   // 2 because Ann got the welcome and then Bob's message
echo $ann.received->last()    // 'Hello, garden' because say broadcast it to the room
```
