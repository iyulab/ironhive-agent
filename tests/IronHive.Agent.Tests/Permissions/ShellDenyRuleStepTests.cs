using AwesomeAssertions;
using IronHive.Agent.Permissions;

namespace IronHive.Agent.Tests.Permissions;

/// <summary>
/// A deny or ask rule describes a command, and a line can run several. The rule refuses (or asks about) the line when any
/// command it runs matches - chained, piped, in a subshell or substitution, behind an assignment, or inside <c>sh -c</c> - not
/// only when the line as a whole starts with it.
/// </summary>
public sealed class ShellDenyRuleStepTests
{
    private static PermissionEvaluator OpenWithDenials(PermissionAction otherwise = PermissionAction.Allow) => new(new PermissionConfig
    {
        Bash =
        [
            new PermissionRule { Pattern = "*", Action = PermissionAction.Allow },
            new PermissionRule { Pattern = "git tag*", Action = PermissionAction.Deny },
            new PermissionRule { Pattern = "git push --force*", Action = PermissionAction.Deny },
        ],
        DefaultAction = otherwise,
    });

    [Theory]
    [InlineData("git tag v2")]
    [InlineData("git status && git tag v2")]
    [InlineData("git status; git tag v2")]
    [InlineData("git status || git tag v2")]
    [InlineData("git status & git tag v2")]
    [InlineData("echo ok | git tag v2")]
    [InlineData("git status\ngit tag v2")]
    [InlineData("(git tag v2)")]
    [InlineData("{ git tag v2; }")]
    [InlineData("echo $(git tag v2)")]
    [InlineData("echo `git tag v2`")]
    [InlineData("FOO=1 git tag v2")]
    [InlineData("env FOO=1 git tag v2")]
    [InlineData("sh -c \"git tag v3\"")]
    [InlineData("bash -lc 'git status && git tag v3'")]
    [InlineData("/bin/bash -c 'git tag v3'")]
    [InlineData("cmd /c git tag v3")]
    [InlineData("pwsh -Command \"git tag v3\"")]
    [InlineData("git status && git push --force origin main")]
    [InlineData("if git tag v2; then :; fi")]
    [InlineData("while git tag v2; do :; done")]
    [InlineData("until git tag v2; do :; done")]
    [InlineData("eval git tag v2")]
    [InlineData("eval \"git tag v2\"")]
    [InlineData("FOO=\"a b\" git tag v2")]
    [InlineData("timeout 5 git tag v2")]
    [InlineData("nice -n 10 git tag v2")]
    [InlineData("xargs git tag < names.txt")]
    [InlineData("sudo git tag v2")]
    [InlineData("env -i HOME=/tmp git tag v2")]
    [InlineData("call git tag v2")]
    [InlineData("nohup time git tag v2")]
    [InlineData("cmd /d /c git tag v3")]
    [InlineData("cmd.exe /s /c \"git tag v3\"")]
    [InlineData("\"C:\\Program Files\\Git\\bin\\bash.exe\" -c \"git tag v3\"")]
    [InlineData("powershell -NoProfile -Command \"git tag v3\"")]
    [InlineData("bash -c \"sh -c 'git tag v4'\"")]
    [InlineData("sudo -u root git tag v2")]
    [InlineData("timeout -s KILL 5 git tag v2")]
    [InlineData("env -u FOO git tag v2")]
    [InlineData("xargs -I {} git tag {}")]
    public void A_deny_rule_refuses_the_line_when_any_command_it_runs_matches(string command)
    {
        var verdict = OpenWithDenials().EvaluateBash(command);

        verdict.Action.Should().Be(PermissionAction.Deny, $"'{command}' runs a command the rules deny");
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("git commit --allow-empty -m \"add a tagline\"")]
    [InlineData("echo git-tags are listed below")]
    [InlineData("git log --oneline && git status")]
    public void A_line_none_of_whose_commands_is_denied_keeps_the_verdict_of_the_whole_line(string command)
    {
        var verdict = OpenWithDenials().EvaluateBash(command);

        verdict.Action.Should().Be(PermissionAction.Allow, $"no command in '{command}' is one the rules deny");
    }

    [Fact]
    public void An_ask_rule_on_one_step_asks_about_a_line_the_whole_of_which_is_allowed()
    {
        var evaluator = new PermissionEvaluator(new PermissionConfig
        {
            Bash =
            [
                new PermissionRule { Pattern = "*", Action = PermissionAction.Allow },
                new PermissionRule { Pattern = "npm publish*", Action = PermissionAction.Ask },
            ],
            DefaultAction = PermissionAction.Allow,
        });

        evaluator.EvaluateBash("npm test && npm publish").Action.Should().Be(PermissionAction.Ask);
        evaluator.EvaluateBash("npm test && npm run build").Action.Should().Be(PermissionAction.Allow);
    }

