namespace KScript.Syntax.Text
{
    /// <summary>
    /// A number written as text: <c>42</c>, <c>-1.5</c>, <c>1e3</c>, read in the invariant culture. NaN and Infinity
    /// are words, not numbers. The runtime and the analyzer read numbers in text with it.
    /// </summary>
    public static class NumberText
    {
        public static bool TryRead(string text, out double number)
        {
            number = 0;
            string t = text?.Trim();
            if (string.IsNullOrEmpty(t)) return false;
            // A finite number starts with a digit or a point, after its sign: most text is turned away here, before parsing.
            char first = t[0] is '+' or '-' && t.Length > 1 ? t[1] : t[0];
            if (first is not ((>= '0' and <= '9') or '.')) return false;
            if (!double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) || !double.IsFinite(parsed)) return false;
            number = parsed;
            return true;
        }

        public static bool IsNumber(string text) => TryRead(text, out _);
    }
}
