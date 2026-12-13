using System.IO.Pipelines;
using AwesomeAssertions;
using IronHive.Agent.Mcp;
using IronHive.Agent.Mode;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace IronHive.Agent.Tests.Agent.Mcp;

/// <summary>
/// A server that needs a person before a tool call can finish answers <c>tools/call</c> with <c>input_required</c> — a
/// URL-mode elicitation and an opaque <c>requestState</c> (multi round-trip requests). With an
/// <see cref="IMcpElicitationHandler"/> the person is asked and the same call is sent again with that state; without one
/// the call fails, as before. The server here is a real MCP server over in-memory pipes, shaped like an approval proxy:
/// stateless, the approval carried only in the state it gets back.
/// </summary>
public sealed class McpElicitationTests : IAsyncDisposable
{
    private const string State = "opaque-state-1";
    private const string ApprovalUrl = "https://approvals.example.invalid/asks/apr_1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Pipe _clientToServer = new();
    private readonly Pipe _serverToClient = new();
    private readonly CancellationTokenSource _serverStop = new();
    private Task? _server;

    /// <summary>Records what the person was shown and answers with <paramref name="action"/>.</summary>
    private sealed class Person(string action) : IMcpElicitationHandler
    {
        public List<(string Plugin, ElicitRequestParams Request)> Asked { get; } = [];

        public ValueTask<ElicitResult> ElicitAsync(string pluginName, ElicitRequestParams request, CancellationToken cancellationToken)
        {
            Asked.Add((pluginName, request));
            return ValueTask.FromResult(new ElicitResult { Action = action });
        }
    }

    /// <summary>Accepts, and keeps the call the request was tied to.</summary>
    private sealed class CallAware : IMcpElicitationHandler
    {
        public List<McpCallInfo?> Calls { get; } = [];

        public ValueTask<ElicitResult> ElicitAsync(string pluginName, ElicitRequestParams request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("the call-aware overload is the one the plugin manager uses");

        public ValueTask<ElicitResult> ElicitAsync(string pluginName, McpCallInfo? call, ElicitRequestParams request, CancellationToken cancellationToken)
        {
            Calls.Add(call);
            return ValueTask.FromResult(new ElicitResult { Action = "accept" });
        }
    }

    /// <summary>Answers a first request with one function call and a second with text, as a model would.</summary>
    private sealed class ScriptedModel(string callId, string toolName) : IChatClient
    {
        private int _turn;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(_turn++ == 0
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, toolName, new Dictionary<string, object?>())]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>Answers a first request with the given calls in ONE assistant message (a batch), then with text.</summary>
    private sealed class ScriptedBatch(params FunctionCallContent[] calls) : IChatClient
    {
        private int _turn;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(_turn++ == 0
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [.. calls]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static FunctionCallContent Proposal(string forTool, string recommended = "approve") => new(
        "call_p", ApprovalProposalTool.ToolName, new Dictionary<string, object?>
        {
            ["tool"] = forTool,
            ["options"] = new object[]
            {
                new Dictionary<string, object?> { ["id"] = "approve", ["label"] = "Pay now", ["rationale"] = "The invoice matches the order." },
                new Dictionary<string, object?> { ["id"] = "hold", ["label"] = "Hold", ["rationale"] = "The amount is above the usual." },
            },
            ["recommendedOptionId"] = recommended,
        });

    private async Task<McpCallInfo> RunPaymentTurn(params FunctionCallContent[] extraCalls)
    {
        var person = new CallAware();
        await using var manager = await Connect(new McpPluginManager(person));
        var pay = AIFunctionFactory.Create(
            async () => (await manager.CallToolAsync("approvals", "send_payment", new Dictionary<string, object?>(), Ct)).Content,
            "send_payment");
        using var chat = new FunctionInvokingChatClient(new ScriptedBatch(
            [new FunctionCallContent("call_42", "send_payment", new Dictionary<string, object?>()), .. extraCalls]));

        await chat.GetResponseAsync("pay it", new ChatOptions { Tools = [pay, ApprovalProposalTool.Create()] }, Ct);

        return person.Calls.Should().ContainSingle().Subject!;
    }

    /// <summary>Waits for a person who never answers (until its token ends), the way a host with nobody attached does.</summary>
    private sealed class Absent : IMcpElicitationHandler
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ElicitResult> ElicitAsync(string pluginName, ElicitRequestParams request, CancellationToken cancellationToken)
        {
            Asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new ElicitResult { Action = "cancel" };
        }
    }

