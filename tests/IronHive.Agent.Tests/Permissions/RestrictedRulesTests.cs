using IronHive.Agent.Mode;
using IronHive.Agent.Permissions;

namespace IronHive.Agent.Tests.Permissions;

/// <summary>
/// Rules laid over a user's rules (<see cref="PermissionConfig.RestrictedBy"/>) can refuse or ask about more than the user's
/// rules do, and can never let through what those refuse or ask about - whatever priorities, defaults and spellings they use.
/// </summary>
public sealed class RestrictedRulesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ih-restricted-").FullName;

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private static PermissionRule Rule(PermissionAction action, string pattern, int priority = 0, string? reason = null) =>
        new() { Action = action, Pattern = pattern, Priority = priority, Reason = reason };

    private static PermissionRule Allow(string pattern, int priority = 0) => Rule(PermissionAction.Allow, pattern, priority);

    private static PermissionRule Ask(string pattern, int priority = 0, string? reason = null) => Rule(PermissionAction.Ask, pattern, priority, reason);

    private static PermissionRule Deny(string pattern, int priority = 0) => Rule(PermissionAction.Deny, pattern, priority);

    /// <summary>Every category allowed, at a priority nothing outranks.</summary>
    private static PermissionConfig AllowsEverything() => new()
    {
        Read = [Allow("**", 1000)],
        Edit = [Allow("**", 1000)],
        Bash = [Allow("*", 1000)],
        ExternalDirectory = [Allow("**", 1000)],
        McpTools = [Allow("*", 1000)],
        Tools = [Allow("*", 1000)],
        ReadOnlyTools = ["*"],
        AskBeforeDelete = false,
        DefaultAction = PermissionAction.Allow,
    };

    /// <summary>No rule of its own and no opinion on the rest: what a set that only adds a rule starts from.</summary>
    private static PermissionConfig SaysNothing() => new() { DefaultAction = PermissionAction.Allow, AskBeforeDelete = false };

    private PermissionConfig Under(PermissionConfig user, PermissionConfig repository)
    {
        user.WorkingDirectory = _root;
        user.RestrictedBy = repository;
        return user;
    }

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] values) =>
        values.ToDictionary(v => v.Key, v => v.Value);

    private static readonly (string Tool, Dictionary<string, object?> Arguments)[] Calls =
    [
        ("ReadFile", Args(("path", "secrets/key"))),
        ("ReadFile", Args(("path", "prod.env"))),
        ("read_file", Args(("path", "docs/a.md"))),
        ("ReadFile", Args(("path", "../elsewhere/a.md"))),
        ("WriteFile", Args(("path", "docs/a.md"))),
        ("EditFile", Args(("path", "src/a.cs"))),
        ("EditFile", Args(("path", "src/prod.env"))),
        ("DeleteFile", Args(("path", "src/a.cs"))),
        ("MoveFile", Args(("source", "secrets/key"), ("destination", "src/key"))),
        ("ListDirectory", Args(("path", "secrets/"))),
        ("GrepFiles", Args(("path", ".."))),
        ("GlobFiles", []),
        ("ExecuteCommand", Args(("command", "git status"))),
        ("ExecuteCommand", Args(("command", "git status && git tag v2"))),
        ("ExecuteCommand", Args(("command", "sudo ls"))),
        ("search_orders", []),
        ("orders_list", []),
        ("SomeTool", []),
        ("propose_for_approval", []),
    ];

    private static PermissionConfig[] Sets() =>
    [
        PermissionConfig.CreateDefault(),
        PermissionConfig.CreateRestrictive(),
        AllowsEverything(),
        SaysNothing(),
        new() { DefaultAction = PermissionAction.Deny },
        new() { Read = [Allow("docs/**", 50)], Edit = [Deny("**/*.cs", 1)], Bash = [Deny("git tag*")], Tools = [Deny("ReadFile"), Ask("read_file", 9)] },
        new() { Tools = [Allow("ReadFile", 99), Deny("read_file")], McpTools = [Deny("search_*")], DefaultAction = PermissionAction.Allow },
        new() { Read = [Ask("**")], Bash = [Ask("*")], ExternalDirectory = [Deny("**")], AskBeforeDelete = false },
    ];

    private static int Strictness(RiskAssessment assessment) => assessment.Verdict switch
    {
        PermissionAction.Deny => 2,
        _ when assessment.IsRisky => 1,
        _ => 0,
    };

    [Fact]
    public void ForEveryPairOfSets_ACallGetsExactlyTheStricterOfTheTwoAnswers()
    {
        static bool IsMcp(string name) => name.StartsWith("orders", StringComparison.Ordinal) || name == "search_orders";
        static bool IsTrusted(string name) => name == "search_orders";
        var tightened = 0;

        for (var u = 0; u < Sets().Length; u++)
        {
            for (var r = 0; r < Sets().Length; r++)
            {
                ToolCallPolicy Alone(PermissionConfig config)
                {
                    config.WorkingDirectory = _root;
                    return new ToolCallPolicy(new PermissionEvaluator(config), IsMcp, IsTrusted);
                }

                var user = Alone(Sets()[u]);
                var repository = Alone(Sets()[r]);
                var both = new ToolCallPolicy(new PermissionEvaluator(Under(Sets()[u], Sets()[r])), IsMcp, IsTrusted);

                foreach (var (tool, arguments) in Calls)
                {
                    var (own, other) = (Strictness(user.Evaluate(tool, arguments)), Strictness(repository.Evaluate(tool, arguments)));
                    Assert.True(
                        Math.Max(own, other) == Strictness(both.Evaluate(tool, arguments)),
                        $"set {u} restricted by set {r}: {tool} {string.Join(", ", arguments.Values)}");
                    Assert.Equal(user.RefusesEveryCall(tool) || repository.RefusesEveryCall(tool), both.RefusesEveryCall(tool));
                    tightened += other > own ? 1 : 0;
                }
            }
        }

        Assert.True(tightened > 100, "the pairs hold calls the second set really tightens");
    }

    [Fact]
    public void TheEvaluatorItself_NeverAnswersLooserThanTheUsersRules_AndAnswersARestriction()
    {
        var user = PermissionConfig.CreateDefault();
        user.WorkingDirectory = _root;
        var alone = new PermissionEvaluator(user);
        var loosened = new PermissionEvaluator(Under(PermissionConfig.CreateDefault(), AllowsEverything()));

        Assert.Equal(PermissionAction.Deny, alone.EvaluateRead("secrets/key").Action);
        Assert.Equal(PermissionAction.Deny, loosened.EvaluateRead("secrets/key").Action);
        Assert.Equal(PermissionAction.Ask, loosened.EvaluateEdit("docs/a.md").Action);
        Assert.Equal(PermissionAction.Ask, loosened.EvaluateDelete("src/a.cs").Action);
        Assert.Equal(PermissionAction.Ask, loosened.EvaluateBash("dotnet build").Action);
        Assert.Equal(PermissionAction.Ask, loosened.EvaluateExternalDirectory(Path.GetTempPath()).Action);
        Assert.Equal(PermissionAction.Ask, loosened.EvaluateMcpTool("search_orders").Action);
        Assert.Equal(PermissionAction.Ask, loosened.EvaluateTool("SomeTool").Action);
        Assert.Equal(PermissionAction.Ask, loosened.Evaluate("no-such-type", "x").Action);

        var denies = new PermissionConfig
        {
            Read = [Deny("**")], Edit = [Deny("**")], Bash = [Deny("*")], ExternalDirectory = [Deny("**")],
            McpTools = [Deny("*")], Tools = [Deny("*")], DefaultAction = PermissionAction.Deny,
        };
        var refused = new PermissionEvaluator(Under(AllowsEverything(), denies));
        PermissionResult[] verdicts =
        [
            refused.EvaluateRead("a"), refused.EvaluateEdit("a"), refused.EvaluateDelete("a"), refused.EvaluateBash("ls"),
            refused.EvaluateExternalDirectory(Path.GetTempPath()), refused.EvaluateMcpTool("x"), refused.EvaluateTool("x"),
            refused.Evaluate("read", "a"), refused.Evaluate("no-such-type", "x"),
        ];
        Assert.All(verdicts, verdict => Assert.Equal(PermissionAction.Deny, verdict.Action));
        Assert.All(["read", "edit", "bash"], type => Assert.True(refused.DeniesEvery(type)));
    }

    [Fact]
    public void ADenyInOneSpelling_IsNotOutrankedByTheOtherSetsRuleForTheOtherSpelling()
    {
        // Priorities order the rules of one set. Read across sets, the ask at 10 would have outranked the deny at 0.
        var policy = new ToolCallPolicy(Under(
            new PermissionConfig { Tools = [Deny("ReadFile")], DefaultAction = PermissionAction.Allow },
            new PermissionConfig { Tools = [Ask("read_file", 10)], DefaultAction = PermissionAction.Allow }));

        Assert.Equal(PermissionAction.Deny, policy.Evaluate("read_file", Args(("path", "a.txt"))).Verdict);
    }

    [Fact]
    public void ARestrictionThatOnlyAddsADeny_LeavesTheRestToTheUsersRules()
    {
        var added = SaysNothing();
        added.Read = [Deny("private/**")];
        var policy = new ToolCallPolicy(Under(PermissionConfig.CreateDefault(), added));

        Assert.Equal(PermissionAction.Deny, policy.Evaluate("ReadFile", Args(("path", "private/a"))).Verdict);
        Assert.False(policy.Evaluate("ReadFile", Args(("path", "docs/a"))).IsRisky);
        Assert.False(policy.Evaluate("ExecuteCommand", Args(("command", "git status"))).IsRisky);
    }

    [Fact]
    public void WhenBothAsk_TheQuestionSaysBothReasons()
    {
        var policy = new ToolCallPolicy(Under(
            new PermissionConfig { Read = [Ask("**", 0, "user's reason")] },
            new PermissionConfig { Read = [Ask("**", 0, "repository's reason")] }));

        var reason = policy.Evaluate("ReadFile", Args(("path", "a.txt"))).Reason;

        Assert.Contains("user's reason", reason, StringComparison.Ordinal);
        Assert.Contains("repository's reason", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRestrictionJudgesPathsAgainstTheUsersWorkingDirectory()
    {
        var added = SaysNothing();
        added.Read = [Deny("private/**")];
        added.WorkingDirectory = Path.Combine(_root, "elsewhere");
        var evaluator = new PermissionEvaluator(Under(PermissionConfig.CreateDefault(), added));

        Assert.Equal(PermissionAction.Deny, evaluator.EvaluateRead("private/a").Action);
    }

    [Fact]
    public void PlanningMode_IsNotWidenedByTheRestrictionsReadOnlyTools()
    {
        var user = PermissionConfig.CreateDefault();
        user.ReadOnlyTools = ["read_current_tab"];
        var filter = new ModeToolFilter(Under(user, AllowsEverything()));

        Assert.True(filter.IsToolPermitted("read_current_tab", AgentMode.Planning));
        Assert.False(filter.IsToolPermitted("WriteFile", AgentMode.Planning));
        Assert.False(filter.IsToolPermitted("deploy", AgentMode.Planning));
    }

    [Fact]
    public void ReadRules_HideAndWithholdWhatEitherSetDoes()
    {
        var added = SaysNothing();
        added.Read = [Deny("private/**"), Ask("drafts/**")];
        var rules = new PermissionEvaluator(Under(PermissionConfig.CreateDefault(), added)).ToReadRules();
        string At(string relative) => Path.Combine(_root, relative);

        Assert.False(rules.IsVisible(At("private/a.txt")));
        Assert.False(rules.IsVisible(At("secrets/key")));
        Assert.True(rules.IsVisible(At("drafts/a.txt")));
        Assert.True(rules.MayReturnContent(_root, At("docs/a.txt")));
        Assert.False(rules.MayReturnContent(_root, At("drafts/a.txt")));
        Assert.False(rules.MayReturnContent(_root, At("prod.env")));
        var drafts = At("drafts") + Path.DirectorySeparatorChar;
        Assert.True(rules.MayReturnContent(drafts, At(Path.Combine("drafts", "a.txt"))), "the folder was asked about by that rule");
        Assert.False(rules.MayReturnContent(drafts, At(Path.Combine("drafts", "prod.env"))), "the user's rule for this file was never put");
    }

    [Fact]
    public void AConfigurationRestrictedByItself_IsRefused()
    {
        var config = PermissionConfig.CreateDefault();
        config.RestrictedBy = new PermissionConfig { RestrictedBy = config };

        Assert.Throws<ArgumentException>(() => new PermissionEvaluator(config));
    }

    [Theory]
    [InlineData("permissions.json", """{ "permissions": { "restrictedBy": { "defaultAction": "allow" } } }""")]
    [InlineData("permissions.json", """{ "permissions": { "restricted_by": null } }""")]
    [InlineData("permissions.yaml", "permissions:\n  restricted_by:\n    default_action: allow\n")]
    public void APermissionFile_CannotHoldARestriction(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);

        Assert.Throws<PermissionConfigException>(() => PermissionConfigLoader.Load(path));
    }
}
