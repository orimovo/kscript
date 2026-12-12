using KScript.Language.Analysis;
using KScript.Language.Catalog;
using KScript.Syntax;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;
using Group = System.Text.RegularExpressions.Group;

namespace KScript.Language.Features
{
    public sealed partial class LanguageService
    {
        private static readonly System.Text.RegularExpressions.Regex ParameterType =
            new System.Text.RegularExpressions.Regex(@"(?<![\w$'""])\$?[A-Za-z_]\w*\s*:\s*([A-Za-z_]\w*)");

        private static readonly HashSet<string> BuiltInTypeNames = new HashSet<string>(KType.Declarable.Append(KType.Any), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Type names, built-in and declared: params="count: int", &lt;let type="uuid(v: 4)"&gt;, field types, and the
        /// types a &lt;type&gt; is named and built on (<c>type Admin with [User, Auditable]</c>).
        /// </summary>
        private static void AddTypeNameTokens(DocumentAnalysis analysis, List<SemanticToken> tokens)
        {
            var names = new TypeNameTokens(analysis, tokens);

            foreach (MarkupElement e in analysis.Markup.DescendantElements())
            {
                names.AddMemberTypes(e);
                names.AddDeclaredTypes(e);
            }
        }

        private sealed class TypeNameTokens(DocumentAnalysis analysis, List<SemanticToken> tokens)
        {
            private readonly HashSet<string> declared = new HashSet<string>(analysis.Symbols.Where(s => s.EnumValues != null || s.Shape?.Type == KType.Type).Select(s => s.Name), StringComparer.Ordinal);
            private bool IsType(string name) => BuiltInTypeNames.Contains(name) || declared.Contains(name) || name is ComponentScript.Contract or ComponentScript.StyleContract or MaskContract.Contract;
            private readonly HashSet<string> errors = analysis.Symbols.Where(s => s.Shape?.Type == KType.ErrorType).Select(s => s.Name)
                .Concat(KScript.Runtime.ErrorTypes.BuiltIn.Keys).ToHashSet(StringComparer.Ordinal);

            public void AddMemberTypes(MarkupElement e)
            {
                if (e.Name == "fn" && e.GetAttribute("params")?.Value is DecodedText ps)
                {
                    foreach (System.Text.RegularExpressions.Match m in ParameterType.Matches(ps.Value))
                    {
                        Group g = m.Groups[1];
                        if (IsType(g.Value))
                        {
                            tokens.Add(new SemanticToken(ps.ToSource(new TextSpan(g.Index, g.Length)), SemanticTokenType.Type, SemanticTokenModifiers.None));
                        }
                    }
                }
                // A migration column's type (Field(type: string), AddField(type: int)) is coloured as a type too.
                if (e.Name is "let" or "set" or "state" or "const" or "field" && e.GetAttribute("type")?.Value is DecodedText type)
                {
                    AddTypeWords(type, IsType, tokens);
                }
                // $kind: RuleKind = at, kind: RuleKind = in: a value of the variable's or field's enum, read from the text as written.
                if (e.Name is "let" or "set" or "state" or "const" or "field" && e.GetAttribute("type")?.Value is DecodedText enumType
                    && (e.GetAttribute("value") ?? e.GetAttribute("default"))?.Value is DecodedText enumValue)
                {
                    AddEnumValueWords(analysis, enumType.Value, enumValue, tokens);
                }
                // A migration column's own type words include enum (Field(type: enum, values: [...])).
                if (e.Name is "Field" or "AddField" or "ChangeField" && e.GetAttribute("type")?.Value is DecodedText columnType)
                {
                    AddTypeWords(columnType, name => IsType(name) || KScript.Data.Migrations.ColumnSpec.KindOf(name) != null, tokens);
                }
                if (e.Name == "fn" && e.GetAttribute("returns")?.Value is DecodedText returns)
                {
                    AddTypeWords(returns, IsType, tokens);
                }
            }

            public void AddDeclaredTypes(MarkupElement e)
            {
                if (e.Name is "type" or "error" or "model")
                {
                    MarkupAttribute inheritance = e.GetAttribute(e.Name == "model" ? "with" : "extends");
                    if (inheritance?.Value is DecodedText bases)
                    {
                        if (analysis.Markup.Syntax == SourceSyntax.Code && inheritance.NameSpan.Length > 0)
                            tokens.Add(new SemanticToken(inheritance.NameSpan, SemanticTokenType.Keyword, SemanticTokenModifiers.None));
                        AddTypeWords(bases, e.Name == "error" ? errors.Contains : IsType, tokens);
                    }
                }
                if (e.Name == "type")
                {
                    if (e.GetAttribute("with")?.Value is DecodedText with)
                    {
                        AddTypeWords(with, IsType, tokens);
                    }
                    if (e.GetAttribute("name")?.Value is DecodedText typeName)
                    {
                        AddTypeWords(typeName, IsType, tokens, SemanticTokenModifiers.Declaration);
                    }
                }
                if (e.Name == "enum" && e.GetAttribute("name")?.Value is DecodedText enumName)
                {
                    AddTypeWords(enumName, IsType, tokens, SemanticTokenModifiers.Declaration);
                }
                // Each value the enum lists is an enum member, whatever the word: at, in or for is a value here, not a keyword.
                if (e.Name == "enum" && e.GetAttribute("values")?.Value is DecodedText values)
                {
                    foreach (KScript.Metadata.EnumValues.Written value in KScript.Metadata.EnumValues.Check(values.Value))
                    {
                        if (value.Problem == null)
                            tokens.Add(new SemanticToken(values.ToSource(new TextSpan(value.Start, value.Name.Length)), SemanticTokenType.EnumMember, SemanticTokenModifiers.Declaration));
                    }
                }
            }
        }

        /// <summary>
        /// The words of a variable's or field's value that are its enum's values, written bare: <c>$kind: RuleKind = at</c>,
        /// <c>$kinds: RuleKind[] = [at, in]</c>.
        /// </summary>
        private static void AddEnumValueWords(DocumentAnalysis analysis, string type, DecodedText value, List<SemanticToken> tokens)
        {
            string name = type.Trim().TrimEnd('?');
            if (name.EndsWith("[]", StringComparison.Ordinal)) name = name[..^2];
            if (analysis.Symbols.FirstOrDefault(s => s.EnumValues != null && s.Name == name) is not Symbol symbol) return;
            foreach ((string word, int start) in KScript.Metadata.NameList.Split(value.Value))
            {
                if (KScript.Metadata.EnumValues.IsWord(word) && symbol.EnumValues.Contains(word, StringComparer.OrdinalIgnoreCase))
                    tokens.Add(new SemanticToken(value.ToSource(new TextSpan(start, word.Length)), SemanticTokenType.EnumMember, SemanticTokenModifiers.None));
            }
        }

        /// <summary>The type names in a type's text (<c>uuid(v: 4)[]?</c>, <c>User, Auditable</c>), skipping what's inside its arguments.</summary>
        private static void AddTypeWords(DecodedText text, Func<string, bool> isType, List<SemanticToken> tokens, SemanticTokenModifiers modifiers = SemanticTokenModifiers.None)
        {
            string s = text.Value;
            int depth = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '(')
                {
                    depth++;
                    continue;
                }
                if (c == ')')
                {
                    depth = Math.Max(0, depth - 1);
                    continue;
                }
                if (depth > 0 || !Lexer.IsIdentStart(c) || (i > 0 && Lexer.IsIdentChar(s[i - 1])))
                {
                    continue;
                }
                int end = i;
                while (end < s.Length && Lexer.IsIdentChar(s[end]))
                {
                    end++;
                }
                if (isType(s.Substring(i, end - i)))
                {
                    tokens.Add(new SemanticToken(text.ToSource(new TextSpan(i, end - i)), SemanticTokenType.Type, modifiers));
                }
                i = end - 1;
            }
        }

