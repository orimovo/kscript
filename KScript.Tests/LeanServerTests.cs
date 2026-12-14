using System.Net.Sockets;
using System.Text;
using KScript.Pages;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KScript.Tests;

/// <summary>
/// kscript serve's own HTTP/1.1 server (LeanServer): requests read straight off the socket, as RFC 9112 says, with
/// the checks that keep a request from being misread (smuggling, folded headers, oversized heads), and responses
/// framed so the client can tell where each ends.
/// </summary>
public sealed class LeanServerTests
{
    /// <summary>Serves <paramref name="handler"/> on a free port and answers the raw requests given.</summary>
    private static async Task<string> Exchange(RequestDelegate handler, params string[] sends)
    {
        int port = TestServer.FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServer>(new LeanServer("127.0.0.1", port));
        WebApplication app = builder.Build();
        app.Run(handler);
        await app.StartAsync();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", port);
            NetworkStream stream = client.GetStream();
            foreach (string send in sends)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(send));
                await Task.Delay(30);
            }
            client.Client.Shutdown(SocketShutdown.Send);
            var received = new MemoryStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await stream.CopyToAsync(received, timeout.Token);
            return Encoding.UTF8.GetString(received.ToArray());
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    /// <summary>Serves <paramref name="handler"/> on a free port, with the server set up by <paramref name="setUp"/>, until disposed.</summary>
    private sealed class Running : IAsyncDisposable
    {
        private readonly WebApplication app;
        public readonly int Port;

        private Running(WebApplication app, int port)
        {
            this.app = app;
            Port = port;
        }

        public static async Task<Running> Start(RequestDelegate handler, Action<LeanServer> setUp = null)
        {
            int port = TestServer.FreePort();
            var server = new LeanServer("127.0.0.1", port);
            setUp?.Invoke(server);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<IServer>(server);
            WebApplication app = builder.Build();
            app.Run(handler);
            await app.StartAsync();
            return new Running(app, port);
        }

        public async Task<TcpClient> Connect()
        {
            var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", Port);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    /// <summary>Sends one request on <paramref name="client"/> and reads until its (short, Content-Length) answer has come.</summary>
    private static async Task<string> Ask(TcpClient client, string path, TimeSpan within, string extraHeaders = "")
    {
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: x\r\n{extraHeaders}\r\n"));
        using var timeout = new CancellationTokenSource(within);
        var text = new StringBuilder();
        var buffer = new byte[4096];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, timeout.Token);
            if (read == 0) return text.ToString();
            text.Append(Encoding.ASCII.GetString(buffer, 0, read));
            string so = text.ToString();
            int head = so.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (head < 0) continue;
            int at = so.IndexOf("Content-Length: ", StringComparison.Ordinal);
            int length = int.Parse(so[(at + 16)..so.IndexOf('\r', at)]);
            if (so.Length - head - 4 >= length) return so;
        }
    }

    [Fact]
    public async Task A_request_holding_its_loop_doesnt_hold_up_the_other_connections_on_it()
    {
        // One request that keeps its thread (here it sleeps) must not stop the other connections answered on the same
        // event loop: a helper takes the loop's events meanwhile. One connection more than there are loops shares one.
        using var release = new ManualResetEventSlim();
        await using Running server = await Running.Start(http =>
        {
            if (http.Request.Path == "/hold") release.Wait(TimeSpan.FromSeconds(10));
            return Hello(http);
        });
        var clients = new List<TcpClient>();
        try
        {
            for (int i = 0; i <= Environment.ProcessorCount; i++)
            {
                TcpClient client = await server.Connect();
                clients.Add(client);
                Assert.Contains("Hello /warm", await Ask(client, "/warm", TimeSpan.FromSeconds(10)));
            }
            Task<string> held = Ask(clients[0], "/hold", TimeSpan.FromSeconds(20));
            await Task.Delay(100);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            foreach (TcpClient other in clients.Skip(1))
                Assert.Contains("Hello /other", await Ask(other, "/other", TimeSpan.FromSeconds(5)));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"the others took {watch.Elapsed}");
            Assert.False(held.IsCompleted);
            release.Set();
            Assert.Contains("Hello /hold", await held);
        }
        finally
        {
            release.Set();
            foreach (TcpClient client in clients) client.Dispose();
        }
    }

    [Fact]
    public async Task Read_ahead_follows_a_grown_buffer_and_cancels_only_the_current_request()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = TimeSpan.FromSeconds(10);
        CancellationToken previous = default;
        await using Running server = await Running.Start(async http =>
        {
            if (http.Request.Path != "/wait")
            {
                previous = http.RequestAborted;
                await Hello(http);
                return;
            }
            using var registration = http.RequestAborted.Register(() => gone.TrySetResult());
            waiting.TrySetResult();
            await gone.Task.WaitAsync(limit);
        });
        using TcpClient client = await server.Connect();
        Assert.EndsWith("Hello /first", await Ask(client, "/first", limit));
        string large = "X-Padding: " + new string('a', 9000) + "\r\n";
        Assert.EndsWith("Hello /large", await Ask(client, "/large", limit, large));
        for (int i = 0; i < 32; i++)
            Assert.EndsWith("Hello /" + i, await Ask(client, "/" + i, limit));
        await client.GetStream().WriteAsync("GET /wait HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
        await waiting.Task.WaitAsync(limit);
        client.Dispose();
        await gone.Task.WaitAsync(limit);
        Assert.False(previous.IsCancellationRequested);
    }

    [Fact]
    public async Task A_slow_reader_receives_the_whole_body_and_does_not_delay_other_clients()
    {
        byte[] body = new byte[6 * 1024 * 1024];
        new Random(42).NextBytes(body);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Running server = await Running.Start(async http =>
        {
            if (http.Request.Path != "/big") { await Hello(http); return; }
            http.Response.ContentLength = body.Length;
            started.TrySetResult();
            await http.Response.Body.WriteAsync(body);
        });
        using TcpClient slow = await server.Connect();
        slow.ReceiveBufferSize = 128 * 1024;
        var limit = TimeSpan.FromSeconds(10);
        Assert.EndsWith("Hello /first", await Ask(slow, "/first", limit));
        NetworkStream stream = slow.GetStream();
        await stream.WriteAsync("GET /big HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
        await started.Task.WaitAsync(limit);
        using TcpClient other = await server.Connect();
        Assert.EndsWith("Hello /other", await Ask(other, "/other", limit));
        using var timeout = new CancellationTokenSource(limit);
        byte[] received = new byte[body.Length + 4096];
        int used = 0, end;
        while ((end = received.AsSpan(0, used).IndexOf("\r\n\r\n"u8)) < 0)
        {
            int count = await stream.ReadAsync(received.AsMemory(used, 4096 - used), timeout.Token);
            Assert.True(count > 0);
            used += count;
        }
        await stream.ReadExactlyAsync(received.AsMemory(used, end + 4 + body.Length - used), timeout.Token);
        Assert.True(received.AsSpan(end + 4, body.Length).SequenceEqual(body));
        Assert.EndsWith("Hello /last", await Ask(slow, "/last", limit));
    }

    [Fact]
    public async Task A_client_that_stops_reading_is_closed_after_the_send_timeout()
    {
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Running server = await Running.Start(async http =>
        {
            byte[] piece = new byte[64 * 1024];
            try
            {
                // Far more than the socket buffers hold, to a client that reads none of it.
                for (int i = 0; i < 1024; i++) await http.Response.Body.WriteAsync(piece);
                failed.TrySetResult(null);
            }
            catch (Exception ex) { failed.TrySetResult(ex); throw; }
        }, s => s.SendTimeout = TimeSpan.FromSeconds(1));
        using TcpClient client = await server.Connect();
        client.ReceiveBufferSize = 4096;
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET /big HTTP/1.1\r\nHost: x\r\n\r\n"));
        Task done = await Task.WhenAny(failed.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.Same(failed.Task, done);
        Assert.NotNull(await failed.Task);
    }

    [Fact]
    public async Task Connections_past_the_most_allowed_are_closed_as_they_come()
    {
        await using Running server = await Running.Start(Hello, s => s.MaxConnections = 2);
        using TcpClient one = await server.Connect(), two = await server.Connect();
        Assert.Contains("Hello /one", await Ask(one, "/one", TimeSpan.FromSeconds(5)));
        Assert.Contains("Hello /two", await Ask(two, "/two", TimeSpan.FromSeconds(5)));
        using (TcpClient three = await server.Connect())
        {
            string answer;
            try { answer = await Ask(three, "/three", TimeSpan.FromSeconds(5)); }
            catch (IOException) { answer = string.Empty; }
            Assert.DoesNotContain("Hello", answer);
        }
        // Once one closes, a new connection is let in again.
        one.Dispose();
        await Task.Delay(300);
        using TcpClient four = await server.Connect();
        Assert.Contains("Hello /four", await Ask(four, "/four", TimeSpan.FromSeconds(5)));
    }

    private static Task Hello(HttpContext http)
    {
        string text = "Hello " + http.Request.Path.Value + http.Request.QueryString.Value;
        http.Response.ContentLength = Encoding.UTF8.GetByteCount(text);
        return http.Response.WriteAsync(text);
    }

    private static int Count(string text, string part) => (text.Length - text.Replace(part, string.Empty).Length) / part.Length;

    [Fact]
    public async Task A_kept_alive_connection_answers_one_request_after_another()
    {
        string answer = await Exchange(Hello,
            "GET /one HTTP/1.1\r\nHost: x\r\n\r\n",
            "GET /two?page=2 HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.Equal(2, Count(answer, "HTTP/1.1 200 OK\r\n"));
        Assert.Contains("Content-Length: 10\r\n\r\nHello /one", answer);
        Assert.Contains("Hello /two?page=2", answer);
        Assert.Contains("Date: ", answer);
        Assert.Contains("Connection: close\r\n", answer);
    }

    [Fact]
    public async Task Stopping_closes_a_kept_alive_connection_waiting_for_its_next_request()
    {
        int port = TestServer.FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServer>(new LeanServer("127.0.0.1", port));
        WebApplication app = builder.Build();
        app.Run(Hello);
        await app.StartAsync();
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes("GET /one HTTP/1.1\r\nHost: x\r\n\r\n"));
        var buffer = new byte[1024];
        Assert.True(await stream.ReadAsync(buffer) > 0);

        // The connection is idle, kept alive for a next request that never comes: stopping mustn't wait for it.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await app.StopAsync();
        await app.DisposeAsync();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Stopping took {watch.Elapsed}.");
    }

    [Fact]
    public async Task Many_connections_at_once_each_get_all_their_answers_including_large_ones()
    {
        int port = TestServer.FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServer>(new LeanServer("127.0.0.1", port));
        WebApplication app = builder.Build();
        // Every fifth answer is 2 MB: more than a socket's buffer, so sending it waits for the client to read.
        app.Run(http =>
        {
            int size = http.Request.Path.Value.EndsWith("/big") ? 2 * 1024 * 1024 : 5;
            http.Response.ContentLength = size;
            return http.Response.Body.WriteAsync(new byte[size]).AsTask();
        });
        await app.StartAsync();
        try
        {
            using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 40 };
            using var http = new HttpClient(handler);
            var clients = Enumerable.Range(0, 40).Select(async client =>
            {
                long total = 0;
                for (int i = 0; i < 15; i++)
                    total += (await http.GetByteArrayAsync($"http://127.0.0.1:{port}/{client}/{i}/{(i % 5 == 4 ? "big" : "small")}")).Length;
                return total;
            });
            long[] totals = await Task.WhenAll(clients);
            Assert.All(totals, total => Assert.Equal(3L * 2 * 1024 * 1024 + 12 * 5, total));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Pipelined_requests_are_answered_in_order()
    {
        string answer = await Exchange(Hello,
            "GET /a HTTP/1.1\r\nHost: x\r\n\r\nGET /b HTTP/1.1\r\nHost: x\r\n\r\nGET /c HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        int a = answer.IndexOf("Hello /a"), b = answer.IndexOf("Hello /b"), c = answer.IndexOf("Hello /c");
        Assert.True(a >= 0 && a < b && b < c, answer);
    }

    private static async Task Echo(HttpContext http)
    {
        using var reader = new StreamReader(http.Request.Body);
        string text = "got " + await reader.ReadToEndAsync();
        http.Response.ContentLength = Encoding.UTF8.GetByteCount(text);
        await http.Response.WriteAsync(text);
    }

    [Fact]
    public async Task A_body_with_a_length_is_read_and_the_next_request_follows()
    {
        string answer = await Exchange(Echo,
            "POST /in HTTP/1.1\r\nHost: x\r\nContent-Length: 11\r\n\r\nhello world",
            "POST /in HTTP/1.1\r\nHost: x\r\nContent-Length: 3\r\nConnection: close\r\n\r\nabc");
        Assert.Contains("got hello world", answer);
        Assert.Contains("got abc", answer);
    }

    [Fact]
    public async Task A_chunked_body_is_put_back_together()
    {
        string answer = await Exchange(Echo,
            "POST /in HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n5\r\nhello\r\n6;note=x\r\n world\r\n0\r\nTrailer: y\r\n\r\n");
        Assert.Contains("got hello world", answer);
    }

    [Fact]
    public async Task A_post_with_no_length_and_not_chunked_has_no_body_and_what_follows_is_the_next_request()
    {
        // RFC 9112 6.3: no Content-Length and no Transfer-Encoding means no body. Reading the bytes after the head as
        // chunks would hide a request inside the first one from a proxy that frames it by the RFC.
        string answer = await Exchange(Echo,
            "POST /in HTTP/1.1\r\nHost: x\r\n\r\n5\r\na=bcd\r\n0\r\n\r\nGET /after HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        // The first request's body is empty ("got " and nothing), and the bytes after its head are read as the next
        // request: "5" isn't one, so it is refused.
        Assert.StartsWith("HTTP/1.1 200 OK", answer);
        Assert.Contains("\r\n\r\ngot HTTP/1.1 400 ", answer);
        Assert.DoesNotContain("a=bcd", answer);
    }

    [Theory]
    [InlineData("1;a\nb\r\nX\r\n0\r\n\r\n")]
    [InlineData("1;a\rb\r\nX\r\n0\r\n\r\n")]
    [InlineData("1\r\nX\r\n0\r\nBad: a\nb\r\n\r\n")]
    public async Task A_chunk_line_or_trailer_with_a_bare_line_break_is_refused(string body)
    {
        string answer = await Exchange(Echo, "POST /in HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" + body);
        Assert.StartsWith("HTTP/1.1 400 ", answer);
    }

    [Fact]
    public async Task Trailers_past_8_kb_are_refused()
    {
        var trailers = new StringBuilder();
        for (int i = 0; i < 200; i++) trailers.Append("X-T").Append(i).Append(": ").Append('a', 60).Append("\r\n");
        string answer = await Exchange(Echo,
            "POST /in HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n1\r\nX\r\n0\r\n" + trailers + "\r\n");
        Assert.StartsWith("HTTP/1.1 400 ", answer);
    }

    [Fact]
    public async Task A_chunk_line_may_have_tabs_and_spaces_around_its_extension()
    {
        string answer = await Exchange(Echo,
            "POST /in HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n5 \t;\tnote=x\r\nhello\r\n0\r\nTrailer: a\tb\r\n\r\n");
        Assert.Contains("got hello", answer);
    }

    [Fact]
    public async Task A_client_that_expects_100_continue_is_told_to_send_the_body()
    {
        string answer = await Exchange(Echo,
            "POST /in HTTP/1.1\r\nHost: x\r\nContent-Length: 2\r\nExpect: 100-continue\r\nConnection: close\r\n\r\n", "ok");
        Assert.StartsWith("HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK", answer);
        Assert.Contains("got ok", answer);
    }

    [Fact]
    public async Task A_body_nobody_reads_is_skipped_so_the_next_request_is_read_right()
    {
        string answer = await Exchange(Hello,
            "POST /first HTTP/1.1\r\nHost: x\r\nContent-Length: 33\r\n\r\nGET /smuggled HTTP/1.1\r\nHost: x\r\n",
            "GET /second HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.Contains("Hello /first", answer);
        Assert.Contains("Hello /second", answer);
        Assert.DoesNotContain("smuggled", answer);
    }

    [Fact]
    public async Task A_response_flushed_before_its_end_is_sent_in_chunks()
    {
        string answer = await Exchange(async http =>
        {
            await http.Response.WriteAsync("first ");
            await http.Response.Body.FlushAsync();
            await http.Response.WriteAsync("second");
        }, "GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.Contains("Transfer-Encoding: chunked\r\n", answer);
        Assert.Contains("\r\n\r\n6\r\nfirst \r\n6\r\nsecond\r\n0\r\n\r\n", answer);
    }

    [Fact]
    public async Task A_head_request_gets_the_length_and_no_body()
    {
        string answer = await Exchange(Hello, "HEAD /page HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", answer);
        Assert.EndsWith("\r\n\r\n", answer);
        Assert.DoesNotContain("Hello", answer);
    }

    [Theory]
    [InlineData(204)]
    [InlineData(304)]
    public async Task Statuses_without_a_body_send_none(int status)
    {
        string answer = await Exchange(async http =>
        {
            http.Response.StatusCode = status;
            await http.Response.WriteAsync("ignored");
        }, "GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.StartsWith($"HTTP/1.1 {status} ", answer);
        Assert.DoesNotContain("ignored", answer);
        Assert.DoesNotContain("Content-Length", answer);
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\r\n\r\n", "400")]
    [InlineData("GET / HTTP/1.1\r\nHost: x\r\nX-Folded: a\r\n b\r\n\r\n", "400")]
    [InlineData("POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 3\r\nTransfer-Encoding: chunked\r\n\r\n", "400")]
    [InlineData("POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 3\r\nContent-Length: 4\r\n\r\n", "400")]
    [InlineData("POST / HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: gzip\r\n\r\n", "400")]
    [InlineData("GET / HTTP/1.1\r\nHost: x\r\nBad Name: y\r\n\r\n", "400")]
    [InlineData("GET / HTTP/2.0\r\nHost: x\r\n\r\n", "505")]
    [InlineData("GET nopath HTTP/1.1\r\nHost: x\r\n\r\n", "400")]
    [InlineData("G(T / HTTP/1.1\r\nHost: x\r\n\r\n", "400")]
    public async Task Requests_that_could_be_misread_are_refused_and_the_connection_closed(string request, string status)
    {
        string answer = await Exchange(Hello, request + "GET /after HTTP/1.1\r\nHost: x\r\n\r\n");
        Assert.StartsWith($"HTTP/1.1 {status} ", answer);
        Assert.Contains("Connection: close", answer);
        Assert.DoesNotContain("Hello", answer);
    }

    [Theory]
    [InlineData("evil.example/path")]
    [InlineData("user@evil.example")]
    [InlineData("a b")]
    [InlineData("evil.example?x")]
    [InlineData("evil.example#x")]
    [InlineData("caf\u00e9.example")]
    public async Task A_host_header_a_url_couldnt_hold_is_refused(string host)
    {
        string answer = await Exchange(Hello, $"GET / HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400 ", answer);
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("example.com:8080")]
    [InlineData("127.0.0.1:80")]
    [InlineData("[::1]:8080")]
    [InlineData("")]
    public async Task A_host_header_a_url_can_hold_is_answered(string host)
    {
        string answer = await Exchange(Hello, $"GET /x HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n");
        Assert.Contains("Hello /x", answer);
    }

    [Theory]
    [InlineData("/a%00b")]
    [InlineData("/files/%ff%fe")]
    public async Task A_path_with_a_nul_or_that_isnt_utf8_once_decoded_is_refused(string path)
    {
        string answer = await Exchange(Hello, $"GET {path} HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400 ", answer);
    }

    [Fact]
    public async Task Headers_past_32_kb_are_refused()
    {
        string answer = await Exchange(Hello, "GET / HTTP/1.1\r\nHost: x\r\nX-Big: " + new string('a', 40 * 1024) + "\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 431 ", answer);
    }

    [Fact]
    public async Task A_refused_request_still_sending_gets_its_answer()
    {
        // The server answers 431 while most of this is still on its way: closing with those bytes unread would reset
        // the connection and the client would lose the answer (always on Windows), so the server reads them first.
        string answer = await Exchange(Hello, "GET / HTTP/1.1\r\nHost: x\r\nX-Big: " + new string('a', 512 * 1024) + "\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 431 ", answer);
    }

    [Theory]
    [InlineData("/a/./b/../c", "/a/c")]
    [InlineData("/../../etc/passwd", "/etc/passwd")]
    [InlineData("/%2e%2e/secret", "/secret")]
    [InlineData("/a%20b", "/a b")]
    [InlineData("/a%2Fb", "/a%2Fb")]
    [InlineData("/caf%C3%A9", "/café")]
    [InlineData("http://example.com/abs?q=1", "/abs?q=1")]
    public async Task Paths_are_decoded_and_never_climb_above_the_root(string target, string seen)
    {
        string answer = await Exchange(Hello, $"GET {target} HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.EndsWith("Hello " + seen, answer);
    }

    [Fact]
    public async Task Http_1_0_closes_after_the_response_unless_kept_alive()
    {
        string answer = await Exchange(Hello, "GET /old HTTP/1.0\r\n\r\nGET /never HTTP/1.0\r\n\r\n");
        Assert.Contains("Hello /old", answer);
        Assert.DoesNotContain("never", answer);

        string kept = await Exchange(Hello, "GET /a HTTP/1.0\r\nConnection: keep-alive\r\n\r\n", "GET /b HTTP/1.0\r\n\r\n");
        Assert.Contains("Connection: keep-alive", kept);
        Assert.Contains("Hello /b", kept);
    }

    [Fact]
    public async Task A_failure_before_the_response_starts_is_an_empty_500()
    {
        string answer = await Exchange(_ => throw new InvalidOperationException("boom"),
            "GET / HTTP/1.1\r\nHost: x\r\n\r\nGET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.Equal(2, Count(answer, "HTTP/1.1 500 Internal Server Error\r\n"));
        Assert.Contains("Content-Length: 0", answer);
        Assert.DoesNotContain("boom", answer);
    }

    [Fact]
    public async Task A_body_over_the_limit_is_413()
    {
        string answer = await Exchange(async http =>
        {
            http.Features.Get<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize = 4;
            await Echo(http);
        }, "POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 10\r\n\r\n0123456789");
        Assert.StartsWith("HTTP/1.1 413 ", answer);
    }

    [Fact]
    public async Task A_file_is_sent_with_its_length()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "file contents");
            string answer = await Exchange(http => http.Response.SendFileAsync(file), "GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
            Assert.Contains("Content-Length: 13\r\n", answer);
            Assert.EndsWith("\r\n\r\nfile contents", answer);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_client_that_leaves_stops_its_request()
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int port = TestServer.FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServer>(new LeanServer("127.0.0.1", port));
        WebApplication app = builder.Build();
        app.Run(async http =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(10), http.RequestAborted); }
            catch (OperationCanceledException) { cancelled.TrySetResult(true); }
        });
        await app.StartAsync();
        try
        {
            using (var client = new TcpClient())
            {
                await client.ConnectAsync("127.0.0.1", port);
                await client.GetStream().WriteAsync("GET / HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
                await Task.Delay(100);
            }
            Assert.True(await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Header_values_a_response_can_not_carry_are_refused()
    {
        string answer = await Exchange(http =>
        {
            http.Response.Headers["X-Bad"] = "line\r\nInjected: yes";
            return http.Response.WriteAsync("x");
        }, "GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.DoesNotContain("Injected: yes", answer);
    }
}
