namespace KScript.Shell
{
    /// <summary>
    /// Whether what was typed so far is a whole entry, or the shell should ask for another line: a bracket, brace or
    /// parenthesis still open, a ``` text block not closed yet, or a line ending in \ (which joins the next line on).
    /// </summary>
    public static class EntryReader
    {
        /// <summary>True when <paramref name="text"/> still needs more lines.</summary>
        public static bool NeedsMore(string text)
        {
            int depth = 0;
            bool block = false;
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (StartsWith(text, i, "```"))
                {
                    block = !block;
                    i += 3;
                    continue;
                }
                if (block)
                {
                    i++;
                    continue;
                }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n') i++;
                    continue;
                }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (end < 0) return true;
                    i = end + 2;
                    continue;
                }
                if (c == '\'' || c == '"')
                {
                    // A string ends at its quote, or at the end of the line (the check then says it isn't closed).
                    int j = i + 1;
                    while (j < text.Length && text[j] != c && text[j] != '\n')
                    {
                        if (c == '"' && text[j] == '\\' && j + 1 < text.Length && text[j + 1] != '\n') j++;
                        j++;
                    }
                    i = j + 1;
                    continue;
                }
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}') depth--;
                i++;
            }
            if (block) return true;
            if (depth > 0) return true;
            return text.TrimEnd(' ', '\t').EndsWith('\\');
        }

        private static bool StartsWith(string text, int at, string word) =>
            at + word.Length <= text.Length && string.CompareOrdinal(text, at, word, 0, word.Length) == 0;
    }
}
