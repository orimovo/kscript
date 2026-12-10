using System.Text;

using KScript.Metadata;
using KScript.Runtime;

using A = KScript.Metadata.AttributeInfo;
using K = KScript.Metadata.AttributeKind;

namespace KScript.IO
{
    /// <summary>A file or folder path with fields (<c>$file.name</c>, <c>.extension</c>, <c>.size</c>) and methods (<c>->read()</c>).</summary>
    public sealed class FileValue : IKObject
    {
        public FileValue(string path) => Path = System.IO.Path.GetFullPath(path);

        /// <summary>
        /// A file inside a folder the script may use whatever the host's file root (an app folder from
        /// <c>@storage()</c>): paths under <paramref name="root"/> skip the host's path check.
        /// </summary>
        public FileValue(string path, string root) : this(path) => Root = root == null ? null : System.IO.Path.GetFullPath(root);

        public string Path { get; }

        /// <summary>The folder this file may be used in without the host's path check, or null.</summary>
        public string Root { get; }

        /// <summary>Throws when the script may not use the file: outside its root (if it has one) and the host's file root.</summary>
        internal void Check(KScriptHost host)
        {
            if (Root != null && (Path == Root || Path.StartsWith(Root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))) return;
            host.CheckPath(Path);
        }

        public string TypeName => KType.File;

        public string ToText() => Path;

        public override string ToString() => Path;

        public override bool Equals(object obj) => obj is FileValue f && f.Path == Path;

        public override int GetHashCode() => Path.GetHashCode();

        /// <summary>Fields go through the package (<see cref="Fields"/>), which checks the script may read the path first.</summary>
        public bool TryGetMember(string name, out object value)
        {
            value = null;
            return false;
        }

        internal object Field(string name) => name switch
        {
            "path" => Path,
            "name" => System.IO.Path.GetFileName(Path),
            "stem" => System.IO.Path.GetFileNameWithoutExtension(Path),
            "extension" => Extension(),
            "mime" => MimeType.ForFile(Path),
            "directory" => new FileValue(System.IO.Path.GetDirectoryName(Path) ?? Path, Root),
            "exists" => File.Exists(Path) || Directory.Exists(Path),
            "is_file" => File.Exists(Path),
            "is_folder" => Directory.Exists(Path),
            "size" => File.Exists(Path) ? (double)new FileInfo(Path).Length : 0d,
            "modified" => File.GetLastWriteTime(Path),
            "created" => File.GetCreationTime(Path),
            _ => null,
        };

        private string Extension() => System.IO.Path.GetExtension(Path).TrimStart('.');

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            Check(call.Host);
            result = name switch
            {
                "read" => FileData.Read(call, Path, 0, call.Bool(1, true)),
                "join" => Checked(call, new FileValue(IOPackage.JoinPath(call.Args.Prepend(Path)), Root)),
                "relative_to" => System.IO.Path.GetRelativePath(IOPackage.PathOf(call.Arg(0), call), Path),
                "sha256" => Sha256(),
                "write" => Write(call),
                "copy_to" => IOPackage.Transfer(call, Path, IOPackage.PathOf(call.Need(0), call), call.Bool(1), move: false),
                "move_to" => IOPackage.Transfer(call, Path, IOPackage.PathOf(call.Need(0), call), call.Bool(1), move: true),
                "delete" => Delete(call),
                "to_string" => Path,
                _ => NoMethod,
            };
            if (ReferenceEquals(result, NoMethod))
            {
                result = null;
                return false;
            }
            return true;
        }

        private static readonly object NoMethod = new object();

        private object Sha256()
        {
            if (!File.Exists(Path)) throw new KScriptException($"There is no file at '{Path}'.", ErrorTypes.FileNotFound);
            using var stream = File.OpenRead(Path);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
        }

