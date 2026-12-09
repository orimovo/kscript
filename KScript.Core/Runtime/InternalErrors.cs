using System.Text.RegularExpressions;
using KScript.Syntax;

namespace KScript.Runtime
{
    /// <summary>
    /// What a failure inside kscript itself says, in a script's terms: "an index was past the end of the list" rather
    /// than the runtime's own wording, its type names or its parameter names. Used for every error kscript didn't
    /// expect (an Internal error) and for runtime messages that reach a script through a FormatException,
    /// ArgumentException and the like.
    /// </summary>
    internal static class InternalErrors
    {
        /// <summary>The Internal error for an exception kscript has no better error type for.</summary>
        internal static KScriptException From(Exception ex) => ex switch
        {
            DivideByZeroException => new KScriptException("Division by zero.", ErrorTypes.Math, ex),
            InsufficientExecutionStackException => new KScriptException("The script went too deep (too much recursion).", ErrorTypes.Limit, ex),
            OutOfMemoryException => new KScriptException("kscript ran out of memory.", ErrorTypes.Limit, ex),
            NullReferenceException => new KScriptException(Sentence("a value was missing (null) where one was needed"), ErrorReport.InternalType, ex),
            IndexOutOfRangeException => new KScriptException(Sentence("an index was past the end of a list"), ErrorReport.InternalType, ex),

            NotImplementedException => new KScriptException(Sentence("this isn't built yet"), ErrorReport.InternalType, ex),
            _ => new KScriptException(Sentence(Words(ex.Message)), ErrorReport.InternalType, ex),
        };

        /// <summary>
        /// An Internal error from a built-in (<c>$list-&gt;at(5)</c>, <c>@fetch(...)</c>) says which one failed:
        /// <c>-&gt;at() failed: an index was past the end of a list.</c> Any other error is given back as it is.
        /// </summary>
        internal static KScriptException Naming(KScriptException error, ExprNode node)
        {
            if (error.Type != ErrorReport.InternalType || error.Cause != null) return error;
            string name = node switch
            {
                MethodCallNode method => "->" + method.Name + "()",
                CommandCallNode command => "@" + command.Name + "()",
                _ => null,
            };
            if (name == null || error.Message.StartsWith(name, StringComparison.Ordinal)) return error;
            var named = new KScriptException($"{name} failed: {Lower(error.Message)}", error.Type, error.InnerException);
            return named;
        }

        // The runtime's own wording for its usual failures, and what a script's author reads instead.
        private static readonly (Regex Pattern, string Words)[] Known =
        {
            (new Regex(@"^Object reference not set to an instance of an object\.?$"), "a value was missing (null) where one was needed"),
            (new Regex(@"^Value cannot be null\.?$"), "a value was missing (null) where one was needed"),
            (new Regex(@"^Nullable object must have a value\.?$"), "a value was missing (null) where one was needed"),
            (new Regex(@"^Index was outside the bounds of the array\.?$"), "an index was past the end of a list"),
            (new Regex(@"^Index was out of range\..*$"), "an index was past the end of a list"),
            (new Regex(@"^Index and length must refer to a location within the string\.?$"), "a position was past the end of the text"),
            (new Regex(@"^startIndex cannot be larger than length of string\.?$"), "a position was past the end of the text"),
            (new Regex(@"^Specified argument was out of the range of valid values\.?$"), "a value was out of range"),
            (new Regex(@"^Sequence contains no elements\.?$"), "the list is empty"),
            (new Regex(@"^Sequence contains no matching element\.?$"), "no item matched"),
            (new Regex(@"^Sequence contains more than one (matching )?element\.?$"), "more than one item matched"),
            (new Regex(@"^Collection was modified; enumeration operation may not execute\.?$"), "the list was changed while it was being looped over"),
            (new Regex(@"^The given key '(?<key>.*)' was not present in the dictionary\.?$"), "there is no key '${key}'"),
            (new Regex(@"^An item with the same key has already been added\. Key: (?<key>.*)$"), "the key '${key}' is there already"),
            (new Regex(@"^Input string was not in a correct format\.?$"), "the text isn't in the format that was expected"),
            (new Regex(@"^The input string '(?<text>.*)' was not in a correct format\.?$"), "'${text}' isn't in the format that was expected"),
            (new Regex(@"^String '(?<text>.*)' was not recognized as a valid DateTime\.?$"), "'${text}' isn't a date"),
            (new Regex(@"^Arithmetic operation resulted in an overflow\.?$"), "the number is too big"),
            (new Regex(@"^Value was either too large or too small for an? (?<type>[\w.]+)\.?$"), "the number is too big or too small"),
            (new Regex(@"^Attempted to divide by zero\.?$"), "division by zero"),
            (new Regex(@"^Operation is not valid due to the current state of the object\.?$"), "this can't be done at this point"),
            (new Regex(@"^The method or operation is not implemented\.?$"), "this isn't built yet"),
            (new Regex(@"^Specified method is not supported\.?$"), "this isn't supported"),
            (new Regex(@"^Unable to cast object of type '(?<from>[^']+)' to type '(?<to>[^']+)'\.?$"), "expected ${to} but got ${from}"),
        };

