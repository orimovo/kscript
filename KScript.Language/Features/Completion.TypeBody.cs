using System.Text.RegularExpressions;
using KScript.Language.Analysis;
using KScript.Language.Catalog;
using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Metadata;
using KScript.Syntax.Text;
using KScript.Syntax.Grammar;

namespace KScript.Language.Features
{
    /// <summary>
    /// Completion and hover inside the block of a .kscript <c>type</c> or <c>model</c>, where a line is a field, a rule
    /// or (in a model) a setting: <c>hidden: [password]</c>, <c>min: 0</c>, <c>validate: ...</c>. Also the rules a type
    /// takes where it is used: <c>title: string(min: 1, max: 200)</c>.
    /// </summary>
    public sealed partial class LanguageService
    {
        /// <summary>Rule lines a type's block can start with, by whether the type is made from one other type (<c>with [int]</c>).</summary>
        private static readonly string[] RefinementRuleLines = { "min", "max", "pattern", "one_of", "not", "validate", "normalize", TypeFactory.Rule, ComputedValues.Rule };
        private static readonly string[] RecordRuleLines = { "pattern", "parse", "validate" };

        private static readonly Regex BodyWordLine = new Regex(@"^[ \t]*(\w*)$", RestrictOptions);
        /// <summary><c>pattern: $na‸</c>: a rule that names a const (see <see cref="RuleConstants"/>); group 1 is the name so far.</summary>
        private static readonly Regex RuleConstantLine = new Regex(@"^[ \t]*(?:" + string.Join("|", Lexicon.TypeRuleAttributes) + @")[ \t]*:[ \t]*\$(\w*)$", RestrictOptions);
        /// <summary><c>string(pattern: $na‸</c>: a type argument's rule naming a const; group 1 is the name so far.</summary>
        private static readonly Regex RuleConstantArgument = new Regex(@":[ \t]*[A-Za-z_][\w.]*\([^()]*\b(?:" + string.Join("|", Lexicon.TypeRuleAttributes) + @")[ \t]*:[ \t]*\$(\w*)$", RestrictOptions);
        private static readonly Regex BodySettingLine = new Regex(@"^[ \t]*(\w+)[ \t]*:[ \t]*(.*)$", RestrictOptions);

        private const RegexOptions RestrictOptions = RegexOptions.Compiled | RegexOptions.CultureInvariant;

        /// <summary>The type or model whose block holds this offset directly (not inside one of its fns). Callers check the file is .kscript.</summary>
        private static MarkupElement BlockOwnerAt(DocumentAnalysis analysis, int offset) =>
            DeclarationBlockAt(analysis, offset) is { Name: "type" or "model" } owner ? owner : null;

        /// <summary>
        /// The declaration (<see cref="DeclarationBlocks.Keywords"/>: type, model, job, error, extend, enum) whose block
        /// holds this offset directly, from just after its <c>{</c> to its <c>}</c>, and not inside one of its fns.
        /// </summary>
        private static MarkupElement DeclarationBlockAt(DocumentAnalysis analysis, int offset)
        {
            MarkupElement e = analysis.Markup.FindElementAt(offset);
            if (e?.Name is "field" or "validate" or "normalize" or ComputedValues.Rule)
            {
                e = e.Parent;
            }
            if (e == null || !DeclarationBlocks.Keywords.Contains(e.Name) || offset < e.StartTagSpan.End)
            {
                return null;
            }
            // An enum's values are one attribute, so its block is the text between its braces.
            (int open, int close) = e.Name == "enum" ? EnumBraces(analysis.Source.Text, e) : (e.ContentSpan.Start - 1, e.ContentSpan.End);
            return open >= 0 && offset > open && offset <= close ? e : null;
        }

        /// <summary>Where an enum's { and } are (the } is the end of the text when it isn't closed yet).</summary>
        private static (int Open, int Close) EnumBraces(string text, MarkupElement e)
        {
            int open = text.IndexOf('{', e.StartTagSpan.End);
            if (open < 0 || open >= e.Span.End) return (-1, -1);
            int close = text.LastIndexOf('}', Math.Max(open, e.Span.End - 1));
            return (open, close > open ? close : e.Span.End);
        }

