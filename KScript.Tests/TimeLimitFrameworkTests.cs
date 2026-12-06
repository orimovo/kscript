namespace KScript.Tests;

public class TimeLimitFrameworkTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    public void NoLimitUnlessTheVariableIsAPositiveNumber(string value) => Assert.Null(TimeLimitFramework.Limit(value));

    [Fact]
    public void TheVariableIsMilliseconds() => Assert.Equal(1.5m, TimeLimitFramework.Limit("1500"));

    [Fact]
    public void OnlyAnUnmarkedTestOverTheLimitBreaksIt()
    {
        var unmarked = new Dictionary<string, List<string>>();
        var slow = new Dictionary<string, List<string>> { [TimeLimitFramework.SpeedTrait] = new List<string> { TimeLimitFramework.Slow } };
        var other = new Dictionary<string, List<string>> { [TimeLimitFramework.SpeedTrait] = new List<string> { "Quick" } };
        Assert.True(TimeLimitFramework.Breaks(1.001m, 1m, unmarked));
        Assert.True(TimeLimitFramework.Breaks(1.001m, 1m, null));
        Assert.True(TimeLimitFramework.Breaks(1.001m, 1m, other));
        Assert.False(TimeLimitFramework.Breaks(1m, 1m, unmarked));
        Assert.False(TimeLimitFramework.Breaks(30m, 1m, slow));
    }
}
