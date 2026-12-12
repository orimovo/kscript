using KScript.Language.Analysis;
using KScript.Pages;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Language.Features;

public sealed partial class LanguageService
{
    private List<CompletionItem> ComponentPropValues(DocumentAnalysis caller, Cursor cursor)
    {
        var attribute = cursor.Attribute;
        string type = ComponentPropType(caller, cursor, attribute, out DocumentAnalysis component);
        if (type == null) return null;

        // Only complete a whole prop at its value slot. Let the expression service handle nested calls and members.
        TextSpan span = attribute.Value.SourceSpan;
        string value = caller.Source[span];
        int start = span.Start, end = span.End;
        bool expression = value.TrimStart().StartsWith('{');
        bool needsClose = false;
        bool inString = false;
        if (expression)
        {
            start += value.IndexOf('{') + 1;
            int last = value.TrimEnd().Length - 1;
            if (value[last] == '}') end = span.Start + last;
            else needsClose = true;
            if (cursor.Offset < start || cursor.Offset > end) return new();
            string body = caller.Source.Text[start..end].Trim();
            if (body.Length > 0 && body[0] is '\'' or '"')
            {
                int closeQuote = body.IndexOf(body[0], 1);
                if (closeQuote >= 0 && closeQuote != body.Length - 1) return null;
                inString = true;
            }
            else
            {
                if (body.Length > 0 && body[0] is '$' or '@') body = body[1..];
                if (body.Any(ch => !Lexer.IsIdentChar(ch) && ch != '-')) return null;
            }
        }

        var replace = TextSpan.FromBounds(start, end);
        string typed = caller.Source.Text[start..cursor.Offset].TrimStart();
        if (inString && typed.Length > 0) typed = typed[1..];
        bool finite = EnumValuesOf(component, SplitType(type).Name) != null || IsFiniteRefinement(component, type);
        bool literalText = IsTextualChoice(component, type);
        var items = new List<CompletionItem>();
        var prop = new PropValue(type, typed, replace, expression, inString, needsClose);
        AddPropChoices(prop, caller, attribute, component, span, literalText, items);
        return CompletePropExpressions(prop, caller, cursor, finite, items);
    }

    private readonly record struct PropValue(string Type, string Typed, TextSpan Replace, bool Expression, bool InString, bool NeedsClose)
    {
        public string AsExpression(string text) => Expression ? text + (NeedsClose ? "}" : "") : "{" + text + "}";
    }

    private string ComponentPropType(DocumentAnalysis caller, Cursor cursor, MarkupAttribute attribute, out DocumentAnalysis component)
    {
        string path = ComponentFile(caller.Path, cursor.TagElement.Name);
        component = null;
        if (path == null || !ScriptFiles.IsScript(path) || Files.ReadText(path) is not string source) return null;

        component = path == caller.Path ? caller : Analyzer.AnalyzeFile(source, path, Files, Catalog);
        var declaration = ComponentScript.FindType(component.Markup, cursor.TagElement.Name);
        string propName = TemplateContract.VariableName(attribute.Name);
        if (declaration == null || !TypeBody.Inputs(declaration).Any(field => field.GetAttributeValue("name")?.TrimEnd('?') == propName))
            return null;
        var componentType = component.RootScope.Lookup(declaration.GetAttributeValue("name"), int.MaxValue)?.Shape.Instance;
        if (componentType == null || !componentType.Fields.TryGetValue(propName, out var prop) || prop.ValueType is not string type)
            return null;
        return type;
    }

