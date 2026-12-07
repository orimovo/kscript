using KScript.Language.Analysis;
using KScript.Language.Features;
using KScript.Metadata;
using KScript.Syntax;
using KScript.Language.Formatting;
using KScript.Syntax.Grammar;

using static KScript.Language.Tests.TestHelpers;

namespace KScript.Language.Tests;

/// <summary>
/// An enum's values can be any word, keywords and word operators included (<c>enum RuleKind { at, from, in }</c>):
/// the editor colours each as an enum member, never a keyword, and the parser, checker and formatter read them as values.
/// </summary>
public class KeywordEnumValueTests
{
    private static readonly string[] Words =
    {
        "at", "from", "between", "in", "as", "to", "if", "elif", "else", "for", "while", "match", "when", "try", "catch",
        "finally", "throw", "return", "exit", "break", "continue", "wait", "guard", "not", "and", "or", "is", "step", "fn",
        "let", "set", "const", "import", "echo", "type", "enum", "model", "eq", "ne", "lt", "le", "gt", "ge",
    };

    private static List<string> Written(DocumentAnalysis analysis, SemanticTokenType type, SemanticTokenModifiers modifiers = SemanticTokenModifiers.None) =>
        new LanguageService().GetSemanticTokens(analysis)
            .Where(t => t.Type == type && (t.Modifiers & modifiers) == modifiers)
            .Select(t => analysis.Source[t.Span]).ToList();

    [Theory]
    [InlineData(", ")]
    [InlineData(",")]
    [InlineData(" ,   ")]
    [InlineData(",\t")]
    [InlineData("\n  ")]
    [InlineData(",\n  ")]
    public void Every_value_in_the_braces_is_an_enum_member_on_one_line_or_many(string separator)
    {
        string source = "/// Rule Kind.\nenum RuleKind { " + string.Join(separator, Words) + " }\n";
        DocumentAnalysis analysis = Analyze(source, "rule-kind.kscript");
        AssertClean(analysis);
        Assert.Equal(Words, Written(analysis, SemanticTokenType.EnumMember, SemanticTokenModifiers.Declaration));
        Assert.DoesNotContain(Written(analysis, SemanticTokenType.Keyword), Words.Contains);
        Assert.Equal(new[] { "RuleKind" }, Written(analysis, SemanticTokenType.Type));
    }

    [Fact]
    public void Kyles_enum_is_three_enum_members()
    {
        DocumentAnalysis analysis = Analyze("/// Rule Kind.\nenum RuleKind { at, from, between }\n", "rule-kind.kscript");
        AssertClean(analysis);
        Assert.Equal(new[] { "at", "from", "between" }, Written(analysis, SemanticTokenType.EnumMember, SemanticTokenModifiers.Declaration));
    }

    [Theory]
    [InlineData("$kind: RuleKind = at", "at")]
    [InlineData("$kind: RuleKind = in", "in")]
    [InlineData("$kind: RuleKind=and", "and")]
    [InlineData("$kinds: RuleKind[] = [at, in]", "at,in")]
    [InlineData("$maybe: RuleKind? = for", "for")]
    [InlineData("echo @label(in)", "in")]
    [InlineData("echo @label( not )", "not")]
    [InlineData("echo @label(kind: or)", "or")]
    [InlineData("echo @label(kind:step)", "step")]
    [InlineData("echo @join([at, in, catch])", "at,in,catch")]
    [InlineData("echo @join([ for ,match ])", "for,match")]
    public void A_bare_value_named_like_a_keyword_is_an_enum_member_where_it_is_used(string line, string values)
    {
        string source = "enum RuleKind { at, from, in, not, and, or, step, catch, for, match }\n"
            + "fn label(kind: RuleKind): string => \"rule {$kind}\"\n"
            + "fn join(kinds: RuleKind[]): string => $kinds->join(', ')\n"
            + line + "\n";
        DocumentAnalysis analysis = Analyze(source, "rules.kscript");
        AssertClean(analysis);
        int usage = source.IndexOf(line, StringComparison.Ordinal);
        List<string> used = new LanguageService().GetSemanticTokens(analysis)
            .Where(t => t.Type == SemanticTokenType.EnumMember && t.Span.Start >= usage)
            .Select(t => analysis.Source[t.Span]).ToList();
        Assert.Equal(values.Split(','), used);
    }

    [Fact]
    public void A_fields_default_named_like_a_keyword_is_an_enum_member()
    {
        DocumentAnalysis analysis = Analyze("enum RuleKind { at, in }\n\ntype Rule {\n  kind: RuleKind = in\n}\n", "rule.kscript");
        AssertClean(analysis);
        Assert.Equal(new[] { "at", "in", "in" }, Written(analysis, SemanticTokenType.EnumMember));
    }

    [Fact]
    public void Keywords_outside_an_enum_stay_keywords()
    {
        DocumentAnalysis analysis = Analyze("enum RuleKind { at, in }\nfor $n in [1, 2] {\n  echo $n in [1] and true\n}\n", "loop.kscript");
        Assert.Equal(new[] { "at", "in" }, Written(analysis, SemanticTokenType.EnumMember));
    }

    [Theory]
    [InlineData("@label(in)", "@label(in)")]
    [InlineData("@label(not)", "@label(not)")]
    [InlineData("@label(kind: and)", "@label(kind:and)")]
    [InlineData("[at, or, step, catch]", "[at or step catch]")]
    [InlineData("{ kind: in }", "{kind:in}")]
    public void A_word_operator_standing_alone_in_a_list_is_a_bare_word(string source, string expected)
    {
        ParseResult result = ExpressionParser.ParseExpression(source);
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(expected, Print(result.Root));
    }

    [Theory]
    [InlineData("@label(not $ready)", "@label((not $ready))")]
    [InlineData("[$a in $b, $c and $d]", "[(in $a $b) (and $c $d)]")]
    public void Word_operators_with_operands_are_still_operators(string source, string expected)
    {
        ParseResult result = ExpressionParser.ParseExpression(source);
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(expected, Print(result.Root));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("null")]
    public void True_false_and_null_cannot_be_enum_values(string word)
    {
        DocumentAnalysis analysis = Analyze($"enum Answer {{ yes, {word} }}\n", "answer.kscript");
        Diagnostic error = Assert.Single(analysis.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(EnumValues.Literal(word).Code, error.Message);
        Assert.Equal(word, analysis.Source[error.Span]);
    }

    [Theory]
    [InlineData("in")]
    [InlineData("and")]
    [InlineData("or")]
    [InlineData("not")]
    [InlineData("step")]
    public void A_line_that_ends_with_a_keyword_value_is_not_joined_to_the_next(string word)
    {
        string source = $"enum RuleKind {{ at, {word} }}\n\nfn pick() {{\n  $kind: RuleKind = {word}\n  echo $kind\n}}\n";
        FormatResult result = Formatter.Format(source, "pick.kscript");
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(source, result.Text);
        Assert.True(StatementLines.EndsWithContinuation($"$ready = $a {word}"));
        Assert.False(StatementLines.EndsWithContinuation($"$kind: RuleKind = {word}"));
        Assert.False(StatementLines.EndsWithContinuation($"@label(kind: {word}"));
    }
}
