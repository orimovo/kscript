using KScript.Projects;

namespace KScript.Tests;

/// <summary>
/// kscript serve no longer hands over to a hand-written Compose file: Docker is a run environment's runtime
/// (kscript make docker, kscript run --env docker). The old spellings are errors that say what to use, never aliases.
/// </summary>
public sealed class ServeDockerRetiredTests
{
    [Theory]
    [InlineData("--docker")]
    [InlineData("--no-docker")]
    public void TheDockerFlagsOfServeSayToUseTheDockerEnvironment(string flag)
    {
        using var site = new TempSite(("index.html", "Ready"));
        var error = new StringWriter();
        int code = new CommandLine { Out = new StringWriter(), Error = error }.Run(new[] { "serve", site.Root, flag });
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains($"kscript serve {flag} was retired. Run the project in Docker with kscript run --env docker (kscript make docker adds environments/docker.kscript)", error.ToString());
    }

    [Theory]
    [InlineData("true")]
    [InlineData("\"auto\"")]
    [InlineData("{ \"service\": \"app\" }")]
    public void ServeDockerInKscriptJsonIsAnErrorWithTheFix(string value)
    {
        ProjectConfig project = ProjectConfig.Parse("{ \"serve\": { \"docker\": " + value + " } }", "/tmp/kscript.json");
        Assert.Contains(project.Errors, e => e.StartsWith("serve.docker was retired: kscript serve always serves here. Run the project in Docker with kscript run --env docker", StringComparison.Ordinal));
    }
}
