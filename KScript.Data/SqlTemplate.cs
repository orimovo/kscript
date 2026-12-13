using KScript.Runtime;
using KScript.Syntax;
using KScript.Syntax.Markup;

namespace KScript.Data
{
    /// <summary>Only the SQL shape and expression syntax are shared. Values always come from the calling scope.</summary>
    internal sealed class SqlTemplate
    {
        private readonly Dialect dialect;
        private readonly string scalarSql;
        private readonly List<Parameter> parameters = new();
        private readonly string tail;

        private sealed record Parameter(string Prefix, DecodedText Text, ParseResult Parse, OldSpelling Old);

        internal SqlTemplate(string sql, Dialect dialect)
        {
            this.dialect = dialect;
            var scalar = new System.Text.StringBuilder();
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < sql.Length; i++)
            {
                char ch = sql[i];
                if (ch == '{' && i + 1 < sql.Length && sql[i + 1] == '{')
                {
                    text.Append('{');
                    i++;
                    continue;
                }
                if (ch == '}' && i + 1 < sql.Length && sql[i + 1] == '}')
                {
                    text.Append('}');
                    i++;
                    continue;
                }
                if (ch != '{')
                {
                    text.Append(ch);
                    continue;
                }
                int depth = 1;
                int j = i + 1;
                char quote = '\0';
                for (; j < sql.Length && depth > 0; j++)
                {
                    char x = sql[j];
                    if (quote != '\0')
                    {
                        if (x == quote) quote = '\0';
                        continue;
                    }
                    if (x is '\'' or '"') quote = x;
                    else if (x == '{') depth++;
                    else if (x == '}') depth--;
                }
                if (depth > 0) throw new KScriptException("This @sql has a { without its }. Write {{ for a brace.", ErrorTypes.Syntax);
                string expression = sql.Substring(i + 1, j - i - 2).Trim();
                if (expression.Length == 0) throw new KScriptException("This @sql has an empty { }. Write {{ }} for braces.", ErrorTypes.Syntax);
                string prefix = text.ToString();
                text.Clear();
                var parsed = ExpressionParser.ParseExpression(expression);
                var old = parsed.Success ? OldSpellings.InExpression(parsed.Nodes, expression, codeFile: true).FirstOrDefault() : null;
                parameters.Add(new Parameter(prefix, DecodedText.Plain(expression, 0), parsed, old));
                scalar.Append(prefix).Append(dialect.Parameter(parameters.Count));
                i = j - 1;
            }
            tail = text.ToString();
            scalarSql = scalar.Append(tail).ToString();
        }

        internal SqlStatement Bind(CallContext call)
        {
            // A list changes the number and positions of placeholders. Rebuild only for that call.
            object[] values = parameters.Count == 0 ? Array.Empty<object>() : new object[parameters.Count];
            SqlWriter expanded = null;
            for (int i = 0; i < parameters.Count; i++)
            {
                Parameter p = parameters[i];
                if (!p.Parse.Success)
                {
                    var error = p.Parse.Errors[0];
                    throw Interpreter.Located(new KScriptException(error.Words, ErrorTypes.Syntax), call.Module, p.Text.ToSource(error.Span.Start));
                }
                if (call.Module.IsCode && p.Old != null)
                    throw Interpreter.Located(new KScriptException(p.Old.Message, ErrorTypes.Syntax), call.Module, p.Text.ToSource(p.Old.Span.Start));

                object value = call.Interpreter.Evaluate(p.Parse.Root, call.Scope, new EvalContext(call.Module, p.Text));
                if (Values.Unwrap(value) is List<object> list)
                {
                    if (expanded == null)
                    {
                        expanded = new SqlWriter(dialect);
                        for (int n = 0; n < i; n++) expanded.Append(parameters[n].Prefix).Value(values[n]);
                    }
                    expanded.Append(p.Prefix).Append("(");
                    for (int k = 0; k < list.Count; k++)
                    {
                        if (k > 0) expanded.Append(", ");
                        expanded.Value(Rows.ToDb(list[k], null, dialect));
                    }
                    if (list.Count == 0) expanded.Append("NULL");
                    expanded.Append(")");
                }
                else
                {
                    values[i] = Rows.ToDb(value, null, dialect);
                    expanded?.Append(p.Prefix).Value(values[i]);
                }
            }
            return expanded == null ? new SqlStatement(scalarSql, values) : expanded.Append(tail).Build();
        }
    }
}
