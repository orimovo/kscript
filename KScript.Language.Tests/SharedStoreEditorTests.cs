using KScript.Language.Features;

namespace KScript.Language.Tests
{
    /// <summary>The editor offers the database and redis cache stores and accepts throttle:user.</summary>
    public class SharedStoreEditorTests
    {
        private static readonly string Folder = Path.Combine(Path.GetTempPath(), "kscript-shared-store-editor");

        private static readonly LanguageService Service = new LanguageService(files: new MemoryFiles());

        private static List<string> Complete(string textWithCaret)
        {
            (string text, int offset) = TestHelpers.WithCaret(textWithCaret);
            return Service.GetCompletions(Service.Analyze(text, Path.Combine(Folder, "main.kscript")), offset).Select(i => i.Label).ToList();
        }

        [Fact]
        public void The_cache_command_offers_the_shared_stores()
        {
            foreach (string spacing in new[] { "", " ", "   ", "\t" })
            {
                List<string> stores = Complete("import KScript.Cache\n$x = @cache(" + spacing + "‸)");
                foreach (string store in new[] { "memory", "file", "database", "redis" }) Assert.Contains(store, stores);
                // VS Code filters by what is typed: "re" leaves redis.
                Assert.Contains("redis", Complete("import KScript.Cache\n$x = @cache(" + spacing + "re‸)"));
            }
        }

        [Fact]
        public void Database_caches_and_per_user_throttles_check_clean()
        {
            Assert.Empty(Service.Analyze("import KScript.Cache\n$shared = @cache(database, name: 'shared')\necho $shared->get('x')\n", Path.Combine(Folder, "main.kscript")).Diagnostics);
            Assert.Empty(Service.Analyze("import KScript.Cache\n$shared = @cache(redis, name: 'shared')\necho $shared->get('x')\n", Path.Combine(Folder, "main.kscript")).Diagnostics);
            Assert.Empty(Service.Analyze("import KScript.Http\n\nRoutes {\n  Get(path: '/x', redirect: '/', middleware: throttle:30:user)\n}\n", Path.Combine(Folder, "routes.kscript")).Diagnostics);
        }
    }
}
