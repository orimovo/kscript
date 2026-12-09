using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using KScript.Pages;
using KScript.Runtime;
using Microsoft.AspNetCore.Http;

namespace KScript.Http
{
    /// <summary>
    /// WebSockets for Socket routes. The handshake is an ordinary GET that goes through the route's middleware (so auth
    /// or throttle can turn it away); once accepted, each event (open, every message, close) is answered as a short
    /// request of its own on a warm worker, so an idle socket holds no interpreter.
    /// </summary>
    public sealed partial class HttpApp
    {
        /// <summary>The app's open sockets and their rooms, for @broadcast() and @sockets().</summary>
        public SocketHub Sockets { get; } = new SocketHub();

        /// <summary>The longest message a client may send, in bytes; a longer one closes its socket (1009).</summary>
        internal static int MaxMessageBytes = 1024 * 1024;

        /// <summary>What a Socket route's middleware chain ends with when the handshake may go ahead.</summary>
        private static readonly HttpResponse SocketAccepted = new HttpResponse(101, string.Empty, null);

        private const string Open = "open", Message = "message", Close = "close";

        /// <summary>The names a socket's functions can ask for, besides the route's {parameters}.</summary>
        public static readonly string[] SocketParameters = { "socket", "message", "request" };

        /// <summary>The answer to a plain request (not a WebSocket handshake) for a Socket route's address.</summary>
        private HttpResponse UpgradeRequired(RequestContext ctx)
        {
            HttpResponse response = ctx.ErrorResponse(426, "This address takes WebSocket connections: connect with new WebSocket('ws://...') in a browser.");
            response.Headers["Upgrade"] = "websocket";
            response.Headers["Connection"] = "Upgrade";
            return response;
        }

        /// <summary>
        /// A request for a Socket route: a WebSocket handshake goes through the route's middleware and, once they let it
        /// through, takes the connection over; anything else is told to upgrade (426).
        /// </summary>
        private async Task<PageResult> SocketHandshakeAsync(HttpRequest request, RouteMatch found, RouteTable table, string path)
        {
            bool upgrading = request.HttpContext.WebSockets.IsWebSocketRequest;
            var (map, error) = await PageServer.ReadPageRequestAsync(request, false, Settings.UploadLimit, Settings.BodyLimit);
            if (error != null) return error;
            map[RouteRequestFields.Ip.Name] = ClientIp(request);
            PageResult result = await HandleOnBigStackAsync(map, new MatchHint(found, table, "GET", path), upgrading);
            if (!upgrading || result?.Status != 101) return result;
            result.Takeover = http => RunSocketAsync(http, result, map, found, table);
            return result;
        }

        /// <summary>A test's handshake (@connect()): the route's middleware decide, as for a browser's.</summary>
        internal PageResult Handshake(ScriptMap request, RouteMatch found, RouteTable table) =>
            HandleOnBigStackAsync(request, new MatchHint(found, table, "GET", Values.ToStr(request[RequestFields.Path.Name])), upgrading: true).GetAwaiter().GetResult();

        /// <summary>Accepts the WebSocket, runs its open function, answers each message, and runs its close function.</summary>
        private async Task RunSocketAsync(HttpContext http, PageResult handshake, ScriptMap request, RouteMatch found, RouteTable table)
        {
            // Headers and cookies the middleware put on the handshake's answer go with the 101.
            foreach (var header in handshake.Headers) http.Response.Headers[header.Key] = header.Value;
            foreach (string cookie in handshake.Cookies) http.Response.Headers.Append("Set-Cookie", cookie);
            using WebSocket webSocket = await http.WebSockets.AcceptWebSocketAsync();
            var transport = new WebSocketTransport(webSocket);
            var socket = new SocketConnection(Sockets, found.Route, found.Index, table, request, transport);
            Sockets.Add(socket);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            var message = new ArrayBufferWriter<byte>();
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, transport.GivenUp);
            try
            {
                await DispatchAsync(socket, Open, null);
                while (socket.IsOpen && webSocket.State == WebSocketState.Open)
                {
                    ValueWebSocketReceiveResult received;
                    try
                    {
                        received = await webSocket.ReceiveAsync(buffer.AsMemory(), reading.Token);
                    }
                    catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
                    {
                        break;
                    }
                    if (received.MessageType == WebSocketMessageType.Close) break;
                    if (received.MessageType == WebSocketMessageType.Binary)
                    {
                        transport.Close(1003, "This socket takes text messages.");
                        continue;
                    }
                    if (message.WrittenCount + received.Count > MaxMessageBytes)
                    {
                        transport.Close(1009, $"Messages can be at most {MaxMessageBytes / 1024} KB.");
                        continue;
                    }
                    message.Write(buffer.AsSpan(0, received.Count));
                    if (!received.EndOfMessage) continue;
                    string text;
                    try
                    {
                        text = Strict.GetString(message.WrittenSpan);
                    }
                    catch (DecoderFallbackException)
                    {
                        transport.Close(1007, "A message wasn't valid UTF-8 text.");
                        continue;
                    }
                    finally
                    {
                        message.ResetWrittenCount();
                    }
                    await DispatchAsync(socket, Message, text);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                socket.Ended();
                try
                {
                    await DispatchAsync(socket, Close, null);
                }
                finally
                {
                    transport.Close(1000, string.Empty);
                    await Task.WhenAny(transport.Writing, Task.Delay(5000));
                }
            }
        }

