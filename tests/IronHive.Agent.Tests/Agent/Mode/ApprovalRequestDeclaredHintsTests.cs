using System.Text.Json;
using AwesomeAssertions;
using IronHive.Agent.Context;
using IronHive.Agent.Delegation;
using IronHive.Agent.Invocation;
using IronHive.Agent.Mode;
using IronHive.Agent.Permissions;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NSubstitute;

namespace IronHive.Agent.Tests.Agent.Mode;

/// <summary>
/// The person approving an MCP tool's call reads what its server declares about it (<see cref="ApprovalRequest.DeclaredHints"/>),
/// and a value the server did not write stays unknown.
/// </summary>
public class ApprovalRequestDeclaredHintsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static McpClientTool McpTool(ToolAnnotations? annotations) =>
        new(Substitute.For<McpClient>(), new Tool
        {
            Name = "drop_table",
            InputSchema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}"""),
            Annotations = annotations,
        });

    private static async Task<ApprovalRequest> AskedFor(AIFunction tool)
    {
        var policy = Substitute.For<IToolCallPolicy>();
        policy.Evaluate(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>?>())
            .Returns(new RiskAssessment { IsRisky = true, Verdict = PermissionAction.Ask, Reason = "asks" });
        ApprovalRequest? seen = null;
        var approval = Substitute.For<IHumanApprovalService>();
        approval.RequestApprovalAsync(Arg.Do<ApprovalRequest>(r => seen = r), Arg.Any<CancellationToken>())
            .Returns(ApprovalResult.Reject("no"));

        await new ApprovalGateMiddleware(policy, approval).InvokeAsync(
            new FunctionInvocationContext { Function = tool, Arguments = [] },
            (_, _) => throw new InvalidOperationException("a rejected call must not run"),
            Ct);

        return seen!;
    }

    [Fact]
    public async Task What_the_server_wrote_reaches_the_approver_and_what_it_left_out_stays_unknown()
    {
        var request = await AskedFor(McpTool(new ToolAnnotations { DestructiveHint = true, IdempotentHint = false }));

        request.DeclaredHints.Should().Be(new DeclaredToolHints { Destructive = true, Idempotent = false });
        request.DeclaredHints!.ReadOnly.Should().BeNull();
        request.DeclaredHints.OpenWorld.Should().BeNull("the protocol's default for it is not what the server said");
    }

    [Fact]
    public async Task A_renamed_and_wrapped_tool_called_by_a_delegate_says_the_same()
    {
        var tool = McpTool(new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = true })
            .WithName("db_drop_table").WithRetrievalHints(aliases: ["remove"]);

        using var scope = DelegationScope.Enter("researcher");
        var request = await AskedFor((AIFunction)tool);

        request.DelegatedBy.Should().Be("researcher");
        request.DeclaredHints.Should().Be(new DeclaredToolHints { ReadOnly = true, OpenWorld = true });
    }

    [Fact]
    public async Task A_tool_no_server_describes_has_none()
    {
        (await AskedFor(McpTool(null))).DeclaredHints.Should().BeNull();
        (await AskedFor(McpTool(new ToolAnnotations { Title = "Drop table" }))).DeclaredHints.Should().BeNull("a title is not a hint");
        (await AskedFor((AIFunction)AIFunctionFactory.Create(() => "x", "local").WithReadOnly(false))).DeclaredHints
            .Should().BeNull("the host's own declaration is not a server's");
    }
}