        private object Write(CallContext call)
        {
            call.Host.CheckWrite("->write()");
            bool append = call.Bool(3), atomic = call.Bool(4);
            if (append && atomic) throw call.Error("append adds to the file and atomic replaces it, so give one of them.", ErrorTypes.Argument);
            FileData.Save(Path, FileData.Encode(call, Path, call.Need(0), call.Has(1) ? call.Arg(1) : null, call.Has(2) ? call.List(2) : null, append), append, atomic);
            return this;
        }

        private object Delete(CallContext call)
        {
            call.Host.CheckWrite("->delete()");
            if (File.Exists(Path))
            {
                File.Delete(Path);
                return true;
            }
            if (!Directory.Exists(Path)) return false;
            Directory.Delete(Path, recursive: true);
            return true;
        }

        private static FileValue Checked(CallContext call, FileValue file)
        {
            file.Check(call.Host);
            return file;
        }

        internal static readonly (string Name, string Type, string Description)[] Fields =
        {
            ("path", KType.String, "The full path as text."),
            ("name", KType.String, "The file name with its extension: report.pdf."),
            ("stem", KType.String, "The file name without its extension: report."),
            ("extension", KType.String, "The extension without the dot: pdf (empty if there isn't one)."),
            ("mime", "mime", "The media type its extension names, such as image/png; application/octet-stream when the extension isn't a known one."),
            ("directory", KType.File, "The folder the file is in."),
            ("exists", KType.Bool, "True when a file or folder is there."),
            ("is_file", KType.Bool, "True when it is a file."),
            ("is_folder", KType.Bool, "True when it is a folder."),
            ("size", KType.Number, "The size in bytes (0 for folders)."),
            ("modified", KType.Date, "When the file was last changed."),
            ("created", KType.Date, "When the file was created."),
        };

