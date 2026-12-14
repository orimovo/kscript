using System.Text;
using KScript.Auth;
using KScript.Http;
using KScript.Pages;
using KScript.Runtime;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace KScript.Tests;

public sealed class RequestDispatchTests
{
    private sealed class Capture : IHttpApplication<DefaultHttpContext>
    {
        internal readonly List<ScriptMap> Requests = [];
        public DefaultHttpContext CreateContext(IFeatureCollection features) => new(features);
        public async Task ProcessRequestAsync(DefaultHttpContext context)
        {
            var (request, error) = await PageServer.ReadRouteRequestAsync(context.Request, false);
            Assert.Null(error);
            Requests.Add(request);
        }
        public void DisposeContext(DefaultHttpContext context, Exception exception) => Assert.Null(exception);
    }

    [Fact]
    public async Task PipelinedHeadersStayDeferredAndIsolatedUntilEdited()
    {
        using var site = new TempSite();
        var app = AuthApp.ForFolder(site.Root);
        var capture = new Capture();
        await LeanServer.AnswerInMemoryAsync(capture, Encoding.ASCII.GetBytes(
            "GET /one HTTP/1.1\r\nHost: test\r\naUtHoRiZaTiOn: bearer  first\r\nConnection: keep-alive, other\r\n\r\n" +
            "GET /a/../two?q=1 HTTP/1.1\r\nHost: test\r\nAuthorization: Bearer second\r\n\r\n" +
            "GET http://test/three HTTP/1.1\r\nHost: test\r\nConnection: close\r\n\r\n"));
        Assert.Equal(new[] { "/one", "/two", "/three" }, capture.Requests.Select(r => (string)r["path"]));
        var first = capture.Requests[0];
        var auth = AuthRequest.For(first, app);
        Assert.Equal("first", auth.BearerToken);
        Assert.Equal("bearer  first", BuiltInMiddleware.Header(first, "authorization"));
        Assert.IsAssignableFrom<ScriptMap.DeferredMap>(first.MemberReceiver("headers"));
        Assert.Equal("second", AuthRequest.For(capture.Requests[1], app).BearerToken);
        Assert.Null(AuthRequest.For(capture.Requests[2], app).BearerToken);
        ((ScriptMap)first["headers"])["authorization"] = "Bearer changed";
        Assert.Equal("changed", auth.BearerToken);
        Assert.Equal("Bearer changed", BuiltInMiddleware.Header(first, "authorization"));
    }

    [Fact]
    public async Task LongHeaderChecksEveryControlByte()
    {
        for (int i = 0; i <= 32; i++)
        {
            char value = i == 32 ? (char)127 : (char)i;
            var capture = new Capture();
            var response = await LeanServer.AnswerInMemoryAsync(capture, Encoding.ASCII.GetBytes(
                "GET / HTTP/1.1\r\nHost: test\r\nAuthorization: Bearer " + new string('x', 257) + value + "y\r\n\r\n"));
            Assert.StartsWith(value == '\t' ? "HTTP/1.1 200" : "HTTP/1.1 400", Encoding.ASCII.GetString(response));
        }
    }

    [Fact]
    public async Task PooledDispatchReleasesSlotsAndPublicTaskCanBeAwaitedTwice()
    {
        using var site = new TempSite(("routes.kscript", """
            import KScript.Http
            Routes {
              Get(path: "/echo/{id}") { return $id }
            }
            """));
        var app = new HttpApp(site.Root);
        int capacity = app.WorkerSlots.CurrentCount;
        for (int i = 0; i < capacity; i++) await app.WorkerSlots.WaitAsync();
        for (int i = 0; i < 12; i++)
        {
            var request = new DefaultHttpContext().Request;
            request.Method = "GET";
            request.Path = "/echo/" + i;
            var pending = app.HandleAsync(request);
            app.WorkerSlots.Release();
            Assert.Equal(i.ToString(), (await pending).Body);
            Assert.Same(await pending, await pending);
            Assert.True(await app.WorkerSlots.WaitAsync(1000));
        }
        for (int i = 0; i < capacity; i++) app.WorkerSlots.Release();
        Assert.Equal(capacity, app.WorkerSlots.CurrentCount);
    }
}
