using System.Globalization;
using IronHive.Abstractions.Exceptions;
using IronHive.Agent.Context;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Tests.Context;

/// <summary>
/// Several tool calls in one round: nothing is older than them, so masking and compaction cannot make room, and their results
/// have to share what the window leaves.
/// </summary>
public class NewestRoundFitsTheWindowTests
{
    private const int Window = 16_384;

    private static ContextManager Manager(int window = Window, bool makeRoom = true) => ContextManager.ForModel(
        "some-local-model-not-in-the-catalog",
        new CompactionConfig
        {
            MaxContextTokens = window,
            MakeRoomInsideTurn = makeRoom,
            ObservationMaskingProtectedTurns = 1,
            ObservationMaskingProtectedTokens = 4_096,
        });

    private static string Paths(int result, int lines) => string.Join('\n', Enumerable.Range(1, lines).Select(i =>
        string.Create(CultureInfo.InvariantCulture, $"src/Module{result}/Feature{i:000}/Handlers/Request_{i * 7919:x}.cs")));

    private static List<ChatMessage> OneRound(params string[] results) =>
    [
        new(ChatRole.System, string.Join(' ', Enumerable.Repeat("word", 7_000))),
        new(ChatRole.User, "read them all"),
        new(ChatRole.Assistant, [.. results.Select((_, i) => (AIContent)new FunctionCallContent($"c{i}", "list", new Dictionary<string, object?> { ["n"] = i }))]),
        new(ChatRole.Tool, [.. results.Select((r, i) => (AIContent)new FunctionResultContent($"c{i}", r))]),
    ];

    private static async Task<IReadOnlyList<ChatMessage>> Send(ContextManager manager, List<ChatMessage> messages, ChatOptions? options = null)
    {
        var model = new Model();
        await new ToolRoundContextChatClient(model, manager).GetResponseAsync(messages, options, TestContext.Current.CancellationToken);
        return model.Requests[^1];
    }

