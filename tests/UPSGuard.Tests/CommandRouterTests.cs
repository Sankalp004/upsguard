using UPSGuard.Core.Telegram;

namespace UPSGuard.Tests;

public class CommandRouterTests
{
    [Theory]
    [InlineData("90s", 90)]
    [InlineData("5m", 300)]
    [InlineData("2h", 7200)]
    [InlineData("10", 600)]
    [InlineData("nonsense", 600)]
    public void Duration_parsing_matches_the_python_build(string text, int expected)
    {
        Assert.Equal(expected, CommandRouter.ParseDuration(text, 10));
    }

    [Theory]
    [InlineData(45, "45 s")]
    [InlineData(600, "10 min")]
    [InlineData(630, "10 min 30 s")]
    public void Duration_text_is_human_readable(double seconds, string expected)
    {
        Assert.Equal(expected, CommandRouter.DurationText(seconds));
    }
}
