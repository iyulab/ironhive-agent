using IronHive.Abstractions.Exceptions;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProviderThatCountsMoreTokens_GetsRequestsThatFitItsCount(bool streaming)
    {
        const double Finer = 1.6;
        var manager = Manager();
        var model = new Recorder();
        model.InputTokensOf = r => (long)(manager.TokenCounter.CountTokens(r) * Finer);
        var client = new ToolRoundContextChatClient(model, manager);
        List<ChatMessage> messages = [new(ChatRole.System, "You are an agent."), new(ChatRole.User, "do the task")];
        for (var i = 1; i <= 40; i++)
        {
            AddRound(messages, i);
            if (streaming)
            {
                await client.GetStreamingResponseAsync(messages, null, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
            }
            else
            {
                await client.GetResponseAsync(messages, null, TestContext.Current.CancellationToken);
            }
        }

        Assert.Equal(40, model.Requests.Count);
        Assert.All(model.Requests, r => Assert.True(model.InputTokensOf(r) <= Window * 0.8, $"{model.InputTokensOf(r)} tokens"));
    }

    [Theory]
    [InlineData(40, 1_500, 0)]
    [InlineData(12, 2_500, 3_000)] // the newest result alone is larger than what the instructions leave of compaction's target
    public async Task CompactedWithoutASummarizer_TheModelStillReadsWhatItSaidAndCalled(int rounds, int resultWords, int instructionWords)
    {
        var options = new ChatOptions { Instructions = Words(instructionWords) };
        var manager = Manager();
        var model = new Recorder();
        var client = new ToolRoundContextChatClient(model, manager);
        List<ChatMessage> messages = [new(ChatRole.System, "You are an agent."), new(ChatRole.User, "do the task")];
        for (var i = 1; i <= rounds; i++)
        {
            messages.Add(new ChatMessage(ChatRole.Assistant,
            [
                new TextContent($"Step {i - 1} is done.\nNext is {i}."),
                new FunctionCallContent($"c{i}", "ReadFile", new Dictionary<string, object?> { ["path"] = $"part{i}.txt" }),
            ]));
            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{i}", $"result {i}: " + Words(resultWords))]));
            await client.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);
        }

        var last = model.Requests[^1];
        var note = Assert.Single(last, m => m.Text.Contains("earlier messages omitted", StringComparison.Ordinal)).Text;
        var known = note + string.Concat(last.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).Select(c => c.Arguments!["path"]));
        Assert.All(Enumerable.Range(1, rounds), i => Assert.Contains($"part{i}.txt", known, StringComparison.Ordinal));
        Assert.Contains("- assistant: Step 0 is done. Next is 1.", note, StringComparison.Ordinal);
        Assert.DoesNotContain("result 1:", note, StringComparison.Ordinal);
        Assert.All(model.Requests, r => Assert.True(manager.TokenCounter.CountTokens(r) + instructionWords <= Window * 0.75));

        // The count covers what earlier rounds had left out as well.
        var omitted = int.Parse(note[1..note.IndexOf(' ', StringComparison.Ordinal)], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(messages.Count, omitted + last.Count - 1);
    }

    public static TheoryData<string> Compactors => ["token", "anchored", "messages"];

    [Theory]
    [MemberData(nameof(Compactors))]
    public async Task TheTask_IsNeverCompactedAway_HoweverLittleRoomIsLeft(string compactor)
    {
        var manager = ContextManager.ForModel("some-local-model-not-in-the-catalog", new CompactionConfig
        {
            MaxContextTokens = Window,
            EnableObservationMasking = false,
            UseAnchoredCompaction = compactor == "anchored",
            UseTokenBasedCompaction = compactor == "token",
        });
        var model = new Recorder();
        var client = new ToolRoundContextChatClient(model, manager);
        // System prompt, tool definitions and the task take the whole target between them.
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string text) => text, "tool", Words(1_500))] };
        var task = "do the task: " + Words(1_500);
        List<ChatMessage> messages = [new(ChatRole.System, Words(2_000)), new(ChatRole.User, "an earlier question"), new(ChatRole.Assistant, "answered"), new(ChatRole.User, task)];
        for (var i = 1; i <= 30; i++)
        {
            AddRound(messages, i);
            await client.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);
        }

        Assert.True(model.Requests[^1].Count < messages.Count);
        Assert.All(model.Requests, r =>
        {
            var at = r.ToList().FindIndex(m => m.Role == ChatRole.User && m.Text == task);
            Assert.True(at >= 0, "the task is gone");
            Assert.Equal(ChatRole.Assistant, r[at + 1].Role);
            Assert.Single(r, m => m.Text == task);
            // The rounds fit beside the prompt, the tools and the task: 5,000 of 10,000 are fixed.
            Assert.True(manager.TokenCounter.CountTokens(r) + 1_500 <= Window * 0.95, $"{manager.TokenCounter.CountTokens(r)} tokens");
        });
    }

    [Fact]
    public async Task AfterAnOverflow_TheTaskIsStillThere()
    {
        var manager = Manager(window: 100_000);
        List<ChatMessage> messages = [new(ChatRole.System, Words(3_000)), new(ChatRole.User, "do the task")];
        for (var i = 1; i <= 10; i++)
        {
            AddRound(messages, i, resultWords: 1_500);
        }

        var compacted = await manager.CompactAfterOverflowAsync(
            messages, new ContextOverflowException("too long") { ContextWindow = 8_000 }, TestContext.Current.CancellationToken);

        Assert.True(compacted.Count < messages.Count);
        Assert.Contains(compacted, m => m.Role == ChatRole.User && m.Text == "do the task");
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

        public Func<IReadOnlyList<ChatMessage>, long>? InputTokensOf { get; set; }

        private UsageDetails? UsageOfLast() => InputTokensOf is { } count ? new UsageDetails { InputTokenCount = count(Requests[^1]) } : null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests.Add([.. messages]);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = UsageOfLast() });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add([.. messages]);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
            if (UsageOfLast() is { } usage)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(usage)]);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
