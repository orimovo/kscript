using System.Reflection;

namespace KScript.Runtime
{
    /// <summary>The product token KScript sends in HTTP Server and User-Agent headers.</summary>
    public static class HttpIdentity
    {
        public const string Product = "kscript";

        /// <summary>The version this binary was built as, such as "0.65.3" (release builds pass it from the tag).</summary>
        public static string Version { get; } = BuiltVersion();

        /// <summary>The product with its version, as a Server header writes it: kscript/0.65.3.</summary>
        public static string ProductWithVersion => Product + "/" + Version;

        private static string BuiltVersion()
        {
            var assembly = Assembly.GetEntryAssembly() ?? typeof(HttpIdentity).Assembly;
            string informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            int plus = informational.IndexOf('+');
            return plus >= 0 ? informational.Substring(0, plus) : informational;
        }
    }
}
