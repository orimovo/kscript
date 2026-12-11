using System;

using SharpFuzz;

namespace KScript.Fuzz
{
    /// <summary>Runs one fuzz target under libFuzzer (libfuzzer-dotnet passes its name as the one argument).</summary>
    /// <remarks>
    /// To run one on Linux as .github/workflows/fuzz.yml does:
    /// <code>
    /// dotnet publish KScript.Fuzz -c Release -o fuzz-out
    /// dotnet tool install --global SharpFuzz.CommandLine --version 2.3.0
    /// sharpfuzz fuzz-out/KScript.Core.dll &amp;&amp; sharpfuzz fuzz-out/KScript.Web.dll
    /// clang -fsanitize=fuzzer libfuzzer-dotnet.cc -o libfuzzer-dotnet   # github.com/Metalnem/libfuzzer-dotnet
    /// ./libfuzzer-dotnet --target_path=fuzz-out/KScript.Fuzz --target_arg=json -timeout=10 KScript.Fuzz/corpus/json
    /// </code>
    /// A crash leaves its input as crash-*; run it again by giving that file instead of the corpus folder.
    /// </remarks>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            switch (args.Length == 1 ? args[0] : null)
            {
                case "json":
                    Fuzzer.LibFuzzer.Run(FuzzTargets.Json);
                    return 0;
                case "http":
                    Fuzzer.LibFuzzer.Run(FuzzTargets.Http);
                    return 0;
                default:
                    Console.Error.WriteLine("usage: KScript.Fuzz json|http (run by libfuzzer-dotnet: see Program.cs)");
                    return 2;
            }
        }
    }
}