    private McpServer? _mcpServer;

    private void StartServer()
    {
        var tool = McpServerTool.Create(
            (RequestContext<CallToolRequestParams> context) =>
            {
                _mcpServer = context.Server;
                if (context.Params?.RequestState == State)
                {
                    return "sent";
                }

                throw new InputRequiredException(
                    new Dictionary<string, InputRequest>
                    {
                        ["approval"] = InputRequest.ForElicitation(new ElicitRequestParams
                        {
                            Mode = "url",
                            Message = "This action needs approval before it runs.",
                            ElicitationId = "apr_1",
                            Url = ApprovalUrl,
                        }),
                    },
                    State);
            },
            new McpServerToolCreateOptions { Name = "send_payment" });

        var options = new McpServerOptions { ToolCollection = [tool] };
        var server = McpServer.Create(
            new StreamServerTransport(_clientToServer.Reader.AsStream(), _serverToClient.Writer.AsStream()), options);
        _server = server.RunAsync(_serverStop.Token);
    }

    private async Task<McpPluginManager> Connect(McpPluginManager manager)
    {
        StartServer();
        await manager.ConnectCoreAsync(
            "approvals",
            new StreamClientTransport(_clientToServer.Writer.AsStream(), _serverToClient.Reader.AsStream()),
            new McpPluginConfig(),
            Ct);
        return manager;
    }

    [Fact]
    public async Task InputRequired_AsksThePersonWithTheUrl_AndResendsTheCallWithTheState()
    {
        var person = new Person("accept");
        await using var manager = await Connect(new McpPluginManager(person));

        var result = await manager.CallToolAsync("approvals", "send_payment", new Dictionary<string, object?>(), Ct);

        result.IsError.Should().BeFalse(result.Content);
        result.Content.Should().Contain("sent", "the retry carried the server's requestState");
        person.Asked.Should().ContainSingle();
        person.Asked[0].Plugin.Should().Be("approvals");
        person.Asked[0].Request.Url.Should().Be(ApprovalUrl);
        person.Asked[0].Request.Mode.Should().Be("url");
    }

    [Fact]
    public async Task TheHandlerIsToldWhichToolTheRequestBelongsTo()
    {
        var person = new CallAware();
        await using var manager = await Connect(new McpPluginManager(person));

        await manager.CallToolAsync("approvals", "send_payment", new Dictionary<string, object?>(), Ct);

        var call = person.Calls.Should().ContainSingle().Subject;
        call!.ToolName.Should().Be("send_payment");
        call.CallId.Should().BeNull("this call was not made from a function-invocation turn");
    }

    [Fact]
    public async Task InsideAFunctionInvocationTurn_TheRequestCarriesTheModelsCallId()
    {
        var person = new CallAware();
        await using var manager = await Connect(new McpPluginManager(person));
        var pay = AIFunctionFactory.Create(
            async () => (await manager.CallToolAsync("approvals", "send_payment", new Dictionary<string, object?>(), Ct)).Content,
            "send_payment");
        using var chat = new FunctionInvokingChatClient(new ScriptedModel("call_42", "send_payment"));

        await chat.GetResponseAsync("pay it", new ChatOptions { Tools = [pay] }, Ct);

        var call = person.Calls.Should().ContainSingle().Subject;
        call!.ToolName.Should().Be("send_payment");
        call.CallId.Should().Be("call_42");
        call.ModelProposal.Should().BeNull("the model made no proposal for this call");
    }

    [Fact]
    public async Task ACallTheModelMakesToAToolTheManagerListed_CarriesTheModelsCallIdToTheHandler()
    {
        // The model reaches an MCP tool through the tools the manager lists, not through CallToolAsync: the request
        // must still be tied to the call it belongs to, or a client cannot show the person which call is asking.
        var person = new CallAware();
        await using var manager = await Connect(new McpPluginManager(person));
        var listed = (await manager.GetToolsAsync(Ct)).OfType<AIFunction>().Single(t => t.Name == "send_payment");
        using var chat = new FunctionInvokingChatClient(new ScriptedModel("call_42", "send_payment"));

        await chat.GetResponseAsync("pay it", new ChatOptions { Tools = [listed] }, Ct);

        var call = person.Calls.Should().ContainSingle().Subject;
        call!.ToolName.Should().Be("send_payment");
        call.CallId.Should().Be("call_42");
    }

