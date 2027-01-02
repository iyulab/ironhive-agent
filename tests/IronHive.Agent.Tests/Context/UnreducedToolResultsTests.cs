using IronHive.Agent.Context;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Tests.Context;

/// <summary>
/// A loaded skill is instructions: a model that has lost its middle does not know which step is missing, so its text stays whole
/// where an observation of the same length is cut or masked.
/// </summary>
public class UnreducedToolResultsTests
{
    private static string Lines(string of) => string.Join('\n', Enumerable.Range(1, 200).Select(i => $"{of} line {i}"));

    private static ContextManager Manager(CompactionConfig config, int window = 16_384)
    {
        config.MaxContextTokens = window;
        return ContextManager.ForModel("unlisted-model", config);
    }

    private static CompactionConfig SmallWindow() => new() { MaxToolResultChars = 1_000, ObservationMaskingProtectedTokens = 500 };

    private static List<ChatMessage> Rounds(params (string Tool, string Result)[] rounds)
    {
        var history = new List<ChatMessage> { new(ChatRole.User, "Do it.") };
        for (var i = 0; i < rounds.Length; i++)
        {
            history.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"c{i}", rounds[i].Tool)]));
            history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{i}", rounds[i].Result)]));
        }

        return history;
    }

    private static List<string> Results(IReadOnlyList<ChatMessage> messages) =>
        [.. messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result!.ToString()!)];

    [Fact]
    public void ALoadedSkill_StaysWhole_WhereAFileIsCutAndMasked()
    {
        var skill = Lines("skill");
        var history = Rounds(("load_skill", skill), ("ReadFile", Lines("first")), ("ReadFile", Lines("second")));

        var results = Results(Manager(SmallWindow()).ReduceToolResults(history));

        Assert.Equal(skill, results[0]);
        Assert.StartsWith("[Masked:", results[1], StringComparison.Ordinal);
        Assert.DoesNotContain("second line 100", results[2], StringComparison.Ordinal);
    }

    [Fact]
    public void TheListIsConfigurable_AndAnEmptyOneReducesASkillLikeAnyResult()
    {
        var config = SmallWindow();
        config.UnreducedToolResults = [];
        var history = Rounds(("load_skill", Lines("skill")), ("get_policy", Lines("policy")));
        Assert.DoesNotContain("skill line 100", Results(Manager(config).ReduceToolResults(history))[0], StringComparison.Ordinal);

        config.UnreducedToolResults = ["GET_POLICY"];
        Assert.Equal(Lines("policy"), Results(Manager(config).ReduceToolResults(history))[1]);
    }

    [Fact]
    public void WhenTheyDoNotAllFit_TheNewestStayWhole()
    {
        var config = SmallWindow();
        var one = new ContextTokenCounter("unlisted-model", 16_384).CountTokens(Lines("old"));
        config.UnreducedToolResultTokens = one * 3 / 2;
        var history = Rounds(("load_skill", Lines("old")), ("load_skill", Lines("new")));

        var results = Results(Manager(config).ReduceToolResults(history));

        Assert.DoesNotContain("old line 100", results[0], StringComparison.Ordinal);
        Assert.Equal(Lines("new"), results[1]);
    }

    [Fact]
    public void ACallIdUsedAgain_NamesTheCallBeforeTheResult()
    {
        var history = Rounds(("load_skill", Lines("skill")));
        history.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c0", "ReadFile")]));
        history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c0", Lines("file"))]));

        var results = Results(Manager(SmallWindow()).ReduceToolResults(history));

        Assert.Equal(Lines("skill"), results[0]);
        Assert.DoesNotContain("file line 100", results[1], StringComparison.Ordinal);
    }

    [Fact]
    public void WhenNothingIsReduced_TheHistoryItselfComesBack()
    {
        var history = Rounds(("load_skill", Lines("skill")), ("ReadFile", "short"));

        Assert.Same(history, Manager(SmallWindow()).ReduceToolResults(history));
    }

    [Fact]
    public async Task MakingRoomInsideATurn_MasksFilesAndNotTheSkill()
    {
        var skill = Lines("skill");
        var rounds = Rounds([("load_skill", skill), .. Enumerable.Range(0, 7).Select(i => ("ReadFile", Lines($"file {i}")))]);
        var manager = Manager(new CompactionConfig(), window: 10_000);
        Assert.Equal(8, Results(manager.ReduceToolResults(rounds)).Count(r => !r.StartsWith("[Masked:", StringComparison.Ordinal)));

        var room = await manager.MakeRoomAsync(rounds, 0, null, TestContext.Current.CancellationToken);

        Assert.NotNull(room);
        var results = Results(room.Value.Messages);
        Assert.Equal(skill, results[0]);
        Assert.StartsWith("[Masked:", results[1], StringComparison.Ordinal);
    }
}
