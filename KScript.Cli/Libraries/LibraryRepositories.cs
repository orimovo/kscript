using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace KScript.Cli
{
    internal static class LibraryRepositories
    {
        internal const string DefaultRepository = GitHubProject.Repository;

        /// <summary>Owners whose public repositories can be named in owner/repo@library without kscript repo add first.</summary>
        internal static IReadOnlyList<string> PublisherOwners { get; } = new[] { GitHubProject.Owner, "waggr-gb" };

        /// <summary>A repository in library-sources.json (the copy this build shipped), searched for every bare name.</summary>
        internal static bool IsSource(string repository) =>
            LibrarySources.Repositories.Contains(repository, System.StringComparer.OrdinalIgnoreCase);

        internal static bool IsPublisherRepository(string repository)
        {
            int slash = repository.IndexOf('/');
            return slash > 0 && slash < repository.Length - 1 && slash == repository.LastIndexOf('/')
                && PublisherOwners.Contains(repository[..slash]);
        }

        internal static bool Contains(string root, string repository) =>
            repository == DefaultRepository || IsSource(repository) || IsPublisherRepository(repository) || File.Exists(Registration(root, repository));

        internal static IEnumerable<string> Registered(string root)
        {
            string folder = Path.Combine(root, ".kscript", "repos");
            LibCommand.CheckDestination(root, folder);
            if (!Directory.Exists(folder)) yield break;
            foreach (string file in Directory.EnumerateFiles(folder).OrderBy(Path.GetFileName, System.StringComparer.Ordinal))
            {
                string marker = Path.GetFileName(file);
                if (marker.Count(c => c == '@') != 1 || new FileInfo(file).LinkTarget != null) continue;
                string name = marker.Replace('@', '/');
                if (LibCommand.TryParseRepository(name, out var repository) && repository == name) yield return repository;
            }
        }

        /// <summary>
        /// Provider namespaces this project registered (kscript repo add owner/repo --as name): each registration file
        /// holds its namespace, if it was given one.
        /// </summary>
        internal static IEnumerable<(string Namespace, string Repository)> Namespaces(string root)
        {
            if (root == null) yield break;
            foreach (string repository in Registered(root))
            {
                string space = File.ReadAllText(Registration(root, repository)).Trim();
                if (LibrarySources.IsNamespace(space)) yield return (space, repository);
            }
        }

        /// <summary>
        /// Registers <paramref name="repository"/> as a library source and, with <paramref name="space"/>, as that provider
        /// namespace. False when it was already there as asked.
        /// </summary>
        internal static bool Add(string root, string repository, string space)
        {
            string registration = Registration(root, repository);
            if (space == null) return Add(root, repository);
            foreach (var (taken, other) in Namespaces(root))
                if (taken == space && other != repository)
                    throw new IOException($"The namespace {space} already names {other} in this project.");
            if (File.Exists(registration) && File.ReadAllText(registration).Trim() == space) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(registration));
            File.WriteAllText(registration, space + "\n");
            return true;
        }

        internal static bool Add(string root, string repository)
        {
            if (repository == DefaultRepository || IsSource(repository) || IsPublisherRepository(repository)) return false;
            string registration = Registration(root, repository);
            if (File.Exists(registration)) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(registration));
            try
            {
                // Each repository has its own marker, so two processes can add sources independently.
                using var marker = new FileStream(registration, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                return true;
            }
            catch (IOException) when (File.Exists(registration)) { return false; }
        }

        private static string Registration(string root, string repository)
        {
            string path = Path.Combine(root, ".kscript", "repos", repository.Replace('/', '@'));
            LibCommand.CheckDestination(root, path);
            return path;
        }
    }
}