        /// <summary>Completions for a line of a declaration's block, or null when the offset isn't one this handles.</summary>
        private List<CompletionItem> TypeBodyCompletions(DocumentAnalysis analysis, int offset)
        {
            string text = analysis.Source.Text;
            int lineStart = offset == 0 ? 0 : text.LastIndexOf('\n', offset - 1) + 1;

            MarkupElement owner = DeclarationBlockAt(analysis, offset);
            if (owner == null)
            {
                return null;
            }
            if (owner.Name == "enum")
            {
                // An enum's block holds the names of its values, which are new words: nothing to suggest, and no statements.
                return new List<CompletionItem>();
            }

            if (owner.Name == "type" && FactoryItemsAt(analysis, owner, offset) is (TextSpan variantSpan, HashSet<string> listed))
            {
                return FactoryItemCompletions(analysis, owner, variantSpan, listed);
            }

            // After a comma between fields (type Rule { name, ‸ }) comes another field's name, a new word: nothing to suggest.
            if (owner.Name != "enum" && FieldCommaBefore(owner, text, offset))
            {
                return new List<CompletionItem>();
            }

            // On the line of the { (type X {‸), what counts is what follows it.
            int brace = owner.ContentSpan.Start - 1;
            string before = text.Substring(Math.Max(lineStart, brace + 1), offset - Math.Max(lineStart, brace + 1));
            if (BodyWordLine.Match(before) is { Success: true } word)
            {
                TextSpan span = TextSpan.FromBounds(offset - word.Groups[1].Length, offset);
                return owner.Name switch
                {
                    "model" => ModelLineCompletions(analysis, owner, span),
                    // A mask holds only its layout, its symbols and methods: the layout first, then the other two.
                    "type" when MaskContract.IsMaskType(owner) => MaskLineCompletions(analysis, owner, span)
                        .Concat(MaskDeclaration.Read(owner)?.LayoutField == null ? Enumerable.Empty<CompletionItem>()
                            : new[] { BodyFnItem(span) }).ToList(),
                    "type" => TypeLineCompletions(owner, span, analysis.DeclaredTypes.GetValueOrDefault(owner)?.RefinementBase != null).ToList(),
                    "job" => JobLineCompletions(owner, span),
                    "extend" => new List<CompletionItem> { BodyFnItem(span), OverrideFnItem(span) },
                    // An error's block holds its fields, whose names are new words.
                    _ => new List<CompletionItem>(),
                };
            }

            return null;
        }

        /// <summary>
        /// <c>pattern: $na‸</c> in a type's block, or <c>string(pattern: $na‸)</c> in a type: the consts, never a variable
        /// that could change while the script runs (see <see cref="RuleConstants"/>).
        /// </summary>
        private List<CompletionItem> RuleConstantCompletions(DocumentAnalysis analysis, int offset)
        {
            if (analysis.Markup.Syntax != SourceSyntax.Code) return null;
            string text = analysis.Source.Text;
            int lineStart = offset == 0 ? 0 : text.LastIndexOf('\n', offset - 1) + 1;
            string before = text.Substring(lineStart, offset - lineStart);
            Match constant = RuleConstantLine.Match(before);
            if (!constant.Success || DeclarationBlockAt(analysis, offset) is not { Name: "type" })
            {
                constant = RuleConstantArgument.Match(before);
                if (!constant.Success) return null;
            }
            TextSpan named = TextSpan.FromBounds(offset - constant.Groups[1].Length, offset);
            return VariableCompletions(analysis, offset, named, withSigil: false).Where(i => i.Kind == CompletionKind.Constant).ToList();
        }

        private static readonly Regex AfterFieldComma = new Regex(@"^[ \t]*,[ \t]*\w*\??$", RestrictOptions);

        /// <summary>True when the caret follows a comma after one of the block's fields, on the same line: <c>type Rule { name, ki‸ }</c>.</summary>
        private static bool FieldCommaBefore(MarkupElement owner, string text, int offset) =>
            owner.ChildElements.Any(field => field.Name == "field" && field.Span.End <= offset
                && AfterFieldComma.IsMatch(text.AsSpan(field.Span.End, offset - field.Span.End)));

