namespace KScript.Http
{
    /// <summary>
    /// The named route constraints (<c>int</c>, <c>number</c>, <c>alpha</c>, <c>alnum</c>, <c>slug</c>, <c>uuid</c>)
    /// checked by hand, each matching exactly the whole value its pattern in <see cref="RoutePattern.NamedConstraints"/>
    /// describes: ASCII digits only, and nothing after (not even the final newline a regular expression's <c>$</c> allows).
    /// </summary>
    internal static class NamedMatch
    {
        /// <summary><c>-?[0-9]+</c></summary>
        public static bool Int(ReadOnlySpan<char> text)
        {
            int end = End(text), at = 0;
            if (at < end && text[at] == '-') at++;
            return Digits(text, ref at, end) && at == end;
        }

        /// <summary><c>-?[0-9]+(\.[0-9]+)?</c></summary>
        public static bool Number(ReadOnlySpan<char> text)
        {
            int end = End(text), at = 0;
            if (at < end && text[at] == '-') at++;
            if (!Digits(text, ref at, end)) return false;
            if (at < end && text[at] == '.')
            {
                at++;
                if (!Digits(text, ref at, end)) return false;
            }
            return at == end;
        }

        /// <summary><c>[A-Za-z]+</c></summary>
        public static bool Alpha(ReadOnlySpan<char> text)
        {
            int end = End(text);
            if (end == 0) return false;
            for (int i = 0; i < end; i++)
                if (!char.IsAsciiLetter(text[i])) return false;
            return true;
        }

        /// <summary><c>[A-Za-z0-9]+</c></summary>
        public static bool Alnum(ReadOnlySpan<char> text)
        {
            int end = End(text);
            if (end == 0) return false;
            for (int i = 0; i < end; i++)
                if (!char.IsAsciiLetterOrDigit(text[i])) return false;
            return true;
        }

        /// <summary><c>[a-z0-9]+(-[a-z0-9]+)*</c></summary>
        public static bool Slug(ReadOnlySpan<char> text)
        {
            int end = End(text);
            if (end == 0) return false;
            bool afterWord = false;
            for (int i = 0; i < end; i++)
            {
                char c = text[i];
                if (char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c)) afterWord = true;
                else if (c == '-' && afterWord) afterWord = false;
                else return false;
            }
            return afterWord;
        }

        /// <summary><c>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}</c></summary>
        public static bool Uuid(ReadOnlySpan<char> text)
        {
            if (End(text) != 36) return false;
            for (int i = 0; i < 36; i++)
            {
                bool dash = i is 8 or 13 or 18 or 23;
                if (dash ? text[i] != '-' : !char.IsAsciiHexDigit(text[i])) return false;
            }
            return true;
        }

        private static int End(ReadOnlySpan<char> text) => text.Length;

        // One or more ASCII digits.
        private static bool Digits(ReadOnlySpan<char> text, ref int at, int end)
        {
            int start = at;
            while (at < end && char.IsAsciiDigit(text[at])) at++;
            return at > start;
        }
    }
}
