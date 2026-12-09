namespace KScript.Http
{
    /// <summary>
    /// The named route constraints (<c>int</c>, <c>number</c>, <c>alpha</c>, <c>alnum</c>, <c>slug</c>, <c>uuid</c>)
    /// checked by hand, each matching exactly what its pattern in <see cref="RoutePattern.NamedConstraints"/>
    /// matches as <c>^(?:pattern)$</c>: <c>\d</c> takes any Unicode digit, and <c>$</c> also allows one final newline.
    /// </summary>
    internal static class NamedMatch
    {
        /// <summary><c>-?\d+</c></summary>
        public static bool Int(string text)
        {
            int end = End(text), at = 0;
            if (at < end && text[at] == '-') at++;
            return Digits(text, ref at, end) && at == end;
        }

        /// <summary><c>-?\d+(\.\d+)?</c></summary>
        public static bool Number(string text)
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
        public static bool Alpha(string text)
        {
            int end = End(text);
            if (end == 0) return false;
            for (int i = 0; i < end; i++)
                if (!char.IsAsciiLetter(text[i])) return false;
            return true;
        }

        /// <summary><c>[A-Za-z0-9]+</c></summary>
        public static bool Alnum(string text)
        {
            int end = End(text);
            if (end == 0) return false;
            for (int i = 0; i < end; i++)
                if (!char.IsAsciiLetterOrDigit(text[i])) return false;
            return true;
        }

        /// <summary><c>[a-z0-9]+(-[a-z0-9]+)*</c></summary>
        public static bool Slug(string text)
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
        public static bool Uuid(string text)
        {
            if (End(text) != 36) return false;
            for (int i = 0; i < 36; i++)
            {
                bool dash = i is 8 or 13 or 18 or 23;
                if (dash ? text[i] != '-' : !char.IsAsciiHexDigit(text[i])) return false;
            }
            return true;
        }

        // Where the value ends for $: before one final newline, as a regular expression without Multiline allows.
        private static int End(string text) => text.Length > 0 && text[^1] == '\n' ? text.Length - 1 : text.Length;

        // One or more \d (Unicode decimal digits, as .NET's \d without ECMAScript).
        private static bool Digits(string text, ref int at, int end)
        {
            int start = at;
            while (at < end && char.IsDigit(text[at])) at++;
            return at > start;
        }
    }
}