        internal static readonly (string Name, string Params, string Description, string Returns)[] Methods =
        {
            ("read", FileData.ReadAs + ", header?: bool", "The file read in the format its extension names (JSON, YAML, CSV, .env, bytes for images and pdf, else text). as: names the format (text, lines, json, yaml, csv, env or bytes), or a type the data is checked against.", KType.Any),
            ("join", "parts...", "A file value for the joined path. Parts can be separate arguments or a list, as in $dir->join(['a', 'b.txt']).", KType.File),
            ("relative_to", "folder", "The path relative to a folder.", KType.String),
            ("sha256", "", "The SHA-256 hash of the file's bytes, in hex.", KType.String),
            ("write", "value, " + FileData.WriteAs + ", headers?: list, append?: bool, atomic?: bool", "Writes a value to the file, as @write() does: text as it is, lists and maps in the format the extension names, as: to name it, append to add text to the end, atomic to replace it in one step. Returns the file.", KType.File),
            ("copy_to", "to, overwrite?: bool", "Copies the file or folder and returns the copy. to is a full path, or an existing folder to copy it into.", KType.File),
            ("move_to", "to, overwrite?: bool", "Moves (or renames) the file or folder and returns it at its new place. to is a full path, or an existing folder to move it into.", KType.File),
            ("delete", "", "Deletes the file, or the folder and everything in it. True if something was deleted.", KType.Bool),
        };
    }

    /// <summary>KScript.IO: reading and writing files and folders.</summary>
    public sealed class IOPackage : KScriptPackage
    {
        public override string Name => "KScript.IO";

        public override string Description => "Files and folders: read, write, list, move, copy and delete.";

        /// <summary>A path argument (text or a file value) resolved against the script's folder.</summary>
        public static string PathOf(object value, CallContext c) => Resolve(value, c.Host, c.Module?.Directory ?? c.Host.WorkingDirectory);

        internal static string JoinPath(IEnumerable<object> parts)
        {
            static IEnumerable<string> Segments(object part) => part is List<object> list
                ? list.SelectMany(Segments)
                : new[] { part is FileValue file ? file.Path : Values.ToStr(part) };
            return Path.Combine(parts.SelectMany(Segments).ToArray());
        }

        private static string Resolve(object value, KScriptHost host, string baseDirectory)
        {
            if (value is FileValue f)
            {
                f.Check(host);
                return f.Path;
            }
            return host.ResolvePath(Values.ToStr(value), baseDirectory);
        }

        protected override void Register(PackageBuilder p)
        {
            foreach (var f in FileValue.Fields)
                p.Field(KType.File, f.Name, f.Type, f.Description, (t, i) =>
                {
                    ((FileValue)t).Check(i.Host);
                    return ((FileValue)t).Field(f.Name);
                });
            foreach (var m in FileValue.Methods)
                p.Method(KType.File, m.Name, m.Params, m.Description, m.Returns, (t, c) => ((FileValue)t).TryCallMethod(c, m.Name, out object r) ? r : null);

            p.Command("file", "path: file_path", "A file value for a path, with fields like .name, .extension and .size, and methods like ->read().", KType.File, c => new FileValue(PathOf(c.Need(0), c)),
                "<let name=\"report\" value=\"@file('out/report.pdf')\" />");
            p.Command("read", "path: file_path, " + FileData.ReadAs + ", header?: bool",
                "Reads a file in the format its extension names: JSON, YAML and CSV into maps and lists, .env into a map, images, pdf and zip as a base64 value of their bytes, and anything else as text. "
                + "as: names the format when the extension doesn't (text, lines, json, yaml, csv, env or bytes), or a type the JSON, YAML or CSV is checked against and turned into records. `not header` reads a csv with no header line. Relative paths are from the script's folder.",
                KType.Any, c => FileData.Read(c, PathOf(c.Need(0), c), 1, c.Bool(2, true), c.Site?.IsLoopSource == true && c.Interpreter.Options.Debugger == null && KScript.Runtime.Timing.Timings.Recorder == null));
            p.Command("write", "path: file_path, value, " + FileData.WriteAs + ", headers?: list, append?: bool, atomic?: bool",
                "Writes a value to a file, replacing it. Text is written as it is, a base64 value as its bytes, and lists and maps in the format the extension names (json, yaml or csv). "
                + "as: names the format (text, lines, json, yaml, csv or bytes), headers: picks and orders a csv's columns, append adds text to the end instead, and atomic replaces the file in one step so a reader never sees half of it. Folders are created as needed.",
                KType.Null, c =>
                {
                    c.Host.CheckWrite("@write()");
                    string path = PathOf(c.Need(0), c);
                    bool append = c.Bool(4), atomic = c.Bool(5);
                    if (append && atomic) throw c.Error("append adds to the file and atomic replaces it, so give one of them.", ErrorTypes.Argument);
                    FileData.Save(path, FileData.Encode(c, path, c.Need(1), c.Has(2) ? c.Arg(2) : null, c.Has(3) ? c.List(3) : null, append), append, atomic);
                    return null;
                });
            p.Command("exists", "path: file_path", "True if a file or folder is at the path.", KType.Bool, c =>
            {
                string path = PathOf(c.Need(0), c);
                return File.Exists(path) || Directory.Exists(path);
            });
            p.Command("is_file", "path: file_path", "True if a file is at the path.", KType.Bool, c => File.Exists(PathOf(c.Need(0), c)));
            p.Command("is_folder", "path: file_path", "True if a folder is at the path.", KType.Bool, c => Directory.Exists(PathOf(c.Need(0), c)));
            p.Command("files", "folder: file_path, pattern?, recursive?: bool", "The files in a folder, as file values. pattern is a wildcard like '*.txt'.", KType.List,
                c => List(c, Directory.EnumerateFiles), "<for each=\"f\" in=\"@files('.', '*.log')\"><echo>{$f.name}</echo></for>");
            p.Command("folders", "folder: file_path, pattern?, recursive?: bool", "The folders in a folder, as file values.", KType.List, c => List(c, Directory.EnumerateDirectories));
            p.Command("join_path", "base, parts...", "Joins a folder and the parts below it with the right separator. Parts may be a list: @join_path(base: $folder, ['archive', $name]).", KType.String,
                c => JoinPath(c.Args));
            p.Command("full_path", "path: file_path", "The absolute path.", KType.String, c => PathOf(c.Need(0), c));
            p.Command("cwd", "", "The folder kscript was run from.", KType.String, c => c.Host.WorkingDirectory);
            p.Command("home", "", "The user's home folder.", KType.String, c => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            p.Command("temp_folder", "", "The folder for temporary files.", KType.String, c => System.IO.Path.GetTempPath());
            p.Command("known_folder", "name: home|desktop|documents|downloads|music|pictures|videos|appdata|temp", "A standard folder: home, desktop, documents, downloads, music, pictures, videos, appdata or temp.", KType.String, c => KnownFolder(c, c.Str(0)));

            p.Command("move", "from: file_path, to: file_path, overwrite?: bool", "Moves (or renames) a file or folder, and returns it as a file value. to is a full path, or an existing folder to move it into. overwrite: true replaces a file that is already there.", KType.File,
                c => Transfer(c, move: true));
            p.Command("copy", "from: file_path, to: file_path, overwrite?: bool", "Copies a file or folder, and returns the copy as a file value. to is a full path, or an existing folder to copy it into. overwrite: true replaces files that are already there.", KType.File,
                c => Transfer(c, move: false));
            p.Command("delete", "path: file_path", "Deletes a file, or a folder and everything in it. Does nothing if it isn't there.", KType.Null, c =>
            {
                c.Host.CheckWrite("@delete()");
                string path = PathOf(c.Need(0), c);
                if (File.Exists(path)) File.Delete(path);
                else if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                return null;
            });
            p.Command("create_folder", "path: file_path", "Creates a folder (and any folders above it), and returns it as a file value. Does nothing if it is already there.", KType.File, c =>
            {
                c.Host.CheckWrite("@create_folder()");
                string path = PathOf(c.Need(0), c);
                Directory.CreateDirectory(path);
                return new FileValue(path);
            });
            p.Command("link", "to: string, at: file_path", "Makes a link at at: that points to another file or folder, and returns it as a file value. to is kept as written, so a relative one is from the link's own folder ('0.62.0' beside latest). A link already at at: is replaced in one step, so a reader never finds it missing; a file or folder there is left alone and is an error.", KType.File,
                c => Link(c, c.Str(0), PathOf(c.Need(1), c)));
            FileFormats.Register(p);
            RegisterExamples(p);
            p.AgentNotes(
                ("@join_path", new AgentNotes(prefer: "@join_path(base: $dir, ['reports', 'a.txt']) over joining text with / or \\.")),
                ("@read", new AgentNotes(prefer: "@read($path, as: Type) checks a JSON file's shape; the format comes from the extension.", pitfall: "A missing file throws FileNotFound: check @exists($path) or catch it.")),
                ("@known_folder", new AgentNotes(prefer: "@known_folder(downloads) over building paths from $env.HOME.")));
        }

        /// <summary>Usage examples, shown in hover and run by kscript docs.</summary>
        private static void RegisterExamples(PackageBuilder p)
        {
            p.Examples(
                ("@read", "<!-- people.json is read as JSON because of its extension: 'Joan' -->\n<do>@write('people.json', [{ name: 'Joan', age: 82 }])</do>\n<echo>{ @read('people.json')->first().name }</echo>\n"
                    + "<!-- as: lines reads a text file a line at a time: ['milk', 'eggs'] -->\n<do>@write('todo.txt', ['milk', 'eggs'], as: lines)</do>\n<echo>{ @read('todo.txt', as: lines) }</echo>"),
                ("@write", "<!-- a map written to settings.json is written as JSON -->\n<do>@write('settings.json', { theme: 'dark', size: 14 })</do>\n<echo>{ @read('settings.json', as: text) }</echo>\n"
                    + "<!-- append adds text to the end: 'one;two;' -->\n<do>@write('log.txt', 'one;')</do>\n<do>@write('log.txt', 'two;', append)</do>\n<echo>{ @read('log.txt') }</echo>"),
                ("@exists", "<do>@write('a.txt', 'a')</do>\n<echo>{ @exists('a.txt') } { @exists('b.txt') }</echo>"),
                ("@is_file", "<do>@write('a.txt', 'a')</do>\n<echo>{ @is_file('a.txt') } { @is_file('.') }</echo>"),
                ("@is_folder", "<do>@create_folder('photos')</do>\n<echo>{ @is_folder('photos') }</echo>"),
                ("@folders", "<do>@create_folder('2025'); @create_folder('2026')</do>\n<echo>{ @folders('.')->map(fn(f) => $f.name)->sort() }</echo>"),
                ("@move", "<do>@write('report.txt', 'Q3')</do>\n<do>@create_folder('archive')</do>\n<let name=\"file\" value=\"@file('report.txt')\" />\n<do>@move($file, @join_path('archive', $file.name))</do>\n<echo>{ @exists('archive/report.txt') } { @exists('report.txt') }</echo>"),
                ("@copy", "<do>@write('a.txt', 'a')</do>\n<echo>{ @copy('a.txt', 'b.txt').name }</echo>"),
                ("@delete", "<do>@write('old.txt', 'x')</do>\n<do>@delete('old.txt')</do>\n<echo>{ @exists('old.txt') }</echo>"),
                ("@create_folder", "<echo>{ @create_folder('out/reports').name }</echo>"),
                ("@link", "<!-- latest points at the newest release's folder: its notes read through it -->\n<do>@write('releases/0.62.0/notes.txt', 'Faster serve')</do>\n<do>@link('0.62.0', at: 'releases/latest')</do>\n<echo>{ @read('releases/latest/notes.txt') }</echo>"),
                ("@join_path", "@join_path('reports', '2026', 'november.pdf')"),
                ("@full_path", "@full_path('notes.txt')->ends_with('notes.txt')"),
                ("@cwd", "@cwd()->count() > 0"),
                ("@home", "@home()->count() > 0"),
                ("@temp_folder", "@temp_folder()->count() > 0"),
                ("@known_folder", "@known_folder(downloads)->count() > 0"),
                ("file.path", "@file('notes.txt').path->ends_with('notes.txt')"),
                ("file.name", "@file('reports/q3.pdf').name"),
                ("file.stem", "@file('reports/q3.pdf').stem"),
                ("file.extension", "@file('reports/q3.pdf').extension"),
                ("file.directory", "@file('reports/q3.pdf').directory.name"),
                ("file.exists", "@file('missing.txt').exists"),
                ("file.is_file", "<do>@write('a.txt', 'a')</do>\n<echo>{ @file('a.txt').is_file }</echo>"),
                ("file.is_folder", "<do>@create_folder('photos')</do>\n<echo>{ @file('photos').is_folder }</echo>"),
                ("file.size", "<do>@write('a.txt', 'hello')</do>\n<echo>{ @file('a.txt').size } bytes</echo>"),
                ("file.modified", "<do>@write('a.txt', 'hello')</do>\n<echo>{ @file('a.txt').modified.year ge 2026 }</echo>"),
                ("file.created", "<do>@write('a.txt', 'hello')</do>\n<echo>{ @file('a.txt').created.year ge 2000 }</echo>"),
                ("file->read", "<!-- 'dark': settings.json is read as JSON -->\n<do>@write('settings.json', { theme: 'dark' })</do>\n<echo>{ @file('settings.json')->read().theme }</echo>"),
                ("file->join", "@file('reports')->join('2026', 'q3.pdf').name"),
                ("file->relative_to", "@file('reports/2026/q3.pdf')->relative_to('reports')"),
                ("file.mime", "@file('photos/cat.png').mime"),
                ("file->sha256", "<do>@write('a.txt', 'hello')</do>\n<echo>{ @file('a.txt')->sha256() }</echo>"),
                ("file->write", "<!-- 'Buy milk': ->write returns the file, so it can be read back -->\n<echo>{ @file('notes/today.txt')->write('Buy milk')->read() }</echo>"),
                ("file->copy_to", "<do>@write('a.txt', 'a')</do>\n<echo>{ @file('a.txt')->copy_to('b.txt').name }</echo>"),
                ("file->move_to", "<do>@write('draft.txt', 'a')</do>\n<echo>{ @file('draft.txt')->move_to('final.txt').name } { @exists('draft.txt') }</echo>"),
                ("file->delete", "<do>@write('old.txt', 'x')</do>\n<echo>{ @file('old.txt')->delete() } { @exists('old.txt') }</echo>"));
        }

        private static void EnsureFolder(string path)
        {
            string dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }

        private static object List(CallContext c, Func<string, string, SearchOption, IEnumerable<string>> enumerate)
        {
            string folder = PathOf(c.Need(0), c);
            if (!Directory.Exists(folder)) throw new KScriptException($"There is no folder at '{folder}'.", ErrorTypes.FileNotFound);
            string pattern = c.Has(1) && c.Arg(1) != null ? c.Str(1) : "*";
            var option = c.Bool(2) ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            return enumerate(folder, pattern, option).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Select(x => (object)new FileValue(x)).ToList();
        }

        private static object Transfer(CallContext c, bool move) => Transfer(c, PathOf(c.Need(0), c), PathOf(c.Need(1), c), c.Bool(2), move);

        internal static object Transfer(CallContext c, string from, string to, bool overwrite, bool move)
        {
            c.Host.CheckWrite(c.Name.EndsWith("_to", StringComparison.Ordinal) ? $"->{c.Name}()" : $"@{c.Name}()");
            bool isFolder = Directory.Exists(from);
            if (!isFolder && !File.Exists(from)) throw new KScriptException($"There is no file or folder at '{from}'.", ErrorTypes.FileNotFound);
            if (Directory.Exists(to)) to = System.IO.Path.Combine(to, System.IO.Path.GetFileName(from.TrimEnd(System.IO.Path.DirectorySeparatorChar)));
            if (string.Equals(from, to, StringComparison.Ordinal)) return new FileValue(to);
            if (isFolder && to.StartsWith(from.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new KScriptException($"'{from}' can't be {(move ? "moved" : "copied")} into itself ('{to}'). Choose a folder outside it.", ErrorTypes.Argument);
            if (!overwrite && (File.Exists(to) || Directory.Exists(to)))
                throw new KScriptException($"'{to}' already exists. Add overwrite: true to replace it.", ErrorTypes.IO);
            EnsureFolder(to);

            if (!isFolder)
            {
                if (move) File.Move(from, to, overwrite);
                else File.Copy(from, to, overwrite);
            }
            else if (move)
            {
                if (overwrite && Directory.Exists(to)) Directory.Delete(to, recursive: true);
                Directory.Move(from, to);
            }
            else
            {
                CopyFolder(from, to, overwrite);
            }
            return new FileValue(to);
        }

        /// <summary>@link(to, at:): a symbolic link at <paramref name="at"/> to <paramref name="target"/>, replacing a link already there in one rename.</summary>
        private static object Link(CallContext c, string target, string at)
        {
            c.Host.CheckWrite("@link()");
            if (string.IsNullOrWhiteSpace(target)) throw c.Error("@link() needs to: what the link points to, such as @link('0.62.0', at: 'releases/latest').", ErrorTypes.Argument);
            var existing = new FileInfo(at);
            if (existing.Exists || Directory.Exists(at))
            {
                if (existing.LinkTarget == null && new DirectoryInfo(at).LinkTarget == null)
                    throw new KScriptException($"'{at}' is a {(Directory.Exists(at) ? "folder" : "file")}, not a link, so @link() won't replace it. Delete it first if it should go.", ErrorTypes.IO);
            }
            EnsureFolder(at);
            string temporary = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(at)!, "." + System.IO.Path.GetFileName(at) + ".link-" + Guid.NewGuid().ToString("N")[..8]);
            File.CreateSymbolicLink(temporary, target);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    if (File.Exists(at) || Directory.Exists(at)) { if (Directory.Exists(at)) Directory.Delete(at); else File.Delete(at); }
                    File.Move(temporary, at);
                }
                else if (rename(temporary, at) != 0)
                {
                    throw new KScriptException($"Couldn't make the link at '{at}' (error {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}).", ErrorTypes.IO);
                }
            }
            catch
            {
                File.Delete(temporary);
                throw;
            }
            return new FileValue(at);
        }

        /// <summary>rename(2): replaces a link in one step, which File.Move won't do when the old link points at a folder.</summary>
        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        private static extern int rename(string from, string to);

        private static void CopyFolder(string from, string to, bool overwrite)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.GetFiles(from)) File.Copy(file, System.IO.Path.Combine(to, System.IO.Path.GetFileName(file)), overwrite);
            foreach (string dir in Directory.GetDirectories(from)) CopyFolder(dir, System.IO.Path.Combine(to, System.IO.Path.GetFileName(dir)), overwrite);
        }

        private static string KnownFolder(CallContext c, string name)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string Special(Environment.SpecialFolder folder, string xdg, string fallback) =>
                (OperatingSystem.IsLinux() ? XdgUserDir(home, xdg) : null)
                ?? (Environment.GetFolderPath(folder) is { Length: > 0 } d && d != home ? d : System.IO.Path.Combine(home, fallback));

            return name.Trim().ToLowerInvariant() switch
            {
                "home" => home,
                "desktop" => Special(Environment.SpecialFolder.DesktopDirectory, "DESKTOP", "Desktop"),
                "documents" => Special(Environment.SpecialFolder.MyDocuments, "DOCUMENTS", "Documents"),
                "downloads" => (OperatingSystem.IsLinux() ? XdgUserDir(home, "DOWNLOAD") : null)
                    ?? (OperatingSystem.IsWindows() ? WindowsDownloads() : null)
                    ?? System.IO.Path.Combine(home, "Downloads"),
                "music" => Special(Environment.SpecialFolder.MyMusic, "MUSIC", "Music"),
                "pictures" => Special(Environment.SpecialFolder.MyPictures, "PICTURES", "Pictures"),
                "videos" => Special(Environment.SpecialFolder.MyVideos, "VIDEOS", OperatingSystem.IsMacOS() ? "Movies" : "Videos"),
                "appdata" => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                _ => System.IO.Path.GetTempPath(), // temp: the name's type allows only these names
            };
        }

        /// <summary>Reads XDG_&lt;key&gt;_DIR from the environment or ~/.config/user-dirs.dirs (Linux desktops rename these folders per language).</summary>
        private static string XdgUserDir(string home, string key)
        {
            string value = Environment.GetEnvironmentVariable("XDG_" + key + "_DIR");
            if (string.IsNullOrEmpty(value))
            {
                string config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : System.IO.Path.Combine(home, ".config");
                string file = System.IO.Path.Combine(config, "user-dirs.dirs");
                if (!File.Exists(file)) return null;
                string prefix = "XDG_" + key + "_DIR=";
                value = File.ReadLines(file).Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal))?.Substring(prefix.Length).Trim('"');
            }
            if (string.IsNullOrEmpty(value)) return null;
            value = value.Replace("$HOME", home);
            // XDG uses $HOME itself for folders that are turned off; that's no answer for "downloads".
            return System.IO.Path.IsPathRooted(value) && System.IO.Path.GetFullPath(value).TrimEnd('/') != home.TrimEnd('/') ? value : null;
        }

        // Runs only on Windows, so a Linux coverage run can't reach it.
        [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static string WindowsDownloads()
        {
            var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(downloads, 0, IntPtr.Zero, out IntPtr path) != 0) return null;
            try
            {
                return System.Runtime.InteropServices.Marshal.PtrToStringUni(path);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem(path);
            }
        }

        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SHGetKnownFolderPath([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);
    }
}
