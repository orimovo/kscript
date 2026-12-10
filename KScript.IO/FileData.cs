using System.Text;

using KScript.Metadata;
using KScript.Runtime;
using KScript.Runtime.Dependencies;

namespace KScript.IO
{
    /// <summary>
    /// The one way a file is read and written: <c>@read(path)</c>, <c>@write(path, value)</c>, <c>$file->read()</c>,
    /// <c>$file->write(value)</c> and an app folder's <c>->read(name)</c> and <c>->write(name, value)</c>. The format comes
    /// from the file's extension (people.json is read as JSON), and <c>as:</c> names it when the extension doesn't say:
    /// <c>@read('notes.txt', as: lines)</c>. On a read, <c>as:</c> may name a type instead, to check the data:
    /// <c>@read('people.json', as: Person[])</c>.
    /// </summary>
    public static class FileData
    {
        /// <summary>The formats a file can be read as.</summary>
        public static readonly IReadOnlyList<string> ReadFormats = new[] { "text", "lines", "json", "yaml", "csv", "env", "bytes" };

        /// <summary>The formats a value can be written as.</summary>
        public static readonly IReadOnlyList<string> WriteFormats = new[] { "text", "lines", "json", "yaml", "csv", "bytes" };

        /// <summary>The read's as: parameter: a format, or a type to check JSON, YAML or CSV against.</summary>
        public static readonly string ReadAs = "as?: " + WordUnion.Write(ReadFormats) + "|type";

        /// <summary>The write's as: parameter.</summary>
        public static readonly string WriteAs = "as?: " + WordUnion.Write(WriteFormats);

        // Files whose bytes aren't text: read as a base64 value.
        private static readonly HashSet<string> Binary = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "png", "jpg", "jpeg", "gif", "webp", "bmp", "ico", "tif", "tiff", "heic", "avif", "pdf", "zip", "gz", "tgz", "tar", "7z", "rar",
            "woff", "woff2", "ttf", "otf", "eot", "mp3", "mp4", "m4a", "wav", "ogg", "oga", "webm", "mov", "avi", "mkv", "flac",
            "bin", "exe", "dll", "so", "dylib", "wasm", "sqlite", "db", "docx", "xlsx", "pptx", "odt", "ods", "jar", "class",
        };

        /// <summary>The format a file's name says: json, yaml, csv, env (.env, .env.local), bytes (images, pdf, zip...) or text.</summary>
        public static string FormatOf(string path)
        {
            string name = Path.GetFileName(path);
            if (name.Equals(".env", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) return "env";
            string extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            return extension switch
            {
                "json" => "json",
                "yaml" or "yml" => "yaml",
                "csv" => "csv",
                "env" => "env",
                _ when Binary.Contains(extension) => "bytes",
                _ => "text",
            };
        }

        /// <summary>
        /// Reads the file at <paramref name="path"/>. <paramref name="asIndex"/> is where the call's as: argument is: a
        /// format, or a type the data is checked against. <paramref name="header"/> is false for a csv with no header line.
        /// </summary>
        public static object Read(CallContext c, string path, int asIndex, bool header) => Read(c, path, asIndex, header, false);

        internal static object Read(CallContext c, string path, int asIndex, bool header, bool iterate)
        {
            return Decode(c, path, asIndex, header, () => DependencyTrace.ReadText(path), () => iterate ? LinesForLoop(path) : LinesOf(DependencyTrace.ReadText(path)), () => DependencyTrace.ReadBytes(path), () =>
            {
                if (!File.Exists(path) && !Directory.Exists(path)) throw new KScriptException($"There is no file at '{path}'.", ErrorTypes.FileNotFound);
            });
        }

        /// <summary>
        /// Reads bytes that came from somewhere other than a file, such as an object in a bucket, as <see cref="Read"/> reads
        /// a file: in the format <paramref name="name"/>'s extension (or the call's as:) names.
        /// </summary>
        public static object Decode(CallContext c, string name, byte[] bytes, int asIndex, bool header)
        {
            string text = null;
            string Text()
            {
                if (text != null) return text;
                using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return text = reader.ReadToEnd();
            }
            List<object> Lines()
            {
                string all = Text();
                var lines = new List<object>(all.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l));
                if (lines.Count > 0 && ((string)lines[^1]).Length == 0) lines.RemoveAt(lines.Count - 1);
                return lines;
            }
            return Decode(c, name, asIndex, header, Text, Lines, () => bytes, null);
        }

