using IronHive.Agent.Context;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Tests.Context;

/// <summary>
/// One user message followed by many tool rounds: history is prepared before the first of them only, so near a known window
/// <see cref="ToolRoundContextChatClient"/> has to shorten the requests that follow, and keep what it sends stable.
/// </summary>
public class MakeRoomInsideTurnTests
{
    private const int Window = 10_000;

    private static ContextManager Manager(int? window = Window, bool makeRoom = true, bool masking = true)
        => ContextManager.ForModel("some-local-model-not-in-the-catalog", new CompactionConfig
        {
            MaxContextTokens = window,
            MakeRoomInsideTurn = makeRoom,
            EnableObservationMasking = masking,
        });

    private static string Words(int count) => string.Join(' ', Enumerable.Repeat("word", count));

    private static void AddRound(List<ChatMessage> messages, int id, int argumentWords = 1, int resultWords = 500)
    {
        messages.Add(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent($"c{id}", "run", new Dictionary<string, object?> { ["n"] = id, ["text"] = Words(argumentWords) })]));
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{id}", $"result {id}: " + Words(resultWords))]));
    }

    private static async Task<List<IReadOnlyList<ChatMessage>>> RunTurn(
        ContextManager manager, int rounds, int argumentWords = 1, int resultWords = 500, ChatOptions? options = null)
    {
        var model = new Recorder();
        var client = new ToolRoundContextChatClient(model, manager);
        List<ChatMessage> messages = [new(ChatRole.System, "You are an agent."), new(ChatRole.User, "do the task")];
        for (var i = 1; i <= rounds; i++)
        {
            AddRound(messages, i, argumentWords, resultWords);
            await client.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);
        }

        return model.Requests;
    }

    [Fact]
    public async Task ALongTurn_StaysUnderTheWindow_AndKeepsTheTaskAndTheNewestResult()
    {
        var manager = Manager();

        var requests = await RunTurn(manager, rounds: 60);

        Assert.All(requests, r => Assert.True(manager.TokenCounter.CountTokens(r) <= Window * 0.75, $"{manager.TokenCounter.CountTokens(r)} tokens"));
        Assert.All(requests, r => Assert.Contains(r, m => m.Role == ChatRole.User && m.Text == "do the task"));
        Assert.StartsWith("result 60: ", (string?)requests[^1][^1].Contents.OfType<FunctionResultContent>().Single().Result);
    }

    [Fact]
    public async Task SwitchedOff_TheSameTurn_GrowsPastTheWindow()
    {
        var manager = Manager(makeRoom: false);

        var requests = await RunTurn(manager, rounds: 60);

        Assert.True(manager.TokenCounter.CountTokens(requests[^1]) > Window);
    }

    [Fact]
    public async Task AGuessedWindow_IsNotActedOn()
    {
        var manager = Manager(window: null);

        var requests = await RunTurn(manager, rounds: 60);

        Assert.True(manager.TokenCounter.IsContextWindowEstimated);
        Assert.Equal(2 + (2 * 60), requests[^1].Count);
        Assert.DoesNotContain(requests[^1], m => m.Contents.OfType<FunctionResultContent>().Any(r => r.Result is string s && s.StartsWith("[Masked", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task MostRounds_SendWhatTheRoundBeforeSent_PlusTheNewMessages()
    {
        var requests = await RunTurn(Manager(), rounds: 60);

        var changes = 0;
        for (var i = 1; i < requests.Count; i++)
        {
            if (!requests[i].Take(requests[i - 1].Count).SequenceEqual(requests[i - 1]))
            {
                changes++;
            }
        }

        // Shortened at least once, and each time enough for several rounds.
        Assert.InRange(changes, 1, 12);
    }

    [Fact]
    public async Task WhatFillsTheWindowIsNotResults_OlderConversationIsCompacted()
    {
        var manager = Manager();

        var requests = await RunTurn(manager, rounds: 40, argumentWords: 500, resultWords: 1);

        Assert.All(requests, r => Assert.True(manager.TokenCounter.CountTokens(r) <= Window * 0.8, $"{manager.TokenCounter.CountTokens(r)} tokens"));
        Assert.Contains(requests[^1], m => m.Role == ChatRole.User && m.Text == "do the task");
    }

    [Fact]
    public async Task WithMaskingOff_RoomIsMadeByCompaction()
    {
        var manager = Manager(masking: false);

        var requests = await RunTurn(manager, rounds: 40);

        Assert.All(requests, r => Assert.True(manager.TokenCounter.CountTokens(r) <= Window * 0.8));
    }

    [Fact]
    public async Task ToolDefinitions_CountTowardTheWindow()
    {
        AITool[] tools = [.. Enumerable.Range(0, 5).Select(i => AIFunctionFactory.Create((string text) => text, $"tool_{i}", Words(500)))];

        var bare = await RunTurn(Manager(), rounds: 9);
        var withTools = await RunTurn(Manager(), rounds: 9, options: new ChatOptions { Tools = tools });

        Assert.True(Manager().TokenCounter.CountTokens(withTools[^1]) < Manager().TokenCounter.CountTokens(bare[^1]));
    }

    [Fact]
    public async Task AResultThatCannotBeShortened_IsNotTriedOnEveryRound()
    {
        var summarizer = new Recorder();
        var manager = ContextManager.ForModel("some-local-model-not-in-the-catalog",
            new CompactionConfig { MaxContextTokens = Window, EnableToolResultCompaction = false }, summarizer);
        var client = new ToolRoundContextChatClient(new Recorder(), manager);
        // The system prompt alone is past the trigger: nothing the manager may touch brings the request under it.
        List<ChatMessage> messages = [new(ChatRole.System, Words(8_000)), new(ChatRole.User, "do the task")];
        for (var i = 1; i <= 20; i++)
        {
            AddRound(messages, i, resultWords: 1);
            await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);
        }

        Assert.InRange(summarizer.Requests.Count, 0, 2);
    }

    private sealed class Recorder : IChatClient
    {
        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests.Add([.. messages]);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