        private static readonly UTF8Encoding Strict = new UTF8Encoding(false, throwOnInvalidBytes: true);

        /// <summary>Answers one event of a socket, with the request's time limit (http.timeout), on a warm worker.</summary>
        internal async Task DispatchAsync(SocketConnection socket, string kind, string text)
        {
            // A socket's reads finish on the server's connection loop; the script runs off it, so other connections keep moving.
            if (!Thread.CurrentThread.IsThreadPoolThread) await Task.Yield();
            using RequestDeadline deadline = RequestDeadline.Start(Settings.Timeout, kind == Close ? CancellationToken.None : socket.Aborted.Token);
            try
            {
                await BigStacks.RunAsync(() => RunSocketEvent(socket, kind, text));
            }
            catch (Exception ex) when (deadline?.Expired == true)
            {
                Log?.WriteLine($"  error: {socket.Path} {kind}: {deadline.Message}");
                socket.Send(new ScriptMap { ["error"] = PageSite.HideErrorDetails ? PageServer.HiddenErrorMessage : deadline.Message, ["status"] = 503.0 });
                _ = ex;
            }
            catch (OperationCanceledException)
            {
                // The client went away while its message was answered.
            }
            RequestHooks.Finish(socket.Request);
        }

        /// <summary>The socket's route in a worker's table: where it was, else found again by its address (the route files may have changed).</summary>
        private static Route SocketRouteIn(Worker worker, SocketConnection socket)
        {
            IReadOnlyList<Route> routes = worker.Routes.Routes;
            if (socket.RouteIndex >= 0 && socket.RouteIndex < routes.Count && routes[socket.RouteIndex] is { Socket: not null } same
                && same.Pattern.Path == socket.Route.Pattern.Path)
                return same;
            RouteMatch match = worker.Routes.Match("GET", socket.Path);
            return match?.Route?.Socket != null ? match.Route : null;
        }

        private void RunSocketEvent(SocketConnection socket, string kind, string text)
        {
            Worker worker = null;
            bool keep = false;
            var ctx = new RequestContext(this, socket.Request);
            try
            {
                worker = TakeWorker();
                ctx.Table = worker.Routes;
                Begin(worker, ctx);
                keep = true;
                Route route = SocketRouteIn(worker, socket);
                if (route == null)
                {
                    socket.Transport.Close(1001, "This address no longer has a Socket route.");
                    return;
                }
                ctx.Route = route;
                ICallable answer = kind switch
                {
                    Open => route.Socket.Open,
                    Message => route.Socket.Message,
                    _ => route.Socket.Close,
                };
                if (answer == null) return;
                object result = CallSocketFunction(ctx, worker.Interpreter, answer, socket, kind == Message ? text : null);
                if (result != null && kind != Close) socket.Send(result);
            }
            catch (HttpAbortSignal abort)
            {
                // @abort(403, 'Admins only') in a socket's function closes it with 4403 and the message.
                int status = abort.Response.Status;
                string reason = Reason(abort.Response);
                socket.Transport.Close(status is >= 100 and < 1000 ? 4000 + status : 1008, reason);
            }
            catch (KScriptException ex) when (ErrorTypes.StatusOf(ex) is int status)
            {
                Log?.WriteLine($"  {status} {ex.Type}: {ex.Message}");
                var body = new ScriptMap { ["error"] = ex.Message, ["status"] = (double)status, ["type"] = ex.Type };
                foreach (var kv in ex.Fields) body.TryAdd(kv.Key, kv.Value);
                socket.Send(body);
            }
            catch (KScriptException ex)
            {
                keep = false;
                SocketFailure(socket, kind, ex.Location != null ? $"{ex.Location}: {ex.Message}" : ex.Message);
            }
            catch (PageException ex)
            {
                keep = false;
                SocketFailure(socket, kind, (ex.Location != null ? ex.Location + ": " : string.Empty) + ex.Message);
            }
            catch
            {
                keep = false;
                throw;
            }
            finally
            {
                if (worker != null && keep)
                {
                    worker.PageRuntime = ctx.TakePageRuntime();
                    ReturnWorker(worker);
                }
            }
        }

