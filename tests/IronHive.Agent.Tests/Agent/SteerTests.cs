using AwesomeAssertions;
using IronHive.Agent.Invocation;
using IronHive.Agent.Loop;
using IronHive.Agent.Tests.Mocks;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Tests.Agent;

/// <summary>
/// <see cref="AgentLoop.Steer"/>: a person's message reaches a running turn at the next round boundary, without cancelling
/// it and without leaving a tool call unanswered.
/// </summary>
public sealed class SteerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Redirect = "read b.cs instead";

    /// <summary>
    /// Reads <c>a.cs</c> first, then <c>c.cs</c>, then answers — unless the last user message says to read <c>b.cs</c>,
    /// in which case it reads that and answers about it. With no tools offered it answers at once.
    /// </summary>
    private sealed class Model(int callsPerRound = 1) : IChatClient
    {
        public Action? OnRequest { get; set; }

        public int Requests { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests++;
            OnRequest?.Invoke();
            var list = messages.ToList();
            var results = list.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString() ?? "").ToList();
            var lastUser = list.Last(m => m.Role == ChatRole.User).Text;
            var offered = options?.Tools is { Count: > 0 };

            if (lastUser.Contains("b.cs", StringComparison.Ordinal))
            {
                return results.Any(r => r.Contains("b.cs", StringComparison.Ordinal)) || !offered
                    ? Text("read b.cs as you asked")
                    : Calls("b.cs");
            }

            if (!offered)
            {
                return Text("stopped reading");
            }

            return results.Count == 0 ? Calls("a.cs")
                : results.Count == callsPerRound ? Calls("c.cs")
                : Text("read a.cs and c.cs");
        }

        private Task<ChatResponse> Calls(string path)
        {
            var calls = Enumerable.Range(0, callsPerRound)
                .Select(i => (AIContent)new FunctionCallContent($"r{Requests}-{path}-{i}", "read", new Dictionary<string, object?> { ["path"] = path }))
                .ToList();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, calls)) { FinishReason = ChatFinishReason.ToolCalls });
        }

        private static Task<ChatResponse> Text(string text) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)) { FinishReason = ChatFinishReason.Stop });

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class Harness
    {
        public List<string> Reads { get; } = [];

        public Model Model { get; }

        public AgentLoop Loop { get; }

        /// <summary>Called inside the tool, with the path being read: the place a person speaks while a tool runs.</summary>
        public Action<string>? DuringRead { get; set; }

        public Harness(
            int callsPerRound = 1, bool concurrent = false, bool turnLimits = false, bool pipeline = true, int? maxIterations = null,
            IToolInvocationMiddleware? guard = null)
        {
            Model = new Model(callsPerRound);
            var builder = new ChatClientBuilder(Model);
            if (pipeline)
            {
                var invocation = guard is null ? ToolInvocationPipeline.CreateDefault(new ToolInvocationOptions()) : new ToolInvocationPipeline([guard], []);
                builder.UseToolInvocationPipeline(invocation, c =>
                {
                    c.AllowConcurrentInvocation = concurrent;
                    if (maxIterations is { } cap)
                    {
                        c.MaximumIterationsPerRequest = cap;
                    }
                });
            }
            else
            {
                builder.UseFunctionInvocation();
            }

            if (turnLimits)
            {
                builder.UseTurnLimits();
            }

            var tools = new List<AITool>
            {
                AIFunctionFactory.Create((string path) =>
                {
                    lock (Reads)
                    {
                        Reads.Add(path);
                    }

                    DuringRead?.Invoke(path);
                    return "content of " + path;
                }, "read"),
            };
            Loop = new AgentLoop(builder.Build(), new AgentOptions { Tools = tools });
        }

        public async Task<(TurnRecord Turn, List<AgentResponseChunk> Chunks)> Run(bool streaming, ChatOptions? options = null)
        {
            if (!streaming)
            {
                var r = await Loop.RunAsync("read the sources", options, Ct);
                return (new TurnRecord { Content = r.Content, ToolCalls = r.ToolCalls, StopReason = r.StopReason, Messages = r.Messages }, []);
            }

            var chunks = new List<AgentResponseChunk>();
            await foreach (var chunk in Loop.RunStreamingAsync("read the sources", options, Ct))
            {
                chunks.Add(chunk);
            }

            return (chunks[^1].Turn!, chunks);
        }

        public void SteerOnceWhenReading(string path)
        {
            var done = false;
            DuringRead = p =>
            {
                if (!done && p == path)
                {
                    done = true;
                    Loop.Steer(new ChatMessage(ChatRole.User, Redirect)).Should().BeTrue();
                }
            };
        }
    }

    private static void ShouldHaveNoUnansweredCall(IReadOnlyList<ChatMessage> history)
    {
        var calls = history.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).Select(c => c.CallId).ToList();
        var answered = history.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.CallId).ToHashSet();
        calls.Should().OnlyContain(id => answered.Contains(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_message_given_while_a_tool_runs_redirects_the_turn_without_cancelling_it(bool streaming)
    {
        var h = new Harness();
        h.SteerOnceWhenReading("a.cs");

        var (turn, chunks) = await h.Run(streaming);

        h.Reads.Should().Equal("a.cs", "b.cs");
        turn.Content.Should().EndWith("read b.cs as you asked");
        turn.StopReason.Should().NotBe(TurnStopReason.ToolTerminated);
        turn.Messages.Should().Contain(m => m.Role == ChatRole.User && m.Text == Redirect);
        h.Loop.History.Should().Contain(m => m.Role == ChatRole.User && m.Text == Redirect);
        ShouldHaveNoUnansweredCall(h.Loop.History);
        if (streaming)
        {
            chunks.Where(c => c.SteerApplied is not null).Should().ContainSingle()
                .Which.SteerApplied!.Text.Should().Be(Redirect);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Every_call_of_the_round_runs_and_is_answered(bool streaming, bool concurrent)
    {
        var h = new Harness(callsPerRound: 3, concurrent: concurrent);
        h.SteerOnceWhenReading("a.cs");

        await h.Run(streaming);

        h.Reads.Count(p => p == "a.cs").Should().Be(3);
        h.Reads.Should().NotContain("c.cs");
        ShouldHaveNoUnansweredCall(h.Loop.History);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_message_given_while_the_answer_is_written_gets_one_more_round(bool streaming)
    {
        var h = new Harness();
        var steered = false;
        h.Model.OnRequest = () =>
        {
            // The third request writes the final answer: the person speaks while it does.
            if (h.Model.Requests == 3 && !steered)
            {
                steered = true;
                h.Loop.Steer(new ChatMessage(ChatRole.User, Redirect)).Should().BeTrue();
            }
        };

        var (turn, _) = await h.Run(streaming);

        h.Reads.Should().Equal("a.cs", "c.cs", "b.cs");
        turn.Content.Should().StartWith("read a.cs and c.cs").And.EndWith("read b.cs as you asked");
        ShouldHaveNoUnansweredCall(h.Loop.History);
    }

    [Fact]
    public async Task Without_a_tool_pipeline_the_message_is_applied_when_the_turn_would_end()
    {
        var h = new Harness(pipeline: false);
        h.SteerOnceWhenReading("a.cs");

        var (turn, _) = await h.Run(streaming: false);

        h.Reads.Should().Equal("a.cs", "c.cs", "b.cs");
        turn.Content.Should().EndWith("read b.cs as you asked");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_rounds_a_message_adds_count_against_the_turn_limit(bool streaming)
    {
        var h = new Harness(turnLimits: true);
        h.SteerOnceWhenReading("a.cs");

        var (turn, _) = await h.Run(streaming, new ChatOptions().WithMaxIterations(1));

        // One tool round in the whole turn: the steer does not start a new budget, so b.cs is never read.
        h.Reads.Should().Equal("a.cs");
        turn.Content.Should().EndWith("read b.cs as you asked");
        turn.StopReason.Should().Be(TurnStopReason.StepLimit);
    }

    [Fact]
    public void With_no_turn_running_the_message_is_not_taken()
    {
        var h = new Harness();

        var taken = h.Loop.Steer(new ChatMessage(ChatRole.User, Redirect));

        taken.Should().BeFalse();
        h.Loop.History.Should().BeEmpty();
    }

    [Fact]
    public async Task A_message_given_after_the_turn_ended_is_not_taken()
    {
        var h = new Harness();
        await h.Run(streaming: false);
        var before = h.Loop.History.Count;

        h.Loop.Steer(new ChatMessage(ChatRole.User, Redirect)).Should().BeFalse();
        h.Loop.History.Should().HaveCount(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_message_the_turn_could_not_apply_stays_at_the_end_of_the_history(bool streaming)
    {
        var h = new Harness();
        h.Model.OnRequest = () =>
        {
            // The person speaks while the second request is out, and that request fails: the message was never applied.
            if (h.Model.Requests == 2)
            {
                h.Loop.Steer(new ChatMessage(ChatRole.User, Redirect)).Should().BeTrue();
                throw new InvalidOperationException("model unavailable");
            }
        };

        var act = () => h.Run(streaming);

        await act.Should().ThrowAsync<Exception>();
        h.Loop.History[^1].Text.Should().Be(Redirect);
    }

    /// <summary>Runs <paramref name="onRequest"/> (with the request's number, from 1) before each request reaches the model.</summary>
    private sealed class Hooked(IChatClient inner, Action<int> onRequest) : DelegatingChatClient(inner)
    {
        private int _requests;

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            onRequest(Interlocked.Increment(ref _requests));
            return base.GetResponseAsync(messages, options, cancellationToken);
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            onRequest(Interlocked.Increment(ref _requests));
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }
    }

    private static async Task<(TurnStopReason StopReason, List<AgentResponseChunk> Chunks)> Turn(
        bool streaming, Func<Task<AgentResponse>> run, Func<IAsyncEnumerable<AgentResponseChunk>> stream)
    {
        if (!streaming)
        {
            return ((await run()).StopReason, []);
        }

        var chunks = new List<AgentResponseChunk>();
        await foreach (var chunk in stream())
        {
            chunks.Add(chunk);
        }

        return (chunks[^1].Turn!.StopReason, chunks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_message_given_while_calls_wait_for_the_host_is_applied_after_their_results(bool streaming)
    {
        var declaration = AIFunctionFactory.CreateDeclaration("ask_host", "Asks the host", AIJsonUtilities.CreateJsonSchema(typeof(string)));
        var mock = new MockChatClient().EnqueueToolCallResponse("ask_host", """{"value":"x"}""").EnqueueResponse("answered");
        AgentLoop loop = null!;
        var hooked = new Hooked(mock, n =>
        {
            if (n == 1)
            {
                loop.Steer(new ChatMessage(ChatRole.User, Redirect)).Should().BeTrue();
            }
        });
        loop = new AgentLoop(
            hooked.AsBuilder().UseToolInvocationPipeline(ToolInvocationPipeline.CreateDefault(new ToolInvocationOptions())).Build(),
            new AgentOptions { Tools = [declaration] });

        var (waiting, _) = await Turn(streaming, () => loop.RunAsync("go", Ct), () => loop.RunStreamingAsync("go", Ct));

        // The turn ends for the host as it would without the message: nothing is added after the open call.
        waiting.Should().Be(TurnStopReason.AwaitingHostTools);
        mock.ReceivedMessages.Should().HaveCount(1);
        loop.History.Should().NotContain(m => m.Text == Redirect);
        var call = loop.History[^1].Contents.OfType<FunctionCallContent>().Should().ContainSingle().Subject;

        var history = loop.History.ToList();
        history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "approved")]));
        loop.InitializeHistory(history);
        var (answered, chunks) = await Turn(streaming, () => loop.ContinueAsync(Ct), () => loop.ContinueStreamingAsync(Ct));

        answered.Should().Be(TurnStopReason.Completed);
        var sent = mock.ReceivedMessages[1];
        var result = sent.ToList().FindIndex(m => m.Contents.OfType<FunctionResultContent>().Any());
        var steer = sent.ToList().FindIndex(m => m.Text == Redirect);
        steer.Should().BeGreaterThan(result);
        ShouldHaveNoUnansweredCall(loop.History);
        if (streaming)
        {
            chunks.Where(c => c.SteerApplied is not null).Should().ContainSingle();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_message_given_when_the_rounds_are_spent_starts_the_next_turn(bool streaming)
    {
        var h = new Harness(maxIterations: 1);
        h.Model.OnRequest = () =>
        {
            // The second request is the closing one the iteration cap allows, offered no tools.
            if (h.Model.Requests == 2)
            {
                h.Loop.Steer(new ChatMessage(ChatRole.User, Redirect)).Should().BeTrue();
            }
        };

        var (first, _) = await h.Run(streaming);

        first.StopReason.Should().Be(TurnStopReason.StepLimit);
        h.Reads.Should().Equal("a.cs");
        h.Loop.History.Should().NotContain(m => m.Text == Redirect);

        h.Model.OnRequest = null;
        var (_, chunks) = await Turn(streaming, () => h.Loop.RunAsync("go on", Ct), () => h.Loop.RunStreamingAsync("go on", Ct));

        var history = h.Loop.History.ToList();
        history.FindIndex(m => m.Text == Redirect).Should().Be(history.FindIndex(m => m.Text == "go on") - 1);
        if (streaming)
        {
            chunks.Where(c => c.SteerApplied is not null).Should().ContainSingle();
        }
    }

    [Fact]
    public async Task A_tool_that_runs_its_own_tool_loop_is_not_cut_short_by_the_outer_message()
    {
        var innerReads = new List<string>();
        var innerModel = new Model();
        var inner = new ChatClientBuilder(innerModel)
            .UseToolInvocationPipeline(ToolInvocationPipeline.CreateDefault(new ToolInvocationOptions()))
            .Build();
        var innerOptions = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create((string path) => { innerReads.Add(path); return "content of " + path; }, "read")],
        };
        var h = new Harness();
        var done = false;
        h.DuringRead = p =>
        {
            if (!done && p == "a.cs")
            {
                done = true;
                h.Loop.Steer(new ChatMessage(ChatRole.User, Redirect)).Should().BeTrue();
                // A delegated agent runs inside this tool call while the outer message waits.
                inner.GetResponseAsync("read the sources", innerOptions, Ct).GetAwaiter().GetResult();
            }
        };

        await h.Run(streaming: false);

        innerReads.Should().Equal("a.cs", "c.cs");
        h.Reads.Should().Equal("a.cs", "b.cs");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failing_last_call_still_ends_the_round_for_the_message(bool streaming)
    {
        var h = new Harness();
        var done = false;
        h.DuringRead = p =>
        {
            if (!done && p == "a.cs")
            {
                done = true;
                h.Loop.Steer(new ChatMessage(ChatRole.User, Redirect)).Should().BeTrue();
                throw new InvalidOperationException("disk error");
            }
        };

        await h.Run(streaming);

        h.Reads.Should().Equal("a.cs", "b.cs");
        ShouldHaveNoUnansweredCall(h.Loop.History);
    }

    /// <summary>Ends the request after a call to <c>a.cs</c>, the way a loop guard does.</summary>
    private sealed class EndsOnFirstRead : IToolInvocationMiddleware
    {
        public async ValueTask<object?> InvokeAsync(FunctionInvocationContext context, ToolInvocationNext next, CancellationToken cancellationToken)
        {
            var result = await next(context, cancellationToken);
            context.Terminate = true;
            return result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_request_a_guard_ended_is_not_resumed_for_the_message(bool streaming)
    {
        var h = new Harness(guard: new EndsOnFirstRead());
        h.SteerOnceWhenReading("a.cs");

        var (turn, _) = await h.Run(streaming);

        // The guard ended the turn; the message waits for the next one instead of running the model again.
        turn.StopReason.Should().Be(TurnStopReason.ToolTerminated);
        h.Reads.Should().Equal("a.cs");
        h.Model.Requests.Should().Be(1);
        h.Loop.History.Should().NotContain(m => m.Text == Redirect);
    }

    [Fact]
    public async Task Clearing_the_history_drops_a_message_waiting_for_the_next_turn()
    {
        var h = new Harness(maxIterations: 1);
        h.Model.OnRequest = () =>
        {
            if (h.Model.Requests == 2)
            {
                h.Loop.Steer(new ChatMessage(ChatRole.User, Redirect)).Should().BeTrue();
            }
        };
        await h.Run(streaming: false);
        h.Model.OnRequest = null;

        h.Loop.ClearHistory();
        await h.Loop.RunAsync("a new conversation", Ct);

        h.Loop.History.Should().NotContain(m => m.Text == Redirect);
    }

    [Fact]
    public void A_non_user_message_is_rejected()
    {
        var h = new Harness();

        var act = () => h.Loop.Steer(new ChatMessage(ChatRole.Assistant, "hi"));

        act.Should().Throw<ArgumentException>();
    }
}