    private void AddPropChoices(in PropValue prop, DocumentAnalysis caller, MarkupAttribute attribute, DocumentAnalysis component, TextSpan span, bool literalText, List<CompletionItem> items)
    {
        foreach (var option in AcceptedValues(component, prop.Type, prop.Typed))
        {
            if ((!literalText && prop.InString) || !option.Value.StartsWith(prop.Typed, StringComparison.OrdinalIgnoreCase)) continue;
            string literal = literalText ? QuotedValue(option.Value) : option.Value;
            string insert = literalText && !prop.Expression ? option.Value : prop.AsExpression(literal);
            TextSpan edit = prop.Replace;
            if ((attribute.Quote != '\0' && insert.Contains(attribute.Quote))
                || literalText && (option.Value.IndexOfAny(['{', '}', '&', '<', '>']) >= 0
                    || !prop.Expression && attribute.Quote == '\0'))
            {
                // An unquoted {expression} is parsed by KScript. HTML quotes, entities and braces inside its
                // string cannot end the attribute or change its value. Replace any enclosing HTML quotes too.
                int from = span.Start - (attribute.Quote != '\0' ? 1 : 0);
                bool closed = attribute.Quote != '\0' && span.End < caller.Source.Text.Length && caller.Source.Text[span.End] == attribute.Quote;
                edit = TextSpan.FromBounds(from, span.End + (closed ? 1 : 0));
                insert = "{" + literal + "}";
            }
            items.Add(new CompletionItem { Label = option.Value, Kind = CompletionKind.Value, InsertText = insert,
                ReplaceSpan = edit, Detail = option.Detail ?? prop.Type, Documentation = option.Documentation, SortText = "0" + option.Value });
        }
    }

    private List<CompletionItem> CompletePropExpressions(in PropValue prop, DocumentAnalysis caller, Cursor cursor, bool finite, List<CompletionItem> items)
    {
        if (prop.InString) return items;
        if (prop.Type.EndsWith('?') && "null".StartsWith(prop.Typed, StringComparison.OrdinalIgnoreCase))
            items.Add(new CompletionItem { Label = "null", Kind = CompletionKind.Value, InsertText = prop.AsExpression("null"), ReplaceSpan = prop.Replace });
        if (finite) return items;
        if (TypeText.WithoutOptional(prop.Type) is "int" or "float" or "number" && "0".StartsWith(prop.Typed, StringComparison.Ordinal))
            items.Add(new CompletionItem { Label = "0", Kind = CompletionKind.Value, Detail = prop.Type, InsertText = prop.AsExpression("0"), ReplaceSpan = prop.Replace });
        if ((TypeText.IsList(prop.Type) || TypeText.WithoutOptional(prop.Type) == KType.List) && prop.Typed.Length == 0)
            items.Add(new CompletionItem { Label = "[]", Kind = CompletionKind.Value, Detail = prop.Type, InsertText = prop.AsExpression("[]"), ReplaceSpan = prop.Replace });
        if (!prop.Expression && prop.Typed.Length > 0 && prop.Typed[0] is not ('$' or '@')) return items;

        // Resolve suggestions in the calling scope. The component's enum/constraint definitions can be private to its file.
        if (new TypeInference(Catalog, caller).TypeNamed(prop.Type, cursor.Offset) is not { Type: not KType.Any }) return items;
        var variables = RankVariables(caller, cursor.Offset, VariableCompletions(caller, cursor.Offset, prop.Replace, withSigil: true), prop.Type, matchingOnly: true);
        var commands = MatchingFieldCommands(caller, cursor.Offset, prop.Type, CommandCompletions(caller, prop.Replace, withSigil: true));
        string typed = prop.Typed;
        foreach (var item in variables.Concat(commands).Where(i => i.Label.StartsWith(typed, StringComparison.OrdinalIgnoreCase)))
            items.Add(new CompletionItem { Label = item.Label, FilterText = item.Label, Kind = item.Kind, Detail = item.Detail,
                Documentation = item.Documentation, InsertText = prop.AsExpression(item.InsertText ?? item.Label), IsSnippet = item.IsSnippet,
                AdditionalEdits = item.AdditionalEdits, ReplaceSpan = prop.Replace, SortText = item.SortText, SuggestAgain = item.SuggestAgain, ShowsSignature = item.ShowsSignature });
        return items;
    }
}