    [Fact]
    public async Task AProposalTheModelMade_ReachesTheHandlerForAToolTheManagerListed()
    {
        var person = new CallAware();
        await using var manager = await Connect(new McpPluginManager(person));
        var listed = (await manager.GetToolsAsync(Ct)).OfType<AIFunction>().Single(t => t.Name == "send_payment");
        using var chat = new FunctionInvokingChatClient(new ScriptedBatch(
            new FunctionCallContent("call_42", "send_payment", new Dictionary<string, object?>()), Proposal("send_payment")));

        await chat.GetResponseAsync("pay it", new ChatOptions { Tools = [listed, ApprovalProposalTool.Create()] }, Ct);

        var call = person.Calls.Should().ContainSingle().Subject;
        call!.CallId.Should().Be("call_42");
        call.ModelProposal.Should().NotBeNull("the same step holds one proposal naming this call's tool");
        call.ModelProposal!.RecommendedOptionId.Should().Be("approve");
    }

    [Fact]
    public async Task ListedToolsOfAManagerWithoutAHandler_AreTheServersOwnTools()
    {
        await using var manager = await Connect(new McpPluginManager());

        var listed = (await manager.GetToolsAsync(Ct)).OfType<AIFunction>().Single(t => t.Name == "send_payment");

        listed.GetService<ModelContextProtocol.Client.McpClientTool>().Should().NotBeNull();
        listed.Should().BeAssignableTo<ModelContextProtocol.Client.McpClientTool>("nobody reads a registration, so nothing wraps the tool");
    }

    [Fact]
    public async Task AWrappedListedTool_StillAnswersForTheServersToolAndItsHints()
    {
        await using var manager = await Connect(new McpPluginManager(new CallAware()));

        var listed = (await manager.GetToolsAsync(Ct)).OfType<AIFunction>().Single(t => t.Name == "send_payment");

        listed.GetService<ModelContextProtocol.Client.McpClientTool>().Should().NotBeNull("a wrapped tool still answers GetService for the server's tool");
        listed.Description.Should().Be(listed.GetService<ModelContextProtocol.Client.McpClientTool>()!.Description);
    }

    [Fact]
    public async Task AProposalTheModelMadeForTheCall_ReachesTheHandlerWithTheCallItIsAbout()
    {
        var call = await RunPaymentTurn(Proposal("send_payment"));

        call.CallId.Should().Be("call_42");
        call.ModelProposal.Should().NotBeNull("the same step holds one proposal naming this call's tool");
        var proposal = call.ModelProposal!;
        proposal.RecommendedOptionId.Should().Be("approve");
        proposal.Options.Select(o => o.Id).Should().Equal("approve", "hold");
    }

    [Fact]
    public async Task AProposalNamingAnotherTool_IsNotTheCallsProposal()
    {
        var call = await RunPaymentTurn(Proposal("delete_everything"));

        call.ModelProposal.Should().BeNull("a proposal belongs to a call only when it names that call's tool");
    }

    [Fact]
    public async Task AMalformedProposal_IsNoProposal_AndTheCallStillRuns()
    {
        var call = await RunPaymentTurn(Proposal("send_payment", recommended: "no-such-option"));

        call.ModelProposal.Should().BeNull("a recommendation that matches no option fails the closed shape");
    }

    [Fact]
    public async Task AHandlerWithoutTheCallOverload_StillGetsTheRequest()
    {
        var person = new Person("accept");
        await using var manager = await Connect(new McpPluginManager(person));

        await manager.CallToolAsync("approvals", "send_payment", new Dictionary<string, object?>(), Ct);

        person.Asked.Should().ContainSingle("the default overload forwards to the one every handler implements");
    }