        /// <summary>A short close reason (at most 123 bytes) from an @abort()'s answer.</summary>
        private static string Reason(HttpResponse response)
        {
            string text = response.Body ?? string.Empty;
            if (response.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true)
            {
                try
                {
                    if (Values.ParseJson(text) is ScriptMap json && json.GetValueOrDefault("error") is string error) text = error;
                }
                catch (KScriptException) { }
            }
            if (string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('<')) text = HttpPackage.ReasonPhrase(response.Status);
            while (Encoding.UTF8.GetByteCount(text) > 123) text = text[..^1];
            return text;
        }

        /// <summary>A socket's function failed: the log says why, and the client gets an error message (the socket stays open).</summary>
        private void SocketFailure(SocketConnection socket, string kind, string message)
        {
            Log?.WriteLine($"  error: {socket.Path} {kind}: {message}");
            if (kind == Close) return;
            socket.Send(new ScriptMap { ["error"] = PageSite.HideErrorDetails ? PageServer.HiddenErrorMessage : message, ["status"] = 500.0 });
        }

        /// <summary>
        /// Calls a socket's function with what it names: socket, message, request and the route's path parameters. A
        /// typed message (fn say(socket, message: ChatLine)) is read from JSON into that type first.
        /// </summary>
        private static object CallSocketFunction(RequestContext ctx, Interpreter interpreter, ICallable fn, SocketConnection socket, string text)
        {
            var parameters = socket.Request.GetValueOrDefault(RequestFields.Params.Name) as ScriptMap ?? new ScriptMap();
            var available = new ScriptMap(StringComparer.Ordinal)
            {
                ["socket"] = socket,
                ["message"] = text,
                ["request"] = socket.Request,
            };
            foreach (var kv in parameters) available[kv.Key] = kv.Value;
            IEnumerable<string> wanted = fn switch
            {
                UserFunction user => user.Parameters.Select(p => p.Name),
                Lambda lambda => lambda.Parameters,
                _ => null,
            };
            if (wanted == null) return interpreter.Call(fn, new object[] { socket });
            ScriptMap named = wanted.Where(available.ContainsKey).ToScriptMap(n => n, n => available[n], StringComparer.Ordinal);
            if (text != null && fn is UserFunction typed && typed.Parameters.FirstOrDefault(p => p.Name == "message") is { Type: string type }
                && TypeRef.Parse(type) is { } declared && !(declared.IsSimple && declared.Name is "string" or "any"))
            {
                object value;
                try
                {
                    value = Values.ParseJson(text);
                }
                catch (KScriptException)
                {
                    value = text;
                }
                try
                {
                    named["message"] = Shapes.ConvertRequest(interpreter, value, type, "The message", typed.Closure, typed.Module);
                }
                catch (KScriptException ex) when (ex.Type == "Shape" || ex.Type == "Type" || ex.Type == "Argument")
                {
                    var body = new ScriptMap { ["error"] = ex.Message, ["status"] = 422.0 };
                    if (ex.Fields.TryGetValue("problems", out object problems)) body["problems"] = problems;
                    socket.Send(body);
                    return null;
                }
            }
            return interpreter.Call(fn, Array.Empty<object>(), named);
        }
    }
}
