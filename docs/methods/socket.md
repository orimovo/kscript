# Sockets

A socket is one WebSocket connection to a `Socket` route of `KScript.Http`: a browser opened it with `new WebSocket('ws://...')`, and it stays open until one side closes it. The route's `open:`, `message:` and `close:` functions each get it as `socket`. `->send()` writes to that one client, `->join()` and `->leave()` put it in rooms that `@broadcast(value, to: room)` reaches, and `->close()` ends it. Its fields are `.id`, `.data` (a map kept for as long as it is open), `.rooms`, `.path`, `.params` and `.is_open`. [WebSockets](../http.md#websockets) shows the whole route.

The examples connect to this small project with `@connect()`, as a test does: `->send()` on the client answers the message there and then, and `.received` lists what the server sent back.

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

`->close(code?, reason?)` closes the socket from the server's side. Use it to end a conversation, or to turn a client away part way through, such as one that said something it shouldn't. The code is 1000 for a normal close (the default), or 4000 to 4999 for codes of your own, and the reason is a short message the client's `onclose` sees. The route's `close:` function still runs:

```kscript
import KScript.Http

$ann = @connect('/rooms/garden')->send('bye')
echo $ann.is_open        // false because say closed the socket when it read bye
echo $ann.close_code     // 4000 because say closed it with code: 4000
echo $ann.close_reason   // 'Goodbye' because say gave that reason
```

## ->join()

`->join(room)` puts the socket in a room, so `@broadcast(value, to: room)` reaches it. A room is only a name: it exists while a socket is in it. Use rooms for anything a message should go to a group of clients for, such as a chat room, a document several people edit, or one user's open tabs:

```kscript
import KScript.Http

$ann = @connect('/rooms/garden')
$bob = @connect('/rooms/garden')
$bob->send('The roses are out')
echo $ann.received->last()   // 'The roses are out' because enter put both sockets in the garden room
echo $bob.received->last()   // 'Welcome to garden' because say broadcast to the room except: the sender
```

## ->leave()

`->leave(room)` takes the socket out of a room, so broadcasts to it stop reaching this client. The socket stays open and stays in its other rooms. A closed socket leaves all of its rooms by itself:

```kscript
import KScript.Http

$ann = @connect('/rooms/garden')->send('leave')
echo $ann.received->last()   // '[]' because say returned .rooms once the socket had left its only room
```

## ->send()

`->send(value)` sends a message to this one client. Text goes as it is, and a map, list, number, true or false goes as JSON, which the page reads with `JSON.parse(event.data)`. It returns false once the socket has closed, rather than failing. Use it for anything only this client should get, such as a welcome or an answer to its own question; what `open:` or `message:` returns is sent the same way:

```kscript
import KScript.Http

$ann = @connect('/rooms/garden')
echo $ann.received   // ['Welcome to garden'] because enter sends a welcome as soon as the socket opens
```
