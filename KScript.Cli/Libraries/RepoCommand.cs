using System;
using System.IO;
using System.Linq;
using KScript.Projects;
using KScript.Runtime;

namespace KScript.Cli
{
    public static class RepoCommand
    {
        public static int Run(string[] args, TextWriter output, TextWriter error) =>
            Run(args, output, error, WorkingFolder.Current);

        internal static int Run(string[] args, TextWriter output, TextWriter error, string workingDirectory)
        {
            if (args.SequenceEqual(new[] { "add", "--help" }) || args.SequenceEqual(new[] { "add", "-h" }))
            {
                CliReference.PrintCommand(output, CliReference.Find("repo"));
                return ExitCodes.Ok;
            }
            string space = args is [_, _, "--as", var given] ? given : null;
            if (args.Length is not (2 or 4) || args[0] != "add" || (args.Length == 4 && space == null) || !LibCommand.TryParseRepository(args[1], out string repository))
            {
                error.WriteLine(CliReference.Usage("repo"));
                return ExitCodes.Usage;
            }
            if (space != null && !LibrarySources.IsNamespace(space))
            {
                error.WriteLine($"'{space}' can't be a provider namespace. Use lower-case words joined by hyphens, such as acme.");
                return ExitCodes.Usage;
            }
            if (space != null && LibrarySources.Namespaces.ContainsKey(space))
            {
                error.WriteLine($"{space} is one of KScript's own provider namespaces ({LibrarySources.FileName}). Choose another name.");
                return ExitCodes.Usage;
            }
            try
            {
                string root = ProjectConfig.FindAndLoad(workingDirectory)?.Directory ?? workingDirectory;
                bool added = LibraryRepositories.Add(root, repository, space);
                string what = space == null ? repository : $"{repository} as the provider namespace {space}";
                output.WriteLine(added ? $"Registered {what} in {root}." : $"{what} is already available in {root}.");
                return ExitCodes.Ok;
            }
            catch (ProjectConfigException ex) { error.WriteLine(ex.Message); return ExitCodes.Usage; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error.WriteLine($"Could not register {repository}: {ex.Message}");
                return ExitCodes.Failed;
            }
        }
    }
}
