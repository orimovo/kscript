using KScript.Metadata;
using KScript.Runtime;
using KScript.Syntax;

using A = KScript.Metadata.AttributeInfo;
using K = KScript.Metadata.AttributeKind;

namespace KScript.Http
{
    /// <summary>
    /// KScript.Http's WebSockets: the Socket route element, the socket and socket_client types, @broadcast(),
    /// @sockets() and, for tests, @connect().
    /// </summary>
    internal static class SocketPackage
    {
        private const string Handler = "Its parameters are filled by name: socket, message, request and the route's {parameters}.";

        internal static void Register(KScriptPackage.PackageBuilder p)
        {
            p.Element(new ElementInfo("Socket", "A WebSocket route: browsers connect to its path with new WebSocket('ws://...'). open: runs when a client connects, message: for each text message it sends, and close: when it leaves. What open or message return is sent back to the client. The route's middleware (such as auth) decide whether the connection opens.", ContentKind.Empty,
                new A("path", K.Text, "The path, with {name} parameters: /chat/{room}.", true) { Literal = true, Type = "slash_path" },
                new A("open", K.FunctionReference, "Runs when a client connects: open: @join, or @chat.join from an imported script. " + Handler),
                new A("message", K.FunctionReference, "Runs for each text message a client sends: message: @say. A typed message (message: ChatLine) is read from JSON into that type. " + Handler),
                new A("close", K.FunctionReference, "Runs once the client has gone: close: @leave. " + Handler),
                new A("middleware", K.FunctionReferences, "Middleware for the handshake, comma separated: built-ins (auth, throttle:30) or <fn>s taking ($request, $next). A refusal (401, 429...) keeps the socket from opening.", false, HttpPackage.BuiltInMiddleware),
                new A("name", K.Text, "A name for the route, for @route('name', ...)."),
                new A("where", K.Text, "Rules for the parameters: where: { room: slug }. Rules: number, int, alpha, alnum, slug, uuid or a regular expression.") { Literal = true })
            {
                Role = ElementRole.Route,
                Context = ElementContext.Script,
                MustBeInside = new[] { "Routes", "Group" },
                InsideAnyAncestor = true,
                Example = "<KScript.Routes>\n  <import path=\"controllers/chat.ks.xml\" as=\"chat\" />\n  <Socket path=\"/chat/{room}\" open=\"chat.join\" message=\"chat.say\" close=\"chat.leave\" />\n</KScript.Routes>",
            }, AddSocket);

            foreach (var f in SocketConnection.Fields) p.Field(KType.Socket, f.Name, f.Type, f.Description);
            foreach (var m in SocketConnection.Methods)
                p.Method(KType.Socket, m.Name, m.Params, m.Description, m.Returns, (t, c) => ((SocketConnection)t).TryCallMethod(c, m.Name, out object r) ? r : null);

            p.Command("broadcast", "value, to?: string|string[], except?: socket|socket[]",
                "Sends a message to every open socket, or to those in the rooms named by to: (->join('lobby') puts a socket in one). except: leaves sockets out, such as the sender. Text is sent as it is, anything else as JSON. Returns how many sockets it went to.",
                KType.Number, Broadcast, "<do>@broadcast({ from: $socket.data.name, text: $message }, to: 'lobby', except: $socket)</do>");
            p.Command("sockets", "room?: string", "The open sockets: all of them, or those in one room. Each has .id, .data and ->send().",
                KType.List, c => Hub(c).Sockets(c.Arg(0, "room") is object room && room != null ? new[] { Values.ToStr(room) } : null).Cast<object>().ToList(),
                "<echo>{ @sockets(room: 'lobby')->count() } online</echo>");
            p.Command("connect", "path: string, options?: map, bearer?: string",
                "For tests: opens a WebSocket to one of this project's Socket routes, as a browser would, through its middleware. `options` takes `headers`, as @visit() does, and @acting_as() signs it in. `->send()` answers a message there and then, `.received` lists what the server sent, and `.status` is 101 once the socket is open (or the status that refused it).",
                KType.SocketClient, SocketClient.Open, "<let name=\"client\" value=\"@connect('/chat/lobby')->send('hello')\" />\n<expect value=\"$client.received\" contains=\"'hello'\" />");

            foreach (var f in SocketClient.Fields) p.Field(KType.SocketClient, f.Name, f.Type, f.Description);
            foreach (var m in SocketClient.Methods)
                p.Method(KType.SocketClient, m.Name, m.Params, m.Description, m.Returns, (t, c) => ((SocketClient)t).TryCallMethod(c, m.Name, out object r) ? r : null);

            p.Examples(
                ("socket->send", "<fn name=\"join\" params=\"socket\">\n  <do>$socket->send({ welcome: $socket.id })</do>\n</fn>"),
                ("socket->join", "<fn name=\"join\" params=\"socket, room\">\n  <do>$socket->join($room)</do>\n</fn>"),
                ("socket->leave", "<fn name=\"part\" params=\"socket, message\">\n  <do>$socket->leave($message)</do>\n</fn>"),
                ("socket->close", "<fn name=\"say\" params=\"socket, message\">\n  <if $message == 'bye'>\n    <do>$socket->close(reason: 'See you soon')</do>\n  </if>\n</fn>"),
                ("socket_client->send", "<let name=\"client\" value=\"@connect('/echo')->send('ping')\" />\n<expect value=\"$client.received\" is=\"['ping']\" />"),
                ("socket_client->close", "<let name=\"client\" value=\"@connect('/echo')->close()\" />\n<expect value=\"$client.is_open\" is=\"false\" />"));
        }

