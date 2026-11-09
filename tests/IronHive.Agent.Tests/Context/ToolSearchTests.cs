using System.Text.Json;
using AwesomeAssertions;
using IronHive.Agent.Context;
using IronHive.Agent.Invocation;
using IronHive.Agent.Loop;
using IronHive.Agent.Mode;
using IronHive.Agent.Permissions;
using IronHive.Agent.Providers;
using IronHive.Agent.Tests.Mocks;
using IndexThinking.Agents;
using NSubstitute;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Tests.Context;

/// <summary>
/// <see cref="ToolSearchOptions"/>: a model that cannot find a tool among the ones retrieval sent can ask the catalog for it
/// inside the turn - observed through a real agent loop, a real function-invoking client and a tool invocation pipeline, over a
/// scripted model that records the tool names of every request it is sent.
/// </summary>
public class ToolSearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Probe
    {
        public List<string> Calls { get; } = [];

        public string Run(string command)
        {
            Calls.Add("run " + command);
            return "ran " + command;
        }

        public string Deploy(string target)
        {
            Calls.Add("deploy " + target);
            return "deployed " + target;
        }

        public string Send(string to)
        {
            Calls.Add("send " + to);
            return "sent to " + to;
        }

        public string Write(string path)
        {
            Calls.Add("write " + path);
            return "wrote " + path;
        }
    }

    /// <summary>Records the pipeline's view: every function name a call went through.</summary>
    private sealed class Spy : IToolInvocationMiddleware
    {
        public List<string> Names { get; } = [];

        public ValueTask<object?> InvokeAsync(FunctionInvocationContext context, ToolInvocationNext next, CancellationToken cancellationToken)
        {
            Names.Add(context.Function.Name);
            return next(context, cancellationToken);
        }
    }

    /// <summary>Beneath the function-invoking client: records a snapshot of the tools each request offers (the options object is shared and mutated).</summary>
    private sealed class OfferedRecorder(IChatClient inner) : DelegatingChatClient(inner)
    {
        /// <summary>The tool names of each request, sorted.</summary>
        public List<string[]> Requests { get; } = [];

        /// <summary>The tool names of each request in the order the loop sent them.</summary>
        public List<string[]> Ordered { get; } = [];

        /// <summary>The tools of each request as the wire sees them: name, description and schema, in order.</summary>
        public List<string> Serialized { get; } = [];

        public List<Dictionary<string, string?>> Descriptions { get; } = [];

        private void Record(ChatOptions? options)
        {
            var tools = options?.Tools ?? [];
            Requests.Add([.. tools.Select(t => t.Name).Order(StringComparer.Ordinal)]);
            Ordered.Add([.. tools.Select(t => t.Name)]);
            Serialized.Add(JsonSerializer.Serialize(tools.Select(t => new { t.Name, t.Description, Schema = (t as AIFunctionDeclaration)?.JsonSchema.GetRawText() })));
            Descriptions.Add(tools.ToDictionary(t => t.Name, t => (string?)t.Description));
        }

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Record(options);
            return base.GetResponseAsync(messages, options, cancellationToken);
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Record(options);
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }
    }

    private static readonly string[] Pinned = ["ReadFile"];

    private static List<AITool> Catalog(Probe probe) =>
    [
        AIFunctionFactory.Create(() => "text", "ReadFile", "Read a file's text."),
        AIFunctionFactory.Create(probe.Write, "WriteFile", "Write text to a file."),
        AIFunctionFactory.Create(probe.Run, "ExecuteCommand", "Run a shell command in the working directory.\nSecond line that is not returned."),
        AIFunctionFactory.Create(() => "ok", "StartMonitor", "Start the capture monitor."),
        AIFunctionFactory.Create(probe.Deploy, "DeployRelease", "Deploy a release to production."),
        AIFunctionFactory.Create(probe.Send, "message.send", "Send a message to someone."),
    ];

    private static ToolRetrievalOptions Retrieval(ToolSearchOptions? search = null, int sticky = 0) => new()
    {
        MaxTools = 2,
        MinRelevanceScore = 0.3f,
        AlwaysInclude = Pinned,
        StickyToolLimit = sticky,
        ToolSearch = search,
    };

    private sealed class Rig
    {
        public required AgentLoop Loop { get; init; }

        public required MockChatClient Model { get; init; }

        public required OfferedRecorder Offered { get; init; }

        public required Spy Spy { get; init; }

        public required Probe Probe { get; init; }
    }

    private static Rig Build(
        ToolRetrievalOptions retrieval,
        bool alias = false,
        Probe? probe = null,
        ToolSchemaCompressionLevel compression = ToolSchemaCompressionLevel.None,
        List<AITool>? catalog = null,
        IToolRetriever? retriever = null,
        bool concurrent = false,
        bool turnLimits = false,
        bool functionInvocation = true,
        params IToolInvocationMiddleware[] steps)
    {
        probe ??= new Probe();
        var spy = new Spy();
        var model = new MockChatClient();
        var builder = new ChatClientBuilder(model);
        if (functionInvocation)
        {
            builder = builder.UseToolInvocationPipeline(
                new ToolInvocationPipeline([spy, .. steps]),
                client => client.AllowConcurrentInvocation = concurrent);
            if (turnLimits)
            {
                builder = builder.UseTurnLimits();
            }
        }

        if (alias)
        {
            builder = builder.UseToolNameAlias();
        }

        OfferedRecorder? recorder = null;
        builder = builder.Use(inner => recorder = new OfferedRecorder(inner));
        var client = builder.Build();
        var loop = new AgentLoop(
            client,
            new AgentOptions { Tools = catalog ?? Catalog(probe), ToolRetrievalOptions = retrieval, ToolSchemaCompression = compression },
            toolRetriever: retriever ?? new KeywordToolRetriever());
        return new Rig { Loop = loop, Model = model, Offered = recorder!, Spy = spy, Probe = probe };
    }

    // «run git pull» in Korean: nothing in the catalog shares a word with it, so retrieval sends the pin only.
    private const string MissedRequest = "git pull 실행해줘";

    private static string ResultOf(Rig rig, int request) =>
        rig.Model.ReceivedMessages[request].SelectMany(m => m.Contents).OfType<FunctionResultContent>().First().Result!.ToString()!;

    [Fact]
    public async Task AMissedTool_IsFoundByTheModel_JoinsTheTurn_AndRunsThroughThePipeline()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()));
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command\"}")
            .EnqueueToolCallResponse("ExecuteCommand", "{\"command\": \"git pull\"}")
            .EnqueueResponse("Pulled.");

        var response = await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        rig.Offered.Requests[0].Should().Equal("ReadFile", "search_tools");
        rig.Offered.Requests[1].Should().Equal("ExecuteCommand", "ReadFile", "search_tools");
        rig.Offered.Requests[2].Should().Contain("ExecuteCommand");
        rig.Probe.Calls.Should().Equal("run git pull");
        rig.Spy.Names.Should().Equal("search_tools", "ExecuteCommand");
        response.Content.Should().Contain("Pulled.");
        ResultOf(rig, 1).Should().Contain("ExecuteCommand: Run a shell command in the working directory.").And.NotContain("Second line");
    }

    [Fact]
    public async Task AMissedTool_IsFoundAndRun_WhenStreamingToo()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()));
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command\"}")
            .EnqueueToolCallResponse("ExecuteCommand", "{\"command\": \"git pull\"}")
            .EnqueueResponse("Pulled.");

        var text = new System.Text.StringBuilder();
        await foreach (var chunk in rig.Loop.RunStreamingAsync(MissedRequest, cancellationToken: Ct))
        {
            text.Append(chunk.TextDelta);
        }

        rig.Offered.Requests[1].Should().Contain("ExecuteCommand");
        rig.Probe.Calls.Should().Equal("run git pull");
        text.ToString().Should().Contain("Pulled.");
    }

    [Fact]
    public async Task AWithheldTool_IsNeverOfferedOrCallable_AndIsNamedWithTheAppsReason()
    {
        var availability = new ByName(("DeployRelease", ToolAvailability.Withheld("deploys are off on this platform")));
        var rig = Build(Retrieval(new ToolSearchOptions { Availability = availability }));
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"deploy a release to production\"}")
            .EnqueueToolCallResponse("DeployRelease", "{\"target\": \"prod\"}")
            .EnqueueResponse("Could not deploy.");

        await rig.Loop.RunAsync("ship it", cancellationToken: Ct);

        ResultOf(rig, 1).Should().Contain("DeployRelease: exists, not permitted here: deploys are off on this platform");
        rig.Offered.Requests.SelectMany(r => r).Should().NotContain("DeployRelease", "a withheld tool is never advertised");
        rig.Probe.Calls.Should().BeEmpty("calling it anyway is refused like any tool the request never offered");
        var refusal = rig.Model.ReceivedMessages[2].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last().Result!.ToString();
        refusal.Should().Contain("not found");
    }

    [Fact]
    public async Task AWithheldTool_IsNotAdvertised_EvenWhenItIsPinnedOrTheUsersSentenceNamesIt()
    {
        var availability = new ByName(("DeployRelease", ToolAvailability.Withheld("deploys are off")));
        var retrieval = Retrieval(new ToolSearchOptions { Availability = availability }) with { AlwaysInclude = ["ReadFile", "DeployRelease"] };
        var rig = Build(retrieval);
        rig.Model.EnqueueResponse("ok");

        await rig.Loop.RunAsync("DeployRelease: deploy a release to production", cancellationToken: Ct);

        rig.Offered.Requests[0].Should().NotContain("DeployRelease", "the gate filters the catalog before retrieval, so a pin or a named tool cannot bring it back");
        rig.Offered.Requests[0].Should().Contain("search_tools");
    }

    [Fact]
    public async Task AWithheldTool_IsNotCarried_WhenItWasSentEarlierWithStickySelection()
    {
        var withheldNow = false;
        var availability = new Switch(() => withheldNow, "DeployRelease");
        var rig = Build(Retrieval(new ToolSearchOptions { Availability = availability }, sticky: 10));
        rig.Model.EnqueueResponse("first").EnqueueResponse("second");

        await rig.Loop.RunAsync("deploy a release to production", cancellationToken: Ct);
        rig.Offered.Requests[0].Should().Contain("DeployRelease");
        withheldNow = true;
        await rig.Loop.RunAsync("deploy a release to production again", cancellationToken: Ct);

        rig.Offered.Requests[1].Should().NotContain("DeployRelease", "a tool withheld since is dropped from the carried set too");
    }

    private sealed class ByName(params (string Name, ToolAvailability Verdict)[] verdicts) : IToolAvailability
    {
        public ToolAvailability Check(AITool tool) =>
            verdicts.Where(v => v.Name == tool.Name).Select(v => v.Verdict).DefaultIfEmpty(ToolAvailability.Available).First();
    }

    private sealed class Switch(Func<bool> withheld, string name) : IToolAvailability
    {
        public ToolAvailability Check(AITool tool) => tool.Name == name && withheld() ? ToolAvailability.Withheld("off") : ToolAvailability.Available;
    }

    [Fact]
    public async Task TheBestMatch_IsReturned_NotTheAlphabeticallyFirst()
    {
        // Two withheld tools used to widen the search's own budget (MaxResults + withheld) and the surplus was cut by name.
        List<AITool> catalog =
        [
            AIFunctionFactory.Create(() => "x", "AaaFirst", "Something else entirely."),
            AIFunctionFactory.Create(() => "x", "BbbSecond", "Another unrelated thing."),
            AIFunctionFactory.Create(() => "x", "ZzzRunCommand", "Run a shell command in the working directory."),
            AIFunctionFactory.Create(() => "x", "HeldOne", "Held back one."),
            AIFunctionFactory.Create(() => "x", "HeldTwo", "Held back two."),
        ];
        var availability = new ByName(("HeldOne", ToolAvailability.Withheld("held")), ("HeldTwo", ToolAvailability.Withheld("held")));
        var rig = Build(
            new ToolRetrievalOptions { MaxTools = 1, MinRelevanceScore = 0.9f, ToolSearch = new ToolSearchOptions { MaxResults = 1, MinRelevanceScore = 0f, Availability = availability } },
            catalog: catalog);
        rig.Model.EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command\"}").EnqueueResponse("ok");

        await rig.Loop.RunAsync("zzz", cancellationToken: Ct);

        rig.Offered.Requests[1].Except(["search_tools"]).Should().Equal("ZzzRunCommand");
        ResultOf(rig, 1).Should().StartWith("These tools are now available").And.Contain("ZzzRunCommand");
    }

    [Fact]
    public async Task WithTheOptionOff_TheRequestIsExactlyTheRetrievalsSelection_InTheSameOrderAndOnTheWire()
    {
        var probe = new Probe();
        // No ToolSearch given at all: the default must be off.
        var plain = new ToolRetrievalOptions { MaxTools = 2, MinRelevanceScore = 0.3f, AlwaysInclude = Pinned };
        plain.ToolSearch.Should().BeNull();
        var off = Build(plain, probe: probe);
        off.Model.EnqueueResponse("ok");
        var control = await new KeywordToolRetriever().RetrieveAsync(MissedRequest, Catalog(probe), plain, Ct);

        await off.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        off.Offered.Ordered.Should().ContainSingle().Which.Should().Equal(control.SelectedTools.Select(t => t.Name), "the loop sends the retrieval's order, not a sorted one");
        off.Offered.Serialized.Single().Should().Be(JsonSerializer.Serialize(control.SelectedTools.Select(t => new { t.Name, t.Description, Schema = (t as AIFunctionDeclaration)?.JsonSchema.GetRawText() })));
        off.Offered.Requests[0].Should().NotContain("search_tools");
    }

    [Fact]
    public async Task NothingIsOffered_WhenTheRequestAlreadyHoldsTheWholeCatalog()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()) with { MaxTools = 50, MinRelevanceScore = 0f });
        rig.Model.EnqueueResponse("ok");

        await rig.Loop.RunAsync("read write run monitor deploy send", cancellationToken: Ct);

        rig.Offered.Requests[0].Should().NotContain("search_tools", "there is nothing left to search for");
    }

    [Fact]
    public async Task TheSearchTool_IsNotOffered_WhenNoFunctionInvokingClientCanRunWhatItAdds()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()), functionInvocation: false);
        rig.Model.EnqueueResponse("ok");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        rig.Offered.Requests[0].Should().Equal("ReadFile");
    }

    [Fact]
    public async Task TheWidenedToolTheModelCalled_IsCarriedIntoTheNextRequest_WhenStickyHasRoom_AndTheOnesItDidNotCallAreNot()
    {
        var rig = Build(Retrieval(new ToolSearchOptions { MinRelevanceScore = 0f }, sticky: 10));
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command\"}")
            .EnqueueToolCallResponse("ExecuteCommand", "{\"command\": \"git pull\"}")
            .EnqueueResponse("Found it.")
            .EnqueueResponse("Next.");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);
        rig.Offered.Requests[1].Except(["ReadFile", "search_tools"]).Should().HaveCountGreaterThan(1, "the search returned several tools");
        await rig.Loop.RunAsync("zzz qqq", cancellationToken: Ct);

        rig.Offered.Requests[^1].Should().Contain("ExecuteCommand", "the next request carries what the model called");
        rig.Offered.Requests[^1].Except(["ReadFile", "search_tools", "ExecuteCommand"]).Should().BeEmpty("what the search merely returned is not carried");
    }

    [Fact]
    public async Task TheCarry_TakesWhatFits_InsteadOfAllOrNothing()
    {
        var rig = Build(Retrieval(new ToolSearchOptions { MinRelevanceScore = 0f }, sticky: 2));
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command, start the monitor\"}")
            .EnqueueToolCallsResponse(("ExecuteCommand", "{\"command\": \"git pull\"}"), ("StartMonitor", "{}"))
            .EnqueueResponse("Found it.")
            .EnqueueResponse("Next.");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);
        await rig.Loop.RunAsync("zzz qqq", cancellationToken: Ct);

        var carried = rig.Offered.Requests[^1].Except(["search_tools"]).ToList();
        carried.Should().Contain("ReadFile").And.HaveCount(2, "the limit is 2: the pin plus one of the two called tools");
    }

    [Fact]
    public async Task TheWidenedSet_BelongsToTheTurn_AndSurvivesAContinuation_ButNotANewUserMessage()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()));
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command\"}")
            .EnqueueResponse("Found it.")
            .EnqueueResponse("Continued.")
            .EnqueueResponse("New turn.");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);
        // A turn that ended on a tool the host runs: its result is appended and the turn continues.
        var history = rig.Loop.History.ToList();
        history.RemoveAt(history.Count - 1);
        history.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("host-1", "HostTool", new Dictionary<string, object?>())]));
        history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("host-1", "done")]));
        rig.Loop.InitializeHistory(history);
        await rig.Loop.ContinueAsync(Ct);
        await rig.Loop.RunAsync("zzz qqq", cancellationToken: Ct);

        rig.Offered.Requests[2].Should().Contain("ExecuteCommand", "a continuation of the same turn still offers what its searches added");
        rig.Offered.Requests[3].Should().NotContain("ExecuteCommand", "a new user message starts a new turn");
    }

    [Fact]
    public async Task AWidenedToolWhoseNameNeedsAnAlias_StillWorks_UnderItsRealName_AndTheResultNamesItByItsAlias()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()), alias: true);
        var alias = ToolNameAliasChatClient.AliasFor("message.send");
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"send a message to someone\"}")
            .EnqueueToolCallResponse(alias, "{\"to\": \"ann\"}")
            .EnqueueResponse("Sent.");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        rig.Offered.Requests[1].Should().Contain(alias).And.NotContain("message.send");
        rig.Probe.Calls.Should().Equal("send ann");
        rig.Spy.Names.Should().Equal("search_tools", "message.send");
        ResultOf(rig, 1).Should().Contain("- " + alias + ":").And.NotContain("message.send");
    }

    [Fact]
    public async Task ANameNeverOfferedNorFound_IsStillRefusedAsNotFound_AndGoesThroughThePipeline()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()));
        rig.Model.EnqueueToolCallResponse("invented_tool", "{}").EnqueueResponse("Gave up.");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        rig.Model.ReceivedMessages[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result!.ToString().Should().Contain("not found");
        rig.Spy.Names.Should().Equal("invented_tool");
    }

    [Fact]
    public async Task MaxResults_BoundsOneSearch_AndMaxToolsPerTurn_BoundsTheTurn()
    {
        var rig = Build(Retrieval(new ToolSearchOptions { MaxResults = 1, MaxToolsPerTurn = 1, MinRelevanceScore = 0f }));
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"file command monitor deploy\"}")
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"message\"}")
            .EnqueueResponse("Done.");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        rig.Offered.Requests[1].Except(["ReadFile", "search_tools"]).Should().HaveCount(1, "one search adds at most MaxResults tools");
        rig.Model.ReceivedMessages[2].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last().Result!.ToString()
            .Should().Contain("No more tools can be added in this turn (limit 1)");
    }

    [Fact]
    public async Task ASearch_FindsATool_ThatOnlyItsDescriptionNames_EvenWhenKeywordScoringGivesItAFractionOfTheFloor()
    {
        // "capture" is one of the four words of StartMonitor's description and no word of its name: the keyword retriever
        // scores it 1/4 of the description weight (0.0625). A search that dropped it for a fixed floor would answer "no
        // tool matches" while the right tool is the only one that scored.
        var rig = Build(Retrieval(new ToolSearchOptions()));
        rig.Model.EnqueueToolCallResponse("search_tools", "{\"query\": \"capture\"}").EnqueueResponse("Found it.");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        ResultOf(rig, 1).Should().Contain("StartMonitor").And.NotContain("No other tool matches");
        rig.Offered.Requests[1].Should().Contain("StartMonitor");
    }

    [Fact]
    public async Task ASearchWithNothingToFind_SaysSo_AndAddsNothing()
    {
        var rig = Build(Retrieval(new ToolSearchOptions { MinRelevanceScore = 0.9f }));
        rig.Model.EnqueueToolCallResponse("search_tools", "{\"query\": \"qqq\"}").EnqueueResponse("Cannot.");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        ResultOf(rig, 1).Should().Contain("No other tool matches");
        rig.Offered.Requests[1].Should().Equal("ReadFile", "search_tools");
    }

    [Fact]
    public async Task TheWidenedTools_GoThroughTheLoopsSchemaCompression()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()), compression: ToolSchemaCompressionLevel.Aggressive);
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command\"}")
            .EnqueueResponse("ok");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        var original = AIFunctionFactory.Create(new Probe().Run, "ExecuteCommand", "Run a shell command in the working directory.\nSecond line that is not returned.");
        var compressed = ToolSchemaCompressor.CompressTools([original], ToolSchemaCompressionLevel.Aggressive).Single();
        compressed.Description.Should().NotBe(original.Description, "the level changes this tool's description, so a skipped compression would be noticed");
        rig.Offered.Descriptions[1]["ExecuteCommand"].Should().Be(compressed.Description);
    }

    /// <summary>Makes every search overlap with the next one, so a missing guard shows as a duplicated tool.</summary>
    private sealed class SlowRetriever(IToolRetriever inner) : IToolRetriever
    {
        public async Task<ToolRetrievalResult> RetrieveAsync(string query, IList<AITool> availableTools, ToolRetrievalOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(80, cancellationToken);
            return await inner.RetrieveAsync(query, availableTools, options, cancellationToken);
        }
    }

    [Fact]
    public async Task TwoSearchesInOneParallelStep_NeverAddTheSameToolTwice()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()), retriever: new SlowRetriever(new KeywordToolRetriever()), concurrent: true);
        rig.Model
            .EnqueueToolCallsResponse(("search_tools", "{\"query\": \"run a shell command\"}"), ("search_tools", "{\"query\": \"shell command\"}"))
            .EnqueueResponse("ok");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        rig.Offered.Ordered[1].Count(n => n == "ExecuteCommand").Should().Be(1, "a duplicate name makes a provider refuse the whole request");
        rig.Offered.Ordered[1].Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task ASearchAndACallInTheSameStep_RunsOneAfterTheOther_AndTheLoopGoesOn()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()));
        rig.Model
            .EnqueueToolCallsResponse(("search_tools", "{\"query\": \"run a shell command\"}"), ("ExecuteCommand", "{\"command\": \"git pull\"}"))
            .EnqueueResponse("Done.");

        var response = await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        response.Content.Should().Contain("Done.");
        rig.Spy.Names.Should().Equal("search_tools", "ExecuteCommand");
        // The function-invoking client looks a call up when it reaches it, so the tool the search just added is found.
        rig.Probe.Calls.Should().Equal("run git pull");
    }

    [Fact]
    public async Task ACatalogToolNamedLikeTheSearchTool_IsLeftAlone_AndNoDuplicateIsAdded()
    {
        var probe = new Probe();
        var catalog = Catalog(probe);
        catalog.Add(AIFunctionFactory.Create(() => "app", "search_tools", "The app's own capability finder."));
        var rig = Build(Retrieval(new ToolSearchOptions()) with { AlwaysInclude = ["ReadFile", "search_tools"] }, probe: probe, catalog: catalog);
        rig.Model.EnqueueResponse("ok");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        rig.Offered.Ordered[0].Count(n => n == "search_tools").Should().Be(1);
        rig.Offered.Descriptions[0]["search_tools"].Should().Be("The app's own capability finder.");
    }

    [Fact]
    public async Task ACatalogToolNamedLikeTheSearchTool_KeepsItsClassification_WhenTheOptionIsOff()
    {
        var probe = new Probe();
        var catalog = Catalog(probe);
        catalog.Add(AIFunctionFactory.Create(() => "app", "search_tools", "The app's own capability finder."));
        var rig = Build(Retrieval(search: null) with { AlwaysInclude = ["ReadFile", "search_tools"] }, probe: probe, catalog: catalog);
        rig.Model.EnqueueResponse("ok");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        rig.Offered.Descriptions[0]["search_tools"].Should().Be("The app's own capability finder.");
        rig.Offered.Requests[0].Should().Equal("ReadFile", "search_tools");
    }

    [Fact]
    public void TheSearchTool_IsReadOnly_ByItsHint_AndByNameSoPlanningModeAndTheDefaultPolicyAllowIt()
    {
        var tool = new ToolSearchTool.Session(new KeywordToolRetriever(), new ToolSearchOptions(), Catalog(new Probe()), ToolSchemaCompressionLevel.None, new ToolSearchTurn()).Create();

        ToolInvocationHints.IsReadOnly(tool).Should().BeTrue("the repeat guards read the hint, not the name list");
        new PermissionEvaluator().IsReadOnlyTool(ToolSearchTool.ToolName).Should().BeTrue();
    }

    [Fact]
    public async Task AnAddedWriteTool_StillAsksTheApprover_OnEveryCall()
    {
        var approver = new RecordingApprover();
        var gate = new ApprovalGateMiddleware(new AskForWrites(), approver);
        var rig = Build(Retrieval(new ToolSearchOptions()), steps: gate);
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"write text to a file\"}")
            .EnqueueToolCallResponse("WriteFile", "{\"path\": \"a.txt\"}")
            .EnqueueResponse("Written.");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        approver.Requests.Should().ContainSingle().Which.ToolName.Should().Be("WriteFile", "widening grants no permission");
        rig.Probe.Calls.Should().Equal("write a.txt");
    }

    [Fact]
    public async Task InPlanningMode_AnAddedWriteToolIsRefused_ButTheSearchItselfIsAllowed()
    {
        var modes = Substitute.For<IModeManager>();
        modes.CurrentMode.Returns(AgentMode.Planning);
        var gate = new ApprovalGateMiddleware(new AllowAll(), approvalService: null, logger: null, modes, new ModeToolFilter(new PermissionEvaluator()));
        var rig = Build(Retrieval(new ToolSearchOptions()), steps: gate);
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command\"}")
            .EnqueueToolCallResponse("ExecuteCommand", "{\"command\": \"git pull\"}")
            .EnqueueResponse("Refused.");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);

        rig.Offered.Requests[1].Should().Contain("ExecuteCommand", "the search ran: planning mode lets the read-only search tool through");
        rig.Probe.Calls.Should().BeEmpty("a tool that is not read-only is refused in planning mode, added by a search or not");
    }

    private sealed class RecordingApprover : IHumanApprovalService
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public Task<ApprovalResult> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(ApprovalResult.Approve());
        }
    }

    private sealed class AskForWrites : IToolCallPolicy
    {
        public RiskAssessment Evaluate(string toolName, IDictionary<string, object?>? arguments) =>
            toolName == "WriteFile" ? RiskAssessment.Risky(RiskLevel.High, "writes a file", "Write a.txt?") : RiskAssessment.Safe;
    }

    private sealed class AllowAll : IToolCallPolicy
    {
        public RiskAssessment Evaluate(string toolName, IDictionary<string, object?>? arguments) => RiskAssessment.Safe;
    }

    [Fact]
    public async Task ATurnOptionThatReplacesTheTools_DropsTheSearchTool()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()));
        rig.Model.EnqueueResponse("ok");
        var only = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "OnlyThis", "The one tool of this turn.")] };

        await rig.Loop.RunAsync(MissedRequest, only, Ct);

        rig.Offered.Requests[0].Should().Equal("OnlyThis");
    }

    [Fact]
    public async Task ARequiredToolMode_StillLetsTheSearchWidenTheTurn()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()));
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command\"}")
            .EnqueueToolCallResponse("ExecuteCommand", "{\"command\": \"git pull\"}")
            .EnqueueResponse("Pulled.");

        await rig.Loop.RunAsync(MissedRequest, new ChatOptions { ToolMode = ChatToolMode.RequireAny }, Ct);

        rig.Offered.Requests[1].Should().Contain("ExecuteCommand");
        rig.Probe.Calls.Should().Equal("run git pull");
    }

    [Fact]
    public async Task ASearchIsOneToolRound_SoAtACapOfOneTheNextRequestOffersNoTools()
    {
        var rig = Build(Retrieval(new ToolSearchOptions()), turnLimits: true);
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command\"}")
            .EnqueueResponse("Out of rounds.");

        await rig.Loop.RunAsync(MissedRequest, new ChatOptions().WithMaxIterations(1), Ct);

        rig.Offered.Requests[1].Should().BeEmpty("the capped round answers without tools: the search used the only round");
    }

    /// <summary>A bag-of-words embedder that counts what it is asked to embed as documents.</summary>
    private sealed class CountingEmbedder : IEmbeddingProvider
    {
        public List<string> Embedded { get; } = [];

        public string ProviderName => "counting";

        public bool IsAvailable => true;

        public int Dimensions => 64;

        public ValueTask<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default) => new(Vector(text));

        public ValueTask<float[][]> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
        {
            lock (Embedded)
            {
                Embedded.AddRange(texts);
            }

            return new(texts.Select(Vector).ToArray());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static float[] Vector(string text)
        {
            var v = new float[64];
            foreach (var token in text.Split([' ', '_', '-', '.', ',', ':', ';', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                v[Math.Abs(token.ToLowerInvariant().Aggregate(17, (h, c) => (h * 31) + c)) % 64] += 1f;
            }

            var norm = MathF.Sqrt(v.Sum(x => x * x));
            return norm == 0 ? v : [.. v.Select(x => x / norm)];
        }
    }

    [Fact]
    public async Task ASearch_DoesNotReEmbedTheCatalog_NorChangeWhatTheNextRequestSees_WithTheEmbeddingRetriever()
    {
        var embedder = new CountingEmbedder();
        var probe = new Probe();
        var retrieval = new ToolRetrievalOptions { MaxTools = 2, MinRelevanceScore = 0.9f, AlwaysInclude = Pinned, ToolSearch = new ToolSearchOptions { MinRelevanceScore = 0.55f } };
        var rig = Build(retrieval, probe: probe, retriever: new EmbeddingToolRetriever(embedder));
        rig.Model
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command\"}")
            .EnqueueToolCallResponse("ExecuteCommand", "{\"command\": \"git pull\"}")
            .EnqueueResponse("Pulled.")
            .EnqueueResponse("Next.");

        await rig.Loop.RunAsync(MissedRequest, cancellationToken: Ct);
        var embeddedAfterTheTurn = embedder.Embedded.Count;
        await rig.Loop.RunAsync("another question", cancellationToken: Ct);

        probe.Calls.Should().Equal("run git pull");
        embeddedAfterTheTurn.Should().Be(Catalog(probe).Count, "each catalog tool is embedded once - the search over the tools not sent embeds nothing again");
        embedder.Embedded.Should().HaveCount(embeddedAfterTheTurn, "the next request over the whole catalog finds every tool still indexed");
    }

    [Fact]
    public async Task TheThinkingLoop_OffersTheSearchToolToo_AndTheModelCanSearchAndCall()
    {
        var probe = new Probe();
        var mock = new MockChatClient()
            .EnqueueToolCallResponse("search_tools", "{\"query\": \"run a shell command\"}")
            .EnqueueToolCallResponse("ExecuteCommand", "{\"command\": \"git pull\"}")
            .EnqueueResponse("Pulled.");
        OfferedRecorder? recorder = null;
        var client = new ChatClientBuilder(mock)
            .UseToolInvocationPipeline(new ToolInvocationPipeline([]))
            .Use(inner => recorder = new OfferedRecorder(inner))
            .Build();
        var turnManager = Substitute.For<IThinkingTurnManager>();
        turnManager.ProcessTurnAsync(Arg.Any<ThinkingContext>(), Arg.Any<Func<IList<ChatMessage>, CancellationToken, Task<ChatResponse>>>())
            .Returns(async call =>
            {
                var send = call.Arg<Func<IList<ChatMessage>, CancellationToken, Task<ChatResponse>>>();
                var response = await send([new ChatMessage(ChatRole.User, "q")], Ct);
                return TurnResult.Success(response, TurnMetrics.Empty, null);
            });
        await using var loop = new ThinkingAgentLoop(
            client,
            turnManager,
            new AgentOptions { Tools = Catalog(probe), ToolRetrievalOptions = Retrieval(new ToolSearchOptions()) },
            toolRetriever: new KeywordToolRetriever());

        await loop.RunAsync(MissedRequest, Ct);

        recorder!.Requests[0].Should().Equal("ReadFile", "search_tools");
        recorder.Requests[1].Should().Contain("ExecuteCommand");
        probe.Calls.Should().Equal("run git pull");
    }

    [Fact]
    public void TheOptions_RejectValuesThatCouldNeverWork()
    {
        var zero = () => new ToolSearchOptions { MaxResults = 0 };
        var negative = () => new ToolSearchOptions { MaxToolsPerTurn = -1 };
        var floor = () => new ToolSearchOptions { MinRelevanceScore = 1.5f };

        zero.Should().Throw<ArgumentOutOfRangeException>();
        negative.Should().Throw<ArgumentOutOfRangeException>();
        floor.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void ADefaultAvailability_IsAvailable_AndAReasonIsOneShortLine()
    {
        default(ToolAvailability).IsAvailable.Should().BeTrue();
        ToolAvailability.Available.Reason.Should().BeNull();
        var withheld = ToolAvailability.Withheld("no deploys\r\nfrom here\n" + new string('x', 400));
        withheld.IsAvailable.Should().BeFalse();
        withheld.Reason.Should().NotContain("\n").And.StartWith("no deploys from here ");
        withheld.Reason!.Length.Should().BeLessThanOrEqualTo(200);
        ToolAvailability.Withheld("  ").Reason.Should().Be("not permitted");
    }
}
