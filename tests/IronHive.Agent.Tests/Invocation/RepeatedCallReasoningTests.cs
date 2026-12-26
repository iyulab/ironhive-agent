using AwesomeAssertions;
using IronHive.Agent.Invocation;
using IronHive.Agent.Loop;
using IronHive.Agent.Tests.Mocks;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Tests.Invocation;

public class RepeatedCallReasoningTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Records the reasoning level of every request that reaches the model.</summary>
    private sealed class Levels(IChatClient inner) : DelegatingChatClient(inner)
    {
        public List<ReasoningEffort?> Sent { get; } = [];

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Sent.Add(options?.Reasoning?.Effort);
            return base.GetResponseAsync(messages, options, cancellationToken);
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Sent.Add(options?.Reasoning?.Effort);
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }
    }

    /// <summary>Three runs of one call, a fourth that is refused, a different call, an answer: six requests.</summary>
    private static async Task<List<ReasoningEffort?>> RunStuckAsync(ReasoningEffort? own, ReasoningEffort? whenRepeating, bool streaming = false)
    {
        var mock = new MockChatClient();
        for (var i = 0; i < 4; i++)
        {
            mock.EnqueueToolCallResponse("status", """{"id":"a"}""");
        }

        mock.EnqueueToolCallResponse("status", """{"id":"b"}""").EnqueueResponse("done");
        var levels = new Levels(mock);
        var client = levels.AsBuilder()
            .UseToolInvocationPipeline(ToolInvocationPipeline.CreateDefault(new ToolInvocationOptions { ReasoningWhenRepeating = whenRepeating }))
            .Build();
        var loop = new AgentLoop(client, new AgentOptions
        {
            Tools = [AIFunctionFactory.Create((string id) => $"{id}: waiting", "status")],
            Reasoning = own is null ? null : new ReasoningOptions { Effort = own, Output = ReasoningOutput.None },
        });

        if (streaming)
        {
            await foreach (var _ in loop.RunStreamingAsync("wait", Ct))
            {
            }
        }
        else
        {
            (await loop.RunAsync("wait", Ct)).StopReason.Should().Be(TurnStopReason.Completed);
        }

        return levels.Sent;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_request_after_the_refusal_reasons_at_the_raised_level(bool streaming)
    {
        var sent = await RunStuckAsync(ReasoningEffort.None, ReasoningEffort.Medium, streaming);

        sent.Should().Equal(
            ReasoningEffort.None, ReasoningEffort.None, ReasoningEffort.None, ReasoningEffort.None, // three runs and the refused call
            ReasoningEffort.Medium,
            ReasoningEffort.None);
    }

    // The refusal that ended a request is still the last thing in the conversation when the user writes again.
    [Fact]
    public async Task The_next_request_after_one_a_refusal_ended_keeps_its_own_level()
    {
        var mock = new MockChatClient();
        for (var i = 0; i < 5; i++)
        {
            mock.EnqueueToolCallResponse("status", """{"id":"a"}""");
        }

        mock.EnqueueResponse("hello");
        var levels = new Levels(mock);
        var client = levels.AsBuilder()
            .UseToolInvocationPipeline(ToolInvocationPipeline.CreateDefault(new ToolInvocationOptions { ReasoningWhenRepeating = ReasoningEffort.Medium }))
            .Build();
        var loop = new AgentLoop(client, new AgentOptions
        {
            Tools = [AIFunctionFactory.Create((string id) => $"{id}: waiting", "status")],
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None, Output = ReasoningOutput.None },
        });

        (await loop.RunAsync("wait", Ct)).StopReason.Should().Be(TurnStopReason.ToolTerminated);
        levels.Sent.Should().HaveCount(5).And.HaveElementAt(4, ReasoningEffort.Medium);
        await loop.RunAsync("something else", Ct);

        levels.Sent.Should().HaveCount(6).And.HaveElementAt(5, ReasoningEffort.None);
    }

    [Fact]
    public async Task Without_the_option_the_level_never_changes() =>
        (await RunStuckAsync(ReasoningEffort.None, whenRepeating: null)).Should().OnlyContain(e => e == ReasoningEffort.None);

    [Fact]
    public async Task A_level_that_is_already_higher_stays() =>
        (await RunStuckAsync(ReasoningEffort.High, ReasoningEffort.Medium)).Should().OnlyContain(e => e == ReasoningEffort.High);

    [Fact]
    public async Task A_request_that_sets_no_level_is_left_alone() =>
        (await RunStuckAsync(own: null, ReasoningEffort.Medium)).Should().OnlyContain(e => e == null);
}