        // A runtime type name, such as System.Collections.Generic.List`1[System.Object] or KScript.Runtime.ScriptMap.
        private static readonly Regex TypeName = new Regex(@"\b(?:System|KScript|Microsoft)(?:\.[\w`]+)+(?:\[[^\]]*\])?");

        // ", parameter 'x'" or "(Parameter 'x')", which name the runtime's own parameters.
        private static readonly Regex ParameterNote = new Regex(@"\s*\(Parameter '[^']*'\)|\s*Parameter name: \w+");

        /// <summary>
        /// A message from the runtime in a script's words: its usual failures reworded, its type names turned into
        /// KScript's (number, text, list), and its parameter names taken out. A message kscript wrote itself is kept.
        /// </summary>
        internal static string Words(string message)
        {
            if (string.IsNullOrEmpty(message)) return "something went wrong";
            string text = ParameterNote.Replace(message, string.Empty).Trim();
            foreach ((Regex pattern, string words) in Known)
            {
                Match m = pattern.Match(text);
                if (!m.Success) continue;
                return Sentence(TypeName.Replace(m.Result(words), t => KScriptTypeOf(t.Value)));
            }
            return TypeName.Replace(text, t => KScriptTypeOf(t.Value));
        }

        /// <summary>The KScript name of a runtime type: number, string, bool, date, list, map or fn, else "a value".</summary>
        internal static string KScriptTypeOf(string runtimeType)
        {
            string name = runtimeType;
            int bracket = name.IndexOf('[');
            if (bracket >= 0) name = name.Substring(0, bracket);
            name = name.Substring(name.LastIndexOf('.') + 1);
            int tick = name.IndexOf('`');
            if (tick >= 0) name = name.Substring(0, tick);
            return name switch
            {
                "Double" or "Single" or "Int16" or "Int32" or "Int64" or "UInt16" or "UInt32" or "UInt64" or "Byte" or "Decimal" or "BigInteger" => "a number",
                "String" or "Char" or "StringBuilder" => "a string",
                "Boolean" => "a bool",
                "DateTime" or "DateTimeOffset" or "DateOnly" => "a date",
                "TimeSpan" or "TimeOnly" => "a duration",
                "List" or "IList" or "Object[]" or "IEnumerable" or "IReadOnlyList" or "ICollection" => "a list",
                "ScriptMap" or "Dictionary" or "IDictionary" or "IReadOnlyDictionary" => "a map",
                "ICallable" or "Lambda" or "UserFunction" or "Func" or "Action" => "a function",
                "Object" => "a value",
                _ => "a value",
            };
        }

        internal static string Sentence(string words)
        {
            if (string.IsNullOrEmpty(words)) return "Something went wrong.";
            string text = char.ToUpperInvariant(words[0]) + words.Substring(1);
            return text.EndsWith('.') || text.EndsWith('!') || text.EndsWith('?') ? text : text + ".";
        }

        private static string Lower(string message) =>
            message.Length > 1 && char.IsUpper(message[0]) && !char.IsUpper(message[1]) ? char.ToLowerInvariant(message[0]) + message.Substring(1) : message;
    }
}
