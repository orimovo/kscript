using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using KScript.Http;
using KScript.Projects;
using Xunit.Abstractions;

namespace KScript.Tests;

/// <summary>
/// What one request costs <c>kscript serve</c> in memory, route by route: benchmarks/serve-budgets.json holds the bytes
/// allocated per request (by the server, its routes and the page, on every thread) when it was recorded, for the pages
/// benchmarks/web serves (a short text, a small JSON object, an HTML page of 100 items). This test serves that site
/// in production mode, sends each page <see cref="Requests"/> times on one kept-alive connection after a warm-up, and
/// fails when a request allocates more than <see cref="ByteSlack"/> times its budget plus <see cref="ByteFloor"/>,
/// as <see cref="BuiltInBudgetTests"/> does for built-ins. Only memory is checked: it is close to the same on every
/// run, where time per request on a shared runner is not.
/// <para>
/// It runs, as BuiltInBudgetTests does, in CI's "Budgets (linux)" job with <see cref="BuiltInBudgetTests.CheckVariable"/>
/// set, in a test process of its own and alone in it (every thread's allocations count). Record the budgets after
/// making a request cheaper or dearer on purpose with
/// <c>KSCRIPT_RECORD_BUDGETS=1 dotnet test KScript.Tests -c Release --filter ServeBudgetTests</c>, and commit the file.
/// </para>
/// </summary>
[Collection(nameof(ServeBudgetTests))]
public sealed class ServeBudgetTests(ITestOutputHelper output)
{
    /// <summary>How many times its recorded bytes a request may allocate: the built-ins' rule.</summary>
    public const double ByteSlack = BuiltInBudgetTests.ByteSlack;

    /// <summary>Bytes a request may allocate over its budget whatever the budget: the server's timers and log batching land on some requests.</summary>
    public const long ByteFloor = 1024;

    /// <summary>Requests measured per round, after <see cref="WarmUp"/> unmeasured ones.</summary>
    public const int Requests = 400, WarmUp = 300, Rounds = 3;

    /// <summary>The pages measured, by the name their budget goes under, as benchmarks/web serves them.</summary>
    public static readonly IReadOnlyList<(string Name, string Path)> Routes = new[]
    {
        ("text", "/hello"),
        ("json", "/api/users/42"),
        ("page", "/page"),
    };

    private static string FilePath => Path.Combine(Conventions.CliConventionTests.RepoRoot(), "benchmarks", "serve-budgets.json");

    /// <summary>The budgets in benchmarks/serve-budgets.json: bytes per request, by route name.</summary>
    internal static SortedDictionary<string, long> Load()
    {
        var budgets = new SortedDictionary<string, long>(StringComparer.Ordinal);
        if (!File.Exists(FilePath)) return budgets;
        JsonObject file = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
        foreach ((string name, JsonNode value) in file["routes"]!.AsObject())
            budgets[name] = value!["bytes"]!.GetValue<long>();
        return budgets;
    }

