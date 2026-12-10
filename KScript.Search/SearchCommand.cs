using System.Globalization;

using KScript.Data;
using KScript.Data.Migrations;
using KScript.Output;
using KScript.Projects;
using KScript.Runtime;
using KScript.Syntax.Text;

namespace KScript.Searching
{
    /// <summary>
    /// <c>kscript search import|clear|status [Model...]</c>: fills the indexes of the project's searchable models from
    /// their tables, empties them, or shows how many records each holds. With no model named, every searchable model.
    /// </summary>
    public static class SearchCommand
    {
        public static string Usage => CliReference.Get("search").Usage;

        private static readonly string[] Actions = { "import", "clear", "status" };

        public static int Run(string[] args, TextWriter output, TextWriter error, string workingDirectory = null, string environment = null)
        {
            var cli = new CliOutput(output);
            var err = new CliOutput(error);
            CliArgs a = CliReference.Parse("search", args);
            if (CliReference.OptionProblem("search", a) is string problem) return Fail(err, problem, ExitCodes.Usage);
            if (a.Positional.Count == 0 || a.Has("help"))
            {
                output.WriteLine("Usage: " + Usage);
                output.WriteLine("Searchable models are those that extend Searchable (KScript.Search). Where their indexes are comes from search in the config.");
                return a.Has("help") ? ExitCodes.Ok : ExitCodes.Usage;
            }
            string action = a.Positional[0];
            if (!Actions.Contains(action))
            {
                string close = Spelling.Closest(action, Actions);
                return Fail(err, $"kscript search has no '{action}' command." + (close != null ? $" Did you mean search {close}?" : string.Empty) + " Usage: " + Usage, ExitCodes.Usage);
            }
            string folder = Path.GetFullPath(a.Value("project") ?? workingDirectory ?? WorkingFolder.Current);
            try
            {
                ProjectConfig project = ProjectConfig.FindAndLoad(folder);
                environment ??= project?.ConfigOptions(null).Environment ?? Environment.GetEnvironmentVariable("KSCRIPT_ENV");
                ConfigOptions config = project?.ConfigOptions(environment);
                if (config != null) config.Root ??= project.Directory;
                var host = new KScriptHost(output, error) { WorkingDirectory = project?.Directory ?? folder, Config = config };
                var migrator = new Migrator(folder, host, project);
                var interpreter = migrator.NewInterpreter();
                foreach (string path in migrator.ModelScripts())
                {
                    Module module = interpreter.Load(path);
                    try
                    {
                        interpreter.RunModule(module);
                    }
                    catch (KScriptException ex)
                    {
                        throw Interpreter.WithLocation(ex, module);
                    }
                }
                List<ModelInfo> searchable = ModelInfo.DeclaredBy(interpreter).Where(m => m.Table != null && m.Marks.Contains(ModelInfo.SearchMark)).OrderBy(m => m.Name, StringComparer.Ordinal).ToList();
                List<string> named = a.Positional.Skip(1).ToList();
                string unknown = named.FirstOrDefault(n => searchable.All(m => m.Name != n));
                if (unknown != null)
                {
                    string close = Spelling.Closest(unknown, searchable.Select(m => m.Name));
                    return Fail(err, $"{unknown} isn't a searchable model of this project." + (close != null ? $" Did you mean {close}?" : searchable.Count > 0 ? $" Searchable: {string.Join(", ", searchable.Select(m => m.Name))}." : string.Empty), ExitCodes.Usage);
                }
                if (named.Count > 0) searchable = searchable.Where(m => named.Contains(m.Name)).ToList();
                if (searchable.Count == 0)
                {
                    cli.Info("There are no searchable models. A model is searchable when it extends Searchable: model Book extends Searchable { ... }, after import KScript.Search.");
                    return ExitCodes.Ok;
                }
                var call = new CallContext(interpreter, "search", Array.Empty<object>());
                var rows = new List<IReadOnlyList<string>>();
                foreach (ModelInfo model in searchable)
                {
                    SearchIndex index = SearchIndex.ForModel(call, model);
                    switch (action)
                    {
                        case "import":
                            cli.Success($"{model.Name}: {Count(index.Import(call), "record")} in the {index.Uid} index ({index.Config.Driver}).");
                            break;
                        case "clear":
                            index.Engine.Clear(index);
                            cli.Success(index.Engine is DatabaseEngine
                                ? $"{model.Name}: the database driver searches the {model.Table} table itself, so there is no index to clear."
                                : $"{model.Name}: the {index.Uid} index is empty.");
                            break;
                        default:
                            rows.Add(new[] { model.Name, index.Uid, index.Config.Driver, Count(index.Engine.Count(index, call), "document") });
                            break;
                    }
                }
                if (action == "status") cli.Table(new[] { "Model", "Index", "Driver", "Holds" }, rows);
                return ExitCodes.Ok;
            }
            catch (ProjectConfigException ex)
            {
                ErrorReport.Write(error, ex);
                return ExitCodes.Usage;
            }
            catch (KScriptException ex)
            {
                ErrorReport.Write(error, ex);
                return ExitCodes.Failed;
            }
        }

        private static string Count(double n, string what) => n.ToString("0", CultureInfo.InvariantCulture) + " " + what + (n == 1 ? string.Empty : "s");

        private static int Fail(CliOutput err, string message, int code)
        {
            err.Error(message);
            return code;
        }
    }
}
