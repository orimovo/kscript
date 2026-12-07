using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace KScript
{
    /// <summary>
    /// Finds out whether this kscript is a program built by <c>kscript compile</c>. Such a program's runtimeconfig.json
    /// names its manifest and its bundle id, and the .NET host extracts the program's files (its scripts, assets and
    /// manifest) to &lt;extraction folder&gt;/&lt;program name&gt;/&lt;bundle id&gt;. Plain kscript has neither property, so
    /// the check costs one lookup.
    /// </summary>
    internal static class CompiledApp
    {
        /// <summary>Must match KScript.Compile.ProgramPackager.ConfigProperty; kscript compile also looks for this
        /// text in KScript.dll to tell that a runtime can run programs.</summary>
        public const string ConfigProperty = "KScript.CompiledApp";

        /// <summary>Must match KScript.Compile.ProgramPackager.BundleIdProperty.</summary>
        public const string BundleIdProperty = "KScript.CompiledApp.BundleId";

        public static bool IsCompiled => AppContext.GetData(ConfigProperty) is string;

        public static string FindManifest() =>
            FindManifest(AppContext.GetData(ConfigProperty) as string,
                ExtractionFolder(AppContext.GetData(BundleIdProperty) as string, Environment.ProcessPath, Environment.GetEnvironmentVariable));

        /// <summary>The manifest under one of the search folders, or null when it isn't in any.</summary>
        internal static string FindManifest(string relative, string searchDirectories)
        {
            if (string.IsNullOrEmpty(relative) || string.IsNullOrEmpty(searchDirectories)) return null;
            foreach (string dir in searchDirectories.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir, relative);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            return null;
        }

        /// <summary>
        /// Where the .NET host extracted this program's files, worked out the way the host does it (the extractor in
        /// dotnet/runtime's corehost): DOTNET_BUNDLE_EXTRACT_BASE_DIR, else .net in the temp folder on Windows and in the
        /// home folder elsewhere; then the program's file name (without .exe) and the bundle id. Up to .NET 9 the host put
        /// this folder in NATIVE_DLL_SEARCH_DIRECTORIES; .NET 10 doesn't.
        /// </summary>
        internal static string ExtractionFolder(string bundleId, string processPath, Func<string, string> environment)
        {
            if (string.IsNullOrEmpty(bundleId) || string.IsNullOrEmpty(processPath)) return null;
            string root = environment("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
            if (string.IsNullOrEmpty(root))
            {
                string parent = OperatingSystem.IsWindows() ? Path.GetTempPath() : environment("HOME");
                if (string.IsNullOrEmpty(parent)) parent = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                root = Path.Combine(parent, ".net");
            }
            string name = Path.GetFileName(processPath);
            if (OperatingSystem.IsWindows() && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            return Path.Combine(Path.GetFullPath(root), name, bundleId);
        }

        internal sealed record Manifest(string Name, string Kind, string Main);

        public static Manifest Read(string path)
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = doc.RootElement;
            string main = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path), root.GetProperty("main").GetString()));
            return new Manifest(root.GetProperty("name").GetString(), root.GetProperty("kind").GetString(), main);
        }

        /// <summary>Arguments the program was opened with, without the ones macOS adds (-psn_…).</summary>
        public static string[] ScriptArguments(string[] args) => args.Where(a => !a.StartsWith("-psn_", StringComparison.Ordinal)).ToArray();
    }
}
