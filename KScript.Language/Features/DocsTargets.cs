using KScript.Language.Analysis;
using KScript.Syntax.Text;

namespace KScript.Language.Features
{
    /// <summary>A built-in name in a document that has a docs page: what a Cmd-click on it shows, and the KScript Docs pane while the caret is on it.</summary>
    /// <param name="Name">What to look the docs up by: <c>@now</c>, <c>list->count</c>, <c>echo</c>, <c>Shape</c>, <c>string</c>.</param>
    /// <param name="Span">The name as written.</param>
    public sealed record DocsTarget(string Name, TextSpan Span);

    public sealed partial class LanguageService
    {
        // What the last hover's "Open docs" link was for. Hovers run on one thread at a time per server, but the
        // field is per thread so a test running hovers in parallel can't see another's.
        [ThreadStatic] private static string docsSearch;

        /// <summary>
        /// The built-in name at <paramref name="offset"/> that has docs, or null: a command, method, statement,
        /// element, built-in type or built-in error type. A name the project declares itself is not one, so a
        /// Cmd-click on it still goes to its source. It is the name a hover there links to the docs for.
        /// </summary>
        public DocsTarget GetDocsTarget(DocumentAnalysis analysis, int offset)
        {
            docsSearch = null;
            HoverResult hover = GetHover(analysis, offset);
            string search = docsSearch;
            docsSearch = null;
            return hover != null && !string.IsNullOrEmpty(search) ? new DocsTarget(search, hover.Span) : null;
        }
    }
}