        /// <summary>A new line in a job: the functions it may declare and doesn't have yet (handle, failed, middleware).</summary>
        private static List<CompletionItem> JobLineCompletions(MarkupElement job, TextSpan replace)
        {
            var declared = job.ChildElements.Where(c => c.Name == "fn").Select(c => c.GetAttributeValue("name")?.Trim()).ToHashSet(StringComparer.Ordinal);
            return KScript.Queueing.QueuePackage.JobFunctionHelp.Where(f => !declared.Contains(f.Name)).Select(f => new CompletionItem
            {
                Label = "fn " + f.Name,
                Kind = CompletionKind.Function,
                Detail = "job function",
                Documentation = f.Description,
                InsertText = f.Snippet,
                IsSnippet = true,
                ReplaceSpan = replace,
                FilterText = f.Name,
                SortText = "0" + f.Name,
            }).ToList();
        }

        /// <summary><c>override fn</c> in an extend block: replaces a built-in method of the type.</summary>
        private static CompletionItem OverrideFnItem(TextSpan replace) => new CompletionItem
        {
            Label = "override fn",
            Kind = CompletionKind.Keyword,
            Detail = "replace a built-in method",
            Documentation = "Replaces one of the type's built-in methods with your own: `override fn format() => ...`.",
            InsertText = "override fn ${1:name}() => $0",
            IsSnippet = true,
            ReplaceSpan = replace,
            FilterText = "override",
            SortText = "3override",
        };

        /// <summary>
        /// A new line in a model: validate and fn. Its options (table, timestamps, unique...) go in the brackets,
        /// model User(timestamps) { }, so they aren't offered as lines.
        /// </summary>
        private List<CompletionItem> ModelLineCompletions(DocumentAnalysis analysis, MarkupElement model, TextSpan replace)
        {
            List<CompletionItem> items = new List<CompletionItem>();
            items.Add(BodyRuleItem("validate", replace, "1"));
            items.Add(BodyFnItem(replace));
            // The lifecycle hooks the model doesn't have yet, each ready to fill in.
            var declared = model.ChildElements.Where(c => c.Name == "fn").Select(c => c.GetAttributeValue("name")?.Trim()).ToHashSet(StringComparer.Ordinal);
            foreach ((string hook, string description) in KScript.Data.ModelHooks.All.Where(h => !declared.Contains(h.Name)))
            {
                items.Add(new CompletionItem
                {
                    Label = "fn " + hook,
                    Kind = CompletionKind.Function,
                    Detail = "model hook",
                    Documentation = description,
                    InsertText = "fn " + hook + "() {\n\t$0\n}",
                    IsSnippet = true,
                    ReplaceSpan = replace,
                    FilterText = hook,
                });
            }
            return items;
        }

        /// <summary>Complete a model option at the caret, in the header or on a legacy setting line in the body.</summary>
        private List<CompletionItem> ModelOptionCompletionsAt(DocumentAnalysis analysis, int offset)
        {
            if (analysis.Markup.Syntax != SourceSyntax.Code || analysis.Markup.FindElementAt(offset) is not { Name: "model" or "job" } model
                || model.GetAttribute("name")?.Span.End is not int nameEnd || offset <= nameEnd)
            {
                return null;
            }
            string text = analysis.Source.Text;
            // A job's options in its brackets: only the field lists (unique_by:) complete here.
            bool job = model.Name == "job";
            if (offset > model.StartTagSpan.End)
            {
                return BodySettingCompletions(analysis, offset, model, text, job);
            }
            int open = nameEnd;
            while (open < offset && char.IsWhiteSpace(text[open])) open++;
            if (open >= offset || text[open] != '(' || InComment(text, offset)) return null;

            foreach (MarkupAttribute option in model.Attributes)
            {
                if (!option.IsArgument || offset <= option.NameSpan.End || offset > option.Span.End) continue;
                int start = option.NameSpan.End;
                while (start < offset && char.IsWhiteSpace(text[start])) start++;
                if (start < offset && text[start] is ':' or '=')
                {
                    return ModelSettingValueCompletions(analysis, model, option.Name, start + 1, offset);
                }
            }
            return HeaderOptionCompletions(offset, model, text, job, open);
        }

