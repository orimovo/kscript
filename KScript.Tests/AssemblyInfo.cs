[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
[assembly: Xunit.TestFramework("KScript.Tests.TimeLimitFramework", "KScript.Tests")]

namespace KScript.Tests
{
    internal static class SuiteSetup
    {
        /// <summary>
        /// Outside CI, kscript test runs only the tests a change can affect, using a graph it keeps in the project.
        /// The suite's tests run kscript test on the same folders again and again and expect every test to run, so the
        /// suite always counts as CI. TestSelectionTests clears it to test picking.
        /// </summary>
        [System.Runtime.CompilerServices.ModuleInitializer]
        internal static void RunAsCi()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))) Environment.SetEnvironmentVariable("CI", "true");
        }

        /// <summary>
        /// kscript make docker and make project --docker install providers from orimovo/kscript-libs: in the suite, a fake
        /// GitHub serves them (<see cref="FakeProviders"/>), so no test reaches the network.
        /// </summary>
        [System.Runtime.CompilerServices.ModuleInitializer]
        internal static void ServeProvidersLocally() => KScript.Scaffolding.DockerMaker.Handler = () => new FakeProviders();

        /// <summary>Passwords are hashed at the lowest cost, as kscript test does, so the tests that hash take milliseconds.</summary>
        [System.Runtime.CompilerServices.ModuleInitializer]
        internal static void HashPasswordsFast()
        {
            if (Environment.GetEnvironmentVariable(KScript.Runtime.EnvironmentVariables.FastPasswordHashing) == null)
                Environment.SetEnvironmentVariable(KScript.Runtime.EnvironmentVariables.FastPasswordHashing, "1");
        }
    }
}
