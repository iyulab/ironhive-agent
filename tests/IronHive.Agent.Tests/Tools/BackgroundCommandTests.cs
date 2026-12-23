using System.Diagnostics;
using System.Text.RegularExpressions;
using IronHive.Agent.Mode;
using IronHive.Agent.Permissions;
using IronHive.Agent.Tools;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Tests.Tools;

/// <summary>A command the model leaves running, reads from, stops - and that does not outlive the session.</summary>
public sealed partial class BackgroundCommandTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("background-").FullName;
    private readonly BackgroundCommands _background = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Prints its first line, then runs far longer than any test.
    private static string LongRunning => OperatingSystem.IsWindows() ? "echo ready& ping -n 300 127.0.0.1 >nul" : "echo ready; sleep 300; true";

    public void Dispose()
    {
        _background.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private Dictionary<string, AIFunction> Tools(BackgroundCommands? background) =>
        BuiltInTools.GetAll(_folder, options: null, new ShellToolOptions { Background = background })
            .OfType<AIFunction>().ToDictionary(t => t.Name);

    private static async Task<string> Call(AIFunction tool, params (string Name, object? Value)[] arguments) =>
        (await tool.InvokeAsync(new AIFunctionArguments(arguments.ToDictionary(a => a.Name, a => a.Value)), Token))!.ToString()!;

    private async Task<string> Start(string command) =>
        IdPattern().Match(await Call(Tools(_background)["ExecuteCommand"], ("command", command), ("background", true))).Value;

    [GeneratedRegex(@"cmd-\d+")]
    private static partial Regex IdPattern();

    [Fact]
    public void WithoutABackgroundHolder_NothingAboutItIsOffered()
    {
        var tools = Tools(background: null);

        Assert.DoesNotContain("ReadCommandOutput", tools.Keys);
        Assert.DoesNotContain("StopCommand", tools.Keys);
        Assert.DoesNotContain("background", tools["ExecuteCommand"].JsonSchema.GetRawText());
    }

    [Fact]
    public async Task ACommandThatKeepsRunning_AnswersAtOnce_IsReadAndStopped()
    {
        var tools = Tools(_background);
        var clock = Stopwatch.StartNew();

        var id = await Start(LongRunning);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
        Assert.Equal([id], _background.Running.Keys);

        var stopped = await Call(tools["StopCommand"], ("id", id));

        Assert.Contains("was stopped", stopped);
        Assert.Empty(_background.Running);
    }

    [Fact]
    public async Task EachRead_ReturnsOnlyWhatIsNew_AndTheEndWithItsExitCode()
    {
        var tools = Tools(_background);
        var id = await Start(OperatingSystem.IsWindows() ? "ping -n 3 127.0.0.1 >nul & echo late& exit 3" : "sleep 2; echo late; exit 3");

        var last = await Call(tools["ReadCommandOutput"], ("id", id), ("waitMs", 60_000));
        var again = await Call(tools["ReadCommandOutput"], ("id", id));

        Assert.Contains("late", last);
        Assert.Contains("Exit code: 3", last);
        Assert.Contains("No new output.", again);
        Assert.Contains("Exit code: 3", again);
    }

    [Fact]
    public async Task ACommandThatFailsAtOnce_SaysSoInTheFirstAnswer_OrTheNextRead()
    {
        var tools = Tools(_background);
        var started = await Call(tools["ExecuteCommand"], ("command", "no-such-program-here"), ("background", true));
        var read = await Call(tools["ReadCommandOutput"], ("id", "cmd-1"), ("waitMs", 60_000));

        Assert.Contains("no-such-program-here", started + read);
        Assert.Contains("ended", read);
    }

    [Fact]
    public async Task ACommandThatReadsInput_GetsNone()
    {
        var id = await Start(OperatingSystem.IsWindows() ? "set /p x=& echo done" : "read x; echo done");

        var read = await Call(Tools(_background)["ReadCommandOutput"], ("id", id), ("waitMs", 60_000));

        Assert.Contains("ended", read);
    }

    [Fact]
    public async Task Disposing_StopsWhatStillRuns_WithTheProcessesItStarted()
    {
        await Start(LongRunning);
        await Start(LongRunning);
        Assert.Equal(2, _background.Running.Count);

        _background.Dispose();

        // The folder is the working directory of every process started: on Windows it cannot go while one is alive.
        Assert.Empty(_background.Running);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Start("echo x"));
    }

    [Fact]
    public async Task AnUnknownId_IsAnsweredWithTheKnownOnes()
    {
        var id = await Start(LongRunning);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => Call(Tools(_background)["ReadCommandOutput"], ("id", "cmd-99")));

        Assert.Contains(id, error.Message);
    }

    [Fact]
    public async Task WithoutBackground_TheSameTool_WaitsAsBefore()
    {
        var result = await Call(Tools(_background)["ExecuteCommand"], ("command", "echo hello"));

        Assert.StartsWith("Exit code: 0", result);
        Assert.Contains("hello", result);
        Assert.Empty(_background.Running);
    }

    [Fact]
    public async Task ATimeout_PointsToBackground_OnlyWhereItIsOffered()
    {
        var with = await Assert.ThrowsAsync<TimeoutException>(() => Call(Tools(_background)["ExecuteCommand"], ("command", LongRunning), ("timeoutMs", 500)));
        var without = await Assert.ThrowsAsync<TimeoutException>(() => Call(Tools(null)["ExecuteCommand"], ("command", LongRunning), ("timeoutMs", 500)));

        Assert.Contains("background=true", with.Message);
        Assert.DoesNotContain("background", without.Message);
    }

    [Fact]
    public void TheRules_JudgeABackgroundCommandAsAnyOther_AndLetItBeReadAndStopped()
    {
        var policy = new ToolCallPolicy(new PermissionConfig
        {
            DefaultAction = PermissionAction.Ask,
            Bash = [new PermissionRule { Pattern = "rm *", Action = PermissionAction.Deny }],
        });

        Assert.Equal(PermissionAction.Deny, policy.Evaluate("ExecuteCommand",
            new Dictionary<string, object?> { ["command"] = "rm x", ["background"] = true }).Verdict);
        Assert.Equal(PermissionAction.Allow, policy.Evaluate("ReadCommandOutput", new Dictionary<string, object?> { ["id"] = "cmd-1" }).Verdict);
        Assert.Equal(PermissionAction.Allow, policy.Evaluate("StopCommand", new Dictionary<string, object?> { ["id"] = "cmd-1" }).Verdict);
    }

    [Fact]
    public void Planning_PermitsReadingACommandsOutput_NotStoppingIt()
    {
        var filter = new ModeToolFilter(new PermissionEvaluator(PermissionConfig.CreateDefault()));

        Assert.True(filter.IsToolPermitted("ReadCommandOutput", AgentMode.Planning));
        Assert.False(filter.IsToolPermitted("StopCommand", AgentMode.Planning));
        Assert.True(filter.IsToolPermitted("StopCommand", AgentMode.Working));
    }
}
