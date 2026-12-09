using KScript.Metadata;
using KScript.Pages;
using KScript.Runtime;

namespace KScript.Http
{
    /// <summary>
    /// A test's end of a WebSocket, from <c>@connect('/chat/lobby')</c>: the handshake goes through the route's middleware
    /// as a browser's would, <c>-&gt;send()</c> answers a message there and then, and <c>.received</c> holds what the
    /// server sent, so a test can check it straight after.
    /// </summary>
    public sealed class SocketClient : IKObject
    {
        private readonly List<object> received = new List<object>();
        private HttpApp app;
        private SocketConnection connection;
        private bool closedByServer;
        private bool ended;

        private SocketClient(string path) => Path = path;

        public string TypeName => KType.SocketClient;

        public string Path { get; }

        /// <summary>101 once the socket opened, else the status its handshake was refused with.</summary>
        public int Status { get; private set; }

        /// <summary>The refusal's body, when the handshake was refused.</summary>
        public string Body { get; private set; } = string.Empty;

        public bool IsOpen => connection != null && !ended && !closedByServer;

        public int? CloseCode { get; private set; }

        public string CloseReason { get; private set; }

        public string ToText() => $"socket client {Path}";

        public override string ToString() => ToText();

        internal void Receive(string text)
        {
            lock (received) received.Add(text);
        }

        internal void ClosedByServer(int code, string reason)
        {
            if (closedByServer || ended) return;
            closedByServer = true;
            CloseCode = code;
            CloseReason = reason;
        }

        /// <summary>Opens a socket to a Socket route of the project the calling script is in.</summary>
        internal static object Open(CallContext call)
        {
            string path = Values.ToStr(call.Arg(0, "path"));
            if (string.IsNullOrWhiteSpace(path)) throw call.Error("@connect() needs the address of a Socket route, such as @connect('/chat/lobby').", ErrorTypes.Argument);
            if (!path.StartsWith('/')) path = "/" + path;
            KScriptHost host = call.Interpreter.Host;
            HttpApp app = LocalApi.AppFor(call.Module?.Directory ?? host.WorkingDirectory)
                ?? throw call.Error($"@connect('{path}'): this project has no routes. Add a Socket route to routes.kscript.", ErrorTypes.Http);
            var uri = new Uri(new Uri("http://localhost"), path);
            RouteTable table = app.Table();
            RouteMatch found = table.Match("GET", uri.AbsolutePath);
            if (found?.Route?.Socket == null)
            {
                string sockets = string.Join(", ", table.Routes.Where(r => r.Socket != null).Select(r => r.Pattern.Path));
                throw call.Error($"@connect('{path}'): no Socket route answers {uri.AbsolutePath}." + (sockets.Length > 0 ? $" The Socket routes are {sockets}." : " The project has no Socket routes."), ErrorTypes.NotFound);
            }

            var headers = new ScriptMap(StringComparer.OrdinalIgnoreCase) { ["connection"] = "Upgrade", ["upgrade"] = "websocket" };
            if (Values.Unwrap(call.Arg(1, "options")) is ScriptMap options && Values.Unwrap(options.GetValueOrDefault("headers")) is ScriptMap given)
                foreach (var kv in given) headers[kv.Key.ToLowerInvariant()] = Values.ToStr(kv.Value);
            if (call.Arg(2, "bearer") is object bearer && bearer != null) headers["authorization"] = "Bearer " + Values.ToStr(bearer);
            var request = new ScriptMap
            {
                [RequestFields.Method.Name] = "GET",
                [RequestFields.Path.Name] = uri.AbsolutePath,
                [RequestFields.Url.Name] = uri.PathAndQuery,
                [RequestFields.Query.Name] = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query).ToScriptMap(q => q.Key, q => (object)q.Value.ToString()),
                [RequestFields.Headers.Name] = headers,
            };
            if (headers.GetValueOrDefault("cookie") is object cookie) request[RequestFields.Cookies.Name] = LocalApi.ParseCookies(Values.ToStr(cookie));
            // A test's @acting_as() reaches the handshake and every message, as it reaches @api() and @visit().
            if (host.Items.TryGetValue(KScript.Auth.Policies.ActingKey, out object acting)) request[KScript.Auth.Policies.ActingKey] = acting;
            if (host.Items.TryGetValue(KScript.Auth.Policies.GuestKey, out object guest)) request[KScript.Auth.Policies.GuestKey] = guest;

            var client = new SocketClient(uri.AbsolutePath) { app = app };
            PageResult result = app.Handshake(request, found, table);
            client.Status = result?.Status ?? 404;
            if (client.Status != 101)
            {
                client.Body = result?.Body ?? string.Empty;
                return client;
            }
            client.connection = new SocketConnection(app.Sockets, found.Route, found.Index, table, request, new TestTransport(client));
            app.Sockets.Add(client.connection);
            client.Dispatch("open", null);
            return client;
        }

        /// <summary>Answers one event on the server's side, then ends the socket if a function closed it.</summary>
        private void Dispatch(string kind, string text)
        {
            app.DispatchAsync(connection, kind, text).GetAwaiter().GetResult();
            if (closedByServer && !ended) End();
        }

        private void End()
        {
            ended = true;
            connection.Ended();
            app.DispatchAsync(connection, "close", null).GetAwaiter().GetResult();
        }

        public bool TryGetMember(string name, out object value)
        {
            value = name switch
            {
                "received" => Received(),
                "status" => (double)Status,
                "body" => Body,
                "path" => Path,
                "is_open" => IsOpen,
                "close_code" => CloseCode is int code ? (double)code : null,
                "close_reason" => CloseReason,
                _ => null,
            };
            return value != null || name is "close_code" or "close_reason";
        }

        private List<object> Received()
        {
            lock (received) return received.ToList();
        }

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            result = this;
            switch (name)
            {
                case "send":
                    object value = call.Need(0);
                    if (!IsOpen) throw call.Error(Status != 101 ? $"The socket to {Path} never opened: its handshake got {Status}." : $"The socket to {Path} is closed.", ErrorTypes.Http);
                    Dispatch("message", SocketConnection.Text(value));
                    return true;
                case "close":
                    if (IsOpen)
                    {
                        CloseCode = 1000;
                        End();
                    }
                    return true;
                default:
                    result = null;
                    return false;
            }
        }

        internal static readonly (string Name, string Type, string Description)[] Fields =
        {
            ("received", KType.List, "Every message the server has sent this client, oldest first, as text (JSON stays text: ->convert(from: json) reads it)."),
            ("status", KType.Number, "101 once the socket opened, or the status its handshake was refused with, such as 401."),
            ("body", KType.String, "The refusal's body, when the handshake was refused."),
            ("path", KType.String, "The address connected to."),
            ("is_open", KType.Bool, "True until the client or the server closes the socket."),
            ("close_code", KType.Number, "The close code once the socket has closed (1000 for a normal close), else null."),
            ("close_reason", KType.String, "The reason the server gave when it closed the socket, else null."),
        };

        internal static readonly (string Name, string Params, string Description, string Returns)[] Methods =
        {
            ("send", "value", "Sends a message to the server as the client would (text as it is, anything else as JSON) and answers it there and then. Returns the client, so sends chain.", KType.SocketClient),
            ("close", "", "Closes the socket from the client's side; the route's close function runs. Returns the client.", KType.SocketClient),
        };
    }
}