        /// <summary>The lookups every token pass shares, built once per document.</summary>
        private sealed class TokenScan
        {
            public TokenScan(DocumentAnalysis analysis)
            {
                Analysis = analysis;
                BareQuoted = analysis.BareQuotedReferences;
                Money = analysis.MoneyLiterals.Values.Distinct().ToDictionary(span => span.Start);
                // The words of every enum in reach, and where a word is an error: a bare word the checker accepted is one of them.
                EnumWords = analysis.Symbols.Where(s => s.EnumValues != null).SelectMany(s => s.EnumValues).ToHashSet(StringComparer.OrdinalIgnoreCase);
                ErrorStarts = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Span.Start).ToHashSet();
                References = new Dictionary<int, SymbolReference>();
                foreach (SymbolReference r in analysis.References.Where(reference => !reference.InDocComment))
                {
                    References.TryAdd(r.Span.Start, r);
                }
            }

            public DocumentAnalysis Analysis { get; }
            public HashSet<TextSpan> BareQuoted { get; }
            public Dictionary<int, TextSpan> Money { get; }
            public HashSet<string> EnumWords { get; }
            public HashSet<int> ErrorStarts { get; }
            public Dictionary<int, SymbolReference> References { get; }
        }

        /// <summary>What one expression region contributes to the token pass.</summary>
        private readonly struct RegionScan
        {
            public RegionScan(TokenScan scan, ExpressionRegion region)
            {
                Scan = scan;
                Region = region;
                Text = region.Source.Value;
                foreach (ExprNode root in region.Nodes)
                {
                    foreach (ExprNode node in root.DescendantsAndSelf())
                    {
                        switch (node)
                        {
                            case LiteralNode literal when literal.Template?.Expressions.Any() == true:
                                Literals.Add(literal);
                                break;
                            case CastNode cast:
                                Casts.Add(cast);
                                break;
                            case ThrowNode thrown:
                                Throws.Add(thrown);
                                break;
                        }
                    }
                }
                foreach (TextSpan span in region.CodeSpans)
                    if (!scan.BareQuoted.Contains(region.Source.ToSource(span))) CodeSpans.Add(span);
            }

            public TokenScan Scan { get; }
            public ExpressionRegion Region { get; }
            public string Text { get; }
            public List<LiteralNode> Literals { get; } = new();
            public List<CastNode> Casts { get; } = new();
            public List<ThrowNode> Throws { get; } = new();
            public List<TextSpan> CodeSpans { get; } = new();
            /// <summary>Starts of the quoted strings and slash paths the parser split into text and code.</summary>
            public HashSet<int> Interpolated { get; } = new HashSet<int>();
        }

        /// <summary>
        /// Tokens for KScript expressions, page commands, component tags and live directives.
        /// The editor's XML/HTML grammar colours the surrounding markup.
        /// </summary>
        public List<SemanticToken> GetSemanticTokens(DocumentAnalysis analysis)
        {
            List<SemanticToken> tokens = new List<SemanticToken>();
            TokenScan scan = new TokenScan(analysis);
            foreach (TextSpan span in scan.BareQuoted)
                tokens.Add(new SemanticToken(span, SemanticTokenType.String, SemanticTokenModifiers.None));
            foreach (NamedColumn column in analysis.NamedColumns)
                tokens.Add(new SemanticToken(column.Span, SemanticTokenType.Property, SemanticTokenModifiers.None));
            foreach (ExpressionRegion region in analysis.Regions)
                AddRegionTokens(new RegionScan(scan, region), tokens);
            AddReferenceTokens(analysis, scan.BareQuoted, tokens);
            AddMarkupElementTokens(analysis, tokens);
            AddTypeNameTokens(analysis, tokens);
            AddMaskLayoutTokens(analysis, tokens);
            AddCodeCallTokens(analysis, tokens);
            AddOneOfTokens(analysis, tokens);
            AddSignatureTokens(analysis, tokens);
            return WithoutOverlaps(tokens.Where(t => t.Span.Length > 0).GroupBy(t => t.Span.Start).Select(g => g.First()).OrderBy(t => t.Span.Start));
        }

        private void AddRegionTokens(in RegionScan region, List<SemanticToken> tokens)
        {
            AddTemplateTokens(region, tokens);
            foreach (TextSpan code in region.CodeSpans)
                AddCodeSpanTokens(region, code, tokens);
        }

        /// <summary>
        /// The lexer returns one token for a quoted string or slash path. The parser has already
        /// distinguished its executable parts from literal text (including SQL and escaped braces).
        /// </summary>
        private static void AddTemplateTokens(in RegionScan region, List<SemanticToken> tokens)
        {
            foreach (LiteralNode literal in region.Literals)
            {
                List<TemplateSegment> parts = literal.Template.Segments;
                // Segment spans omit the opening quote. Unlike the literal node's span, they also
                // exclude any parentheses around the literal, so this is the lexer's token start.
                region.Interpolated.Add(parts[0].Span.Start - (literal.Kind == LiteralKind.String ? 1 : 0));
                foreach (TemplateSegment part in parts)
                {
                    if (part.Kind == TemplateSegmentKind.Text)
                    {
                        tokens.Add(new SemanticToken(region.Region.Source.ToSource(part.Span), SemanticTokenType.String, SemanticTokenModifiers.None));
                    }
                    else if (part.Node != null && !region.Scan.BareQuoted.Contains(region.Region.Source.ToSource(part.Span)))
                    {
                        region.CodeSpans.Add(part.Node.Span);
                    }
                }
            }
        }

        private void AddCodeSpanTokens(in RegionScan region, TextSpan code, List<SemanticToken> tokens)
        {
            List<Token> list = Lexer.Tokenize(region.Text, code.Start, Math.Min(code.End, region.Text.Length));
            for (int i = 0; i < list.Count; i++)
            {
                TextSpan span = region.Region.Source.ToSource(list[i].Span);
                if (region.Scan.Money.TryGetValue(span.Start, out TextSpan amount))
                {
                    tokens.Add(new SemanticToken(amount, SemanticTokenType.Number, SemanticTokenModifiers.None));
                    while (i + 1 < list.Count && region.Region.Source.ToSource(list[i + 1].Span.Start) < amount.End) i++;
                    continue;
                }
                if (TryClassifyToken(region, list, i, span, out SemanticTokenType type, out SemanticTokenModifiers modifiers))
                    tokens.Add(new SemanticToken(span, type, modifiers));
            }
        }

        /// <summary>The colour of the lexer token at <paramref name="i"/>, or false where it takes none.</summary>
        private bool TryClassifyToken(in RegionScan region, List<Token> list, int i, TextSpan span, out SemanticTokenType type, out SemanticTokenModifiers modifiers)
        {
            Token t = list[i];
            type = SemanticTokenType.String;
            modifiers = SemanticTokenModifiers.None;
            switch (t.Kind)
            {
                case TokenKind.Number:
                case TokenKind.Duration:
                    type = SemanticTokenType.Number;
                    return true;
                case TokenKind.String:
                    // A quoted value in a native type's form ('application/octet-stream', '/docs', '1.4.2') is coloured as a native.
                    // The token's text is what is inside the quotes.
                    if (region.Interpolated.Contains(t.Span.Start)) return false;
                    if (NativeLiterals.IsNative(t.Text)) modifiers = SemanticTokenModifiers.Native;
                    return true;
                case TokenKind.SlashPath:
                case TokenKind.FilePath:
                case TokenKind.Email:
                case TokenKind.Uuid:
                case TokenKind.Url:
                    modifiers = SemanticTokenModifiers.Native;
                    return !region.Interpolated.Contains(t.Span.Start);
                case TokenKind.Variable:
                    ClassifyVariable(region.Scan, span, out type, out modifiers);
                    return true;
                case TokenKind.Command:
                    bool builtIn = Catalog.GetCommand(t.Text) != null && region.Scan.Analysis.RootScope.LookupFunction(t.Text, int.MaxValue) == null;
                    type = SemanticTokenType.Function;
                    modifiers = builtIn ? SemanticTokenModifiers.DefaultLibrary : 0;
                    return true;
                case TokenKind.Identifier:
                    return TryClassifyIdentifier(region, list, i, span, out type, out modifiers);
                case TokenKind.Punctuation:
                    type = SemanticTokenType.Operator;
                    return !"()[]{},;:".Contains(t.Text);
                default:
                    // Regex: no token. One token would paint the whole regex one colour over the grammar, which
                    // colours its parts (anchors, groups, classes, quantifiers) as VS Code colours a JS regex.
                    return false;
            }
        }

        private static void ClassifyVariable(TokenScan scan, TextSpan span, out SemanticTokenType type, out SemanticTokenModifiers modifiers)
        {
            scan.References.TryGetValue(span.Start + 1, out SymbolReference r);
            type = r?.Symbol.Kind == SymbolKind.Parameter ? SemanticTokenType.Parameter : SemanticTokenType.Variable;
            modifiers = (r?.Symbol.IsConst == true ? SemanticTokenModifiers.Readonly : 0)
                | (r?.Symbol.Kind == SymbolKind.BuiltIn ? SemanticTokenModifiers.DefaultLibrary : 0)
                | (r?.IsDeclaration == true ? SemanticTokenModifiers.Declaration : 0);
        }

        private static bool TryClassifyIdentifier(in RegionScan region, List<Token> list, int i, TextSpan span, out SemanticTokenType type, out SemanticTokenModifiers modifiers)
        {
            Token t = list[i];
            Token prev = i > 0 ? list[i - 1] : default;
            Token next = i + 1 < list.Count ? list[i + 1] : default;
            if (TryClassifyWord(region, t, prev, next, span, out type, out modifiers)) return true;
            return TryClassifyByPosition(region, list, i, span, out type, out modifiers);
        }

        /// <summary>Identifiers the checker or the keyword list names: pattern literals, throw, cast types, enum words and keywords.</summary>
        private static bool TryClassifyWord(in RegionScan region, Token t, Token prev, Token next, TextSpan span, out SemanticTokenType type, out SemanticTokenModifiers modifiers)
        {
            TokenScan scan = region.Scan;
            modifiers = SemanticTokenModifiers.None;
            if (scan.References.TryGetValue(span.Start, out SymbolReference literal) && literal.IsPatternLiteral)
            {
                type = SemanticTokenType.String;
                modifiers = SemanticTokenModifiers.Native;
            }
            else if (t.Text == "throw" && region.Throws.Any(n => n.Span.Start == t.Span.Start))
            {
                type = SemanticTokenType.Keyword;
            }
            else if (region.Throws.Any(n => n.ErrorType != null && n.ErrorTypeSpan.Start == t.Span.Start))
            {
                type = SemanticTokenType.Type;
            }
            else if (prev.Text == "as" && region.Casts.Any(c => c.TypeSpan.Start == t.Span.Start))
            {
                type = SemanticTokenType.Type;
            }
            else if (scan.EnumWords.Contains(t.Text) && IsBareValue(prev, next) && !scan.References.ContainsKey(span.Start) && !scan.ErrorStarts.Contains(span.Start))
            {
                // $kind: RuleKind = at, @label(in), [at, from]: a value of an enum, written bare.
                type = SemanticTokenType.EnumMember;
            }
            else if (Lexer.Keywords.Contains(t.Text) || (t.Text == "as" && region.Casts.Any(c => c.OperatorSpan.Start == t.Span.Start)))
            {
                type = SemanticTokenType.Keyword;
            }
            else
            {
                type = default;
                return false;
            }
            return true;
        }

        /// <summary>Identifiers coloured by what surrounds them: after -> or ., before : ( or ., or a reference to a symbol.</summary>
        private static bool TryClassifyByPosition(in RegionScan region, List<Token> list, int i, TextSpan span, out SemanticTokenType type, out SemanticTokenModifiers modifiers)
        {
            Token t = list[i];
            Token prev = i > 0 ? list[i - 1] : default;
            Token next = i + 1 < list.Count ? list[i + 1] : default;
            modifiers = SemanticTokenModifiers.None;
            if (prev.Is("->") || prev.Is("?->") || (prev.Is("!") && i >= 2 && (list[i - 2].Is("->") || list[i - 2].Is("?->"))))
            {
                type = SemanticTokenType.Method;
                modifiers = SemanticTokenModifiers.DefaultLibrary;
            }
            else if (prev.Is(".") || prev.Is("?."))
            {
                type = SemanticTokenType.Property;
            }
            else if (next.Is(":"))
            {
                type = SemanticTokenType.Property;
                modifiers = SemanticTokenModifiers.Key;
            }
            else if (next.Is("("))
            {
                type = region.Scan.Analysis.RootScope.LookupFunction(t.Text, int.MaxValue) != null ? SemanticTokenType.Function : SemanticTokenType.Method;
            }
            else if (next.Is("."))
            {
                type = SemanticTokenType.Namespace;
            }
            else if (region.Scan.References.TryGetValue(span.Start, out SymbolReference r))
            {
                // Post->where(...): a type or model by name is a type, as where it is declared.
                type = r.Symbol.Kind == SymbolKind.Parameter ? SemanticTokenType.Parameter
                    : r.Symbol.IsTypeDeclaration || r.Symbol.Shape.Type == KType.Type || r.Symbol.EnumValues != null ? SemanticTokenType.Type
                    : SemanticTokenType.Variable;
                modifiers = r.IsDeclaration ? SemanticTokenModifiers.Declaration : 0;
            }
            else
            {
                type = default;
                return false;
            }
            return true;
        }

        /// <summary>Names declared in attributes (name="x", each="p", params="a, b") and function references.</summary>
        private static void AddReferenceTokens(DocumentAnalysis analysis, HashSet<TextSpan> bareQuoted, List<SemanticToken> tokens)
        {
            HashSet<int> covered = new HashSet<int>(tokens.Select(t => t.Span.Start));
            TextSpan[] suppressed = bareQuoted.OrderBy(span => span.Start).ToArray();
            int suppressedIndex = 0;
            foreach (SymbolReference r in analysis.References.Where(reference => !reference.InDocComment).OrderBy(reference => reference.Span.Start))
            {
                while (suppressedIndex < suppressed.Length && suppressed[suppressedIndex].End <= r.Span.Start)
                    suppressedIndex++;
                if (covered.Contains(r.Span.Start) || covered.Contains(r.Span.Start - 1)
                    || (suppressedIndex < suppressed.Length && suppressed[suppressedIndex].Contains(r.Span.Start)))
                {
                    continue;
                }
                SemanticTokenType type = r.Symbol.Kind switch
                {
                    SymbolKind.Function => SemanticTokenType.Function,
                    SymbolKind.Parameter => SemanticTokenType.Parameter,
                    SymbolKind.Import => SemanticTokenType.Namespace,
                    SymbolKind.FrontMatter => SemanticTokenType.Property,
                    SymbolKind.Field => SemanticTokenType.Property,
                    // A <type> or <enum> by name (Age in with [Age], or where it is declared) is coloured as a type.
                    _ when r.Symbol.Shape.Type == KType.Type || r.Symbol.EnumValues != null => SemanticTokenType.Type,
                    _ => SemanticTokenType.Variable,
                };
                tokens.Add(new SemanticToken(r.Span, type,
                    (r.IsDeclaration ? SemanticTokenModifiers.Declaration : 0) | (r.Symbol.IsConst ? SemanticTokenModifiers.Readonly : 0)));
            }
        }

        /// <summary>Component and page-command tags, and the live directives on their attributes.</summary>
        private static void AddMarkupElementTokens(DocumentAnalysis analysis, List<SemanticToken> tokens)
        {
            var pages = analysis.ComponentMarkup.Select(fragment => fragment.Markup);
            if (analysis.Kind != DocumentKind.Script) pages = pages.Prepend(analysis.Markup);
            var components = analysis.Links.Where(link => link.Kind == "component").Select(link => link.Span).ToHashSet();
            foreach (MarkupElement element in pages.SelectMany(page => page.DescendantElements()))
            {
                bool component = components.Contains(element.NameSpan);
                bool command = global::KScript.Pages.PageElementNames.KScript.Contains(element.Name);
                AddAttributeTokens(element, component, command, tokens);
                if (!component && !command) continue;
                var type = component ? SemanticTokenType.Type : SemanticTokenType.Keyword;
                var modifiers = component ? SemanticTokenModifiers.None : SemanticTokenModifiers.DefaultLibrary;
                tokens.Add(new SemanticToken(element.NameSpan, type, modifiers));
                if (element.EndNameSpan is TextSpan end) tokens.Add(new SemanticToken(end, type, modifiers));
            }
        }

        private static void AddAttributeTokens(MarkupElement element, bool component, bool command, List<SemanticToken> tokens)
        {
            foreach (MarkupAttribute attribute in element.Attributes)
            {
                bool directive = component
                    ? attribute.Name.Equals("live-id", StringComparison.OrdinalIgnoreCase) || global::KScript.Pages.TemplateContract.IsLoadCallback(attribute.Name)
                    : !command && global::KScript.Pages.LiveAttributes.IsDirective(attribute.Name);
                if (directive)
                    tokens.Add(new SemanticToken(attribute.NameSpan, SemanticTokenType.Keyword, SemanticTokenModifiers.DefaultLibrary));
                else if (component)
                    tokens.Add(new SemanticToken(attribute.NameSpan, SemanticTokenType.Property, SemanticTokenModifiers.None));
            }
        }

        /// <summary>
        /// A .kscript statement written as a call (Index(columns: [...]), Get(path: ...), Field(...)) is coloured as
        /// the built-in function it reads as. Lower-case statements (if, for, echo) are keywords the grammar colours.
        /// </summary>
        private void AddCodeCallTokens(DocumentAnalysis analysis, List<SemanticToken> tokens)
        {
            if (analysis.Markup.Syntax != SourceSyntax.Code) return;
            foreach (MarkupElement element in analysis.Markup.DescendantElements())
            {
                if (element.NameSpan.Length > 0 && char.IsUpper(element.Name[0]) && Catalog.GetElement(element.Name) != null
                    && analysis.Source.Text.AsSpan(element.NameSpan.Start, element.NameSpan.Length).SequenceEqual(element.Name))
                    tokens.Add(new SemanticToken(element.NameSpan, SemanticTokenType.Function, SemanticTokenModifiers.DefaultLibrary));
            }
        }

        /// <summary>One-of groups (add|remove: file) share one colour: their names where declared and passed, and their bars.</summary>
        private static void AddOneOfTokens(DocumentAnalysis analysis, List<SemanticToken> tokens)
        {
            if (analysis.OneOfSpans.Count == 0) return;
            var oneOf = analysis.OneOfSpans.GroupBy(span => span.Start).ToDictionary(g => g.Key, g => g.First());
            var marked = new HashSet<int>();
            for (int i = 0; i < tokens.Count; i++)
                if (oneOf.TryGetValue(tokens[i].Span.Start, out TextSpan part) && tokens[i].Span.Length == part.Length)
                {
                    tokens[i] = new SemanticToken(tokens[i].Span, tokens[i].Type, (tokens[i].Modifiers & ~SemanticTokenModifiers.Key) | SemanticTokenModifiers.OneOf);
                    marked.Add(part.Start);
                }
            foreach (TextSpan part in oneOf.Values.Where(p => !marked.Contains(p.Start)))
                tokens.Add(new SemanticToken(part, part.Length == 1 ? SemanticTokenType.Operator : SemanticTokenType.Parameter, SemanticTokenModifiers.OneOf));
        }

        /// <summary>Method signatures (fn label(): string;) are shown in italics, so a method with no body stands out from one with a body.</summary>
        private static void AddSignatureTokens(DocumentAnalysis analysis, List<SemanticToken> tokens)
        {
            foreach (MarkupElement fn in analysis.Markup.DescendantElements().Where(e => e.Name == "fn" && e.GetAttribute("signature") != null))
            {
                TextSpan whole = fn.Span;
                for (int i = 0; i < tokens.Count; i++)
                    if (tokens[i].Span.Start >= whole.Start && tokens[i].Span.End <= whole.End)
                        tokens[i] = new SemanticToken(tokens[i].Span, tokens[i].Type, tokens[i].Modifiers | SemanticTokenModifiers.Signature);
                if (fn.GetAttribute("name") is { Value: not null } name && !tokens.Any(t => t.Span.Start == name.Value.SourceSpan.Start))
                    tokens.Add(new SemanticToken(name.Value.SourceSpan, SemanticTokenType.Method, SemanticTokenModifiers.Declaration | SemanticTokenModifiers.Signature));
            }
        }

        /// <summary>
        /// A mask's layout is a picture, so each of its characters is coloured by what it matches: itself or a value like
        /// text, a regex like a regex, a fn(cell) like a function, and any (not part of the shape) dimmed like a comment.
        /// </summary>
        private static void AddMaskLayoutTokens(DocumentAnalysis analysis, List<SemanticToken> tokens)
        {
            if (analysis.Markup.Syntax != SourceSyntax.Code) return;
            foreach (MarkupElement type in analysis.Markup.DescendantElements().Where(e => e.Name == "type"))
            {
                if (MaskDeclaration.Read(type) is not MaskDeclaration mask) continue;
                foreach (MaskDeclaration.Cell cell in mask.Cells)
                {
                    SemanticTokenType colour = mask.MeaningOf(cell.Symbol) switch
                    {
                        MaskDeclaration.Meaning.Anything or MaskDeclaration.Meaning.Null => SemanticTokenType.Comment,
                        MaskDeclaration.Meaning.Link => SemanticTokenType.Operator,
                        MaskDeclaration.Meaning.Regex => SemanticTokenType.Regexp,
                        MaskDeclaration.Meaning.Test => SemanticTokenType.Function,
                        _ => SemanticTokenType.String,
                    };
                    tokens.Add(new SemanticToken(cell.Span, colour, SemanticTokenModifiers.None));
                }
            }
        }

        /// <summary>
        /// Whether a word between <paramref name="prev"/> and <paramref name="next"/> stands alone as a value: first in its
        /// code (a typed variable's value) or after =, (, [, a comma or a named argument's colon, and before the end of the value.
        /// </summary>
        private static bool IsBareValue(Token prev, Token next) =>
            (prev.Kind == TokenKind.EndOfInput || prev.Is("=") || prev.Is("(") || prev.Is("[") || prev.Is(",") || prev.Is(":") || prev.Is("==") || prev.Is("!="))
            && (next.Kind == TokenKind.EndOfInput || next.Is(",") || next.Is(")") || next.Is("]") || next.Is("}") || next.Is(";"));

        /// <summary>
        /// The protocol doesn't allow overlapping tokens, and editors drop them. Where one token holds another
        /// (@posts.list holding list), the outer one ends where the inner one starts; a token that only partly overlaps
        /// the one before it is left out.
        /// </summary>
        private static List<SemanticToken> WithoutOverlaps(IEnumerable<SemanticToken> sorted)
        {
            List<SemanticToken> kept = new List<SemanticToken>();
            foreach (SemanticToken token in sorted)
            {
                if (kept.Count > 0 && kept[^1] is SemanticToken last && token.Span.Start < last.Span.End)
                {
                    if (token.Span.End > last.Span.End) continue;
                    kept[^1] = new SemanticToken(TextSpan.FromBounds(last.Span.Start, token.Span.Start), last.Type, last.Modifiers);
                    if (kept[^1].Span.Length == 0) kept.RemoveAt(kept.Count - 1);
                }
                kept.Add(token);
            }
            return kept;
        }
    }
}