    [Fact]
    public void A_step_that_no_rule_names_does_not_fall_to_the_default_action()
    {
        // Only a rule that matched a step counts: an unnamed step under a deny-by-default config does not refuse a line an
        // exact rule allows.
        var evaluator = new PermissionEvaluator(new PermissionConfig
        {
            Bash = [new PermissionRule { Pattern = "make build && make test", Action = PermissionAction.Allow }],
            DefaultAction = PermissionAction.Deny,
        });

        evaluator.EvaluateBash("make build && make test").Action.Should().Be(PermissionAction.Allow);
    }

    [Theory]
    [InlineData("git push origin main --force")]
    [InlineData("git push --force")]
    [InlineData("git status && git push origin main --force-with-lease")]
    public void A_pattern_with_a_leading_wildcard_finds_a_flag_after_other_arguments(string command)
    {
        var evaluator = new PermissionEvaluator(new PermissionConfig
        {
            Bash =
            [
                new PermissionRule { Pattern = "*", Action = PermissionAction.Allow },
                new PermissionRule { Pattern = "git push *--force*", Action = PermissionAction.Deny },
                new PermissionRule { Pattern = "git push --force*", Action = PermissionAction.Deny },
            ],
        });

        evaluator.EvaluateBash(command).Action.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void A_prefix_rule_still_meets_the_command_as_written_in_a_later_step()
    {
        // The built-in rules deny sudo *; stripping sudo to judge what it runs must not hide the sudo itself.
        var evaluator = new PermissionEvaluator(PermissionConfig.CreateDefault());

        evaluator.EvaluateBash("echo a && sudo ls").Action.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void A_step_rule_of_lower_priority_does_not_override_the_rule_that_judged_the_whole_line()
    {
        var evaluator = new PermissionEvaluator(new PermissionConfig
        {
            Bash =
            [
                new PermissionRule { Pattern = "make build && make test", Action = PermissionAction.Allow, Priority = 10 },
                new PermissionRule { Pattern = "make test*", Action = PermissionAction.Deny },
            ],
        });

        evaluator.EvaluateBash("make build && make test").Action.Should().Be(PermissionAction.Allow,
            "an allow wins over a deny only from a higher priority, and this one has it");
        evaluator.EvaluateBash("make lint && make test").Action.Should().Be(PermissionAction.Deny);
    }

    [Theory]
    [InlineData("npm publish && git tag v2")]
    [InlineData("git tag v2 && npm publish")]
    public void An_ask_on_an_earlier_step_does_not_hide_a_deny_on_a_later_one(string command)
    {
        var evaluator = new PermissionEvaluator(new PermissionConfig
        {
            Bash =
            [
                new PermissionRule { Pattern = "*", Action = PermissionAction.Allow },
                new PermissionRule { Pattern = "npm publish*", Action = PermissionAction.Ask, Priority = 5 },
                new PermissionRule { Pattern = "git tag*", Action = PermissionAction.Deny },
            ],
        });

        evaluator.EvaluateBash(command).Action.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void An_operator_inside_quotes_still_splits_so_the_text_after_it_is_read_as_a_command()
    {
        // The line is not parsed (cmd.exe and bash quote differently), so this commit message is refused, not asked about.
        var evaluator = new PermissionEvaluator(PermissionConfig.CreateDefault());

        evaluator.EvaluateBash("git commit -m \"fix; sudo handling\"").Action.Should().Be(PermissionAction.Deny);
    }

    [Theory]
    [InlineData("ExecuteCommand")]
    [InlineData("execute_command")]
    public void The_tool_call_policy_refuses_a_shell_call_one_of_whose_steps_is_denied(string tool)
    {
        var policy = new IronHive.Agent.Mode.ToolCallPolicy(OpenWithDenials());

        var assessment = policy.Evaluate(tool, new Dictionary<string, object?> { ["command"] = "git status && git tag v2" });

        assessment.Verdict.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void The_refusal_names_the_rule_that_matched_a_step()
    {
        var verdict = OpenWithDenials().EvaluateBash("git status && git tag v2");

        verdict.MatchedRule.Should().NotBeNull();
        verdict.MatchedRule!.Pattern.Should().Be("git tag*");
    }

    [Theory]
    [InlineData("git status && git tag v2", new[] { "git status", "git tag v2" })]
    [InlineData("FOO=1 git tag v2", new[] { "git tag v2" })]
    [InlineData("sh -c \"git tag v3\"", new[] { "git tag v3" })]
    [InlineData("git status", new string[0])]
    public void The_steps_of_a_line_are_the_commands_a_shell_would_run(string line, string[] expected)
    {
        ShellSteps.Of(line).Should().BeEquivalentTo(expected);
    }
}