        private List<CompletionItem> BodySettingCompletions(DocumentAnalysis analysis, int offset, MarkupElement model, string text, bool job)
        {
            if (job) return null;
            int lineStart = text.LastIndexOf('\n', offset - 1) + 1;
            Match setting = BodySettingLine.Match(text[lineStart..offset]);
            if (!setting.Success || !KScript.Syntax.Grammar.Lexicon.ModelSettingNames.Contains(setting.Groups[1].Value)
                || model.Children.OfType<MarkupComment>().Any(c => offset > c.Span.Start && offset <= c.Span.End))
                return null;
            return ModelSettingValueCompletions(analysis, model, setting.Groups[1].Value, offset - setting.Groups[2].Length, offset);
        }

        private List<CompletionItem> HeaderOptionCompletions(int offset, MarkupElement model, string text, bool job, int open)
        {
            if (job) return null;
            int word = WordStart(text, offset);
            int before = word;
            while (before > open && char.IsWhiteSpace(text[before - 1])) before--;
            if (before <= open || text[before - 1] is not ('(' or ',')) return null;
            int end = offset;
            while (end < text.Length && Lexer.IsIdentChar(text[end])) end++;
            TextSpan replace = TextSpan.FromBounds(word, end);
            HashSet<string> have = model.Attributes.Where(a => a.NameSpan.Start != word).Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
            return ModelOptionCompletions(have, replace);
        }

        /// <summary>The options a model takes in its brackets and doesn't have yet.</summary>
        private List<CompletionItem> ModelOptionCompletions(HashSet<string> have, TextSpan replace)
        {
            ElementInfo info = Catalog.GetElement("model");
            List<CompletionItem> items = new List<CompletionItem>();
            // extra: is only an option in the brackets, not a setting line in the body (a field may be called extra).
            foreach (string name in KScript.Syntax.Grammar.Lexicon.ModelSettingNames.Append("extra").Where(n => !have.Contains(n) && !ModelMixins.IsRetiredOption(n)))
            {
                AttributeInfo a = info?.GetAttribute(name);
                items.Add(new CompletionItem
                {
                    Label = name,
                    Kind = CompletionKind.Attribute,
                    Detail = "model option",
                    Documentation = a?.Description,
                    // A flag is on by being named: model User(timestamps).
                    InsertText = a == null ? name + ": $1" : FieldNameType.Of(a) is { IsSelf: true, IsList: true } ? name + ": [$1]" : ArgumentSnippets.Argument(a, 1),
                    IsSnippet = a?.Kind != AttributeKind.Bool,
                    SuggestAgain = FieldNameType.Of(a) is { IsSelf: true } || name == "extra",
                    ReplaceSpan = replace,
                    SortText = "0" + name,
                });
            }
            return items;
        }

        /// <summary>A new line in a type: the rules it can have and a method declaration.</summary>
        private List<CompletionItem> TypeLineCompletions(MarkupElement type, TextSpan replace, bool refined)
        {
            List<CompletionItem> items = new List<CompletionItem>();
            foreach (string rule in refined ? RefinementRuleLines : RecordRuleLines)
            {
                MarkupAttribute set = type.GetAttribute(rule);
                if (set != null && set.NameSpan.Start != replace.Start)
                {
                    continue;
                }
                items.Add(BodyRuleItem(rule, replace, "0"));
            }
            items.Add(BodyFnItem(replace));
            if (!refined && type.Name == "type")
            {
                // operator +(other: Point): Point => ...: what $a + $b does for the type's records.
                string self = type.GetAttributeValue("name")?.Trim() ?? "Self";
                items.Add(new CompletionItem
                {
                    Label = CodeParser.OperatorWord,
                    Kind = CompletionKind.Keyword,
                    Detail = "what an operator does for this type",
                    Documentation = $"What `$a + $b` gives when `$a` is a {self}: `operator +(other: {self}): {self} => ...`. Any of + - * / % ** works, and `operator -()` turns a value round.",
                    InsertText = "operator ${1|+,-,*,/,%,**|}(${2:other}: ${3:" + self + "}): " + self + " => $0",
                    IsSnippet = true,
                    ReplaceSpan = replace,
                    SortText = "1operator",
                });
            }
            if (!refined && TypeBody.Constructor(type) == null)
            {
                items.Add(new CompletionItem
                {
                    Label = CodeParser.ConstructWord,
                    Kind = CompletionKind.Keyword,
                    Detail = "constructor",
                    Documentation = Catalog.GetElement(CodeParser.ConstructWord)?.Description,
                    InsertText = "construct({\n  ${1:name}: ${2:string},\n}) {\n  $0\n}",
                    IsSnippet = true,
                    ReplaceSpan = replace,
                    SortText = "1construct",
                });
            }
            if (ComponentScript.IsComponentType(type))
            {
                // A component keeps the types only it uses inside its own block.
                foreach (string word in ComponentScript.NestedDeclarations)
                {
                    items.Add(new CompletionItem
                    {
                        Label = word,
                        Kind = CompletionKind.Keyword,
                        Detail = $"a {word} only this component uses",
                        Documentation = Catalog.GetElement(word)?.Description,
                        InsertText = word switch
                        {
                            "enum" => "enum ${1:Name} { ${2:first}, ${3:second} }",
                            "error" => "error ${1:Name}(message: '${2:What went wrong}')",
                            _ => word + " ${1:Name} {\n  ${2:name}: ${3:string}\n}",
                        },
                        IsSnippet = true,
                        ReplaceSpan = replace,
                        SortText = "2" + word,
                    });
                }
            }
            return items;
        }

