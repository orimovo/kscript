using System.Collections.Concurrent;
using KScript.Metadata;
using KScript.Runtime;
using KScript.Pages;

namespace KScript.Http
{
    /// <summary>The functions that answer a Socket route: when a client connects, sends a message, and leaves.</summary>
    public sealed class SocketHandlers
    {
        public ICallable Open { get; init; }
        public ICallable Message { get; init; }
        public ICallable Close { get; init; }
        public string OpenName { get; init; }
        public string MessageName { get; init; }
        public string CloseName { get; init; }

        /// <summary>What answers the route, for <c>kscript routes</c>.</summary>
        public string Describe() =>
            "socket " + string.Join(", ", new[] { ("open", OpenName), ("message", MessageName), ("close", CloseName) }
                .Where(h => h.Item2 != null).Select(h => h.Item1 + ": " + h.Item2));
    }

    /// <summary>Where a socket's messages go: a WebSocket, or a test's <see cref="SocketClient"/>.</summary>
    internal abstract class SocketTransport
    {
        /// <summary>Sends one text message. It must not wait: the message is queued if need be.</summary>
        public abstract void Send(string text);

        /// <summary>Closes the connection with a WebSocket close code and a reason.</summary>
        public abstract void Close(int code, string reason);
    }

    /// <summary>
    /// One WebSocket connection to a Socket route, as its functions get it (<c>$socket</c>): its id, the rooms it is in,
    /// a <c>.data</c> map kept for as long as it is open, and <c>-&gt;send()</c>, <c>-&gt;join()</c>, <c>-&gt;leave()</c> and
    /// <c>-&gt;close()</c>.
    /// </summary>
    public sealed class SocketConnection : IKObject
    {
        private static long count;
        private readonly HashSet<string> rooms = new HashSet<string>(StringComparer.Ordinal);
        private volatile bool open = true;

        internal SocketConnection(SocketHub hub, Route route, int routeIndex, RouteTable table, ScriptMap request, SocketTransport transport)
        {
            Hub = hub;
            Route = route;
            RouteIndex = routeIndex;
            Table = table;
            Request = request;
            Transport = transport;
            Id = "s" + Interlocked.Increment(ref count).ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
        }

        public string TypeName => KType.Socket;

        /// <summary>The connection's own id: unique while the server runs.</summary>
        public string Id { get; }

        /// <summary>A map the socket's functions keep things in between messages, such as the name a client chose.</summary>
        public ScriptMap Data { get; } = new ScriptMap(StringComparer.Ordinal);

        /// <summary>The handshake request, after its middleware: every message's functions get it as $request.</summary>
        internal ScriptMap Request { get; }

        internal SocketHub Hub { get; }

        /// <summary>The route as the table that accepted the socket had it, and where it is there.</summary>
        internal Route Route { get; }
        internal int RouteIndex { get; }
        internal RouteTable Table { get; }

        internal SocketTransport Transport { get; }

        /// <summary>Stops a message's functions when the client goes away.</summary>
        internal CancellationTokenSource Aborted { get; } = new CancellationTokenSource();

        public bool IsOpen => open;

        public string Path => Values.ToStr(Request.GetValueOrDefault(RequestFields.Path.Name));

        public IReadOnlyCollection<string> Rooms
        {
            get { lock (rooms) return rooms.Order(StringComparer.Ordinal).ToList(); }
        }

        public string ToText() => $"socket {Id}";

        public override string ToString() => ToText();

        /// <summary>Sends a value: text as it is, anything else as JSON. Nothing happens once the socket is closed.</summary>
        public bool Send(object value)
        {
            if (!open) return false;
            Transport.Send(Text(value));
            return true;
        }

        /// <summary>What a value is sent as: text as it is, a function refused, anything else JSON.</summary>
        internal static string Text(object value) => Values.Unwrap(value) switch
        {
            string text => text,
            ICallable => throw new KScriptException("A function can't be sent over a socket. Send text, or a map or list (sent as JSON).", ErrorTypes.Argument),
            HttpResponse response => response.Body,
            _ => Values.ToJson(value),
        };

        public void Join(string room)
        {
            CheckRoom(room);
            if (!open) return;
            lock (rooms) if (!rooms.Add(room)) return;
            Hub.Join(this, room);
        }

        public void Leave(string room)
        {
            CheckRoom(room);
            lock (rooms) if (!rooms.Remove(room)) return;
            Hub.Leave(this, room);
        }

        public bool In(string room)
        {
            lock (rooms) return rooms.Contains(room);
        }

        private static void CheckRoom(string room)
        {
            if (string.IsNullOrWhiteSpace(room)) throw new KScriptException("A room needs a name, such as ->join('lobby').", ErrorTypes.Argument);
        }

        /// <summary>Closes the socket from the server's side; its close function still runs.</summary>
        public void Close(int code = 1000, string reason = null)
        {
            if (!open) return;
            if (code != 1000 && (code < 3000 || code > 4999))
                throw new KScriptException($"{code} isn't a close code a server may choose. Use 1000 (the default), or 4000 to 4999 for codes of your own.", ErrorTypes.Argument);
            if (reason != null && System.Text.Encoding.UTF8.GetByteCount(reason) > 123)
                throw new KScriptException("A close reason can be at most 123 bytes long.", ErrorTypes.Argument);
            Transport.Close(code, reason ?? string.Empty);
        }

