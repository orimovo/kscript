using System.Text.Json;
using System.Text.Json.Nodes;

namespace KScript.Language.Agents
{
    public static partial class AgentDocs
    {
        /// <summary>
        /// The project's MCP servers file, relative to the root. Claude Code reads it when it opens the project (and asks
        /// once before starting a server it hasn't seen), so the agent has the KScript docs tools from the start.
        /// </summary>
        public const string McpFile = ".mcp.json";

        /// <summary>The name the <c>kscript mcp</c> server goes by in <see cref="McpFile"/>.</summary>
        public const string McpServerName = "kscript";

        private static readonly JsonDocumentOptions McpRead = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        /// <summary>
        /// <see cref="McpFile"/> with the <c>kscript mcp</c> server in it: a new file when there is none, else the
        /// existing one with a <c>kscript</c> entry added to <c>mcpServers</c>. A file that already names the server (by
        /// that name, or any entry that runs <c>kscript mcp</c>) or that isn't a JSON object is returned unchanged, so a
        /// person's own setup always wins.
        /// </summary>
        public static string McpConfig(string existing)
        {
            if (string.IsNullOrWhiteSpace(existing)) return Serialize(new JsonObject { ["mcpServers"] = new JsonObject { [McpServerName] = McpServer() } });

            JsonObject root;
            try
            {
                root = JsonNode.Parse(existing, documentOptions: McpRead) as JsonObject;
            }
            catch (JsonException)
            {
                return existing;
            }
            if (root is null) return existing;

            if (root["mcpServers"] is not JsonObject servers)
            {
                if (root["mcpServers"] is not null) return existing;
                root["mcpServers"] = servers = new JsonObject();
            }
            if (servers.ContainsKey(McpServerName) || servers.Any(entry => RunsKScriptMcp(entry.Value))) return existing;
            servers[McpServerName] = McpServer();
            return Serialize(root);
        }

        private static JsonObject McpServer() => new JsonObject
        {
            ["command"] = "kscript",
            ["args"] = new JsonArray("mcp"),
        };

        private static bool RunsKScriptMcp(JsonNode server)
        {
            if (server is not JsonObject entry || entry["command"] is not JsonValue command || !command.TryGetValue(out string program)) return false;
            string name = Path.GetFileNameWithoutExtension(program.Replace('\\', '/').Split('/')[^1]);
            return name.Equals("kscript", StringComparison.OrdinalIgnoreCase)
                && entry["args"] is JsonArray args && args.Count > 0 && args[0] is JsonValue first
                && first.TryGetValue(out string verb) && verb == "mcp";
        }

        private static string Serialize(JsonObject root) =>
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n";

        /// <summary>
        /// Adds the <c>kscript mcp</c> server to the project's <see cref="McpFile"/>, unless it is there. Not part of
        /// <c>kscript agents --check</c>: a project without the file is still up to date.
        /// </summary>
        private static bool WriteMcpConfig(string root)
        {
            string path = Path.Combine(root, McpFile);
            string old = File.Exists(path) ? File.ReadAllText(path) : null;
            string text = McpConfig(old);
            if (text == old) return false;
            File.WriteAllText(path, text);
            return true;
        }
    }
}
