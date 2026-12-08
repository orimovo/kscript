using KScript.Runtime;

namespace KScript.Tests;

/// <summary>
/// A record method's arguments bound at run time: a name it hasn't got, and a value given twice, stop the run with an
/// Argument error even though the method is declared once per type and shared by every record. The editor reports
/// both before the run, so they can't sit in a sample script.
/// </summary>
public class RecordMethodArgumentTests
{
    private const string Counter = "type Counter {\n  n: int\n  fn ahead(by: int, times: int = 1): int => .n + $by * $times\n}\n$few = Counter(n: 1)\n";

    private static KScriptException Fails(string code) =>
        Assert.Throws<KScriptException>(() => ScriptRunner.Run(Counter + code, path: Path.Combine(Path.GetTempPath(), "record-methods.kscript")));

    [Fact]
    public void AnUnknownNameIsAnArgumentError()
    {
        KScriptException error = Fails("echo $few->ahead(2, steps: 3)\n");
        Assert.Equal("Argument", error.Type);
        Assert.Contains("steps", error.Message);
    }

    [Fact]
    public void AValueGivenTwiceIsAnArgumentError()
    {
        KScriptException error = Fails("echo $few->ahead(2, by: 3)\n");
        Assert.Equal("Argument", error.Type);
        Assert.Contains("by", error.Message);
    }

    [Fact]
    public void TheSameMethodReadsEachRecordsOwnFields() =>
        Assert.Equal("7\n106\n", ScriptRunner.Run(Counter + "$many = Counter(n: 100)\necho $few->ahead(2, times: 3)\necho $many->ahead(2, times: 3)\n", path: Path.Combine(Path.GetTempPath(), "record-methods.kscript")));
}
