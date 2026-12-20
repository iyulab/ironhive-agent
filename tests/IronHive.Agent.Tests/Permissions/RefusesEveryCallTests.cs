using IronHive.Agent.Mode;
using IronHive.Agent.Permissions;

namespace IronHive.Agent.Tests.Permissions;

/// <summary>
/// A tool no call of which could pass the rules is told apart from one that a path or a command may still get through, so a
/// host can leave it out of what it offers the model.
/// </summary>
public class RefusesEveryCallTests
{
    private static readonly string[] FileAndShellTools =
        ["ReadFile", "WriteFile", "EditFile", "DeleteFile", "MoveFile", "ListDirectory", "GlobFiles", "GrepFiles", "ExecuteCommand"];

    private static PermissionRule Rule(PermissionAction action, string pattern, int priority = 0) =>
        new() { Action = action, Pattern = pattern, Priority = priority };

    private static PermissionRule Allow(string pattern, int priority = 0) => Rule(PermissionAction.Allow, pattern, priority);

    private static PermissionRule Deny(string pattern, int priority = 0) => Rule(PermissionAction.Deny, pattern, priority);

    [Fact]
    public void RulesThatAllowOnlyMcpTools_RefuseEveryOtherTool()
    {
        var policy = new ToolCallPolicy(
            new PermissionConfig
            {
                DefaultAction = PermissionAction.Deny,
                Bash = [Deny("*")],
                Edit = [Deny("**/*")],
                McpTools = [Allow("*")],
            },
            name => name == "search_orders");

        string[] builtIn = [.. FileAndShellTools, "ManageTodo", "WebSearch", "ExploreSite"];
        Assert.All(builtIn, tool => Assert.True(policy.RefusesEveryCall(tool), tool));
        Assert.False(policy.RefusesEveryCall("search_orders"));
    }

    [Fact]
    public void TheDefaultRules_RefuseNoTool()
    {
        var policy = new ToolCallPolicy(PermissionConfig.CreateDefault());

        Assert.All([.. FileAndShellTools, "ManageTodo", "WebSearch"], tool => Assert.False(policy.RefusesEveryCall(tool), tool));
    }

    [Fact]
    public void OneAllowedPathOrCommand_KeepsTheTool()
    {
        var policy = new ToolCallPolicy(new PermissionConfig
        {
            DefaultAction = PermissionAction.Deny,
            Read = [Allow("docs/**")],
            Edit = [Deny("**/*"), Allow("out/**", 1)],
            Bash = [Allow("git status")],
        });

        Assert.All(["ReadFile", "WriteFile", "EditFile", "DeleteFile", "MoveFile", "ExecuteCommand"],
            tool => Assert.False(policy.RefusesEveryCall(tool), tool));
    }

    [Fact]
    public void AnAllowTheDenyOfEverythingOutranks_DoesNotKeepTheTool()
    {
        var policy = new ToolCallPolicy(new PermissionConfig { Bash = [Allow("git status"), Deny("*")] });

        Assert.Equal(PermissionAction.Deny, policy.Evaluate("ExecuteCommand", Args("command", "git status")).Verdict);
        Assert.True(policy.RefusesEveryCall("ExecuteCommand"));
    }

    [Fact]
    public void ADenyOfThePathsInside_KeepsTheToolWhileAPathOutsideMayPass()
    {
        // The default action asks about a folder outside the working directory
        var asked = new ToolCallPolicy(new PermissionConfig { Read = [Deny("**/*")] });
        var closed = new ToolCallPolicy(new PermissionConfig { Read = [Deny("**/*")], ExternalDirectory = [Deny("**")] });

        Assert.False(asked.RefusesEveryCall("ReadFile"));
        Assert.True(closed.RefusesEveryCall("ReadFile"));
        Assert.True(closed.RefusesEveryCall("EditFile"));
        Assert.False(closed.RefusesEveryCall("WriteFile"));
    }

    [Fact]
    public void ADenyOfTopLevelNames_IsNotADenyOfEveryPath()
    {
        var policy = new ToolCallPolicy(new PermissionConfig { Read = [Deny("*")], ExternalDirectory = [Deny("**")] });

        Assert.False(policy.RefusesEveryCall("ReadFile"));
    }

    [Theory]
    [InlineData("ExecuteCommand")]
    [InlineData("execute_command")]
    [InlineData("WebSearch")]
    public void AToolDeniedByName_IsRefused(string tool)
    {
        var policy = new ToolCallPolicy(new PermissionConfig
        {
            DefaultAction = PermissionAction.Allow,
            Tools = [Deny("ExecuteCommand"), Deny("WebSearch")],
        });

        Assert.True(policy.RefusesEveryCall(tool));
        Assert.False(policy.RefusesEveryCall("ManageTodo"));
    }

    [Fact]
    public void APolicyThatDoesNotAnswer_RefusesNothing()
    {
        IToolCallPolicy policy = new SilentPolicy();

        Assert.False(policy.RefusesEveryCall("ExecuteCommand"));
    }

    /// <summary>The answer may be a cautious «no», never a wrong «yes»: whatever rules are combined, a refused tool has no call that passes.</summary>
    [Fact]
    public void ARefusedTool_HasNoCallThatPasses()
    {
        string[] patterns = ["*", "**", "**/*", "*.md", "src/**", "git *"];
        string[] paths = ["a.md", "src/b.cs", "src/deep/c.md", "../outside.md", "/elsewhere/d.md"];
        string[] commands = ["git status", "ls", "git status && ls"];
        var random = new Random(4258);
        var refused = 0;

        for (var round = 0; round < 150; round++)
        {
            List<PermissionRule> Rules() => [.. Enumerable.Range(0, random.Next(3)).Select(_ =>
                Rule((PermissionAction)random.Next(3), patterns[random.Next(patterns.Length)], random.Next(3)))];
            var policy = new ToolCallPolicy(new PermissionConfig
            {
                DefaultAction = random.Next(2) == 0 ? PermissionAction.Deny : (PermissionAction)random.Next(3),
                Read = Rules(),
                Edit = Rules(),
                Bash = Rules(),
                ExternalDirectory = Rules(),
                Tools = Rules(),
            });

            foreach (var tool in FileAndShellTools.Where(policy.RefusesEveryCall))
            {
                refused++;
                var calls = tool switch
                {
                    "ExecuteCommand" => commands.Select(c => Args("command", c)),
                    "MoveFile" => paths.Select(p => new Dictionary<string, object?> { ["source"] = p, ["destination"] = "src/new.cs" }),
                    _ => paths.Select(p => Args("path", p)),
                };
                Assert.All(calls, call => Assert.Equal(PermissionAction.Deny, policy.Evaluate(tool, call).Verdict));
            }
        }

        Assert.True(refused > 50, $"Only {refused} refused tools were checked.");
    }

    private static Dictionary<string, object?> Args(string name, string value) => new() { [name] = value };

    private sealed class SilentPolicy : IToolCallPolicy
    {
        public RiskAssessment Evaluate(string toolName, IDictionary<string, object?>? arguments) => RiskAssessment.Safe;
    }
}
