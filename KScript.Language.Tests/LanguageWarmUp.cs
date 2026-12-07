using System.Text;
using System.Text.Json.Nodes;

using KScript.Language.Analysis;
using KScript.Language.Features;
using KScript.Language.Rules;
using KScript.Language.Tests.Editor;
using KScript.LanguageServer;
using KScript.Tests;

namespace KScript.Language.Tests
{
    /// <summary>
    /// What most of these tests run, run once before them when they are timed: a sample project's library analysed with
    /// its project's rules, every editor feature on a script, and a language server session that asks for lenses.
    /// </summary>
    public sealed class LanguageWarmUp : ITestWarmUp
    {
        public void Run()
        {
            string scripts = Path.Combine(AppContext.BaseDirectory, "samples", "scripts");
            foreach (string script in new[] { Path.Combine(scripts, "lib", "strings.kscript"), Path.Combine(scripts, "tour.kscript") })
            {
                string text = File.ReadAllText(script);
                var files = new OverlayFiles(SnapshotFiles.Shared, script, text);
                var service = new LanguageService(files: files);
                DocumentAnalysis analysis = service.Analyze(text, script, rules: DocumentRules.ForProject(scripts, files));
                for (int offset = 0; offset <= text.Length; offset += 17)
                {
                    service.GetCompletions(analysis, offset);
                    service.GetHover(analysis, offset);
                    service.GetSignatureHelp(analysis, offset);
                    service.GetDefinition(analysis, offset);
                    service.GetReferences(analysis, offset, true);
                    service.PrepareRename(analysis, offset);
                }
                service.GetOutline(analysis);
                service.GetSemanticTokens(analysis);
            }
            Serve();
        }

        /// <summary>A short language server session: open a script, ask for its lenses and colours, change it, ask again.</summary>
        private static void Serve()
        {
            string uri = Workspace.PathToUri(Path.Combine(Path.GetTempPath(), "kscript-warm-up", "warm.kscript"));
            JsonObject Doc() => new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } };
            var messages = new List<JsonObject>
            {
                new JsonObject { ["id"] = 1, ["method"] = "initialize", ["params"] = new JsonObject { ["capabilities"] = new JsonObject(), ["initializationOptions"] = new JsonObject { ["codeLens"] = true } } },
                new JsonObject { ["method"] = "initialized", ["params"] = new JsonObject() },
                new JsonObject
                {
                    ["method"] = "textDocument/didOpen",
                    ["params"] = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = "kscript-code", ["version"] = 1, ["text"] = "fn twice(n: int): int {\n  return $n * 2\n}\necho @twice(4)\n" } },
                },
                new JsonObject { ["id"] = 2, ["method"] = "textDocument/codeLens", ["params"] = Doc() },
                new JsonObject { ["id"] = 3, ["method"] = "textDocument/semanticTokens/full", ["params"] = Doc() },
                new JsonObject
                {
                    ["method"] = "textDocument/didChange",
                    ["params"] = new JsonObject
                    {
                        ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = 2 },
                        ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = "fn twice(n: int): int {\n  return $n * 2\n}\necho @twice(4) + 1\n" }),
                    },
                },
                new JsonObject { ["id"] = 4, ["method"] = "textDocument/codeLens", ["params"] = Doc() },
                new JsonObject { ["id"] = 5, ["method"] = "shutdown" },
                new JsonObject { ["method"] = "exit" },
            };
            using var input = new MemoryStream(messages.SelectMany(Bytes).ToArray());
            using var output = new MemoryStream();
            new KScriptLanguageServer(input, output, EmptyFileSystem.Instance).RunAsync().GetAwaiter().GetResult();
        }

        private static byte[] Bytes(JsonObject message)
        {
            message["jsonrpc"] = "2.0";
            byte[] body = Encoding.UTF8.GetBytes(message.ToJsonString());
            return Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n").Concat(body).ToArray();
        }
    }
}