        /// <summary>The sockets of the app answering this request, else of the project the calling script is in (a test).</summary>
        internal static SocketHub Hub(CallContext c) =>
            RequestContext.Current(c.Host)?.App.Sockets
            ?? LocalApi.AppFor(c.Module?.Directory ?? c.Host.WorkingDirectory)?.Sockets
            ?? throw c.Error("@broadcast() and @sockets() need a project with routes: a Socket route in routes.kscript.", ErrorTypes.Http);

        private static object Broadcast(CallContext c)
        {
            object value = c.Need(0);
            List<string> rooms = null;
            if (c.Arg(1, "to") is object to && Values.Unwrap(to) is object target)
            {
                rooms = target is List<object> list ? list.Select(Values.ToStr).ToList() : new List<string> { Values.ToStr(target) };
                if (rooms.Any(string.IsNullOrWhiteSpace)) throw c.Error("to: names rooms, such as to: 'lobby'.", ErrorTypes.Argument);
            }
            List<SocketConnection> except = null;
            if (c.Arg(2, "except") is object left && Values.Unwrap(left) is object skip)
            {
                except = (skip is List<object> many ? many : new List<object> { skip }).Select(s => Values.Unwrap(s) as SocketConnection
                    ?? throw c.Error($"except: takes sockets, such as except: $socket, not {Values.Describe(s)}.", ErrorTypes.Argument)).ToList();
            }
            return (double)Hub(c).Broadcast(value, rooms, except);
        }

        private static bool? AddSocket(ElementRun run)
        {
            RequestContext ctx = HttpPackage.Context(run);
            string open = run.Raw("open")?.Trim().TrimStart('@');
            string message = run.Raw("message")?.Trim().TrimStart('@');
            string close = run.Raw("close")?.Trim().TrimStart('@');
            if (open == null && message == null && close == null)
                throw run.Error($"<{run.Element.Name}> needs something to answer with: open: @join, message: @say or close: @leave.", null, ErrorTypes.Http);

            RoutePattern pattern;
            try
            {
                pattern = new RoutePattern(RoutePattern.Join(ctx.Prefix, run.RequiredRaw("path")), run.Raw("where"));
            }
            catch (KScriptException ex)
            {
                throw run.Error(ex.Words, "path", ErrorTypes.Http);
            }

            var middleware = ctx.MiddlewareFor(run).ToList();
            middleware.AddRange(HttpPackage.ResolveMiddleware(run, run.Raw("middleware")));
            string name = run.Raw("name")?.Trim();
            var handlers = new SocketHandlers
            {
                Open = open != null ? HttpPackage.ResolveFunction(run, open, "open") : null,
                Message = message != null ? HttpPackage.ResolveFunction(run, message, "message") : null,
                Close = close != null ? HttpPackage.ResolveFunction(run, close, "close") : null,
                OpenName = open,
                MessageName = message,
                CloseName = close,
            };
            ctx.Add(run, new Route
            {
                Methods = new[] { "GET" },
                Pattern = pattern,
                Name = name != null ? ctx.NamePrefix + name : null,
                Middleware = middleware,
                Socket = handlers,
                ControllerName = handlers.Describe(),
                Element = run.Element,
                Module = run.Module,
                Scope = run.Scope,
                Api = ctx.Api,
                File = run.Module.Path,
                Line = run.Module.Source.GetPosition(run.Element.Span.Start).Line + 1,
            });
            return null;
        }
    }
}
