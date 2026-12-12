using IronHive.Agent.Delegation;
using IronHive.Agent.Loop;
using IronHive.Agent.Tests.Mocks;
using IronHive.Agent.Tracking;
using Microsoft.Extensions.AI;
using NSubstitute;

namespace IronHive.Agent.Tests.Delegation;

/// <summary>
/// The delegation tools over the runner that needs no Ironbees (<see cref="AgentLoopRunner"/>): each call is a fresh agent
/// loop that never sees the parent's conversation, and the limits the tools keep are the same as for an Ironbees agent.
/// </summary>
public class AgentLoopRunnerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> InvokeAsync(AIFunction tool, string task, string? context = null)
    {
        var args = new AIFunctionArguments { ["task"] = task };
        if (context is not null)
        {
            args["context"] = context;
        }

        var result = await tool.InvokeAsync(args, Ct);
        return result?.ToString() ?? string.Empty;
    }

    private static IAgentLoop Loop(AgentResponse response, Action<string, ChatOptions?>? seen = null)
    {
        var loop = Substitute.For<IAgentLoop, IDisposable>();
        loop.RunAsync(Arg.Any<string>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                seen?.Invoke(ci.Arg<string>(), ci.Arg<ChatOptions?>());
                return response;
            });
        return loop;
    }

    [Fact]
    public async Task A_model_that_delegates_gets_the_answer_of_a_sub_loop_that_never_saw_the_parent_conversation()
    {
        // The sub-loop is a real AgentLoop on its own client: it is asked once, and only with the task and context.
        var subClient = new MockChatClient().EnqueueResponse("the config is in src/app.json");
        var runner = new AgentLoopRunner("research", "Looks things up in the repository.",
            _ => Task.FromResult<IAgentLoop>(new AgentLoop(subClient, new AgentOptions())));
        var tool = DelegationTools.Create(runner);
        var parentClient = new MockChatClient()
            .EnqueueToolCallResponse("research", """{"task":"find the config file","context":"a .NET solution"}""")
            .EnqueueResponse("It is in src/app.json.");
        var parent = new AgentLoop(parentClient.AsBuilder().UseFunctionInvocation().Build(), new AgentOptions { Tools = [tool] });

        var answer = await parent.RunAsync("PARENT-ONLY: where is the config? keep this secret", Ct);

        Assert.Equal("It is in src/app.json.", answer.Content);
        var asked = Assert.Single(subClient.ReceivedMessages);
        var text = string.Join("\n", asked.Select(m => m.Text));
        Assert.Contains("find the config file", text);
        Assert.Contains("a .NET solution", text);
        Assert.DoesNotContain("PARENT-ONLY", text);
        var toolResult = parentClient.ReceivedMessages[1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Single();
        Assert.Equal("the config is in src/app.json", toolResult.Result?.ToString());
    }

    [Fact]
    public async Task Each_call_runs_in_a_new_loop_which_is_disposed_afterwards()
    {
        var loops = new List<IAgentLoop>();
        var runner = new AgentLoopRunner("research", "Looks things up.", _ =>
        {
            var loop = Loop(new AgentResponse { Content = "ok" });
            loops.Add(loop);
            return Task.FromResult(loop);
        });
        var tool = DelegationTools.Create(runner);

        await InvokeAsync(tool, "one");
        await InvokeAsync(tool, "two");

        Assert.Equal(2, loops.Count);
        Assert.NotSame(loops[0], loops[1]);
        foreach (var loop in loops)
        {
            ((IDisposable)loop).Received(1).Dispose();
        }
    }

    [Fact]
    public async Task The_tool_turn_cap_travels_on_the_run_and_a_run_stopped_by_it_comes_back_partial()
    {
        ChatOptions? sent = null;
        var runner = new AgentLoopRunner("research", "Looks things up.",
            _ => Task.FromResult(Loop(new AgentResponse { Content = "halfway", StopReason = TurnStopReason.StepLimit }, (_, o) => sent = o)))
        {
            MaxToolTurns = 4,
        };

        var output = await InvokeAsync(DelegationTools.Create(runner), "go");

        Assert.Equal(4, TurnLimits.MaxIterationsOf(sent));
        Assert.StartsWith("halfway", output);
        Assert.Contains("'research' stopped at its tool-turn limit", output);
        Assert.Contains("partial", output);
    }

    [Fact]
    public async Task The_tool_turn_cap_stops_a_real_sub_loop_built_with_turn_limits()
    {
        // The sub-model calls its tool whenever it is offered one; its pipeline allows 10 rounds, the delegation 2.
        var model = new CallsWhileOffered();
        var look = AIFunctionFactory.Create((string what) => "found " + what, "look");
        var pipeline = new ChatClientBuilder(model)
            .UseFunctionInvocation(configure: c => c.MaximumIterationsPerRequest = 10).UseTurnLimits().Build();
        var runner = new AgentLoopRunner("research", "Looks things up.",
            _ => Task.FromResult<IAgentLoop>(new AgentLoop(pipeline, new AgentOptions { Tools = [look] })))
        {
            MaxToolTurns = 2,
        };

        var output = await InvokeAsync(DelegationTools.Create(runner), "go");

        Assert.Equal(3, model.Calls);
        Assert.StartsWith("answered without tools", output);
    }

    /// <summary>A model that calls its tool on every request that offers tools, and answers once none are offered.</summary>
    private sealed class CallsWhileOffered : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            var message = options?.Tools is { Count: > 0 }
                ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"c{Calls}", "look", new Dictionary<string, object?> { ["what"] = "more" })])
                : new ChatMessage(ChatRole.Assistant, "answered without tools");
            return Task.FromResult(new ChatResponse(message));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    [Fact]
    public async Task A_run_without_a_turn_cap_sends_no_options_and_a_completed_run_is_not_marked()
    {
        ChatOptions? sent = new();
        var runner = new AgentLoopRunner("research", "Looks things up.",
            _ => Task.FromResult(Loop(new AgentResponse { Content = "done" }, (_, o) => sent = o)));

        var output = await InvokeAsync(DelegationTools.Create(runner), "go");

        Assert.Null(sent);
        Assert.Equal("done", output);
    }

    [Fact]
    public async Task The_runs_usage_is_recorded_and_counts_against_the_parents_limit()
    {
        var created = 0;
        var runner = new AgentLoopRunner("research", "Looks things up.", _ =>
        {
            created++;
            return Task.FromResult(Loop(new AgentResponse { Content = "ok", Usage = new TokenUsage { InputTokens = 30, OutputTokens = 20 } }));
        });
        var tracker = new UsageTracker();
        var limiter = new UsageLimiter(new UsageLimitsConfig { MaxSessionTokens = 40, StopOnLimit = true });
        var tool = DelegationTools.Create(runner, new DelegationOptions { UsageTracker = tracker, UsageLimiter = limiter });

        await InvokeAsync(tool, "first");
        var refused = await InvokeAsync(tool, "second");

        Assert.Equal(50, tracker.GetSessionUsage().TotalTokens);
        Assert.Equal(50, limiter.GetCurrentUsage().Tokens);
        Assert.Contains("usage limit", refused);
        Assert.Equal(1, created);
    }

    [Fact]
    public async Task A_sub_loop_on_the_parents_usage_limited_pipeline_is_counted_once_when_it_says_so()
    {
        // The sub-loop shares a pipeline bound to the parent's limiter: that pipeline already records each model call.
        var limiter = new UsageLimiter(new UsageLimitsConfig { MaxSessionTokens = 1000, StopOnLimit = true });
        var tracker = new UsageTracker();
        var subClient = new MockChatClient()
            .EnqueueResponse("one", new UsageDetails { InputTokenCount = 30, OutputTokenCount = 20, TotalTokenCount = 50 })
            .EnqueueResponse("two", new UsageDetails { InputTokenCount = 30, OutputTokenCount = 20, TotalTokenCount = 50 });
        var shared = subClient.AsBuilder().UseUsageLimit(limiter).Build();
        AgentLoopRunner Runner(bool reports) => new("research", "Looks things up.",
            _ => Task.FromResult<IAgentLoop>(new AgentLoop(shared, new AgentOptions(), usageTracker: tracker)))
        {
            ReportUsage = reports,
        };

        await InvokeAsync(DelegationTools.Create(Runner(reports: false), new DelegationOptions { UsageLimiter = limiter, UsageTracker = tracker }), "go");

        Assert.Equal(50, limiter.GetCurrentUsage().Tokens);
        Assert.Equal(50, tracker.GetSessionUsage().TotalTokens);

        // The default reports the run's usage, so the same construction is counted twice - the reason the switch exists.
        await InvokeAsync(DelegationTools.Create(Runner(reports: true), new DelegationOptions { UsageLimiter = limiter, UsageTracker = tracker }), "go");

        Assert.Equal(150, limiter.GetCurrentUsage().Tokens);
    }

    [Fact]
    public async Task The_run_is_inside_a_delegation_scope_naming_the_delegate()
    {
        string? during = "not observed";
        var runner = new AgentLoopRunner("research", "Looks things up.", _ =>
        {
            var loop = Substitute.For<IAgentLoop>();
            loop.RunAsync(Arg.Any<string>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    during = DelegationScope.AgentName;
                    return new AgentResponse { Content = "done" };
                });
            return Task.FromResult(loop);
        });

        await InvokeAsync(DelegationTools.Create(runner), "look it up");

        Assert.Equal("research", during);
        Assert.Null(DelegationScope.AgentName);
    }

    [Fact]
    public async Task A_sub_loop_that_delegates_again_past_the_depth_limit_is_refused_and_its_model_sees_why()
    {
        var subClient = new MockChatClient()
            .EnqueueToolCallResponse("research", """{"task":"dig deeper"}""")
            .EnqueueResponse("done without going deeper");
        AIFunction? tool = null;
        var runner = new AgentLoopRunner("research", "Looks things up.",
            _ => Task.FromResult<IAgentLoop>(new AgentLoop(subClient.AsBuilder().UseFunctionInvocation().Build(), new AgentOptions { Tools = [tool!] })));
        tool = DelegationTools.Create(runner, new DelegationOptions { MaxDepth = 1 });

        var output = await InvokeAsync(tool, "look it up");

        Assert.Equal("done without going deeper", output);
        var toolResult = subClient.ReceivedMessages[1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Single();
        Assert.Contains("refused", toolResult.Result?.ToString());
        Assert.Contains("limit 1", toolResult.Result?.ToString());
    }

    [Fact]
    public async Task A_failed_run_throws_naming_the_delegate_and_the_cause()
    {
        var runner = new AgentLoopRunner("research", "Looks things up.",
            _ => Task.FromException<IAgentLoop>(new InvalidOperationException("provider unavailable")));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeAsync(DelegationTools.Create(runner), "go"));

        Assert.Contains("'research' failed", ex.Message);
        Assert.Contains("provider unavailable", ex.Message);
    }

    [Fact]
    public async Task Cancelling_the_parent_cancels_the_run()
    {
        var runner = new AgentLoopRunner("research", "Looks things up.", _ =>
        {
            var loop = Substitute.For<IAgentLoop>();
            loop.RunAsync(Arg.Any<string>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.Delay(Timeout.Infinite, ci.Arg<CancellationToken>()).ContinueWith<AgentResponse>(
                    _ => throw new OperationCanceledException(ci.Arg<CancellationToken>()), TaskScheduler.Default));
            return Task.FromResult(loop);
        });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var pending = DelegationTools.Create(runner).InvokeAsync(new AIFunctionArguments { ["task"] = "go" }, cts.Token).AsTask();
        cts.CancelAfter(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public void The_tool_is_named_from_the_delegate_unless_it_sets_a_tool_name()
    {
        var named = DelegationTools.Create(new AgentLoopRunner("code.review", "Reviews a diff.", _ => throw new NotSupportedException()));
        var renamed = DelegationTools.Create(new AgentLoopRunner("code.review", "Reviews a diff.", _ => throw new NotSupportedException())
        {
            ToolName = "review",
        });

        Assert.Equal("code_review", named.Name);
        Assert.Equal("Reviews a diff.", named.Description);
        Assert.Equal("review", renamed.Name);
    }
}
