using KScript.Language.Analysis;
using KScript.Language.Features;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// Asks every editor feature (suggestions, hover, signature help, go to definition, references and rename) at every
    /// offset of every file in samples/, and checks that none of them throws. One test per stretch of about
    /// <see cref="PartChars"/> characters of a file, so a failure names the file and where, and every test is short;
    /// the files are split into four classes, which xUnit runs side by side, with all of a file's parts in one.
    /// </summary>
    public abstract class SampleFeatureTests : IClassFixture<EditorWarmUp>
    {
        private const int Shards = 4;

        /// <summary>About how many characters of a file one test asks every feature at.</summary>
        internal const int PartChars = 250;

        private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "samples");

        public static IEnumerable<object[]> Files() =>
            Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(Root, p).Replace('\\', '/'))
                // Not what kscript itself keeps there: other tests check the samples, which writes .kscript/cache, and
                // a run after that would walk megabytes of cache a character at a time.
                .Where(p => !p.Split('/').Contains(".kscript"))
                .OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => new object[] { p });

        protected static IEnumerable<object[]> Shard(int shard) =>
            Files().SelectMany((file, i) => i % Shards == shard
                ? Enumerable.Range(0, PartsOf((string)file[0])).Select(part => new object[] { file[0], part + 1 })
                : Enumerable.Empty<object[]>());

        /// <summary>How many parts a file is asked in: one per <see cref="PartChars"/> characters, and at least one.</summary>
        internal static int PartsOf(string file) =>
            Math.Max(1, (File.ReadAllText(Path.Combine(Root, file)).Length + PartChars) / PartChars);

        protected static void NeverThrow(string file, int part)
        {
            string path = Path.Combine(Root, file);
            (string text, LanguageService service, DocumentAnalysis a) = Opened(path);
            int parts = PartsOf(file);
            int from = (part - 1) * PartChars;
            int to = part == parts ? text.Length : Math.Min(text.Length, part * PartChars - 1);
            for (int offset = from; offset <= to; offset++)
            {
                service.GetCompletions(a, offset);
                service.GetHover(a, offset);
                service.GetSignatureHelp(a, offset);
                service.GetDefinition(a, offset);
                service.GetReferences(a, offset, true);
                service.PrepareRename(a, offset);
            }
            if (part == 1)
            {
                service.GetOutline(a);
                service.GetSemanticTokens(a);
            }
        }

        /// <summary>The file analysed once for all its parts: the last few are kept, as each class asks a file's parts in a row.</summary>
        private static (string Text, LanguageService Service, DocumentAnalysis Analysis) Opened(string path)
        {
            lock (OpenedGate)
            {
                foreach (var kept in OpenedFiles)
                    if (kept.Path == path) return (kept.Text, kept.Service, kept.Analysis);
            }
            string text = File.ReadAllText(path);
            var service = new LanguageService(files: SnapshotFiles.Shared);
            DocumentAnalysis analysis = service.Analyze(text, path);
            lock (OpenedGate)
            {
                OpenedFiles.Insert(0, (path, text, service, analysis));
                if (OpenedFiles.Count > Shards * 2) OpenedFiles.RemoveAt(OpenedFiles.Count - 1);
            }
            return (text, service, analysis);
        }

        private static readonly object OpenedGate = new object();
        private static readonly List<(string Path, string Text, LanguageService Service, DocumentAnalysis Analysis)> OpenedFiles = new();

        [Fact]
        public void EveryOffsetOfEveryFileIsInOnePart()
        {
            var cases = Enumerable.Range(0, Shards).SelectMany(s => Shard(s).Select(row => (Shard: s, File: (string)row[0], Part: (int)row[1]))).ToList();
            Assert.Equal(Files().Count(), cases.Select(c => c.File).Distinct().Count());
            Assert.All(cases.GroupBy(c => c.File), parts =>
            {
                Assert.Single(parts.Select(p => p.Shard).Distinct());
                Assert.Equal(Enumerable.Range(1, PartsOf(parts.Key)), parts.Select(p => p.Part));
            });
            // The parts of a file meet: each starts on the offset after the last one's end, and the last ends at the end.
            int length = File.ReadAllText(Path.Combine(Root, "scripts", "tests", "language", "masks.test.kscript")).Length;
            int count = PartsOf("scripts/tests/language/masks.test.kscript");
            Assert.True(count > 1);
            Assert.True((count - 1) * PartChars <= length);
        }
    }

    public class SampleFeatureTests0 : SampleFeatureTests
    {
        public static IEnumerable<object[]> Files0() => Shard(0);

        [Theory]
        [MemberData(nameof(Files0))]
        public void FeaturesNeverThrow(string file, int part) => NeverThrow(file, part);
    }

    public class SampleFeatureTests1 : SampleFeatureTests
    {
        public static IEnumerable<object[]> Files1() => Shard(1);

        [Theory]
        [MemberData(nameof(Files1))]
        public void FeaturesNeverThrow(string file, int part) => NeverThrow(file, part);
    }

    public class SampleFeatureTests2 : SampleFeatureTests
    {
        public static IEnumerable<object[]> Files2() => Shard(2);

        [Theory]
        [MemberData(nameof(Files2))]
        public void FeaturesNeverThrow(string file, int part) => NeverThrow(file, part);
    }

    public class SampleFeatureTests3 : SampleFeatureTests
    {
        public static IEnumerable<object[]> Files3() => Shard(3);

        [Theory]
        [MemberData(nameof(Files3))]
        public void FeaturesNeverThrow(string file, int part) => NeverThrow(file, part);
    }
}
