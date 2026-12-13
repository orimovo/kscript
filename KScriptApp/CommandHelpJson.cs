using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace KScript;

// Versioned editor contract. Keep the human-readable usage alongside the structured forms.
internal record HelpCatalog(int SchemaVersion, HelpCommand[] Commands, IReadOnlyList<CliOption> GlobalOptions);
internal record HelpCommand(string Name, string Description, string Group, string Usage, HelpForm[] Forms, IReadOnlyList<CliOption> Options);
internal record HelpForm(string Action, string Description, HelpField[] Fields);
internal record HelpField(string Name, string Option, string Type, string Description, bool Required, string Hint,
    string Default, string[] Choices, string Parent, string[] Conflicts, string Section);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(HelpCatalog))]
internal partial class HelpJsonContext : JsonSerializerContext { }

internal static class CommandHelpJson
{
    public static void Write(TextWriter output, CliCommand only = null)
    {
        var commands = (only == null ? CliReference.Groups.SelectMany(g => g.Commands).Select(CliReference.Get) : new[] { only })
            .Select(c => new HelpCommand(c.Name, c.Summary, c.Group, c.Usage, Forms(c).ToArray(), c.Options)).ToArray();
        output.WriteLine(JsonSerializer.Serialize(new HelpCatalog(1, commands, CliReference.GlobalOptions), HelpJsonContext.Default.HelpCatalog));
    }

    // A top-level | separates actions. Inside brackets it separates values or mutually exclusive switches.
    private static IEnumerable<HelpForm> Forms(CliCommand command)
    {
        foreach (string line in command.Usage.Split('\n'))
        {
            string verb = line.Split(' ')[1];
            if (verb.Trim('[', ']') != command.Name) continue;
            string body = line[("kscript " + verb).Length..].Trim();
            // These alternatives use shorthand in the display usage.
            if (command.Name == "lib" && body.StartsWith("update")) body = "update [library]";
            if (command.Name == "provider" && body.StartsWith("update")) body = "update [provider]";
            if (command.Name == "version" && body.StartsWith("[list ")) body = "list [--available]";
            if (command.Name == "version" && body.EndsWith(" <version>"))
                body = string.Join("|", body.Split(' ')[0].Split('|').Select(a => a + " <version>"));
            int depth = 0, start = 0;
            for (int i = 0; i <= body.Length; i++)
            {
                if (i < body.Length)
                {
                    if (body[i] is '[' or '<') depth++;
                    if (body[i] is ']' or '>') depth--;
                    if (body[i] != '|' || depth != 0) continue;
                }
                string form = body[start..i].Trim();
                start = i + 1;
                string action = Regex.Match(form, @"^[a-z][\w-]*").Value;
                if (form.StartsWith("--plan") || form.StartsWith("--list")) action = form.Split(' ')[0];
                string description = command.Options.FirstOrDefault(o => o.Name.Split(' ')[0] == action)?.Description ?? "";
                yield return new HelpForm(action, description, Fields(command, form[action.Length..]).ToArray());
            }
        }
    }

    private static IEnumerable<HelpField> Fields(CliCommand command, string form)
    {
        // Optional groups can nest. The first option of a group controls its nested fields.
        var parents = new Stack<string>();
        string current = null;
        foreach (Match token in Regex.Matches(form, @"<([^>]+)>|\[([^\[\]-][^\[\]]*)\]|\[|\]|(-{1,2}[\w-]+)(?: +(<[^>]+>|[\w][\w,=|.-]*))?"))
        {
            if (token.Value == "[") { parents.Push(current); current = null; continue; }
            if (token.Value == "]") { current = parents.Pop(); continue; }
            string option = token.Groups[3].Success ? token.Groups[3].Value : null;
            string name = option?.TrimStart('-') ?? (token.Groups[1].Success ? token.Groups[1].Value : token.Groups[2].Value);
            string hint = option == null ? name : token.Groups[4].Value.Trim('<', '>');
            var spec = command.Options.FirstOrDefault(o => o.Flags.Contains(name));
            string parent = parents.Count > 0 ? parents.Peek() : null;
            if (option == null && current != null && command.Name == "test") parent = current;
            if (option != null) current = name;
            if (command.Name == "docs" && name == "locales") parent = "translate";
            if (command.Name == "deploy" && name == "to") parent = "upload";
            string[] choices = hint.Contains('|') && !hint.Contains('/') && !hint.Contains(',') && !hint.Contains("...")
                ? hint.Split('|') : Array.Empty<string>();
            bool number = int.TryParse(hint, out _);
            string type = hint == "" ? "flag" : choices.Length > 0 ? "choice" :
                number || hint is "n" or "s" or "workers" or "line" ? "integer" : "text";
            string fallback = number ? hint : name switch
            {
                "host" => "localhost",
                "site folder" or "dir" => ".",
                "output" when choices.Length > 0 => choices[0],
                "timeout" when command.Name == "test" => "10",
                "sleep" when command.Name == "worker" => "1s",
                "concurrency" when command.Name == "worker" => "1",
                "out" when command.Name == "compile" => "dist",
                "to" when command.Name == "compile" => "exe",
                "template" => "web",
                _ => null
            };
            string section = command.Name != "serve" ? null : name switch
            {
                "https" or "no-https" or "https-port" => "HTTPS",
                "with-docs" or "docs-port" or "with-worker" or "with-scheduler" => "Services",
                "no-reload" or "migrate" or "no-jit" => "Runtime",
                _ => "Server"
            };
            string[] conflicts = name switch
            {
                "missing" or "import" or "check" when command.Name == "docs" => new[] { "missing", "import", "check" }.Except([name]).ToArray(),
                "https" or "https-port" => ["no-https"],
                "no-https" => ["https", "https-port"],
                "jit" => ["no-jit"],
                "no-jit" when command.Name == "run" => ["jit"],
                "parallel" => ["no-parallel"],
                "no-parallel" => ["parallel"],
                "all" or "failed" or "changed" when command.Name == "test" => new[] { "all", "failed", "changed" }.Except([name]).ToArray(),
                "plan" or "rollback" or "upload" when command.Name == "deploy" => new[] { "plan", "rollback", "upload" }.Except([name]).ToArray(),
                _ => []
            };
            yield return new HelpField(name, option, type, spec?.Description ?? "", token.Groups[1].Success ||
                (option != null && parents.Count == 0) || (name == "to" && parent == "upload") || (name == "locales" && parent == "translate"),
                hint, fallback, choices, parent, conflicts, section);
        }
    }
}
