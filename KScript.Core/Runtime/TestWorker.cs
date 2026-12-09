namespace KScript.Runtime
{
    /// <summary>
    /// The worker this process is in a parallel <c>kscript test</c> run (<c>kscript test --parallel</c>): its number,
    /// from <see cref="EnvironmentVariables.TestWorker"/>, which the run sets in each worker it starts. Packages use it
    /// to keep what a worker makes apart from the others, such as KScript.Data's database for <c>test.database: config</c>.
    /// </summary>
    public static class TestWorker
    {
        /// <summary>This process's worker number (1, 2, ...), or null when it isn't a worker.</summary>
        public static int? Number =>
            int.TryParse(System.Environment.GetEnvironmentVariable(EnvironmentVariables.TestWorker), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) && n > 0 ? n : null;
    }
}