        private CompletionItem BodyRuleItem(string rule, TextSpan replace, string sortGroup)
        {
            string doc = rule is "validate" or "normalize" or ComputedValues.Rule ? Catalog.GetElement(rule)?.Description : Catalog.GetElement("type")?.GetAttribute(rule)?.Description;
            string snippet = rule switch
            {
                "validate" => "validate: ${1:\\$value > 0}, '${2:message}'",
                "normalize" => "normalize: ${1:\\$value->trim()}",
                ComputedValues.Rule => "value: ${1:\\$value}",
                "pattern" => "pattern: /${1:^[a-z]+\\$}/",
                "one_of" or "not" => rule + ": [$1]",
                // factory(label) => try each $label |> ‸: Enter goes straight on to the types it can give back.
                TypeFactory.Rule => rule + "(${1:value}) => try each \\$$1 |> $2",
                _ => rule + ": $1",
            };
            return new CompletionItem
            {
                Label = rule,
                Kind = CompletionKind.Keyword,
                Detail = rule == TypeFactory.Rule ? "makes a value of a type made from this one" : rule == ComputedValues.Rule ? "what the value reads as" : "rule",
                Documentation = doc,
                InsertText = snippet,
                IsSnippet = true,
                ReplaceSpan = replace,
                SortText = sortGroup + rule,
                SuggestAgain = rule == TypeFactory.Rule,
            };
        }

        /// <summary>A factory's try each up to the caret: the names after its |&gt;, one per line too.</summary>
        private static readonly Regex FactoryItemsBefore = new Regex(@"(?:^|\n)[ \t]*factory\b[^\n]*?\btry[ \t]+each\b[^|\n]*\|>([\w \t,\r\n]*)$", RestrictOptions);

        /// <summary>
        /// The word at the caret among the types a type's factory tries (<c>factory(label) =&gt; try each $label |&gt; NumberEntry, ‸</c>,
        /// one per line too), and the names already written, or null when the caret isn't there.
        /// </summary>
        private static (TextSpan Replace, HashSet<string> Listed)? FactoryItemsAt(DocumentAnalysis analysis, MarkupElement owner, int offset)
        {
            string text = analysis.Source.Text;
            int open = owner.ContentSpan.Start;
            if (offset < open || offset > text.Length) return null;
            Match match = FactoryItemsBefore.Match(text, open, offset - open);
            if (!match.Success || match.Index + match.Length != offset) return null;
            int start = offset;
            while (start > 0 && Lexer.IsIdentChar(text[start - 1])) start--;
            int end = offset;
            while (end < text.Length && Lexer.IsIdentChar(text[end])) end++;
            // Every name written counts as listed, before the caret and after it up to the _ => line or the type's }, except the one being replaced.
            int stop = offset;
            while (stop < text.Length && (Lexer.IsIdentChar(text[stop]) || text[stop] is ' ' or '\t' or ',' or '\r' or '\n') && !(text[stop] == '_' && (stop + 1 >= text.Length || !Lexer.IsIdentChar(text[stop + 1])))) stop++;
            string list = match.Groups[1].Value + text.Substring(offset, stop - offset);
            string current = text.Substring(start, end - start);
            var listed = NameList.Split(list).Select(n => n.Name).Where(n => n != current).ToHashSet(StringComparer.Ordinal);
            return (TextSpan.FromBounds(start, end), listed);
        }

