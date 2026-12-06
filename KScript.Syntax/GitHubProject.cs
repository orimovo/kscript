namespace KScript
{
    /// <summary>KScript's home on GitHub, named once. The C# code builds every other owner, repository and URL from these.</summary>
    public static class GitHubProject
    {
        public const string Owner = "orimovo";
        public const string Repository = Owner + "/kscript";
        public const string Url = "https://github.com/" + Repository;

        /// <summary>The default branch's files as served raw, such as the install scripts.</summary>
        public const string RawUrl = "https://raw.githubusercontent.com/" + Repository + "/master";
    }
}
