using KScript.Runtime;
using KScript.Syntax;
using KScript.Syntax.Markup;

namespace KScript.Data
{
    /// <summary>Only the SQL shape and expression syntax are shared. Values always come from the calling scope.</summary>
    internal sealed class SqlTemplate
    {
        private readonly Dialect dialect;
        private SqlRowPlan resultPlan;

        internal SqlRowPlan ResultPlan(System.Data.Common.DbDataReader reader)
        {
            var plan = Volatile.Read(ref resultPlan);
            if (plan != null && plan.Matches(reader)) return plan;
            plan = new SqlRowPlan(reader);
            Volatile.Write(ref resultPlan, plan);
            return plan;
        }

        private readonly SqlStatement literal;
        private readonly string scalarSql;
        private readonly string positionalSql;
        private readonly List<Parameter> parameters = new();
        private readonly string tail;

        private sealed record Parameter(string Prefix, DecodedText Text, ParseResult Parse, OldSpelling Old)
        {
            // The hint is only a candidate. Scope checks its name even when a different
            // request or another thread last bound this template.
            private int slot;
            internal object Read(CallContext call)
            {
                if (Parse.Root is VariableNode variable && call.Scope.TryGetOwnPlain(variable.Name, ref slot, out object value)
                    && value is not IDeclaredType)
                {
                    call.Interpreter.Step();
                    return value;
                }
                return call.Interpreter.Evaluate(Parse.Root, call.Scope, new EvalContext(call.Module, Text));
            }
        }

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
            if (parameters.Count == 0) literal = new SqlStatement(scalarSql, Array.Empty<object>()) { Template = this };
            else if (dialect is PostgresDialect) positionalSql = PositionalSql();
        }

        // Npgsql can send native positional placeholders without parsing and
        // rewriting the SQL at every execution. Keep named text for query logs.
        // Restrict this to unambiguous, single-statement scalar templates. Quoted
        // text, comments, native placeholders and list expansion use the normal path.
        private string PositionalSql()
        {
            static bool Simple(string part) =>
                !part.AsSpan().ContainsAny("'\";$@:\\") && !part.Contains("--") && !part.Contains("/*");
            if (!Simple(tail)) return null;
            var sql = new System.Text.StringBuilder(scalarSql.Length);
            for (int i = 0; i < parameters.Count; i++)
            {
                string before = parameters[i].Prefix;
                string after = i + 1 < parameters.Count ? parameters[i + 1].Prefix : tail;
                if (!Simple(before) || before.Length == 0 || !" =(<>,\t\r\n".Contains(before[^1])
                    || (after.Length != 0 && !" ),\t\r\n".Contains(after[0]))) return null;
                sql.Append(before).Append('$').Append((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            return sql.Append(tail).ToString();
        }

        internal SqlStatement Bind(CallContext call)
        {
            // A list changes the number and positions of placeholders. Rebuild only for that call.
            if (literal != null) return literal;
            object first = null, second = null;
            var values = parameters.Count > 2 ? new object[parameters.Count] : null;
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

                object value = p.Read(call);
                if (Values.Unwrap(value) is List<object> list)
                {
                    if (expanded == null)
                    {
                        expanded = new SqlWriter(dialect);
                        for (int n = 0; n < i; n++) expanded.Append(parameters[n].Prefix).Value(values == null ? first : values[n]);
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
                    object scalar = Rows.ToDb(value, null, dialect);
                    if (expanded != null) expanded.Append(p.Prefix).Value(scalar);
                    else if (values != null) values[i] = scalar;
                    else if (i == 0) first = scalar;
                    else second = scalar;
                }
            }
            if (expanded != null) return expanded.Append(tail).Build();
            if (values != null) return new SqlStatement(scalarSql, values, positionalSql) { Template = this };
            return new SqlStatement(scalarSql, positionalSql, parameters.Count, first, second) { Template = this };
        }
    }
}