    private static void Save(IReadOnlyDictionary<string, long> bytes)
    {
        var routes = new JsonObject();
        foreach ((string name, string path) in Routes)
            routes[name] = new JsonObject { ["path"] = path, ["bytes"] = bytes[name] };
        var file = new JsonObject
        {
            ["about"] = "Bytes kscript serve allocated per request (on every thread) for each page of benchmarks/web, served in production mode "
                + "on one kept-alive connection. ServeBudgetTests fails CI when a request allocates over 1.25 times its bytes (plus 1 KB). "
                + "Record again with: KSCRIPT_RECORD_BUDGETS=1 dotnet test KScript.Tests -c Release --filter ServeBudgetTests",
            ["routes"] = routes,
        };
        File.WriteAllText(FilePath, file.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n");
    }

    [Fact]
    public void Every_route_measured_has_a_budget()
    {
        if (Environment.GetEnvironmentVariable(BuiltInBudgetTests.RecordVariable) == "1") return;
        SortedDictionary<string, long> budgets = Load();
        Assert.Equal(Routes.Select(r => r.Name).Order(StringComparer.Ordinal), budgets.Keys);
        Assert.All(budgets.Values, bytes => Assert.True(bytes > 0));
    }

    [Fact]
    public async Task Each_request_stays_within_its_allocation_budget()
    {
        bool record = Environment.GetEnvironmentVariable(BuiltInBudgetTests.RecordVariable) == "1";
        if (Environment.GetEnvironmentVariable(BuiltInBudgetTests.CheckVariable) != "1" && !record) return;

        Dictionary<string, (long Fewest, long Most)> measured = await MeasureAsync();
        foreach ((string name, (long fewest, long most)) in measured)
            output.WriteLine($"{name}: {fewest} to {most} bytes per request");
        if (record)
        {
            Save(measured.ToDictionary(m => m.Key, m => m.Value.Most));
            return;
        }
        SortedDictionary<string, long> budgets = Load();
        var problems = new List<string>();
        foreach ((string name, _) in Routes)
        {
            long bytes = measured[name].Fewest;
            if (bytes > budgets[name] * ByteSlack + ByteFloor)
                problems.Add($"{name}: one request allocated {bytes:N0} bytes, over its budget of {budgets[name]:N0} (it may take {ByteSlack}x plus {ByteFloor}).");
        }
        Assert.True(problems.Count == 0,
            "Requests to kscript serve allocate more than their budgets. If one is bigger on purpose, record the budgets again "
            + $"({BuiltInBudgetTests.RecordVariable}=1 dotnet test KScript.Tests -c Release --filter ServeBudgetTests) and say why in the pull request.\n"
            + string.Join("\n", problems));
    }

    /// <summary>Each route's bytes per request: the fewest and the most of <see cref="Rounds"/> rounds.</summary>
    private static async Task<Dictionary<string, (long Fewest, long Most)>> MeasureAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "kscript-serve-budget-" + Guid.NewGuid().ToString("N"));
        CopyFolder(Path.Combine(Conventions.CliConventionTests.RepoRoot(), "benchmarks", "web", "kscript"), root);
        using var stop = new CancellationTokenSource();
        var listening = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int port = TestServer.FreePort();
        Task<int> server = HttpServer.RunAsync(root, ProjectConfig.FindAndLoad(root), port, "127.0.0.1", null, stop.Token,
            started: url => listening.TrySetResult(url), production: true);
        try
        {
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            client.Connect(new IPEndPoint(IPAddress.Loopback, port));
            byte[] buffer = new byte[256 * 1024];
            var result = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
            foreach ((string name, string path) in Routes)
            {
                byte[] request = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nAccept: */*\r\n\r\n");
                // The first answer is checked: a budget measured on an error page would measure the wrong thing.
                Assert.StartsWith("HTTP/1.1 200 ", Encoding.ASCII.GetString(buffer, 0, Ask(client, request, buffer)));
                for (int i = 1; i < WarmUp; i++) Ask(client, request, buffer);
                long fewest = long.MaxValue, most = 0;
                for (int round = 0; round < Rounds; round++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    long before = GC.GetTotalAllocatedBytes(precise: true);
                    for (int i = 0; i < Requests; i++) Ask(client, request, buffer);
                    long perRequest = (GC.GetTotalAllocatedBytes(precise: true) - before) / Requests;
                    fewest = Math.Min(fewest, perRequest);
                    most = Math.Max(most, perRequest);
                }
                result[name] = (fewest, most);
            }
            return result;
        }
        finally
        {
            stop.Cancel();
            await server.WaitAsync(TimeSpan.FromSeconds(30));
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Sends one request and reads its whole answer (framed by Content-Length) into <paramref name="buffer"/>, allocating
    /// nothing itself, so what is measured is the server's. Returns the answer's length.
    /// </summary>
    private static int Ask(Socket client, byte[] request, byte[] buffer)
    {
        client.Send(request);
        int filled = 0, total = -1;
        while (total < 0 || filled < total)
        {
            int read = client.Receive(buffer, filled, buffer.Length - filled, SocketFlags.None);
            if (read == 0) throw new IOException("The server closed the connection.");
            filled += read;
            if (total >= 0) continue;
            ReadOnlySpan<byte> received = buffer.AsSpan(0, filled);
            int headEnd = received.IndexOf("\r\n\r\n"u8);
            if (headEnd < 0) continue;
            int at = received[..headEnd].IndexOf("\r\nContent-Length: "u8);
            if (at < 0) throw new InvalidDataException("The answer has no Content-Length.");
            ReadOnlySpan<byte> digits = received[(at + 18)..];
            if (!Utf8Parser.TryParse(digits[..digits.IndexOf((byte)'\r')], out int length, out _))
                throw new InvalidDataException("The answer's Content-Length isn't a number.");
            total = headEnd + 4 + length;
        }
        return filled;
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(from, file);
            // Editor and kscript folders a run left in the checkout are not the site.
            if (relative.StartsWith('.') && relative.Contains(Path.DirectorySeparatorChar)) continue;
            string target = Path.Combine(to, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}

/// <summary>ServeBudgetTests counts every thread's allocations, so nothing else in the process may run beside it.</summary>
[CollectionDefinition(nameof(ServeBudgetTests), DisableParallelization = true)]
public sealed class ServeBudgetCollection
{
}