        private static object Decode(CallContext c, string path, int asIndex, bool header, Func<string> text, Func<object> lines, Func<byte[]> bytes, Action exists)
        {
            object given = c.Has(asIndex) ? c.Arg(asIndex, "as") : null;
            string format = FormatNamed(given, ReadFormats);
            bool typed = given != null && format == null;
            format ??= FormatOf(path);
            if (typed && format is not ("json" or "yaml" or "csv"))
                throw c.Error($"as: a type checks JSON, YAML or CSV, but {Path.GetFileName(path)} is read as {format}. Name the format the file is written in: as: json.", ErrorTypes.Argument);
            if (!header && format != "csv")
                throw c.Error($"`not header` says a csv has no header line, but {Path.GetFileName(path)} is read as {format}.", ErrorTypes.Argument);
            exists?.Invoke();
            object data = format switch
            {
                "lines" => lines(),
                "json" => Values.ParseJson(text()),
                "yaml" => Yaml.Parse(text(), Path.GetFileName(path)),
                "csv" => Csv.Read(c, new StringReader(text()), header),
                "env" => Env(c, text(), path),
                "bytes" => Base64Type.EncodeBytes(bytes()),
                _ => text(),
            };
            return typed ? Shapes.MapJson(c, data, asIndex) : data;
        }

        /// <summary>
        /// The lines of a file's text as File.ReadAllLines splits them (at \r\n, \n or \r, with no line after a last
        /// line break), straight into the list a script is given.
        /// </summary>
        internal static List<object> LinesOf(string text)
        {
            var lines = new List<object>(text.AsSpan().Count('\n') + 1);
            ReadOnlySpan<char> rest = text;
            int at = 0;
            while (at < text.Length)
            {
                int end = rest[at..].IndexOfAny('\n', '\r');
                if (end < 0)
                {
                    lines.Add(text[at..]);
                    break;
                }
                lines.Add(text.Substring(at, end));
                at += end;
                at += text[at] == '\r' && at + 1 < text.Length && text[at + 1] == '\n' ? 2 : 1;
            }
            return lines;
        }

        private static object LinesForLoop(string path)
        {
            byte[] bytes = DependencyTrace.ReadBytes(path);
            if (Ascii.IsValid(bytes)) return new AsciiLines(bytes);
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return LinesOf(reader.ReadToEnd());
        }

        private static ScriptMap Env(CallContext c, string text, string path)
        {
            var map = new ScriptMap();
            foreach (var pair in DotEnv.Parse(text, c.Host.EnvironmentVariable, Path.GetFileName(path))) map[pair.Key] = pair.Value;
            return map;
        }

        /// <summary>
        /// The bytes of <paramref name="value"/> written to <paramref name="path"/>: text as it is, a base64 value as its
        /// bytes, and anything else in the format the file's extension (or <paramref name="format"/>) names.
        /// </summary>
        public static byte[] Encode(CallContext c, string path, object value, object format, List<object> headers, bool append)
        {
            string named = FormatNamed(format, WriteFormats);
            if (format != null && named == null)
                throw c.Error($"'{Values.ToStr(format)}' isn't a format to write. Use {string.Join(", ", WriteFormats)}.", ErrorTypes.Argument);
            object plain = Values.Unwrap(value);
            string chosen = named
                ?? (plain is string ? "text"
                : Base64Type.TryDecodeBytes(value, out _) ? "bytes"
                : FormatOf(path) is "json" or "yaml" or "csv" ? FormatOf(path)
                : "text");
            if (headers != null && chosen != "csv")
                throw c.Error($"headers: picks the columns of a csv, but this is written as {chosen}.", ErrorTypes.Argument);
            if (append && chosen is not ("text" or "lines"))
                throw c.Error($"append adds text to the end of a file, but this is written as {chosen}, which is written whole.", ErrorTypes.Argument);
            return chosen switch
            {
                "bytes" => Base64Type.TryDecodeBytes(value, out byte[] bytes) ? bytes
                    : throw c.Error($"as: bytes writes a base64 value, such as an upload's .bytes, but this is {Values.Describe(value)}.", ErrorTypes.Type),
                "json" => Encoding.UTF8.GetBytes(Values.ToJson(value, indented: true)),
                "yaml" => Encoding.UTF8.GetBytes(Yaml.Write(value)),
                "csv" => Encoding.UTF8.GetBytes(Csv.Write(c, plain as List<object>
                    ?? throw c.Error($"A csv is written from a list of rows, but this is {Values.Describe(value)}.", ErrorTypes.Type), headers?.Select(Values.ToStr).ToArray())),
                "lines" => Encoding.UTF8.GetBytes(string.Concat((plain as List<object> ?? new List<object> { value }).Select(line => Values.ToStr(line) + "\n"))),
                _ => Encoding.UTF8.GetBytes(Values.ToStr(value)),
            };
        }

        /// <summary>Writes <paramref name="bytes"/> to <paramref name="path"/>, making its folder; atomic replaces the file in one step.</summary>
        public static void Save(string path, byte[] bytes, bool append, bool atomic)
        {
            string folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            if (append)
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write);
                stream.Write(bytes);
                return;
            }
            if (!atomic)
            {
                File.WriteAllBytes(path, bytes);
                return;
            }
            string temporary = Path.Combine(folder ?? ".", ".kscript-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                    stream.Write(bytes);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        private static string FormatNamed(object given, IReadOnlyList<string> formats) =>
            Values.Unwrap(given) is string word && formats.Contains(word.Trim().ToLowerInvariant()) ? word.Trim().ToLowerInvariant() : null;
    }
}
