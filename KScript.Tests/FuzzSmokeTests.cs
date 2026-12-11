using System.Diagnostics;

using KScript.Fuzz;

namespace KScript.Tests;

/// <summary>
/// The fuzz targets KScript.Fuzz runs nightly under libFuzzer (.github/workflows/fuzz.yml), run here without it: the
/// seed corpus, then <see cref="Mutations"/> inputs made from it by a fixed seed (bytes flipped, inserted, dropped and
/// repeated, seeds cut and spliced). Every one must be read or refused by the reader's own error, never fail some other
/// way, and none may take longer than <see cref="SlowestInput"/>: a quick check on any machine that the targets still
/// build and run, and a first look for the faults the fuzzer hunts.
/// </summary>
public sealed class FuzzSmokeTests
{
    /// <summary>How many mutated inputs each target is given after its seeds, unless <see cref="MutationsVariable"/> says.</summary>
    public const int Mutations = 3000;

    /// <summary>The longest one input may take before it counts as a hang.</summary>
    public static readonly TimeSpan SlowestInput = TimeSpan.FromSeconds(2);

    /// <summary>
    /// For a longer hunt on a machine without libFuzzer: <c>KSCRIPT_FUZZ_MUTATIONS=200000 KSCRIPT_FUZZ_SEED=7 dotnet test
    /// KScript.Tests -c Release --filter FuzzSmokeTests</c>.
    /// </summary>
    public const string MutationsVariable = "KSCRIPT_FUZZ_MUTATIONS", SeedVariable = "KSCRIPT_FUZZ_SEED";

    private const int DefaultSeed = 20261211;

    private static int Setting(string variable, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(variable), out int value) ? value : otherwise;

    [Fact]
    public void Json_reading_survives_the_corpus_and_its_mutations() => Run("json", FuzzTargets.Json);

    [Fact]
    public void Http_request_reading_survives_the_corpus_and_its_mutations() => Run("http", FuzzTargets.Http);

    [Fact]
    public async Task The_http_target_answers_each_request_of_a_connection_in_memory()
    {
        // The seam the HTTP target drives: the same reading and answering as on a socket, so pipelined requests get one
        // answer each and a refused one its status, whatever size the reads come in.
        string folder = Path.Combine(Conventions.CliConventionTests.RepoRoot(), "KScript.Fuzz", "corpus", "http");
        foreach (int readSize in new[] { 0, 1, 7 })
        {
            string pipelined = await Answer(Path.Combine(folder, "pipelined.http"), readSize);
            Assert.Equal(2, CountOf(pipelined, "HTTP/1.1 200 "));
            string chunked = await Answer(Path.Combine(folder, "post-chunked.http"), readSize);
            Assert.Equal(2, CountOf(chunked, "HTTP/1.1 200 "));
            Assert.StartsWith("HTTP/1.1 505 ", await Answer(Path.Combine(folder, "bad-version.http"), readSize));
            Assert.StartsWith("HTTP/1.1 400 ", await Answer(Path.Combine(folder, "bad-smuggle.http"), readSize));
        }

        static async Task<string> Answer(string file, int readSize) =>
            System.Text.Encoding.ASCII.GetString(await KScript.Pages.LeanServer.AnswerInMemoryAsync(FuzzTargets.EchoApplication, File.ReadAllBytes(file), readSize));

        static int CountOf(string text, string part) => (text.Length - text.Replace(part, string.Empty, StringComparison.Ordinal).Length) / part.Length;
    }

    private delegate void Target(ReadOnlySpan<byte> data);

    private static void Run(string corpus, Target target)
    {
        string folder = Path.Combine(Conventions.CliConventionTests.RepoRoot(), "KScript.Fuzz", "corpus", corpus);
        List<byte[]> seeds = Directory.GetFiles(folder).Order(StringComparer.Ordinal).Select(File.ReadAllBytes).ToList();
        Assert.NotEmpty(seeds);

        var random = new Random(Setting(SeedVariable, DefaultSeed));
        IEnumerable<byte[]> inputs = seeds.Concat(Enumerable.Range(0, Setting(MutationsVariable, Mutations)).Select(_ => Mutate(seeds, random)));
        TimeSpan slowest = TimeSpan.Zero;
        byte[] slowestInput = null;
        foreach (byte[] input in inputs)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                target(input);
            }
            catch (Exception ex)
            {
                Assert.Fail($"The {corpus} target failed on the input (base64) {Convert.ToBase64String(input)}\n{ex}");
            }
            if (watch.Elapsed > slowest)
            {
                slowest = watch.Elapsed;
                slowestInput = input;
            }
        }
        Assert.True(slowest < SlowestInput, $"The {corpus} target took {slowest} on the input (base64) {Convert.ToBase64String(slowestInput)}");
    }

    /// <summary>One input made from the seeds: a few of libFuzzer's own kinds of change, chosen at random.</summary>
    internal static byte[] Mutate(List<byte[]> seeds, Random random)
    {
        var bytes = new List<byte>(seeds[random.Next(seeds.Count)]);
        int changes = 1 + random.Next(4);
        for (int i = 0; i < changes; i++)
        {
            int at = bytes.Count == 0 ? 0 : random.Next(bytes.Count);
            switch (random.Next(7))
            {
                case 0 when bytes.Count > 0:
                    bytes[at] ^= (byte)(1 << random.Next(8));
                    break;
                case 1:
                    bytes.Insert(at, Interesting[random.Next(Interesting.Length)]);
                    break;
                case 2 when bytes.Count > 0:
                    bytes.RemoveRange(at, Math.Min(bytes.Count - at, 1 + random.Next(8)));
                    break;
                case 3 when bytes.Count > 0:
                    // A piece repeated, as a fuzzer grows a list or a header block.
                    int length = Math.Min(bytes.Count - at, 1 + random.Next(32));
                    List<byte> piece = bytes.GetRange(at, length);
                    for (int n = random.Next(1, 8); n > 0; n--) bytes.InsertRange(at, piece);
                    break;
                case 4:
                    // Another seed's start or end spliced in.
                    byte[] other = seeds[random.Next(seeds.Count)];
                    int cut = random.Next(other.Length + 1);
                    bytes.InsertRange(at, random.Next(2) == 0 ? other[..cut] : other[cut..]);
                    break;
                case 5 when bytes.Count > 0:
                    bytes.RemoveRange(at, bytes.Count - at);
                    break;
                default:
                    if (bytes.Count > 0) bytes[at] = Interesting[random.Next(Interesting.Length)];
                    break;
            }
        }
        return bytes.ToArray();
    }

    // Bytes the readers treat specially: structure, digits, escapes, line ends, controls and non-ASCII.
    private static readonly byte[] Interesting = "{}[]\",:-+.eE0123456789\\/ \t\r\n;%?#*abcfnrtu"u8.ToArray()
        .Concat(new byte[] { 0, 1, 0x1F, 0x7F, 0x80, 0xC3, 0xE2, 0xFF }).ToArray();
}