        /// <summary>The connection has ended: it leaves its rooms and sends nothing more.</summary>
        internal void Ended()
        {
            open = false;
            List<string> left;
            lock (rooms)
            {
                left = rooms.ToList();
                rooms.Clear();
            }
            foreach (string room in left) Hub.Leave(this, room);
            Hub.Remove(this);
            try { Aborted.Cancel(); } catch (ObjectDisposedException) { }
        }

        public bool TryGetMember(string name, out object value)
        {
            value = name switch
            {
                "id" => Id,
                "data" => Data,
                "rooms" => Rooms.Cast<object>().ToList(),
                "path" => Path,
                "params" => Request.GetValueOrDefault(RequestFields.Params.Name) ?? new ScriptMap(),
                "is_open" => open,
                _ => null,
            };
            return value != null;
        }

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            result = null;
            switch (name)
            {
                case "send":
                    result = Send(call.Need(0));
                    return true;
                case "join":
                    Join(call.Str(0));
                    result = this;
                    return true;
                case "leave":
                    Leave(call.Str(0));
                    result = this;
                    return true;
                case "close":
                    object code = call.Arg(0, "code");
                    object reason = call.Arg(1, "reason");
                    Close(code == null ? 1000 : (int)Values.ToNumber(code, "code"), reason == null ? null : Values.ToStr(reason));
                    return true;
                default:
                    return false;
            }
        }

        internal static readonly (string Name, string Type, string Description)[] Fields =
        {
            ("id", KType.String, "The connection's own id, unique while the server runs: keep it to tell clients apart."),
            ("data", KType.Map, "A map kept for as long as the socket is open, for what its messages need to remember: $socket.data.name = $message."),
            ("rooms", KType.List, "The rooms the socket has joined, in name order."),
            ("path", KType.String, "The address the client connected to, such as /chat/lobby."),
            ("params", KType.Map, "The route's path parameters, such as { room: 'lobby' } for /chat/{room}."),
            ("is_open", KType.Bool, "True until the socket closes."),
        };

        internal static readonly (string Name, string Params, string Description, string Returns)[] Methods =
        {
            ("send", "value", "Sends a message to this client: text as it is, and a map, list, number, true or false as JSON. Returns false once the socket has closed.", KType.Bool),
            ("join", "room: string", "Adds the socket to a room, so @broadcast($message, to: room) reaches it. Returns the socket.", KType.Socket),
            ("leave", "room: string", "Takes the socket out of a room. Returns the socket.", KType.Socket),
            ("close", "code?: int, reason?: string", "Closes the socket: 1000 (the default) for a normal close, or 4000 to 4999 for codes of your own, with a short reason. The route's close function still runs.", KType.Null),
        };
    }

    /// <summary>Every open socket of an app, and the rooms they have joined, for @broadcast().</summary>
    public sealed class SocketHub
    {
        private readonly ConcurrentDictionary<string, SocketConnection> all = new ConcurrentDictionary<string, SocketConnection>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, SocketConnection>> rooms =
            new ConcurrentDictionary<string, ConcurrentDictionary<string, SocketConnection>>(StringComparer.Ordinal);

        public int Count => all.Count;

        internal void Add(SocketConnection socket) => all[socket.Id] = socket;

        internal void Remove(SocketConnection socket) => all.TryRemove(socket.Id, out _);

        internal void Join(SocketConnection socket, string room) =>
            rooms.GetOrAdd(room, _ => new ConcurrentDictionary<string, SocketConnection>(StringComparer.Ordinal))[socket.Id] = socket;

        internal void Leave(SocketConnection socket, string room)
        {
            if (!rooms.TryGetValue(room, out var members)) return;
            members.TryRemove(socket.Id, out _);
            if (members.IsEmpty) rooms.TryRemove(new KeyValuePair<string, ConcurrentDictionary<string, SocketConnection>>(room, members));
        }

        /// <summary>The open sockets: all of them, or those in any of <paramref name="inRooms"/>, oldest first.</summary>
        public List<SocketConnection> Sockets(IReadOnlyCollection<string> inRooms = null)
        {
            IEnumerable<SocketConnection> found = inRooms == null
                ? all.Values
                : inRooms.SelectMany(r => rooms.TryGetValue(r, out var members) ? members.Values : Enumerable.Empty<SocketConnection>()).Distinct();
            return found.Where(s => s.IsOpen).OrderBy(s => s.Id.Length).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
        }

        /// <summary>Sends a value to every socket in the rooms (or every socket), but <paramref name="except"/>. Returns how many it went to.</summary>
        public int Broadcast(object value, IReadOnlyCollection<string> inRooms = null, IReadOnlyCollection<SocketConnection> except = null)
        {
            string text = SocketConnection.Text(value);
            int sent = 0;
            foreach (SocketConnection socket in Sockets(inRooms))
            {
                if (except != null && except.Contains(socket)) continue;
                if (!socket.IsOpen) continue;
                socket.Transport.Send(text);
                sent++;
            }
            return sent;
        }
    }
}