        /// <summary>The types made from <paramref name="owner"/> that its factory doesn't try yet, in the order found.</summary>
        private static List<CompletionItem> FactoryItemCompletions(DocumentAnalysis analysis, MarkupElement owner, TextSpan replace, HashSet<string> listed)
        {
            string parent = owner.GetAttributeValue("name")?.Trim();
            if (string.IsNullOrEmpty(parent)) return new List<CompletionItem>();
            return analysis.FactoryCandidates(parent).Where(name => !listed.Contains(name)).Select((name, i) => new CompletionItem
            {
                Label = name,
                Kind = CompletionKind.Constant,
                Detail = $"made from {parent}",
                Documentation = $"`type {name} with [{parent}]`: a value {parent}'s factory can give back.",
                ReplaceSpan = replace,
                SortText = i.ToString("D3"),
            }).ToList();
        }

        private CompletionItem BodyFnItem(TextSpan replace) => new CompletionItem
        {
            Label = "fn",
            Kind = CompletionKind.Keyword,
            Detail = "method",
            Documentation = Catalog.GetElement("fn")?.Description,
            InsertText = CodeStatementSnippet("fn"),
            IsSnippet = true,
            ReplaceSpan = replace,
            SortText = "2fn",
        };

        /// <summary>After <c>timestamps: </c>, true and false; after <c>hidden: [</c> and the other field lists, the model's fields.</summary>
        private List<CompletionItem> ModelSettingValueCompletions(DocumentAnalysis analysis, MarkupElement model, string setting, int start, int offset)
        {
            string text = analysis.Source.Text;
            while (start < offset && char.IsWhiteSpace(text[start])) start++;
            int wordStart = Math.Max(start, WordStart(text, offset));
            int wordEnd = offset;
            while (wordEnd < text.Length && Lexer.IsIdentChar(text[wordEnd])) wordEnd++;
            TextSpan replace = TextSpan.FromBounds(wordStart, wordEnd);
            AttributeInfo option = Catalog.GetElement(model.Name)?.GetAttribute(setting);
            if (model.Name == "job" && FieldNameType.Of(option) is not { IsSelf: true }) return null;
            if (ScalarSettingCompletions(setting, start, text, wordStart, replace, option) is List<CompletionItem> scalars) return scalars;
            if (FieldNameType.Of(option) is not { IsSelf: true } names) return new List<CompletionItem>();

            int beforeWord = wordStart;
            if (beforeWord > start && text[beforeWord - 1] is '\'' or '"') beforeWord--;
            while (beforeWord > start && char.IsWhiteSpace(text[beforeWord - 1])) beforeWord--;
            bool single = !names.IsList;
            bool startList = !single && wordStart == start;
            var position = new FieldListPosition(text, start, offset, wordStart, wordEnd, beforeWord, startList, single);
            if (CheckFieldListPosition(position, model, setting, ref replace) is List<CompletionItem> invalid) return invalid;

            // Composite indexes may reuse a column in another group. Exclude only siblings of the current item.
            HashSet<string> listed = new(StringComparer.Ordinal);
            if (!single && !startList)
            {
                if (!CollectSiblingFields(position, model, setting, names, listed)) return new List<CompletionItem>();
            }
            return analysis.ModelOptionFields(model, setting).Where(f => !listed.Contains(f.Name)).Select((f, i) => new CompletionItem
            {
                Label = f.Name, Kind = CompletionKind.Field, Detail = f.DeclaredType ?? f.Shape.Display(), Documentation = f.Description,
                InsertText = startList ? "[" + f.Name + "]" : null,
                ReplaceSpan = replace, SortText = i.ToString("D3"),
            }).ToList();
        }

        private readonly record struct FieldListPosition(string Text, int Start, int Offset, int WordStart, int WordEnd, int BeforeWord, bool StartList, bool Single);

