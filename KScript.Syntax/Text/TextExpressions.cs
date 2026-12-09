namespace KScript.Syntax.Text
{
    /// <summary>
    /// Where a <c>{ expression }</c> in a page's text ends. Shared by kscript serve's page template and the markup
    /// parser that kscript check and the editor use, so both keep '&lt;' inside the expression (in a string, say)
    /// as part of it rather than reading it as a tag.
    /// </summary>
    public static class TextExpressions
    {
        /// <summary>
        /// The offset of the '}' that closes the expression whose body starts at <paramref name="from"/> (just after
        /// the opening '{', or after '{!'), or -1 when there is none: an unclosed string, or a tag before the brace,
        /// which means the '{' was text and not an expression.
        /// </summary>
        public static int End(string text, int from)
        {
            int depth = 0;
            char quote = '\0';
            for (int i = from; i < text.Length; i++)
            {
                char c = text[i];
                if (quote != '\0')
                {
                    if (Quotes.IsEscape(text, i, text.Length, quote)) i++;
                    else if (c == quote) quote = '\0';
                    else if (c == '\n') return -1;
                    continue;
                }
                if (c == '\'' || c == '"') quote = c;
                else if (c == '{') depth++;
                else if (c == '}')
                {
                    if (depth == 0) return i;
                    depth--;
                }
                else if (c == '<' && depth == 0 && i + 1 < text.Length && (text[i + 1] == '/' || char.IsLetter(text[i + 1])))
                {
                    return -1;
                }
            }
            return -1;
        }
    }
}
