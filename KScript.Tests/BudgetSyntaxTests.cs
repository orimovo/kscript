using KScript.Syntax;
using KScript.Syntax.Grammar;
using KScript.Syntax.Markup;

namespace KScript.Tests;

/// <summary>
/// Kyle (7 December 2026): new syntax can't merge without a performance budget. Built-in methods, commands and
/// statements have theirs in benchmarks/budgets.json (<see cref="BuiltInBudgetTests"/>); the language's own syntax is
/// what runs them, so it is held to <c>budget(...) { }</c> blocks in the samples' test files instead. Every kind of
/// expression the parser makes, every operator and every flow statement has to appear inside one, so a new one fails
/// <see cref="Every_piece_of_syntax_is_inside_a_budget"/> until a budget runs it.
/// </summary>
public class BudgetSyntaxTests
{
    /// <summary>Expression kinds that are never run: a parse error.</summary>
    private static readonly HashSet<string> NeverRun = new(StringComparer.Ordinal) { nameof(ErrorNode) };

    /// <summary>Statements a budget can't time: exit ends the script, wait only sleeps.</summary>
    private static readonly HashSet<string> Untimed = new(StringComparer.Ordinal) { "exit", "wait" };

    /// <summary>Every kind of expression node the parser makes.</summary>
    public static IEnumerable<string> ExpressionKinds() => typeof(ExprNode).Assembly.GetTypes()
        .Where(t => t.IsSubclassOf(typeof(ExprNode)) && !t.IsAbstract && !NeverRun.Contains(t.Name))
        .Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal);

    /// <summary>
    /// Every operator with a meaning of its own, written as .kscript writes it: the XML spellings (lt, eq...) and the
    /// unexplained symbols (&amp;&amp;, the ? and : of a conditional, which <see cref="ExpressionKinds"/> covers) are left out.
    /// </summary>
    public static IEnumerable<string> Operators() => OperatorTable.All
        .Where(o => o.Kind != OperatorKind.Punctuation && o.Summary != null)
        .Where(o => !(o.Word && o.Kind is OperatorKind.Comparison or OperatorKind.Equality && o.Text != "in"))
        .Select(o => o.Text);

    /// <summary>Every statement that runs code (if, for, try, return, echo...), as opposed to declaring something.</summary>
    public static IEnumerable<string> Statements() => Lexicon.Statements
        .Where(s => s.Kind is StatementKind.Flow or StatementKind.Continuation or StatementKind.Value && !Untimed.Contains(s.Word))
        .Select(s => s.Word);

    /// <summary>What the budgets in the samples' test files hold: expression kinds, operators and statements.</summary>
    internal static (HashSet<string> Kinds, HashSet<string> Operators, HashSet<string> Statements, int Budgets) Budgeted()
    {
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        var operators = new HashSet<string>(StringComparer.Ordinal);
        var statements = new HashSet<string>(StringComparer.Ordinal);
        var symbols = OperatorTable.All.Select(o => o.Text).ToHashSet(StringComparer.Ordinal);
        int count = 0;
        string samples = Path.Combine(Conventions.CliConventionTests.RepoRoot(), "samples");
        foreach (string file in Directory.EnumerateFiles(samples, "*.test.kscript", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(file);
            MarkupDocument document = CodeParser.Parse(text);
            foreach (MarkupElement budget in Elements(document.Children).Where(e => e.Name == "budget"))
            {
                count++;
                foreach (MarkupElement e in Elements(budget.Children))
                {
                    statements.Add(e.Name);
                    foreach (MarkupAttribute a in e.Attributes) Add(ExpressionParser.ParseExpression(a.Value?.Value), kinds);
                    foreach (MarkupText t in e.Children.OfType<MarkupText>()) Add(ExpressionParser.ParseStatements(t.Value), kinds);
                }
                // Operators are read from the block's own text, token by token, so text inside strings doesn't count.
                var lexer = new Lexer(text, budget.Span.Start, budget.Span.End);
                for (Token token = lexer.Next(); token.Kind != TokenKind.EndOfInput; token = lexer.Next())
                    if (symbols.Contains(token.Text)) operators.Add(token.Text);
            }
        }
        return (kinds, operators, statements, count);
    }

    private static IEnumerable<MarkupElement> Elements(IEnumerable<MarkupNode> nodes)
    {
        foreach (MarkupElement e in nodes.OfType<MarkupElement>())
        {
            yield return e;
            foreach (MarkupElement inner in Elements(e.Children.Concat(e.FunctionBlocks))) yield return inner;
        }
    }

    private static void Add(ParseResult parsed, HashSet<string> kinds)
    {
        // An attribute that isn't an expression (a name, a template) reads as an error: it holds no syntax to count.
        if (parsed.Errors.Count > 0) return;
        var stack = new Stack<ExprNode>(parsed.Nodes.Where(n => n != null));
        while (stack.Count > 0)
        {
            ExprNode node = stack.Pop();
            kinds.Add(node.GetType().Name);
            foreach (ExprNode child in node.Children ?? Enumerable.Empty<ExprNode>())
                if (child != null) stack.Push(child);
        }
    }

    [Fact]
    public void Every_piece_of_syntax_is_inside_a_budget()
    {
        var (kinds, operators, statements, count) = Budgeted();
        Assert.True(count > 0, "No budget(...) blocks were found in the samples' test files.");
        var missing = ExpressionKinds().Where(k => !kinds.Contains(k)).Select(k => "expression " + k)
            .Concat(Operators().Where(o => !operators.Contains(o)).Select(o => "operator " + o))
            .Concat(Statements().Where(s => !statements.Contains(s)).Select(s => "statement " + s))
            .ToList();
        Assert.True(missing.Count == 0,
            "This syntax runs in no budget(...) block, so nothing fails when it gets slower. Use it inside one in samples/scripts/tests/performance/ "
            + "(budget(runs: ..., within: ..., allocates: ...) { ... } in a test):\n" + string.Join("\n", missing));
    }

    [Fact]
    public void The_guard_sees_syntax_in_a_budget()
    {
        Assert.Contains("BinaryNode", ExpressionKinds());
        Assert.Contains("??", Operators());
        Assert.DoesNotContain("lt", Operators());
        Assert.Contains("for", Statements());
        Assert.DoesNotContain("exit", Statements());
    }
}