        private List<CompletionItem> ScalarSettingCompletions(string setting, int start, string text, int wordStart, TextSpan replace, AttributeInfo option)
        {
            if (option?.Kind == AttributeKind.Bool)
            {
                return wordStart == start ? new[] { "true", "false" }.Select(v => new CompletionItem
                {
                    Label = v, Kind = CompletionKind.Value, Detail = setting, ReplaceSpan = replace, SortText = v == "true" ? "0" : "1",
                }).ToList() : new List<CompletionItem>();
            }
            if (option?.Type != null && WordUnion.Words(option.Type) is { Count: > 0 } words && FieldNameType.Of(option) == null)
            {
                // extra: drop|keep|error: one of its words, bare or in the quotes typed.
                int quote = wordStart > start && text[wordStart - 1] is '\'' or '"' ? 1 : 0;
                if (wordStart - quote != start) return new List<CompletionItem>();
                return words.Select((w, i) => new CompletionItem
                {
                    Label = w, Kind = CompletionKind.Value, Detail = setting, ReplaceSpan = replace, FilterText = w, SortText = i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture),
                }).ToList();
            }
            return null;
        }

        private bool CollectSiblingFields(in FieldListPosition position, MarkupElement model, string setting, FieldNameType names, HashSet<string> listed)
        {
            int depth = 0;
            for (int i = position.Start; i < position.Offset; i++)
            {
                if (position.Text[i] == '[') depth++;
                else if (position.Text[i] == ']') depth--;
            }
            if (depth < 1 || depth > (names.Shape == FieldNameShape.Groups ? 2 : 1)) return false;
            MarkupAttribute attr = model.GetAttribute(setting);
            int limit = attr?.Span.End ?? position.Offset;
            int groupStart = depth == 1 ? position.Start : position.Text.LastIndexOf('[', position.BeforeWord - 1);
            int level = depth - 1;
            for (int i = groupStart; i < limit;)
            {
                char ch = position.Text[i++];
                if (ch == '[') level++;
                else if (ch == ']' && --level < depth) break;
                else if (level == depth && Lexer.IsIdentStart(ch))
                {
                    int first = i - 1;
                    while (i < limit && Lexer.IsIdentChar(position.Text[i])) i++;
                    if (first != position.WordStart || i != position.WordEnd) listed.Add(position.Text[first..i]);
                }
            }
            return true;
        }

        private List<CompletionItem> CheckFieldListPosition(in FieldListPosition position, MarkupElement model, string setting, ref TextSpan replace)
        {
            if (position.StartList)
            {
                // Before the opening bracket, accepting a field should create a valid list.
                int next = position.WordEnd;
                while (next < position.Text.Length && position.Text[next] is ' ' or '\t') next++;
                if (position.Text.AsSpan(next).StartsWith("[]", StringComparison.Ordinal))
                    replace = TextSpan.FromBounds(position.WordStart, next + 2);
                else if (model.GetAttribute(setting)?.Value?.SourceSpan is { Length: > 0 } value && value.Start >= position.Offset)
                    return new List<CompletionItem>();
                else if (next < position.Text.Length && position.Text[next] is not (',' or ')' or '}' or ';' or '\r' or '\n'))
                    return new List<CompletionItem>();
            }
            else if (position.Single ? position.BeforeWord != position.Start : position.BeforeWord <= position.Start || position.Text[position.BeforeWord - 1] is not ('[' or ','))
                return new List<CompletionItem>();
            return null;
        }

        /// <summary>Hover for a setting or rule line in a type or model block (<c>hidden:</c>, <c>min:</c>). A rule given to a type (<c>string(min: 1)</c>) is TypeArgumentHover's.</summary>
        private HoverResult TypeBodyHover(DocumentAnalysis analysis, int offset)
        {
            if (analysis.Markup.Syntax != SourceSyntax.Code)
            {
                return null;
            }
            MarkupElement owner = BlockOwnerAt(analysis, offset);
            MarkupAttribute line = owner?.Attributes.FirstOrDefault(a => a.NameSpan.Length > 0 && offset >= a.NameSpan.Start && offset <= a.NameSpan.End && a.NameSpan.Start >= owner.StartTagSpan.End);
            if (line != null && Catalog.GetElement(owner.Name)?.GetAttribute(line.Name) is AttributeInfo a)
            {
                string what = owner.Name == "model" && KScript.Syntax.Grammar.Lexicon.ModelSettingNames.Contains(line.Name) ? "model setting" : "rule";
                return new HoverResult($"**{a.Name}** ({what})\n\n{a.Description}{OptionsLine(a)}{DocsLink(owner.Name)}", line.NameSpan);
            }

            return null;
        }
    }
}