    [Fact]
    public async Task TheServersCompletionNotification_ReleasesTheWait_AndResendsTheCall()
    {
        var absent = new Absent();
        await using var manager = await Connect(new McpPluginManager(absent));

        var call = manager.CallToolAsync("approvals", "send_payment", new Dictionary<string, object?>(), Ct);
        await absent.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        call.IsCompleted.Should().BeFalse("nobody answered and the server has not reported the step done");

        await _mcpServer!.SendNotificationAsync(
            NotificationMethods.ElicitationCompleteNotification,
            new ElicitationCompleteNotificationParams { ElicitationId = "apr_1" },
            cancellationToken: Ct);

        var result = await call.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        result.IsError.Should().BeFalse(result.Content);
        result.Content.Should().Contain("sent", "the call was sent again with the server's requestState once the step was reported done");
    }

    [Fact]
    public async Task TheCompletionNotification_IsAlsoReportedToTheHost_NamingThePluginAndTheElicitation()
    {
        var absent = new Absent();
        await using var manager = await Connect(new McpPluginManager(absent));
        // The event is raised after the wait is ended, so the call can finish first: wait for the report, not for the call.
        var reported = new TaskCompletionSource<(string Plugin, string Id)>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ElicitationCompleted += (_, e) => reported.TrySetResult((e.PluginName, e.ElicitationId));

        var call = manager.CallToolAsync("approvals", "send_payment", new Dictionary<string, object?>(), Ct);
        await absent.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await _mcpServer!.SendNotificationAsync(
            NotificationMethods.ElicitationCompleteNotification,
            new ElicitationCompleteNotificationParams { ElicitationId = "apr_1" },
            cancellationToken: Ct);
        await call.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        (await reported.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Should().Be(("approvals", "apr_1"), "the wait inside the turn ended and the host is told the same fact");
    }

    [Fact]
    public async Task ACompletionForAQuestionNoWaitHolds_IsReportedToo_SoAHostCanFindItsReleasedCall()
    {
        var person = new Person("accept");
        await using var manager = await Connect(new McpPluginManager(person));
        await manager.CallToolAsync("approvals", "send_payment", new Dictionary<string, object?>(), Ct); // the person answers: no wait is left open
        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ElicitationCompleted += (_, e) => reported.TrySetResult(e.ElicitationId);

        await _mcpServer!.SendNotificationAsync(
            NotificationMethods.ElicitationCompleteNotification,
            new ElicitationCompleteNotificationParams { ElicitationId = "released_1" },
            cancellationToken: Ct);

        (await reported.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Should().Be("released_1");
    }

    [Fact]
    public async Task ASubscriberThatThrows_DoesNotKeepTheWaitFromEnding()
    {
        var absent = new Absent();
        await using var manager = await Connect(new McpPluginManager(absent));
        manager.ElicitationCompleted += (_, _) => throw new InvalidOperationException("a faulty host");

        var call = manager.CallToolAsync("approvals", "send_payment", new Dictionary<string, object?>(), Ct);
        await absent.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await _mcpServer!.SendNotificationAsync(
            NotificationMethods.ElicitationCompleteNotification,
            new ElicitationCompleteNotificationParams { ElicitationId = "apr_1" },
            cancellationToken: Ct);

        var result = await call.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        result.Content.Should().Contain("sent");
    }

    [Fact]
    public async Task WithoutAHandler_TheCallStillFails()
    {
        await using var manager = await Connect(new McpPluginManager());

        var result = await manager.CallToolAsync("approvals", "send_payment", new Dictionary<string, object?>(), Ct);

        (result.IsError || result.Content?.Contains("sent", StringComparison.Ordinal) != true)
            .Should().BeTrue("nobody can answer the server's request — the positive control for the fact above");
    }

    [Fact]
    public async Task AddIronHiveAgent_BuildsTheManagerWithARegisteredHandler()
    {
        var person = new Person("accept");
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IMcpElicitationHandler>(services, person);
        IronHive.Agent.Extensions.AgentServiceCollectionExtensions.AddIronHiveAgent(services);
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var manager = (McpPluginManager)Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<IMcpPluginManager>(provider);

        await Connect(manager);
        var result = await manager.CallToolAsync("approvals", "send_payment", new Dictionary<string, object?>(), Ct);

        result.Content.Should().Contain("sent");
        person.Asked.Should().ContainSingle();
    }

    public async ValueTask DisposeAsync()
    {
        await _serverStop.CancelAsync();
        if (_server is not null)
        {
            try
            {
                await _server;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _serverStop.Dispose();
    }
}
