using System;
using System.Text;
using System.Text.Json;
using KScript.Projects;

namespace KScript.Cli;

/// <summary>Edits one JSONC property while retaining comments and unrelated text verbatim.</summary>
internal static class JsonConfigEdit
{
    internal static string Quote(string value) => "\"" + JsonEncodedText.Encode(value).ToString() + "\"";

    /// <summary>
    /// Sets the property at <paramref name="path"/> to <paramref name="value"/> (JSON text), keeping comments and
    /// everything else as it was. A property that isn't there yet goes after the object's last one, on a line of its
    /// own, and objects it needs on the way are written out the same way, two spaces a level.
    /// </summary>
    internal static string SetProperty(string json, string[] path, string value, Func<Exception> expectedObject = null)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        string newline = json.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string Indent(int level) => new string(' ', level * 2);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        reader.Read();
        for (int depth = 0; depth < path.Length; depth++)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw expectedObject?.Invoke() ?? new ProjectConfigException("Expected an object in kscript.json.");
            int open = (int)reader.BytesConsumed;
            int lastEnd = -1;
            reader.Read();
            while (reader.TokenType == JsonTokenType.PropertyName && !reader.ValueTextEquals(path[depth]))
            {
                reader.Read();
                reader.Skip();
                lastEnd = (int)reader.BytesConsumed;
                reader.Read();
            }
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                for (int i = path.Length - 1; i > depth; --i)
                    value = "{" + newline + Indent(i + 1) + Quote(path[i]) + ": " + value + newline + Indent(i) + "}";
                string property = Indent(depth + 1) + Quote(path[depth]) + ": " + value;
                if (lastEnd < 0)
                {
                    int close = (int)reader.TokenStartIndex;
                    return Encoding.UTF8.GetString(bytes, 0, open) + newline + property + newline + Indent(depth) +
                        Encoding.UTF8.GetString(bytes, close, bytes.Length - close);
                }
                // A trailing comma after the last property stays where it is, and serves.
                int after = lastEnd;
                while (after < bytes.Length && (bytes[after] == ' ' || bytes[after] == '\t')) after++;
                string comma = ",";
                if (after < bytes.Length && bytes[after] == ',') { lastEnd = after + 1; comma = ""; }
                return Encoding.UTF8.GetString(bytes, 0, lastEnd) + comma + newline + property +
                    Encoding.UTF8.GetString(bytes, lastEnd, bytes.Length - lastEnd);
            }
            reader.Read();
            if (depth + 1 < path.Length) continue;
            int start = (int)reader.TokenStartIndex;
            reader.Skip();
            int end = (int)reader.BytesConsumed;
            return Encoding.UTF8.GetString(bytes, 0, start) + value + Encoding.UTF8.GetString(bytes, end, bytes.Length - end);
        }
        throw new InvalidOperationException();
    }

    /// <summary>
    /// Takes a top-level property out of a JSONC object, with its comma, leaving comments and everything else as it
    /// was. The text is returned unchanged when the property isn't there.
    /// </summary>
    internal static string RemoveProperty(string json, string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartObject) return json;
        int previousEnd = (int)reader.BytesConsumed;
        reader.Read();
        while (reader.TokenType == JsonTokenType.PropertyName)
        {
            bool found = reader.ValueTextEquals(name);
            int start = (int)reader.TokenStartIndex;
            reader.Read();
            reader.Skip();
            int end = (int)reader.BytesConsumed;
            if (found)
            {
                // Take the comma after the value, or else the one before the property (it was the last one).
                return RemovePropertySpan(bytes, previousEnd, start, end);
            }
            previousEnd = end;
            reader.Read();
        }
        return json;
    }

    private static string RemovePropertySpan(byte[] bytes, int previousEnd, int start, int end)
    {
        int after = end;
        while (after < bytes.Length && (bytes[after] == ' ' || bytes[after] == '\t')) after++;
        bool commaBefore = false;
        if (after < bytes.Length && bytes[after] == ',') end = after + 1;
        else
        {
            int before = start - 1;
            while (before > previousEnd && char.IsWhiteSpace((char)bytes[before])) before--;
            if (bytes[before] == ',') { start = before; commaBefore = true; }
        }
        // The spaces after it go too, so { "a": 1, "b": 2 } loses "a" and leaves { "b": 2 }.
        if (!commaBefore) while (end < bytes.Length && (bytes[end] == ' ' || bytes[end] == '\t')) end++;

        ExpandWholeLine(bytes, ref start, ref end);
        return Encoding.UTF8.GetString(bytes, 0, start) + Encoding.UTF8.GetString(bytes, end, bytes.Length - end);
    }

    private static void ExpandWholeLine(byte[] bytes, ref int start, ref int end)
    {
        // Take the rest of the line too when the property was on a line of its own.
        int lineStart = start;
        while (lineStart > 0 && (bytes[lineStart - 1] == ' ' || bytes[lineStart - 1] == '\t')) lineStart--;
        int lineEnd = end;
        while (lineEnd < bytes.Length && (bytes[lineEnd] == ' ' || bytes[lineEnd] == '\t')) lineEnd++;
        if ((lineStart == 0 || bytes[lineStart - 1] == '\n') && lineEnd < bytes.Length && (bytes[lineEnd] == '\n' || bytes[lineEnd] == '\r'))
        {
            start = lineStart;
            end = lineEnd + (bytes[lineEnd] == '\r' && lineEnd + 1 < bytes.Length && bytes[lineEnd + 1] == '\n' ? 2 : 1);
        }
    }
}
