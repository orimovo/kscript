using KScript.Language.Analysis;
using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;
using TypeRef = KScript.Runtime.TypeRef;

namespace KScript.Language.Features
{
    public sealed partial class LanguageService
    {
        /// <summary>
        /// The one rule for every value slot whose type is known: a typed variable's value (<c>$lights: Graph = ‸</c>), a
        /// parameter's or field's default, a typed list's item, a call's argument (<c>->take(count: ‸)</c>). Only what can
        /// be that type is offered: variables of the type (or of no known type), functions and commands that give it, the
        /// type itself (to make one), and the words that fit (null for an optional type, true/false/not for a bool).
        /// Everything else (other types, $args, @char_of where a Graph goes) is left out. Anywhere else nothing changes.
        /// </summary>
        private List<CompletionItem> OnlyWhatFits(DocumentAnalysis analysis, int offset, List<CompletionItem> items)
        {
            if (items.Count == 0 || analysis.Markup.Syntax != SourceSyntax.Code || offset <= 0 || offset > analysis.Source.Text.Length) return items;
            string text = analysis.Source.Text;
            int start = WordStart(text, offset);
            char sigil = start > 0 && text[start - 1] is '$' or '@' ? text[start - 1] : '\0';
            if (sigil != '\0') start--;
            if (ExpectedTypeAtValueStart(analysis, start, out bool inList) is not string type) return items;
            // @show(graph: [‸]): a list for a parameter that is one value is the mistake, so nothing in it fits.
            if (inList) return ListNeverFits(analysis, type, offset) ? new List<CompletionItem>() : items;
            var inference = new TypeInference(Catalog, analysis);
            TypeRef parsed = TypeRef.Parse(type);
            TypeShape wanted = inference.TypeNamed(type, offset);
            // date_format and the other types read from text are known by name even where inference has no shape for them.
            if ((wanted == null || wanted.Type is KType.Any or null) && parsed.ListDepth == 0 && KScript.Metadata.NativeTypes.IsNative(parsed.Name))
                wanted = new TypeShape(parsed.Name);
            if (wanted == null || wanted.Type is KType.Any or null) return items;
            return FittingValueItems(analysis, offset, items, sigil, type, parsed, wanted);
        }

        private List<CompletionItem> FittingValueItems(DocumentAnalysis analysis, int offset, List<CompletionItem> items, char sigil, string type, TypeRef parsed, TypeShape wanted)
        {
            string own = parsed?.Name;
            bool isEnum = own != null && EnumValuesOf(analysis, own) != null;
            bool optional = parsed?.Optional == true;

            List<CompletionItem> variables = items.Where(i => IsVariableItem(i, sigil)).ToList();
            HashSet<CompletionItem> fittingVariables = RankVariables(analysis, offset, variables, type, matchingOnly: true).ToHashSet();
            List<CompletionItem> calls = items.Where(i => IsCallItem(i, sigil)).ToList();
            HashSet<CompletionItem> fittingCalls = MatchingFieldCommands(analysis, offset, type, calls).ToHashSet();
            return items.Where(i =>
            {
                if (IsVariableItem(i, sigil)) return fittingVariables.Contains(i);
                if (IsCallItem(i, sigil)) return fittingCalls.Contains(i);
                string name = i.FilterText ?? i.Label;
                if (IsTypeItem(i, sigil)) return parsed.ListDepth == 0 && (name == own || i.Label == own || (isEnum && i.Label.EndsWith("." + own, StringComparison.Ordinal)));
                // f('x', ignore_case): a flag's name, or not before it, where a flag can go.
                if (i.Kind == CompletionKind.Keyword && i.Detail == "flag") return true;
                if (i.Kind == CompletionKind.Keyword)
                    return i.Label switch
                    {
                        "null" => optional,
                        "true" or "false" or "not" => wanted.Type == KType.Bool,
                        _ => false,
                    };
                return true;
            }).ToList();
        }

        /// <summary>The declared type of the value that starts at <paramref name="start"/>, when it is known exactly; else null.</summary>
        private string ExpectedTypeAtValueStart(DocumentAnalysis analysis, int start, out bool inList)
        {
            inList = false;
            string type;
            // A slot the text declares, or one the checker worked out (an overloaded method's argument, a field set by ->where).
            if (ExpectedSlotAt(analysis, start) is { } slot) type = slot.Type;
            else if (CallArgumentSlotAt(analysis, start) is (string argument, bool noList))
            {
                type = argument;
                inList = noList;
            }
            else if (BoolAttributeAt(analysis, start)) type = KType.Bool;
            else return null;
            if (string.IsNullOrWhiteSpace(type)) return null;
            // A choice of types, a function, or one picked by the call (Self, a type variable) isn't one known type.
            if (type.Contains('|', StringComparison.Ordinal) || type.Contains("Self", StringComparison.Ordinal) || type.Contains("fn", StringComparison.Ordinal)
                || type.Contains('(', StringComparison.Ordinal) || TypeRef.Parse(type) is not { } parsed || parsed.Name.Length == 1)
                return null;
            return type;
        }

        /// <summary><c>Table(header: ‸)</c>: the value of a statement's true/false argument.</summary>
        private bool BoolAttributeAt(DocumentAnalysis analysis, int start)
        {
            Cursor cursor = Locate(analysis, start);
            return cursor.InAttributeValue && cursor.Attribute != null && cursor.TagElement != null
                && Catalog.GetElement(cursor.TagElement.Name)?.GetAttribute(cursor.Attribute.Name) is { Kind: KScript.Metadata.AttributeKind.Bool };
        }

        private static bool IsVariableItem(CompletionItem i, char sigil) =>
            sigil == '$' ? i.Kind is CompletionKind.Variable or CompletionKind.Parameter or CompletionKind.Constant
            : sigil == '\0' && i.Label.StartsWith('$') && i.Kind is CompletionKind.Variable or CompletionKind.Parameter or CompletionKind.Constant;

        private static bool IsCallItem(CompletionItem i, char sigil) =>
            sigil == '@' ? i.Kind is CompletionKind.Function or CompletionKind.Command or CompletionKind.Module
            : sigil == '\0' && i.Label.StartsWith('@') && i.Kind is CompletionKind.Function or CompletionKind.Command or CompletionKind.Module;

        /// <summary>A type's name (Graph, colours.NoteColor), offered where a value starts to make one or name a member.</summary>
        private static bool IsTypeItem(CompletionItem i, char sigil) =>
            sigil == '\0' && !i.Label.StartsWith('$') && !i.Label.StartsWith('@')
            && (i.Kind is CompletionKind.Variable or CompletionKind.Constant or CompletionKind.Module
                || i.Kind == CompletionKind.Value && i.Detail != null && (i.Detail.Contains("(import \"", StringComparison.Ordinal) || i.Detail.Contains("(from ", StringComparison.Ordinal)));
    }
}
