using AwesomeAssertions;
using IronHive.Agent.Tools;

namespace IronHive.Agent.Tests.Tools;

/// <summary>The shell gets the command the model wrote, whatever quotes and backslashes it holds.</summary>
public class ExecuteCommandQuotingTests
{
    [Theory]
    [InlineData("""echo "a\"b" """, "a\"b")]
    [InlineData("""printf '%s' 'x\"y'""", "x\\\"y")]
    [InlineData("""echo "one \"two three\" four" """, "one \"two three\" four")]
    [InlineData("""printf '%s' "\\"; echo ' end'""", "\\ end")]
    public async Task Quotes_and_backslashes_reach_the_shell_as_written(string command, string expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "bash quoting");

        var result = await new ToolProvider(Path.GetTempPath())
            .ExecuteCommand(command, cancellationToken: TestContext.Current.CancellationToken);

        result.Should().StartWith("Exit code: 0").And.Contain(expected);
    }

    [Fact]
    public async Task A_timeout_that_cannot_be_used_is_refused_before_the_command_starts()
    {
        var root = Directory.CreateTempSubdirectory("bad-timeout").FullName;
        try
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                new ToolProvider(root).ExecuteCommand("echo x> ran.txt", -5, TestContext.Current.CancellationToken));

            await Task.Delay(500, TestContext.Current.CancellationToken);
            File.Exists(Path.Combine(root, "ran.txt")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
