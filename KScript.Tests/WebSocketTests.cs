using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using KScript.Http;
using KScript.Pages;
using KScript.Projects;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KScript.Tests;

/// <summary>
/// WebSockets on kscript serve: the lean server's switch of protocol (IHttpUpgradeFeature, which ASP.NET's WebSocket
/// support sits on), and Socket routes answered over real connections, on the lean server and on Kestrel. What the
/// routes do with messages is tested in samples/chat/tests, through @connect().
/// </summary>
public sealed class WebSocketTests
{
    private static async Task<(WebApplication App, int Port)> Lean(RequestDelegate handler)
    {
        int port = TestServer.FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServer>(new LeanServer("127.0.0.1", port));
        WebApplication app = builder.Build();
        app.UseWebSockets();
        app.Run(handler);
        await app.StartAsync();
        return (app, port);
    }

    /// <summary>Echoes each text message back, upper-cased, until the client closes.</summary>
    private static async Task Echo(HttpContext http)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = 400;
            await http.Response.WriteAsync("upgradable: " + http.Features.Get<IHttpUpgradeFeature>()?.IsUpgradableRequest);
            return;
        }
        using WebSocket socket = await http.WebSockets.AcceptWebSocketAsync();
        byte[] buffer = new byte[1024];
        var message = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult got = await socket.ReceiveAsync(buffer, CancellationToken.None);
            if (got.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                return;
            }
            message.Write(buffer, 0, got.Count);
            if (!got.EndOfMessage) continue;
            byte[] reply = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(message.ToArray()).ToUpperInvariant());
            message.SetLength(0);
            await socket.SendAsync(reply, WebSocketMessageType.Text, true, CancellationToken.None);
        }
    }

    private static async Task<string> Receive(ClientWebSocket socket)
    {
        byte[] buffer = new byte[64 * 1024];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var text = new StringBuilder();
        WebSocketReceiveResult got;
        do
        {
            got = await socket.ReceiveAsync(buffer, timeout.Token);
            if (got.MessageType == WebSocketMessageType.Close) return null;
            text.Append(Encoding.UTF8.GetString(buffer, 0, got.Count));
        }
        while (!got.EndOfMessage);
        return text.ToString();
    }

    private static Task Send(ClientWebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    [Fact]
    public async Task The_lean_server_switches_a_connection_to_a_WebSocket()
    {
        var (app, port) = await Lean(Echo);
        try
        {
            using var client = new ClientWebSocket();
            await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/echo"), CancellationToken.None);
            await Send(client, "hello");
            Assert.Equal("HELLO", await Receive(client));
            // Messages bigger than the server's read buffer arrive whole.
            string big = new string('a', 20_000);
            await Send(client, big);
            Assert.Equal(big.ToUpperInvariant(), await Receive(client));
            await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            Assert.Equal("bye", client.CloseStatusDescription);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_WebSocket_works_over_https_too()
    {
        // wss://: the switch of protocol keeps reading and writing through TLS.
        string folder = Directory.CreateTempSubdirectory("kscript-wss-").FullName;
        using HttpsCertificates certificates = HttpsCertificates.ForDevelopment(folder);
        int plain = TestServer.FreePort(), secure = TestServer.FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServer>(new LeanServer("127.0.0.1", plain, new ServeHttps(secure, certificates)));
        WebApplication app = builder.Build();
        app.UseWebSockets();
        app.Run(Echo);
        await app.StartAsync();
        try
        {
            using var client = new ClientWebSocket();
            client.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            await client.ConnectAsync(new Uri($"wss://127.0.0.1:{secure}/echo"), CancellationToken.None);
            await Send(client, "hello");
            Assert.Equal("HELLO", await Receive(client));
            string big = new string('a', 20_000);
            await Send(client, big);
            Assert.Equal(big.ToUpperInvariant(), await Receive(client));
            await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            Assert.Equal("bye", client.CloseStatusDescription);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_frame_sent_with_the_handshake_is_read_after_the_switch()
    {
        var (app, port) = await Lean(Echo);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", port);
            NetworkStream stream = tcp.GetStream();
            // The handshake and a masked text frame ("hi") in one write: the frame is already read when the switch happens.
            byte[] head = Encoding.ASCII.GetBytes("GET /echo HTTP/1.1\r\nHost: x\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n"
                + "Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
            byte[] mask = { 1, 2, 3, 4 };
            byte[] frame = { 0x81, 0x82, mask[0], mask[1], mask[2], mask[3], (byte)('h' ^ mask[0]), (byte)('i' ^ mask[1]) };
            await stream.WriteAsync(head.Concat(frame).ToArray());
            byte[] buffer = new byte[1024];
            var received = new MemoryStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!Encoding.ASCII.GetString(received.ToArray()).Contains("HI"))
            {
                int read = await stream.ReadAsync(buffer, timeout.Token);
                Assert.True(read > 0, "The connection closed before the echo: " + Encoding.ASCII.GetString(received.ToArray()));
                received.Write(buffer, 0, read);
            }
            string answer = Encoding.ASCII.GetString(received.ToArray());
            Assert.StartsWith("HTTP/1.1 101 Switching Protocols\r\n", answer);
            Assert.Contains("Connection: Upgrade\r\n", answer);
            Assert.Contains("Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n", answer);
            Assert.DoesNotContain("Content-Length", answer);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("POST /echo HTTP/1.1\r\nHost: x\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nContent-Length: 0\r\n\r\n")]
    [InlineData("GET /echo HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\n\r\n")]
    [InlineData("GET /echo HTTP/1.1\r\nHost: x\r\nConnection: keep-alive, Upgrade\r\n\r\n")]
    public async Task Only_a_GET_with_Connection_Upgrade_and_an_Upgrade_header_can_switch(string request)
    {
        var (app, port) = await Lean(Echo);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", port);
            NetworkStream stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
            byte[] buffer = new byte[4096];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string answer = string.Empty;
            while (!answer.Contains("upgradable: ", StringComparison.Ordinal))
            {
                int read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0) break;
                answer += Encoding.ASCII.GetString(buffer, 0, read);
            }
            Assert.StartsWith("HTTP/1.1 400 Bad Request\r\n", answer);
            Assert.Contains("upgradable: False", answer);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private static string ChatProject()
    {
        string root = Path.Combine(Path.GetTempPath(), "kscript-websockets", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "controllers"));
        File.WriteAllText(Path.Combine(root, "kscript.json"), "{ \"name\": \"sockets\" }");
        File.WriteAllText(Path.Combine(root, "routes.kscript"), """
            import KScript.Http
            import "controllers/chat.kscript" as chat

            fn members(request: map, next: fn) {
              if $request.query.code != 'kscript' => @abort(401, message: 'Members only.')
              return $next($request)
            }

            Routes {
              Socket(path: /chat/{room}, open: @chat.join, message: @chat.say, close: @chat.leave)
              Socket(path: /members, message: @chat.echo, middleware: members)
            }
            """);
        File.WriteAllText(Path.Combine(root, "controllers", "chat.kscript"), """
            import KScript.Http

            fn join(socket, room: string) {
              $socket->join($room)
              return { room: $room }
            }

            fn say(socket, room: string, message: string) {
              if $message == 'bye' => return $socket->close(code: 4001, reason: 'Goodbye')
              if $message == 'boom' => return @nope()
              @broadcast({ text: $message }, to: $room, except: $socket)
            }

            fn leave(socket, room: string) {
              @broadcast({ left: $socket.id }, to: $room)
            }

            fn echo(message: string) => $message
            """);
        return root;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Socket_routes_answer_real_WebSockets(bool kestrel)
    {
        string root = ChatProject();
        PageServer.UseKestrel = kestrel;
        using var stop = new CancellationTokenSource();
        var listening = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> server = HttpServer.RunAsync(root, ProjectConfig.FindAndLoad(root), TestServer.FreePort(), "127.0.0.1", null, stop.Token,
            started: url => listening.SetResult(url));
        try
        {
            string url = await listening.Task.WaitAsync(TimeSpan.FromSeconds(20));
            string ws = "ws" + url[4..];

            // A plain request for a Socket route is told to upgrade.
            using var http = new HttpClient { BaseAddress = new Uri(url) };
            using HttpResponseMessage plain = await http.GetAsync("/chat/lobby");
            Assert.Equal((HttpStatusCode)426, plain.StatusCode);

            using var ada = new ClientWebSocket();
            using var bob = new ClientWebSocket();
            await ada.ConnectAsync(new Uri(ws + "/chat/lobby"), CancellationToken.None);
            Assert.Equal("{\"room\":\"lobby\"}", await Receive(ada));
            await bob.ConnectAsync(new Uri(ws + "/chat/lobby"), CancellationToken.None);
            Assert.Equal("{\"room\":\"lobby\"}", await Receive(bob));

            await Send(ada, "hello");
            Assert.Equal("{\"text\":\"hello\"}", await Receive(bob));

            // An error in a function answers that client and keeps the socket open.
            await Send(ada, "boom");
            Assert.Contains("\"status\":500", await Receive(ada));
            await Send(bob, "still here");
            Assert.Equal("{\"text\":\"still here\"}", await Receive(ada));

            // ->close() closes from the server with its code and reason, and close: tells the room.
            await Send(bob, "bye");
            Assert.Null(await Receive(bob));
            Assert.Equal((WebSocketCloseStatus)4001, bob.CloseStatus);
            // A browser answers the close, as this does.
            await bob.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            Assert.Equal("Goodbye", bob.CloseStatusDescription);
            Assert.Contains("\"left\"", await Receive(ada));

            // Middleware run on the handshake: a refusal keeps the socket from opening.
            using var stranger = new ClientWebSocket();
            stranger.Options.CollectHttpResponseDetails = true;
            await Assert.ThrowsAsync<WebSocketException>(() => stranger.ConnectAsync(new Uri(ws + "/members"), CancellationToken.None));
            Assert.Equal(HttpStatusCode.Unauthorized, stranger.HttpStatusCode);
            using var member = new ClientWebSocket();
            await member.ConnectAsync(new Uri(ws + "/members?code=kscript"), CancellationToken.None);
            await Send(member, "ping");
            Assert.Equal("ping", await Receive(member));

            await ada.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            await member.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
        finally
        {
            PageServer.UseKestrel = false;
            stop.Cancel();
            await server.WaitAsync(TimeSpan.FromSeconds(20));
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