    private static List<string> Results(IReadOnlyList<ChatMessage> request) =>
        [.. request.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => ToolResultText.Of(r.Result))];

    [Fact]
    public async Task SevenLargeResultsInOneRound_StayUnderTheWindow_EachWithItsBeginningAndEnd()
    {
        var manager = Manager();
        var texts = Enumerable.Range(0, 7).Select(i => Paths(i, 200)).ToArray();
        var messages = OneRound(texts);
        Assert.True(manager.TokenCounter.CountTokens(messages) > Window);

        var sent = await Send(manager, messages);

        Assert.InRange(manager.TokenCounter.CountTokens(sent), Window * 0.55, Window * 0.70);
        Assert.Contains(sent, m => m.Role == ChatRole.User && m.Text == "read them all");
        Assert.All(Results(sent).Zip(texts), pair =>
        {
            Assert.StartsWith(pair.Second.Split('\n')[0] + "\n", pair.First, StringComparison.Ordinal);
            Assert.EndsWith("\n" + pair.Second.Split('\n')[^1], pair.First, StringComparison.Ordinal);
            Assert.Contains("left out here to fit the context window", pair.First, StringComparison.Ordinal);
        });
        // The caller's messages are untouched.
        Assert.Equal(texts, Results(messages));
    }

    [Fact]
    public async Task SwitchedOff_TheRoundIsSentWhole()
    {
        var manager = Manager(makeRoom: false);

        var sent = await Send(manager, OneRound([.. Enumerable.Range(0, 7).Select(i => Paths(i, 200))]));

        Assert.True(manager.TokenCounter.CountTokens(sent) > Window);
    }

    [Fact]
    public async Task ALargeResult_DoesNotCostTheSmallOnesTheirs()
    {
        var small = Paths(1, 20);

        var sent = Results(await Send(Manager(), OneRound(small, Paths(2, 550), small)));

        Assert.Equal(small, sent[0]);
        Assert.Equal(small, sent[2]);
        Assert.Contains("left out here", sent[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(230)]
    [InlineData(270)]
    public async Task AReadThatFits_IsNotShortened_HoweverMuchOfTheWindowItTakes(int lines)
    {
        // 8,000 tokens, one file a round: each one is most of the window, and none has to be read twice.
        var manager = ContextManager.ForModel("some-local-model-not-in-the-catalog", new CompactionConfig
        {
            MaxContextTokens = 8_000,
            EnableObservationMasking = false,
            ProtectRecentTokens = 3_000,
            MinimumPruneTokens = 1_500,
        });
        var model = new Model();
        var client = new ToolRoundContextChatClient(model, manager);
        List<ChatMessage> messages = [new(ChatRole.System, string.Join(' ', Enumerable.Repeat("word", 2_200))), new(ChatRole.User, "read them one at a time")];
        for (var round = 0; round < 5; round++)
        {
            messages.Add(new(ChatRole.Assistant, [new FunctionCallContent($"r{round}", "read")]));
            messages.Add(new(ChatRole.Tool, [new FunctionResultContent($"r{round}", Paths(round, lines))]));
            await client.GetResponseAsync(messages, null, TestContext.Current.CancellationToken);

            Assert.Equal(Paths(round, lines), Results(model.Requests[^1])[^1]);
        }

        Assert.All(model.Requests, r => Assert.True(manager.TokenCounter.CountTokens(r) <= 8_000));
    }

    [Fact]
    public async Task WhatWasLeftOut_IsReadBackFromThePositionTheNoteNames_AndIsNotShortenedAgain()
    {
        var manager = Manager();
        var tool = CompactedResultTool.Create(manager);
        var whole = Paths(1, 550);
        var messages = OneRound(whole);

        var shortened = Results(await Send(manager, messages, new ChatOptions { Tools = [tool] }))[0];

        var note = System.Text.RegularExpressions.Regex.Match(shortened, "Characters ([\\d,]+)–([\\d,]+) of [\\d,]+ left out here.*id \"(c0)\" and offset (\\d+) to read them");
        Assert.True(note.Success, shortened);
        var (from, to) = (int.Parse(note.Groups[4].Value, CultureInfo.InvariantCulture), int.Parse(note.Groups[2].Value.Replace(",", ""), CultureInfo.InvariantCulture));
        Assert.StartsWith(whole[..from], shortened, StringComparison.Ordinal);
        Assert.EndsWith(whole[to..], shortened, StringComparison.Ordinal);

        var read = (await tool.InvokeAsync(new AIFunctionArguments { ["id"] = "c0", ["offset"] = from }, TestContext.Current.CancellationToken))!.ToString()!;
        Assert.True(manager.TokenCounter.CountTokens(read) <= (Window / 4) + 60, $"{manager.TokenCounter.CountTokens(read)} tokens");
        messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("again", tool.Name)]));
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("again", read)]));
        Assert.Equal(read, Results(await Send(manager, messages, new ChatOptions { Tools = [tool] }))[^1]);
    }

    [Fact]
    public async Task ReadingInParts_GivesTheWholeResult()
    {
        var manager = Manager(window: 4_000);
        var tool = CompactedResultTool.Create(manager);
        var whole = Paths(1, 400) + "\n" + string.Concat(Enumerable.Repeat("가나다 😀 ", 500));
        await Send(manager, [new(ChatRole.User, "read"), new(ChatRole.Assistant, [new FunctionCallContent("c0", "list")]), new(ChatRole.Tool, [new FunctionResultContent("c0", whole)])]);

        var all = "";
        while (all.Length < whole.Length)
        {
            var part = (await tool.InvokeAsync(new AIFunctionArguments { ["id"] = "c0", ["offset"] = all.Length }, TestContext.Current.CancellationToken))!.ToString()!;
            var text = part[..part.LastIndexOf("\n\n[Characters ", StringComparison.Ordinal)];
            Assert.NotEmpty(text);
            all += text;
        }

        Assert.Equal(whole, all);
    }

    [Fact]
    public async Task TheRoundAfter_StartsFromWhatWasSent()
    {
        var model = new Model();
        var client = new ToolRoundContextChatClient(model, Manager());
        var messages = OneRound([.. Enumerable.Range(0, 7).Select(i => Paths(i, 200))]);
        await client.GetResponseAsync(messages, null, TestContext.Current.CancellationToken);
        messages.Add(new ChatMessage(ChatRole.Assistant, "that is all"));

        await client.GetResponseAsync(messages, null, TestContext.Current.CancellationToken);

        Assert.Equal(model.Requests[0], model.Requests[1].Take(model.Requests[0].Count));
    }

    [Theory]
    [InlineData(11_000)] // the prompt alone is close to the trigger
    [InlineData(13_000)] // and past it
    public async Task BesideALargePrompt_EveryRoundFits(int promptWords)
    {
        var manager = Manager();
        var model = new Model();
        var client = new ToolRoundContextChatClient(model, manager);
        List<ChatMessage> messages = [new(ChatRole.System, string.Join(' ', Enumerable.Repeat("word", promptWords))), new(ChatRole.User, "go")];
        for (var round = 0; round < 6; round++)
        {
            var id = round;
            messages.Add(new(ChatRole.Assistant, [.. Enumerable.Range(0, 4).Select(i => (AIContent)new FunctionCallContent($"r{id}-{i}", "list"))]));
            messages.Add(new(ChatRole.Tool, [.. Enumerable.Range(0, 4).Select(i => (AIContent)new FunctionResultContent($"r{id}-{i}", Paths(i, 60)))]));
            await client.GetResponseAsync(messages, null, TestContext.Current.CancellationToken);
        }

        Assert.All(model.Requests, r => Assert.True(manager.TokenCounter.CountTokens(r) <= Window * 0.95, $"{manager.TokenCounter.CountTokens(r)} tokens"));
    }

    [Fact]
    public async Task ARefusedRequest_IsRetriedWithTheRoundShortened()
    {
        // The window is not known, so nothing is shortened before the server says no.
        var manager = ContextManager.ForModel("some-local-model-not-in-the-catalog", new CompactionConfig());
        var messages = OneRound([.. Enumerable.Range(0, 7).Select(i => Paths(i, 200))]);
        var counted = manager.TokenCounter.CountTokens(messages);
        var model = new Model { RefuseOnce = new ContextOverflowException("too long") { ContextWindow = Window, RequestTokens = (int)(counted * 1.3) } };

        await new ToolRoundContextChatClient(model, manager).GetResponseAsync(messages, null, TestContext.Current.CancellationToken);

        Assert.Equal(2, model.Requests.Count);
        // By the server's count, which is finer than ours.
        Assert.True(manager.TokenCounter.CountTokens(model.Requests[1]) * 1.3 <= Window * 0.75);
    }

    [Fact]
    public async Task ARefusedRequest_WithRoomMakingOff_IsNotShortened()
    {
        var manager = Manager(makeRoom: false);
        var messages = OneRound([.. Enumerable.Range(0, 7).Select(i => Paths(i, 200))]);
        var model = new Model { RefuseOnce = new ContextOverflowException("too long") { ContextWindow = Window } };

        await new ToolRoundContextChatClient(model, manager).GetResponseAsync(messages, null, TestContext.Current.CancellationToken);

        Assert.Equal(2, model.Requests.Count);
        Assert.DoesNotContain(Results(model.Requests[1]), r => r.Contains("left out here", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACallIdUsedAgain_ShowsAndReadsBackItsOwnResult()
    {
        var manager = Manager();
        var tool = CompactedResultTool.Create(manager);
        var options = new ChatOptions { Tools = [tool] };
        var (first, second) = (Paths(1, 550), Paths(2, 550));
        await Send(manager, OneRound(first), options);

        var sent = Results(await Send(manager, OneRound(second), options))[0];

        Assert.StartsWith(second.Split('\n')[0], sent, StringComparison.Ordinal);
        Assert.EndsWith(second.Split('\n')[^1], sent, StringComparison.Ordinal);
        var id = System.Text.RegularExpressions.Regex.Match(sent, "id \"([^\"]+)\"").Groups[1].Value;
        var read = (await tool.InvokeAsync(new AIFunctionArguments { ["id"] = id }, TestContext.Current.CancellationToken))!.ToString()!;
        Assert.StartsWith(second.Split('\n')[0], read, StringComparison.Ordinal);
        read = (await tool.InvokeAsync(new AIFunctionArguments { ["id"] = "c0" }, TestContext.Current.CancellationToken))!.ToString()!;
        Assert.StartsWith(first.Split('\n')[0], read, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedCall_StaysFailed_AndKeepsItsProperties(bool readable)
    {
        var manager = Manager();
        var options = readable ? new ChatOptions { Tools = [CompactedResultTool.Create(manager)] } : null;
        var messages = OneRound(Paths(1, 550));
        var result = messages[^1].Contents.OfType<FunctionResultContent>().Single();
        result.Exception = new InvalidOperationException("no");
        result.AdditionalProperties = new AdditionalPropertiesDictionary { ["mine"] = 1 };

        var sent = (await Send(manager, messages, options))[^1].Contents.OfType<FunctionResultContent>().Single();

        Assert.Contains("left out here", ToolResultText.Of(sent.Result), StringComparison.Ordinal);
        Assert.Same(result.Exception, sent.Exception);
        Assert.Equal(1, sent.AdditionalProperties!["mine"]);
        Assert.Single(result.AdditionalProperties);
    }

    [Fact]
    public void ShortenedTwice_TheNoteNamesEverythingThatIsGone()
    {
        var counter = Manager().TokenCounter;
        var whole = Paths(1, 550);

        var once = NewestRoundFitter.Fit(OneRound(whole), 4_000, counter.CountTokens, null);
        var twice = Results(NewestRoundFitter.Fit(once, 1_000, counter.CountTokens, null))[0];

        var note = Assert.Single(System.Text.RegularExpressions.Regex.Matches(twice, "\\n\\[([\\d,]+) characters left out[^\\]]*\\]\\n"));
        var gone = int.Parse(note.Groups[1].Value.Replace(",", ""), CultureInfo.InvariantCulture);
        Assert.Equal(whole.Length, twice.Length - note.Length + gone);
    }

    [Fact]
    public async Task BesideALargePrompt_WhatIsReadBackIsNotShortenedAgain()
    {
        var manager = Manager();
        var tool = CompactedResultTool.Create(manager);
        var options = new ChatOptions { Tools = [tool] };
        var messages = OneRound(Paths(1, 550));
        messages[0] = new(ChatRole.System, string.Join(' ', Enumerable.Repeat("word", 8_000)));
        await Send(manager, messages, options);
        var read = (await tool.InvokeAsync(new AIFunctionArguments { ["id"] = "c0", ["offset"] = 3_000 }, TestContext.Current.CancellationToken))!.ToString()!;
        messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("again", tool.Name)]));
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("again", read)]));

        Assert.Equal(read, Results(await Send(manager, messages, options))[^1]);
    }

    [Fact]
    public async Task AnImageInTheRound_Stays()
    {
        var messages = OneRound(Paths(1, 550), "x");
        var image = new DataContent(new byte[64], "image/png");
        messages[^1].Contents.OfType<FunctionResultContent>().Last().Result = new List<AIContent> { image };

        var sent = await Send(Manager(), messages);

        var kept = sent[^1].Contents.OfType<FunctionResultContent>().Last().Result;
        Assert.Same(image, Assert.Single(Assert.IsAssignableFrom<IEnumerable<AIContent>>(kept)));
    }

    [Theory]
    [InlineData(new[] { 10, 10, 10 }, 30, int.MaxValue)]
    [InlineData(new[] { 100, 10, 100 }, 110, 50)]
    [InlineData(new[] { 100, 100 }, -5, 0)]
    public void EqualShare_LeavesSmallResultsWhole(int[] sizes, int budget, int expected)
        => Assert.Equal(expected, NewestRoundFitter.EqualShare(sizes, budget));

    private sealed class Model : IChatClient
    {
        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public Exception? RefuseOnce { get; set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests.Add([.. messages]);
            if (RefuseOnce is { } refusal)
            {
                RefuseOnce = null;
                throw refusal;
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
