using System.Text;

using KScript.Metadata;
using KScript.Runtime;

namespace KScript.Storage
{
    /// <summary>
    /// One of an app's folders (config, data, cache, state or logs), with methods to read and write the files in it:
    /// <c>@storage(config)->write('settings.json', $settings)</c>. Names are paths inside the folder; a name that
    /// would leave it (an absolute path, or ..) is refused.
    /// </summary>
    public sealed class StorageFolder : IKObject
    {
        public StorageFolder(string app, string kind, string path)
        {
            App = app;
            Kind = kind;
            Path = System.IO.Path.GetFullPath(path);
        }

        public string App { get; }
        public string Kind { get; }
        public string Path { get; }

        public string TypeName => KType.Storage;

        public string ToText() => Path;

        public override string ToString() => Path;

        public override bool Equals(object obj) => obj is StorageFolder f && f.Path == Path;

        public override int GetHashCode() => Path.GetHashCode();

        public bool TryGetMember(string name, out object value)
        {
            value = name switch
            {
                "path" => Path,
                "app" => App,
                "kind" => Kind,
                _ => null,
            };
            return value != null;
        }

        /// <summary>The full path of a name inside the folder. Throws when the name would leave it.</summary>
        public string Resolve(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new KScriptException("The file name is empty. Give a name inside the folder, such as 'settings.json'.", ErrorTypes.Argument);
            string relative = name.Trim().Replace('\\', '/');
            if (System.IO.Path.IsPathRooted(relative) || relative.Split('/').Contains(".."))
                throw new KScriptException($"'{name}' isn't inside the app's {Kind} folder. Use a name such as 'settings.json' or 'notes/today.txt'.", ErrorTypes.Permission);
            return System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, relative));
        }

        /// <summary>Methods go through the package, so their arguments are bound by name first (default:, ttl:, recursive).</summary>
        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            result = null;
            return false;
        }

        /// <summary>Runs a method with its arguments already bound to their places.</summary>
        internal bool Invoke(CallContext call, string name, out object result)
        {
            result = name switch
            {
                "path_of" => Resolve(call.Str(0)),
                "exists" => call.Has(0) && call.Arg(0) != null ? Exists(Resolve(call.Str(0))) : Directory.Exists(Path),
                "read" => Read(call),
                "file" => new KScript.IO.FileValue(Resolve(call.Str(0)), Path),
                "move" => Transfer(call, move: true),
                "copy" => Transfer(call, move: false),
                "write" => Write(call),
                "delete" => Delete(call),
                "list" => List(call),
                "folder" => new StorageFolder(App, Kind, Resolve(call.Str(0))),
                "clear" => Clear(call),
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

        private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

        /// <summary>A file read in the format its extension names, or the default (null) when the file isn't there yet.</summary>
        private object Read(CallContext call)
        {
            string path = Resolve(call.Str(0));
            return File.Exists(path) ? KScript.IO.FileData.Read(call, path, 2, call.Bool(3, true)) : call.Arg(1);
        }

        /// <summary>
        /// Writes a value as <c>@write()</c> does. A file is written beside itself and then moved over the old one, so a crash
        /// never leaves half a settings file; append adds text to the end instead.
        /// </summary>
        private object Write(CallContext call)
        {
            call.Host.CheckWrite("->write()");
            string path = Resolve(call.Str(0));
            bool append = call.Bool(4);
            KScript.IO.FileData.Save(path, KScript.IO.FileData.Encode(call, path, call.Need(1), call.Has(2) ? call.Arg(2) : null, call.Has(3) ? call.List(3) : null, append), append, atomic: !append);
            return null;
        }

        /// <summary>Moves or copies a file (or folder) to another name in the folder; overwrite replaces what is there.</summary>
        private object Transfer(CallContext call, bool move)
        {
            call.Host.CheckWrite($"->{call.Name}()");
            string from = Resolve(call.Str(0)), to = Resolve(call.Str(1));
            bool isFolder = Directory.Exists(from);
            if (!isFolder && !File.Exists(from)) throw new KScriptException($"There is no '{call.Str(0)}' in the app's {Kind} folder.", ErrorTypes.FileNotFound);
            if (string.Equals(from, to, StringComparison.Ordinal)) return null;
            if (isFolder && to.StartsWith(from.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new KScriptException($"'{call.Str(0)}' can't be {(move ? "moved" : "copied")} into itself.", ErrorTypes.Argument);
            bool overwrite = call.Bool(2);
            if (!overwrite && (File.Exists(to) || Directory.Exists(to)))
                throw new KScriptException($"'{call.Str(1)}' is already in the app's {Kind} folder. Add overwrite to replace it.", ErrorTypes.IO);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(to));
            if (!isFolder)
            {
                if (move) File.Move(from, to, overwrite);
                else File.Copy(from, to, overwrite);
                return null;
            }
            if (Directory.Exists(to)) Directory.Delete(to, recursive: true);
            else if (File.Exists(to)) File.Delete(to);
            if (move) Directory.Move(from, to);
            else CopyFolder(from, to);
            return null;
        }

        private static void CopyFolder(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.GetFiles(from)) File.Copy(file, System.IO.Path.Combine(to, System.IO.Path.GetFileName(file)), true);
            foreach (string dir in Directory.GetDirectories(from)) CopyFolder(dir, System.IO.Path.Combine(to, System.IO.Path.GetFileName(dir)));
        }

        private object Delete(CallContext call)
        {
            call.Host.CheckWrite("->delete()");
            string path = Resolve(call.Str(0));
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
            if (!Directory.Exists(path)) return false;
            Directory.Delete(path, recursive: true);
            return true;
        }

        private object List(CallContext call)
        {
            if (!Directory.Exists(Path)) return new List<object>();
            // A regex (/\.json$/) is matched against each name, folders included; text is a wildcard such as '*.json'.
            RegexValue regex = Values.Unwrap(call.Arg(0)) as RegexValue;
            string pattern = regex == null && call.Has(0) && call.Arg(0) != null ? call.Str(0) : "*";
            string[] parts = pattern.Replace('\\', '/').Split('/');
            if (System.IO.Path.IsPathRooted(pattern) || pattern.StartsWith('/') || pattern.StartsWith('\\') || parts.Contains(".."))
                throw new KScriptException($"'{pattern}' isn't inside the app's {Kind} folder. Use a pattern such as '*.json' or 'notes/*.txt'.", ErrorTypes.Permission);
            // A pattern may name a folder first (notes/*.txt); one that isn't there has no files.
            if (parts.Length > 1 && !Directory.Exists(System.IO.Path.Combine(Path, string.Join('/', parts[..^1])))) return new List<object>();
            var option = call.Bool(1) ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            return Directory.EnumerateFiles(Path, pattern, option)
                .Select(f => System.IO.Path.GetRelativePath(Path, f).Replace('\\', '/'))
                .Where(f => regex == null || RegexValue.Run(regex, r => r.IsMatch(f)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Cast<object>()
                .ToList();
        }

        private object Clear(CallContext call)
        {
            call.Host.CheckWrite("->clear()");
            if (!Directory.Exists(Path)) return 0d;
            int count = 0;
            foreach (string file in Directory.GetFiles(Path))
            {
                File.Delete(file);
                count++;
            }
            foreach (string dir in Directory.GetDirectories(Path))
            {
                count += Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length;
                Directory.Delete(dir, recursive: true);
            }
            return (double)count;
        }

        internal static readonly (string Name, string Type, string Description)[] Fields =
        {
            ("path", KType.String, "The folder's full path."),
            ("app", KType.String, "The app the folder belongs to."),
            ("kind", KType.String, "Which of the app's folders it is: config, data, cache, state or logs."),
        };

        internal static readonly (string Name, string Params, string Description, string Returns)[] Methods =
        {
            ("path_of", "name", "The full path of a file in the folder. The folder's own path is the field .path.", KType.String),
            ("exists", "name?", "True if the file (or, without a name, the folder) is there.", KType.Bool),
            ("read", "name, default?, " + KScript.IO.FileData.ReadAs + ", header?: bool", "A file read in the format its extension names, as @read() reads it (settings.json as JSON, notes.txt as text), or default (null) when it isn't there yet. as: names the format, or a type the data is checked against.", KType.Any),
            ("file", "name", "A file in the folder as a file value, with .size, .modified, .mime and the file methods.", KType.File),
            ("move", "from, to, overwrite?: bool", "Moves (or renames) a file or folder inside the folder. overwrite replaces what is at to.", KType.Null),
            ("copy", "from, to, overwrite?: bool", "Copies a file or folder inside the folder. overwrite replaces what is at to.", KType.Null),
            ("write", "name, value, " + KScript.IO.FileData.WriteAs + ", headers?: list, append?: bool", "Writes a value to a file as @write() does (text as it is, lists and maps in the format the extension names), replacing it safely: a crash never leaves half a file. append adds text to the end instead. Folders are created as needed.", KType.Null),
            ("delete", "name", "Deletes a file, or a folder and everything in it. True if something was deleted.", KType.Bool),
            ("list", "pattern?, recursive?: bool", "The names of the files in the folder, such as ['notes/a.txt', 'settings.json']. pattern is a wildcard like '*.json', or a regex like /^notes\\/.*\\.md$/ matched against the whole name.", KType.List),
            ("folder", "name", "A folder inside this one, with the same methods.", KType.Storage),
            ("clear", "", "Deletes everything in the folder. Returns how many files were deleted.", KType.Number),
        };
    }

    /// <summary>
    /// KScript.Storage: the folders an app keeps its files in, in the right place on each platform, named after the app
    /// (app.name in kscript.json, else the script's name).
    /// </summary>
    public sealed class StoragePackage : KScriptPackage
    {
        public override string Name => "KScript.Storage";

        public override string Description => "App folders for config, data, cache, state and logs, in the right place on each platform, and buckets on S3-compatible servers (AWS S3, MinIO).";

        /// <summary>The app's name for a call: the app argument, else the script's project or name.</summary>
        public static string AppName(CallContext c, int appArgument)
        {
            if (c.Has(appArgument) && c.Arg(appArgument) != null) return AppFolders.CleanName(c.Str(appArgument));
            return AppFolders.CleanName(AppFolders.AppNameFor(c.Module?.Directory ?? c.Host.WorkingDirectory, c.Module?.Path));
        }

        /// <summary>One of the app's folders.</summary>
        public static StorageFolder Folder(CallContext c, int kindArgument, int appArgument)
        {
            string kind = AppFolders.CheckKind(c.Has(kindArgument) && c.Arg(kindArgument) != null ? c.Str(kindArgument) : "data");
            string app = AppName(c, appArgument);
            return new StorageFolder(app, kind, AppFolders.Folder(app, kind));
        }

        /// <summary>The bucket a call names (or the config's), made first when create is passed and it isn't there.</summary>
        public static Buckets.Bucket Bucket(CallContext c, int nameArgument, int createArgument)
        {
            string name = c.Has(nameArgument) && c.Arg(nameArgument) != null ? c.Str(nameArgument) : null;
            var client = new Buckets.S3Client(Buckets.S3Settings.For(c, name));
            if (c.Bool(createArgument) && !client.BucketExists())
            {
                c.Host.CheckWrite("@bucket(create)");
                client.CreateBucket();
            }
            return new Buckets.Bucket(client, string.Empty);
        }

        protected override void Register(PackageBuilder p)
        {
            foreach (var f in StorageFolder.Fields)
                p.Field(KType.Storage, f.Name, f.Type, f.Description);
            foreach (var m in StorageFolder.Methods)
                p.Method(KType.Storage, m.Name, m.Params, m.Description, m.Returns, (t, c) => ((StorageFolder)t).Invoke(c, m.Name, out object r) ? r : null);

            foreach (var f in Buckets.Bucket.Fields)
                p.Field(KType.Bucket, f.Name, f.Type, f.Description);
            foreach (var m in Buckets.Bucket.Methods)
                p.Method(KType.Bucket, m.Name, m.Params, m.Description, m.Returns, (t, c) => ((Buckets.Bucket)t).Invoke(c, m.Name, out object r) ? r : null);

            p.Requires("KScript.IO");
            p.Command("bucket", "name?, create?: bool",
                "A bucket on an S3-compatible server: AWS S3, MinIO, Cloudflare R2 and the like. The server and its key come from storage.s3 in the project's config (endpoint, region, key, secret, bucket), else the AWS_* variables. name picks another bucket on the same server; create makes the bucket when it isn't there.",
                KType.Bucket, c => Bucket(c, 0, 1),
                "<do>@bucket()->write('notes/today.txt', 'Buy milk')</do>\n<echo>{ @bucket()->read('notes/today.txt') }</echo>");
            p.Command("storage", "kind?: config|data|cache|state|logs, app?",
                "One of the app's folders, in the right place for this platform: config (settings), data (the app's files), cache (files that can be made again), state (history, recent files) or logs. The default is data. The app is app.name in kscript.json, else the script's name.",
                KType.Storage, c => Folder(c, 0, 1),
                "<do>@storage(config)->write('settings.json', { theme: 'dark' })</do>\n<echo>{ @storage(config)->read('settings.json').theme }</echo>");
            p.Command("app_name", "", "The name the app's folders are named after: app.name in kscript.json, else name, else the script's name.", KType.String, c => AppName(c, 99),
                "<echo>{ @app_name() }</echo>");
            p.Command("app_folders", "app?", "Every folder of the app, by kind: { config: ..., data: ..., cache: ..., state: ..., logs: ... }.", KType.Map, c =>
            {
                string app = AppName(c, 0);
                var map = new ScriptMap();
                foreach (string kind in AppFolders.Kinds) map[kind] = AppFolders.Folder(app, kind);
                return map;
            }, "<echo>{ @app_folders(app: 'Notes').cache }</echo>");

            p.Examples(
                ("storage->path_of", "<echo>{ @storage(data)->path_of('notes/today.txt') }</echo>"),
                ("storage->exists", "<echo>{ @storage(config)->exists('settings.json') }</echo>"),
                ("storage->read", "<!-- '' until notes.txt is written -->\n<echo>{ @storage(data)->read('notes.txt', default: '') }</echo>\n<type name=\"Settings\" fields=\"theme: string\" />\n<!-- settings.json read as JSON and checked against Settings -->\n<let name=\"settings\" value=\"@storage(config)->read('settings.json', as: Settings)\" />\n<echo>{ $settings?.theme ?? 'light' }</echo>"),
                ("storage->write", "<!-- a map written to settings.json is written as JSON -->\n<do>@storage(config)->write('settings.json', { theme: 'dark', size: 14 })</do>\n<!-- append adds a line to the log -->\n<do>@storage(logs)->write('app.log', 'Started' + @char_of(10), append)</do>"),
                ("storage->delete", "<do>@storage(cache)->delete('thumbnails')</do>"),
                ("storage->list", "<for each=\"name\" in=\"@storage(data)->list('*.txt', recursive)\"><echo>{ $name }</echo></for>"),
                ("storage->folder", "<let name=\"notes\" value=\"@storage(data)->folder('notes')\" />\n<do>$notes->write('today.txt', 'Buy milk')</do>"),
                ("storage->clear", "<echo>{ @storage(cache)->clear() } files removed</echo>"),
                ("storage->file", "<do>@storage(data)->write('notes.txt', 'Buy milk')</do>\n<echo>{ @storage(data)->file('notes.txt').size } bytes</echo>"),
                ("storage->move", "<do>@storage(data)->write('draft.txt', 'hi'); @storage(data)->move('draft.txt', 'final.txt')</do>\n<echo>{ @storage(data)->exists('final.txt') }</echo>"),
                ("storage->copy", "<do>@storage(data)->write('a.txt', 'hi'); @storage(data)->copy('a.txt', 'b.txt', overwrite)</do>\n<echo>{ @storage(data)->read('b.txt') }</echo>"),
                ("bucket->exists", "<echo>{ @bucket()->exists('reports/june.pdf') }</echo>"),
                ("bucket->read", "<!-- '' until notes.txt is written -->\n<echo>{ @bucket()->read('notes.txt', default: '') }</echo>"),
                ("bucket->write", "<!-- a map written to settings.json is written as JSON -->\n<do>@bucket()->write('settings.json', { theme: 'dark' })</do>"),
                ("bucket->delete", "<echo>{ @bucket()->delete('drafts') }</echo>"),
                ("bucket->list", "<for each=\"name\" in=\"@bucket()->list('*.pdf', recursive)\"><echo>{ $name }</echo></for>"),
                ("bucket->copy", "<do>@bucket()->copy('avatars/ann.png', 'backups/ann.png', overwrite)</do>"),
                ("bucket->move", "<do>@bucket()->move('uploads/new.png', 'avatars/ann.png')</do>"),
                ("bucket->folder", "<let name=\"avatars\" value=\"@bucket()->folder('avatars')\" />\n<echo>{ $avatars->list() }</echo>"),
                ("bucket->clear", "<echo>{ @bucket()->folder('thumbnails')->clear() } objects removed</echo>"),
                ("bucket->url", "<echo>{ @bucket()->url('reports/june.pdf', expires: 1h) }</echo>"));
        }
    }
}
