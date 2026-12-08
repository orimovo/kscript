using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Language.Analysis
{
    /// <summary>
    /// Imports that go round in a circle. Running any file of the circle fails with an Import error on the import that
    /// closes it, so each file reports the import whose script leads back to it, with the runtime's message.
    /// </summary>
    public sealed partial class Analyzer
    {
        /// <summary>The scripts each script imports by path, read once per analysis.</summary>
        private readonly Dictionary<string, IReadOnlyList<string>> scriptImports = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        private void CheckImportCycle(MarkupElement import, string src, string full)
        {
            if (full == null || result.Path == null || Kind != DocumentKind.Script || import.GetAttribute("path")?.Value is not DecodedText value)
            {
                return;
            }
            string self = System.IO.Path.GetFullPath(result.Path);
            // A script importing itself closes the smallest circle.
            if (!string.Equals(full, self, StringComparison.Ordinal) && !LeadsTo(full, self))
            {
                return;
            }
            Report(TrimmedSpan(value), DiagnosticSeverity.Error, DiagnosticCodes.ImportCycle,
                $"{src} imports this script back (directly or through other scripts). Imports can't go round in a circle.");
        }

        /// <summary>True when the script at <paramref name="from"/> imports <paramref name="target"/>, directly or through others.</summary>
        private bool LeadsTo(string from, string target)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>();
            pending.Push(from);
            while (pending.Count > 0)
            {
                string path = pending.Pop();
                if (!seen.Add(path))
                {
                    continue;
                }
                foreach (string next in ImportsOf(path))
                {
                    if (string.Equals(next, target, StringComparison.Ordinal))
                    {
                        return true;
                    }
                    pending.Push(next);
                }
            }
            return false;
        }

        private Dictionary<string, List<(string Path, string Type)>> reachableTypeMethods;

        /// <summary>
        /// The methods (and fields) by name, with the file and type that declare each, of every type a script this one imports declares, however deep, and of
        /// the project's own native types. A value whose type this file can't see, such as an item of a map another
        /// script made, may be one of those types' records at run time: <c>$summary->net()</c> in <c>for month, summary in
        /// @summaries(...)</c>, where only the imported script imports Summary.
        /// </summary>
        private Dictionary<string, List<(string Path, string Type)>> ReachableTypeMembers()
        {
            if (reachableTypeMethods != null) return reachableTypeMethods;
            reachableTypeMethods = new Dictionary<string, List<(string Path, string Type)>>(StringComparer.Ordinal);
            if (result.Path == null) return reachableTypeMethods;
            var seen = new HashSet<string>(StringComparer.Ordinal) { System.IO.Path.GetFullPath(result.Path) };
            var pending = new Stack<string>(ImportsOf(System.IO.Path.GetFullPath(result.Path)).Concat(ProjectNativeFiles()));
            while (pending.Count > 0)
            {
                string path = pending.Pop();
                if (!seen.Add(path) || files.ReadText(path) is not string text) continue;
                MarkupDocument doc = MarkupParser.Parse(new SourceText(text), MarkupParser.KindFromPath(path), path);
                foreach (MarkupElement type in doc.DescendantElements().Where(e => e.Name is "type" or "model"))
                {
                    string typeName = type.GetAttributeValue("name")?.Trim();
                    foreach (MarkupElement member in type.ChildElements.Where(c => c.Name is "fn" or "field"))
                    {
                        if (member.GetAttributeValue("name")?.Trim() is not { Length: > 0 } name) continue;
                        if (!reachableTypeMethods.TryGetValue(name, out var owners)) reachableTypeMethods[name] = owners = new List<(string, string)>();
                        owners.Add((path, typeName));
                    }
                }
                foreach (string next in ImportsOf(path)) pending.Push(next);
            }
            return reachableTypeMethods;
        }

        /// <summary>The scripts a script imports by path, resolved the way the runtime does: next to the importing file.</summary>
        private IReadOnlyList<string> ImportsOf(string path)
        {
            if (scriptImports.TryGetValue(path, out IReadOnlyList<string> known))
            {
                return known;
            }
            scriptImports[path] = Array.Empty<string>();
            string text = files.ReadText(path);
            string dir = System.IO.Path.GetDirectoryName(path);
            if (text == null || dir == null)
            {
                return Array.Empty<string>();
            }
            MarkupDocument doc = MarkupParser.Parse(new SourceText(text), MarkupParser.KindFromPath(path), path);
            CodeArguments.Normalise(doc, catalog.GetElement);
            var imports = new List<string>();
            foreach (MarkupElement e in doc.DescendantElements().Where(x => x.Name == "import" && x.GetAttribute("package") == null))
            {
                string src = e.GetAttributeValue("path")?.Trim();
                if (string.IsNullOrEmpty(src) || src.Contains('{') || src.Contains('\0'))
                {
                    continue;
                }
                imports.Add(System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, src)));
            }
            return scriptImports[path] = imports;
        }
    }
}
