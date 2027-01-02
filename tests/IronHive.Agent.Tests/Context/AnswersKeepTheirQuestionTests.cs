using IronHive.Agent.Context;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Tests.Context;

/// <summary>
/// «No.» says nothing once the question it answers is gone: compaction keeps the two together or summarizes the two together.
/// </summary>
public class AnswersKeepTheirQuestionTests
{
    private sealed class Summarizer(string summary = "the summary") : IChatClient
    {
        public List<string> Prompts { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Prompts.Add(string.Concat(messages.Select(m => m.Text)));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, summary)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        { }
    }

    private static List<ChatMessage> Interview(int questions)
    {
        var history = new List<ChatMessage>();
        for (var i = 1; i <= questions; i++)
        {
            history.Add(new ChatMessage(ChatRole.Assistant, $"Have you ever had any trouble of kind {i}, now or in the past few years?"));
            history.Add(new ChatMessage(ChatRole.User, $"No, not {i}."));
        }

        return history;
    }

    private static ContextManager Manager(IChatClient? summarizer, bool anchored, string? instructions = null) => ContextManager.ForModel("unlisted-model",
        new CompactionConfig { MaxContextTokens = 1_600, UseAnchoredCompaction = anchored, SummaryInstructions = instructions, GoalReminder = new() { Enabled = false } }, summarizer);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EveryAnswerKept_StandsAfterItsQuestion(bool anchored, bool summarized)
    {
        using var summarizer = new Summarizer();
        var history = Interview(80);

        var prepared = await Manager(summarized ? summarizer : null, anchored).PrepareHistoryAsync(history, TestContext.Current.CancellationToken);

        Assert.True(prepared.Count < history.Count);
        var answers = 0;
        for (var i = 0; i < prepared.Count; i++)
        {
            if (prepared[i].Role == ChatRole.User)
            {
                answers++;
                Assert.Same(history[history.IndexOf(prepared[i]) - 1], prepared[i - 1]);
            }
        }

        Assert.NotEqual(0, answers);
        if (summarized)
        {
            // What was not kept reached the summarizer, question and answer
            var prompt = Assert.Single(summarizer.Prompts);
            Assert.Contains("trouble of kind 1,", prompt, StringComparison.Ordinal);
            Assert.Contains("No, not 1.", prompt, StringComparison.Ordinal);
            Assert.Contains("fever? no", prompt, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SummaryInstructions_ReplaceTheBuiltInOnes(bool anchored)
    {
        using var summarizer = new Summarizer();

        await Manager(summarizer, anchored, "Keep the blood pressure readings.").PrepareHistoryAsync(Interview(80), TestContext.Current.CancellationToken);

        var prompt = Assert.Single(summarizer.Prompts);
        Assert.Contains("Keep the blood pressure readings.", prompt, StringComparison.Ordinal);
        Assert.Contains("No, not 1.", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("fever? no", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnASmallWindow_TheSummaryGetsRoomForWhatItReplaces(bool anchored)
    {
        using var summarizer = new Summarizer();
        var history = Interview(80);

        await Manager(summarizer, anchored).PrepareHistoryAsync(history, TestContext.Current.CancellationToken);

        var limit = System.Text.RegularExpressions.Regex.Match(Assert.Single(summarizer.Prompts), @"under (\d+) tokens").Groups[1].Value;
        var older = new ContextTokenCounter("unlisted-model", 100_000).CountTokens(history);
        Assert.InRange(int.Parse(limit, System.Globalization.CultureInfo.InvariantCulture), older / 12, older);
    }

    [Theory]
    [InlineData(false, "\n")]
    [InlineData(true, "\n")]
    [InlineData(false, " ")]
    public async Task ASummaryThatDoesNotEnd_IsCut(bool anchored, string between)
    {
        var endless = "First line.\n" + string.Join(between, Enumerable.Repeat("The same thing was said again.", 5_000));
        using var summarizer = new Summarizer(endless);

        var prepared = await Manager(summarizer, anchored).PrepareHistoryAsync(Interview(80), TestContext.Current.CancellationToken);

        Assert.Contains(prepared, m => m.Role == ChatRole.System && m.Text.Contains("First line.", StringComparison.Ordinal));
        Assert.InRange(new ContextTokenCounter("unlisted-model", 100_000).CountTokens(prepared), 1, 1_600);
    }

    [Fact]
    public async Task AnInstruction_OutlastsAnsweredQuestions()
    {
        // The pairs take the room, and a summary carries them; the instruction is the one that has to stay as it was said
        const string Instruction = "Ask me one thing at a time, and never write a file without asking.";
        List<ChatMessage> history = [new(ChatRole.User, Instruction), .. Interview(80)];
        using var summarizer = new Summarizer();

        var prepared = await Manager(summarizer, anchored: false).PrepareHistoryAsync(history, TestContext.Current.CancellationToken);

        Assert.Contains(prepared, m => m.Role == ChatRole.User && m.Text == Instruction);
    }

    [Fact]
    public async Task AShortRequestAfterAStatement_IsNotAnAnswer()
    {
        var history = new List<ChatMessage>();
        for (var i = 1; i <= 60; i++)
        {
            history.Add(new ChatMessage(ChatRole.Assistant, $"There are {i} warnings in the log file, and none of them is new since the last time."));
            history.Add(new ChatMessage(ChatRole.User, $"Count file {i}."));
        }

        var prepared = await Manager(null, anchored: false).PrepareHistoryAsync(history, TestContext.Current.CancellationToken);

        Assert.True(prepared.Count(m => m.Role == ChatRole.User) > prepared.Count(m => m.Role == ChatRole.Assistant));
    }
}
