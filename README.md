# IronHive.Agent

Reusable agent engine for AI-powered CLI tools. Provides the core agent loop, context management, mode system, MCP plugin integration, and built-in tools.

## Features

- **Agent Loop**: Single-threaded master loop with streaming support; `RunAsync`/`RunStreamingAsync` accept an optional per-turn `ChatOptions` override (merged onto the loop's configured defaults) for callers that need to adjust temperature, tools, or reasoning flags on a single turn; a turn can also start from a `ChatMessage` (`RunAsync(message)` / `RunStreamingAsync(message)` — text plus an image, a page, an audio clip as `DataContent`/`UriContent`; a user message with at least one part); `ContinueAsync`/`ContinueStreamingAsync` continue from the current history without a new user message — the second half of a host-executed tool round trip (see [Tools the host runs](#tools-the-host-runs)). Every turn says why it ended — `AgentResponse.StopReason` / `TurnRecord.StopReason` (`Completed` · `OutputLimit` · `ContentFilter` · `ToolTerminated` · `AwaitingHostTools` · `StepLimit` · `WrappedUp`); `AgentOptions.WrapUpAtStepLimit` (`new StepLimitWrapUp { ToolNames = ["replace"] }`, opt-in, `AgentLoop`) closes a turn that reached the function-invocation iteration cap with one more request instead of ending it there — a call the model still made at the cap to one of the named tools runs (through the client's tool pipeline, permission rules included), any other is answered with a notice, a closing instruction is added, and the request offers only the named tools, so an agent whose work only counts once a final tool runs keeps it (`StopReason = WrappedUp`); `AgentOptions.MaxTurnDuration` caps one turn's wall-clock time (past it the turn throws `TimeoutException`); `AgentOptions.Reasoning` sets how much the model reasons on every call (`new ReasoningOptions { Effort = ReasoningEffort.Low }` — the OpenAI-compatible provider sends `reasoning_effort`, a thinking-token budget and the chat-template thinking switches; how strictly a server holds a level is up to the server, and `ReasoningEffort.None` is the one servers enforce; a per-turn `ChatOptions.Reasoning` replaces it; unset sends nothing, so a reasoning model may think for tens of thousands of tokens per call); `AgentOptions.Suggestions` (`new SuggestionOptions { Mode = SuggestionMode.Always }` from `IronHive.Abstractions.Messages`) asks the model to end its answer with follow-up suggestions — the same instruction and `<suggestion>` block format as `MessageRequest.Suggestions` on the IronHive message loop — takes the blocks out of the text (streamed or not, and out of the history) and returns them as `AgentResponse.Suggestions` / `TurnRecord.Suggestions` (on a stream, the closing chunk's `Turn`)
- **Context Management**: Auto-compaction (by default token-based: the most recent 40k tokens are kept and compaction runs once at least 20k can be pruned; `UseTokenBasedCompaction = false` switches to a 92% threshold). Older messages are summarized (one summary, extended on each compaction, from the messages' text and their tool calls and results), except user messages and the calls and results of `ProtectedToolOutputs` (default: the built-in file-reading tools); a tool call and its results are always kept or summarized together, goal reminders; observation masking of old tool results. Compaction reduces what is sent, never the loop's `History`, which keeps every message as it happened — per user turn, and with `CompactionConfig.ObservationMaskingProtectedTokens` by a size budget inside one turn (add `.UseToolRoundContext(contextManager)` after `UseFunctionInvocation()` so every round of a turn is reduced, see [Long single-message tasks](#long-single-message-tasks))
- **Mode System**: Plan/Work/HITL mode transitions with tool filtering
- **Steering a running turn**: `agentLoop.Steer(new ChatMessage(ChatRole.User, "not that site, the other one"))` gives a running turn (`RunAsync`, `RunStreamingAsync`, `ContinueAsync`, from another thread) the person's message without cancelling it. It is applied after the current round's tool calls have all finished — none is interrupted or left without a result — or after the answer being written, and the turn goes on for another round with it; a streamed turn reports it as `AgentResponseChunk.SteerApplied`, it is kept in `History` and in the turn's `Messages`, and the added rounds count against the turn's limits (`TurnLimits.WithMaxIterations`). Returns `false` when no turn is running — send it as the next turn. With `UseToolInvocationPipeline()` the round ends at the next tool boundary; with a bare `UseFunctionInvocation()` the message waits until the request ends. A turn that ends with calls waiting for the host (`AwaitingHostTools`), with its rounds spent (`StepLimit`, `WrappedUp`) or because a tool or guard ended it does not run again for the message: the next turn (`ContinueAsync` after the host's results, or `RunAsync`) starts with it; `ClearHistory()` drops it. A message the turn could not apply because it threw or was cancelled stays at the end of `History`. A tool loop running inside a tool call (a delegated agent) is not ended by the outer turn's message. `AgentLoop` only; other `IAgentLoop` implementations return `false`
- **Tool invocation pipeline**: every tool call runs through ordered `IToolInvocationMiddleware` steps and every result through `IToolResultMiddleware` steps — on a chat client, in the Ironbees adapter, and for results a host supplies before `ContinueAsync`. Turn it on with `chatClient.AsBuilder().UseToolInvocationPipeline().Build(serviceProvider)` in place of `UseFunctionInvocation()` (`AddIronHiveAgent` registers the pipeline with its default loop guards; `AddIronHiveAgentApprovalGate()` adds the permission gate; `AddToolInvocationMiddleware<T>()` / `AddToolResultMiddleware<T>()` add your own). See [Tool Invocation Pipeline](#tool-invocation-pipeline)
- **MCP Plugins**: Model Context Protocol server connections, hot reload; supports Stdio and HTTP/SSE transports; `IsHealthyAsync` for liveness checks. A server's URL-mode elicitation (`IMcpElicitationHandler`) waits for a person and ends early when the server sends `notifications/elicitation/complete`; `IMcpPluginManager.ElicitationCompleted` reports each such notification (plugin and elicitation id) for a host that holds a released call (`CallAwaitingInput`) on that question and sends it again itself (`ReissueAsync`). A tool that returns an image hands the loop text and image content, which the IChatClient bridge carries to providers whose tool results hold images; `CallToolAsync` returns them as `McpToolResult.Images`, and `ToolResultText.Of` is how the loop reads such a result as text. `McpToolResult.Delivery` says whether the server answered an error result (`Answered`), the answer never came (`NoAnswer` — what the server did is unknown) or the request was never sent (`NotSent`). A server that needs a person before a call can finish (URL-mode elicitation — `input_required` with a `requestState`, or `elicitation/create`: an approval link, a payment confirmation, a first-use OAuth connection) reaches an `IMcpElicitationHandler` the host provides (`new McpPluginManager(handler)`, or a registered `IMcpElicitationHandler` service for `AddIronHiveAgent`); the MCP client re-sends the call with the server's state once the handler returns `accept`. Without a handler no elicitation capability is advertised and such a call fails
- **Form-mode elicitation (opt-in).** A handler that returns `true` from `IMcpElicitationHandler.SupportsForms` (default `false`) makes the manager advertise form mode next to URL mode: a server can then ask for a few non-sensitive values with a flat schema (strings with `email` / `uri` / `date` / `date-time` formats, numbers, booleans, single- and multi-select enums) and the handler returns them as `ElicitResult.Content` of an `accept`, defaults included. `ElicitationFormContent.Validate(request, content)` checks an answer against the schema - a host calls it before it hands the answer over, so a typo can be fixed while the question is still open; the manager runs the same check on what a handler returns, and an `accept` that fails it reaches the server as `cancel`. A handler that does not opt in is never asked a form (a server that sends one anyway reads `decline`). Secrets are never collected in a form - a server asks for them in URL mode - and a handler should show which server is asking and let the person review the answer before it is sent.
- **`ask_user`: the model asks the person a question with choices (opt-in).** `AskUserTool.Create(handler, isPersonAvailable)` returns a tool (`ask_user`, declared read-only) for the loop's `Tools`: the model gives a short question and 1 to 8 options (`id` + `label`), `allowOther` when the person may answer in their own words, `multiple` when they may pick several. The question goes down the same bridge as an MCP server's form-mode question (`IMcpElicitationHandler`, which must say `SupportsForms`), with `AskUserTool.AskerName` (`model`) as the asker so the person is told the model is asking; the answer comes back as short JSON (`{"answer":"accepted","choice":"id"}`, an array for `multiple`, `"other"` for their own words, or `declined` / `cancelled`). The tool refuses with plain text starting `Not asked` when the arguments cannot make a question, the handler cannot show forms, or `isPersonAvailable` says nobody is there (a scheduled or background run). Tell the model not to ask for passwords, keys or tokens.
- **Agent Skills (`SKILL.md`)**: `SkillsLoader.Create(new SkillsConfig { Roots = [userSkillsDir, projectSkillsDir] })` discovers skills per the [Agent Skills specification](https://agentskills.io/specification) and validates them as `skills-ref validate` does (invalid ones are *reported* in `Diagnostics`, never thrown; the first root wins a name collision and the shadowed one is reported). `loader.Contributor` puts every name + description in the system instructions; `loader.LoadTool` (`load_skill`) returns a skill's body — or a file inside its directory, and nothing outside it — on demand. `Enabled`/`Exclude`/`Filter` narrow the set per session; `MaxMetadataCharacters` bounds the section and what does not fit is in `Dropped`/`DroppedCount` (still loadable by name). `SkillDiscovery.Discover(config)` is the same discovery as a plain call, for a UI that lists skills before a session exists. Frontmatter keys the specification does not define reject the skill by default (as `skills-ref validate` does); `UnknownFields = UnknownFieldPolicy.Accept` loads such skills and reports the keys as a warning — skill trees written for one client's extensions (e.g. `argument-hint`) need this, and it also allows what that client allows: a `name` that is missing or not the folder's, a missing `description` (the body's first line), `when_to_use` (added to the description), a list in `allowed-tools`. A name in `Enabled` that matches nothing is reported (`EnabledNotFound`), not dropped silently. DI: `services.AddAgentSkills(config)` registers the loader and its contributor; add `LoadTool` to the loop's tools yourself. Text only — `scripts/` are never executed; `allowed-tools` is parsed, not enforced
- **System instruction sections**: add to the system instructions without replacing the prompt — implement `ISystemInstructionContributor` and register it in the container (or `ContextManager.AddInstructionContributor`); needs a `ContextManager` on the loop
- **AGENTS.md**: `new AgentsMdInstructions(workingDirectory)` is a contributor that adds the [AGENTS.md](https://agents.md) files from the repository root (the directory with `.git`) down to the working directory, root first so the nearest file comes last and wins; nothing above the repository is read, and an edit applies on the next turn. `AgentsMdOptions.MaxCharacters` (default 32,000) bounds it — the farthest files are left out first. Not registered by `AddIronHiveAgent` (it needs the session's working directory): create one per session and pass it to the loop's `ContextManager`
- **Built-in Tools**: Read, Write, Edit, Delete, Move, ListDirectory, Shell, Glob, Grep, Todo — `BuiltInTools.GetAll(workingDirectory)`. `EditFile(path, oldText, newText, replaceAll)` replaces exact text (exactly one match unless `replaceAll`; the file's line endings and byte-order mark are kept), so a one-line change does not rewrite the whole file. `WriteFile` into an existing file (overwrite or `append`) keeps its encoding and line endings too. `GrepFiles(pattern, filePattern, path, literal)` searches each line with a regular expression, ignoring case; a line that holds the pattern as plain text matches too, `literal` turns the expression off, and a pattern that is no valid expression is searched for as text with a note. `ReadFile` reads a text file over 1 MB in parts of up to 50,000 characters and names the line to go on from; a binary file is refused. With `FileToolOptions { ReadsImages = () => ... }` it returns a PNG, JPEG, GIF or WebP file as an image whenever the function says that the provider and model in use take images in tool results. With `ShellToolOptions { Background = new BackgroundCommands() }` a command can be left running - see [Background commands](#background-commands). A host decides where they reach and what runs around a write with `FileToolOptions`: `BuiltInTools.GetAll(workingDirectory, new FileToolOptions { AllowedRoots = ["."], WriteInterceptor = ... })`. The working directory alone is not a boundary — `AllowedRoots` is (default: none, opt-in). `FileToolOptions.ReadRules` (default: none) decides which paths `ListDirectory`, `GlobFiles` and `GrepFiles` show and whose lines `GrepFiles` may return - usually the read rules of the permission evaluator (`ToReadRules()`, see [Permission Defaults](#permission-defaults)). A recursive `ListDirectory`, `GlobFiles` and `GrepFiles` do not enter a link to a directory below the folder they start in - they name each link the call would have gone into, as a path the model can pass to list or search it. The shell tool's commands inherit the host's environment; a host that keeps secrets there for itself (provider API keys) takes them out with `ShellToolOptions`: `BuiltInTools.GetAll(workingDirectory, fileOptions, new ShellToolOptions { RemoveEnvironmentVariables = ["OPENAI_API_KEY"] })` — `env` in a command then cannot print them into the tool result (default: none removed). A variable that holds a removed value under another name goes with it, unless `KeepEnvironmentVariables` names it. Names learned later — such as the variables the MCP plugins' `headerSources` read (`McpHeaderSources.EnvironmentVariableOf`) — go through `MoreEnvironmentVariablesToRemove`, asked before each command. A tool that fails (file not found, `oldText` not unique, a command that times out, …) throws, so the loop's guards count it as a failure and `RepeatedErrorGuardMiddleware` ends a request that keeps failing the same way; the model reads the message (`UseToolInvocationPipeline` sets `IncludeDetailedErrors = true`, and the Ironbees adapter always passes it — turn it off in `UseToolInvocationPipeline(configure: c => c.IncludeDetailedErrors = false)`; a plain `UseFunctionInvocation()` keeps Microsoft.Extensions.AI's generic message). A path outside `AllowedRoots` is a refusal and comes back as text
- **Delegation (agent as a tool)**: `DelegationTools.Create(runner, options)` turns a delegate (`IDelegateRunner`) into an `AIFunction` the model calls to hand off a sub-task; each call is an isolated run with its own context, tools and model, and only the task and the optional context the calling model passes reach it. Without Ironbees, use `AgentLoopRunner`: `DelegationTools.Create(new AgentLoopRunner("research", "Looks a question up and answers with sources.", _ => Task.FromResult<IAgentLoop>(new AgentLoop(subPipeline, new AgentOptions { ModelId = ..., SystemPrompt = ..., Tools = researchTools }))) { Model = ..., MaxToolTurns = 8 })` runs every call in a fresh `IAgentLoop` the callback builds, with the tools you give it (disposed afterwards). `MaxToolTurns` needs `UseTurnLimits()` in that loop's pipeline: once the rounds are spent the model is offered no tools and answers from what it has. Usage is recorded once: by default the delegation records the run's usage into the parent's limiter and tracker, so build the sub-loop without them; if its pipeline is bound to the parent's limiter (`UseUsageLimit(limiter)`) or it was built with the parent's limiter or tracker, set `ReportUsage = false`. With Ironbees (`IronHive.Agent.Ironbees` package), `new IronbeesAgentRunner(orchestrator, new DelegatedAgent { AgentName = "research", Model = ..., MaxToolTurns = ... })` runs an Ironbees named agent — its `agent.yaml` tools (an agent that lists `tools` gets exactly those), prompt and model, with per-delegation model, reasoning level, output cap and tool-turn limit. The same limits hold for both: `DelegationOptions` bounds nesting depth (across delegates), concurrency (shared by the tools of one `Create` call), and feeds the delegated usage — priced on the delegate's model — into the parent's `IUsageLimiter`/`IUsageTracker`; the run is inside `DelegationScope`, so its tool calls' approvals name the delegate. A run that stops at its turn limit comes back marked partial; a run that fails throws, naming the delegate and the cause, so the loop reports it to the model like any failing tool and `RepeatedErrorGuardMiddleware` ends the request when the same failure repeats. Give a delegate's loop no delegation tools unless the sub-task needs them; `MaxDepth` refuses nesting past the limit. Not registered by `AddIronHiveAgent`: create the tools where the factory or orchestrator is available and add them to the loop's `Tools`. For Ironbees agents, an `agent.yaml` needs a `model:` section (Ironbees refuses to load one without it); leave `deployment` out to run on the caller's model — a deployment is sent to the server as the model id. Not registered by `AddIronHiveAgent`: create the tools where the orchestrator is available and add them to the loop's `Tools`. To call a named agent from application code instead, use `IAgentOrchestrator.ProcessStructuredAsync(input, new ProcessOptions { AgentName = ... })`
- **Read back a masked or shortened tool result**: `CompactedResultTool.Create(contextManager)` gives the model a
  `retrieve_tool_result(id, offset?)` tool. With it registered, the context manager keeps the original of every result it
  masks or shortens, and the placeholders say «call retrieve_tool_result with id "…"» instead of asking for the same call
  again — which a tool with side effects (a write, a send) cannot repeat, and a reading tool may answer differently by
  then. A long original is returned in parts of at most `MaxToolResultChars`. Off by default: add the tool to the loop's
  `Tools` (a manager without it keeps nothing and its placeholders are unchanged). It counts as read-only (like `advisor`),
  so planning mode and approval rules allow it.
- **Advisor (consult a stronger model)**: `AdvisorTool.Create(strongerClient, new AdvisorOptions { ModelId = ..., MaxCalls = 5 })` gives the working model a no-argument tool that sends the conversation so far — its requests, tool calls and results — to a stronger model and returns that model's review. The working model decides when to consult (the default description says: before committing to an approach, when stuck, before declaring done), so the strong model is paid for only where judgment matters. Works under `FunctionInvokingChatClient` and inside Ironbees agents (`ChatClientFrameworkAdapter`); elsewhere pass `AdvisorOptions.Conversation`. The advisor is never given tools; `MaxCalls`, `UsageLimiter` and `UsageTracker` bound and account for it. Not registered by `AddIronHiveAgent`: add the tool to the loop's `Tools`
- **Deep research (`IronHive.DeepResearch` package)**: `AddDeepResearch(...)` registers an iterative research pipeline — query planning, web search, content extraction, sufficiency analysis, then a cited report — over one text-generation service (`ChatClientTextGenerationAdapter` for an `IChatClient`). Results report the run's token usage; the cost is left null because the run does not know which model priced its calls. Tune it through the options callback: `services.AddDeepResearch(chatClient, o => { o.SufficiencyThreshold = 0.7m; o.MinSourcesBeforeReport = 5; o.MaxSearchRetriesPerIteration = 2; })`. `SufficiencyThreshold` is the score at which research stops. `MinSourcesBeforeReport` keeps it iterating while fewer sources were collected and a gap remains. The per-query iteration limit is `ResearchRequest.MaxIterations`, capped by `Depth`. Run it through the registered `IDeepResearcher`: `await sp.GetRequiredService<IDeepResearcher>().ResearchAsync(new ResearchRequest { Query = "..." })` (`ResearchStreamAsync` yields progress as it goes). `ResearchRequest.Language` names the output language (`"ko"`, `"en"`, …); left empty, the default, the answer follows the language of the question. Tavily web search needs its API key in `DeepResearchOptions.SearchApiKeys["tavily"]` (e.g. `o.SearchApiKeys["tavily"] = tavilyKey` in the options callback) It opens public internet addresses only, also after a redirect; behind a proxy or for an intranet set `PublicAddressesOnly = false` (with `UseWebFluxPackage`, WebFlux's own `Http.PublicAddressesOnly` decides).
- **Checkpoint contract**: `ICheckpointService` / `CheckpointInfo` — the shape of a host's pre-destructive-operation snapshot store. There is no built-in implementation and the loop does not call it; a host that wants checkpoints implements and invokes it
- **Permission System**: Rule-based access control for files, commands, and tools; ships with sensible defaults. One `IToolCallPolicy` gives each call its verdict (`ToolCallPolicy` over the rules by default — register your own to replace it); `AddIronHiveAgentApprovalGate()` acts on it, enforces Planning mode, and asks the `IHumanApprovalService` on `Ask`. See [Human Approval Gate](#human-approval-gate)
- **Model-authored approval proposal (opt-in)**: add `ApprovalProposalTool.Create()` to the loop's `Tools` and the model can tell the person approving a call what it weighed - up to 5 options (id, label, rationale), a recommended option or one question - in the same step as the call. The approver receives it as `ApprovalRequest.ModelProposal`, a `ModelAuthoredProposal`: bounded, plain text, typed as the model's own and kept apart from the verified tool, arguments and `Description`. Information only - it never changes a verdict or stands in for the approval. A loop without the tool is unchanged ([details](#showing-the-approver-what-the-model-weighed-opt-in)).
- **Planning System**: `DefaultTaskPlanner`, `DefaultPlanExecutor`, `HeuristicPlanEvaluator`, `PlannerTriggerDetector`, `PlanAndExecuteOrchestrator`. `DefaultPlanExecutor` streams each step: a `StepProgressEvent` per text delta, a `StepToolCallEvent` per finished tool call (name, success), then `StepCompletedEvent` with the whole text. Not registered by `AddIronHiveAgent` — construct them where an `IChatClient` and the tools are available (or register them yourself)
- **Usage Tracking**: Token/cost tracking (`IUsageTracker`) and session limits (`IUsageLimiter`, registered by `AddIronHiveAgent` when `UsageLimits` is set). Pass the limiter to `AgentLoop` or `ThinkingAgentLoop` (`usageLimiter:`) and a turn past the limit is refused with `UsageLimitExceededException`. The loop checks once per turn; to check every model call — each tool round of a turn too — put `UseUsageLimit()` inside function invocation (`.UseToolInvocationPipeline().UseUsageLimit()`): the loop binds its limiter to it, and the round after the one that reached the limit throws instead of calling the model
- **Tracing (OpenTelemetry, GenAI semantic conventions)**: every turn of `AgentLoop` / `ThinkingAgentLoop` is an `invoke_agent` span on the `AgentTelemetry.SourceName` (`"IronHive.Agent"`) source — `gen_ai.agent.name` (`AgentOptions.Name`), `gen_ai.request.model`, `gen_ai.usage.*`, tool-call count, `error.type` when the turn throws. Add `.UseOpenTelemetry()` to the chat client and its `chat` and `execute_tool` spans nest under the turn. See [Tracing](#tracing)
- **Error Recovery**: Categorized error handling with recovery strategies (`IErrorRecoveryService`). Passed to either loop (`errorRecovery:`), a buffered turn that fails transiently is retried once. A provider refusal is read with `IronProw.Core`'s `IHttpFailureReader` (status and `Retry-After`) and its transient-status boundary, so the loop retries what the IronProw gateway retries and waits out a rate limit as long as the provider asked; register an extra `IHttpFailureReader` for a provider-specific exception. An account that cannot pay (IronHive's `BillingException`, HTTP 402) is `ErrorCategory.Billing` and escalates — it is never waited out as a rate limit. Per-call HTTP headers for a gateway (an attribution tag per run) go in the turn's override `ChatOptions.AdditionalProperties[ChatClientAdapter.RequestHeadersKey]` (`RunAsync(prompt, options)`)
- **Webhook System**: Event notifications with HMAC signing. Turn it on with `services.AddIronHiveAgent(o => o.Webhook = new WebhookConfig { Endpoints = [new WebhookEndpoint { Url = "...", Secret = "..." }] })` (per endpoint: `EventFilter`, `Headers`, `TimeoutSeconds`, `RetryCount`). The built-in sender is the usage limiter, which posts `TokenLimitWarning` / `CostLimitWarning` events — so it also needs `UsageLimits` set; other events are sent through `IWebhookService` by your own code

## Packages

| Package | Purpose |
|---|---|
| `IronHive.Agent` | Agent loop, context management, modes, approvals, MCP plugins, built-in tools, advisor tool, and the guard/memory seams |
| `IronHive.DeepResearch` | Iterative web research pipeline with cited reports (`AddDeepResearch`) |
| `IronHive.Agent.Ironbees` | Ironbees integration: `ChatClientFrameworkAdapter` (and `ChatClientLLMAdapter`, the same bridge over an `IChatClientFactory`, with provider-name normalization), `AddIronbees`, `OrchestratedAgentLoop`, `IronbeesAgentRunner` (a named agent as a delegate for `DelegationTools`), `IronbeesEmbeddingProviderAdapter`. `services.AddIronbees(o => ...)` takes an `Action<IronbeesOptions>` and needs a model client: set `IronbeesOptions.ChatClientFactory` (`Func<ModelConfig, IChatClient>`) or register an `IChatClient`. Options: `AgentsDirectory` (default `./agents`), `DefaultAgentName`, `SelectorType`, `EmbeddingProvider`, `HybridKeywordWeight`, `EnableToolExecution`, `WorkingDirectory`, `FileTools` / `ShellTools` (the built-in tools' `FileToolOptions` / `ShellToolOptions` when tool execution is on), `MaxToolTurns`, `ConversationsDirectory` |
| `IronHive.Agent.FluxGuard` | FluxGuard-backed tool guards: `FluxGuardMcpToolCallGuard` (`IMcpToolCallGuard`), `McpGuardrailToolResultGuard` (`IToolResultGuard`), `AddIronHiveAgentFluxGuard()` |

## Installation

```bash
dotnet add package IronHive.Agent
dotnet add package IronHive.DeepResearch   # only for deep research
dotnet add package IronHive.Agent.FluxGuard   # only for FluxGuard tool-call / tool-result guards
dotnet add package IronHive.Agent.Ironbees    # only for Ironbees agents, AddIronbees and delegation tools
```

## Quick Start

```csharp
using IronHive.Agent.Loop;
using Microsoft.Extensions.AI;
using OpenAI;

// Construct IChatClient from any Microsoft.Extensions.AI-compatible provider
IChatClient chatClient = new OpenAIClient("YOUR_API_KEY")
    .GetChatClient("gpt-4o")
    .AsIChatClient();

var agentLoop = new AgentLoop(chatClient, new AgentOptions
{
    SystemPrompt = "You are a helpful assistant."
});

await foreach (var chunk in agentLoop.RunStreamingAsync("Hello!"))
{
    Console.Write(chunk.TextDelta);
}
```

`AgentLoop`'s constructor only requires `chatClient` — `AgentOptions`, `IUsageTracker`,
`ContextManager`, `IErrorRecoveryService`, and `IToolRetriever` are all optional and can be added
incrementally as your application needs them.

### Multi-Provider Setup (Advanced)

`AddIronHiveAgent()` registers `IUsageTracker`, `ContextManager`, and `IErrorRecoveryService`, but
deliberately does **not** register `IChatClientProvider`/`IChatClientFactory`/`IAgentLoopFactory` —
picking an `IChatClient` for a specific backend (OpenAI, a local server, ...) is an application
decision, not something this library can default to. If your app needs to select between multiple
backends at runtime (e.g. a CLI that switches between a cloud and a local model), implement
`IChatClientProvider` per backend and compose them:

```csharp
using IronHive.Agent.Context;
using IronHive.Agent.Loop;
using IronHive.Agent.Providers;
using Microsoft.Extensions.AI;
using OpenAI;

// One IChatClientProvider per backend
public class OpenAiChatClientProvider : IChatClientProvider
{
    public string ProviderName => "openai";
    public bool IsAvailable => true;

    public Task<IChatClient> GetChatClientAsync(string? modelOverride = null, CancellationToken ct = default)
        => Task.FromResult(new OpenAIClient("YOUR_API_KEY")
            .GetChatClient(modelOverride ?? "gpt-4o")
            .AsIChatClient());

    public Task<bool> CheckHealthAsync(CancellationToken ct = default) => Task.FromResult(true);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

// Compose providers into a single lookup-by-name factory
var openAiProvider = new OpenAiChatClientProvider();
var factory = new ChatClientFactory(
    providers: new Dictionary<string, IChatClientProvider> { ["openai"] = openAiProvider },
    defaultProvider: openAiProvider);

// Implement IAgentLoopFactory to turn AgentLoopFactoryOptions into an AgentLoop, e.g.:
public class MyAgentLoopFactory(IChatClientFactory chatClients, ContextManager contextManager) : IAgentLoopFactory
{
    public Task<IAgentLoop> CreateAsync(CancellationToken ct = default)
        => CreateAsync(new AgentLoopFactoryOptions(), ct);

    public async Task<IAgentLoop> CreateAsync(AgentLoopFactoryOptions options, CancellationToken ct = default)
    {
        var chatClient = options.Provider is not null
            ? await chatClients.CreateAsync(options.Provider, options.Model, ct)
            : await chatClients.CreateAsync(options.Model, ct);

        return new AgentLoop(chatClient, new AgentOptions { SystemPrompt = options.SystemPrompt }, contextManager: contextManager);
    }
}
```

Register your `IAgentLoopFactory` implementation and `IChatClientFactory`/`IChatClientProvider`s in
DI alongside `AddIronHiveAgent()` — this library has no vendor-neutral default to offer for them.

To use several backends in order of preference, wrap them in `new FallbackChatClientProvider(primary, secondary, …)` — itself an `IChatClientProvider`. On first use it picks the first provider that is available and passes its health check, and keeps it; it does not fail over per call (`SwitchToNextProviderAsync` moves to the next one when you decide to).

## Architecture

```
IronHive.Agent/
├── Loop/           # Agent loop (IAgentLoop, AgentLoop, ThinkingAgentLoop)
├── Context/        # Context management (compaction, token counting, goal reminders)
├── Mode/           # Plan/Work/HITL mode system
├── Mcp/            # MCP plugin management and tool discovery
├── Tools/          # Built-in tools (BuiltInTools, TodoTool)
├── Delegation/     # Delegation tools (DelegationTools, AgentLoopRunner), the advisor tool, DelegationScope
├── Planning/       # Plan-and-execute orchestration (DefaultTaskPlanner, DefaultPlanExecutor, HeuristicPlanEvaluator, PlannerTriggerDetector)
├── Permissions/    # Permission evaluation and configuration
├── Tracking/       # Usage tracking and limits
├── Providers/      # Chat client, embedding, rerank provider abstractions
├── Webhook/        # Webhook event notifications
├── ErrorRecovery/  # Error categorization and recovery
└── Extensions/     # DI registration extensions

IronHive.Agent.Ironbees/   # Ironbees integration: ChatClientFrameworkAdapter, AddIronbees, OrchestratedAgentLoop,
                           # IronbeesAgentRunner, IronbeesEmbeddingProviderAdapter
IronHive.Agent.FluxGuard/  # FluxGuard-backed IMcpToolCallGuard / IToolResultGuard
```

`IronHive.Agent` itself references neither Ironbees nor FluxGuard (0.19.0), so a host that uses the
loop, modes, approvals and tools ships none of their natives or SDKs. The seams they plug into — `IToolResultGuard`,
`IMcpToolCallGuard`, `ApprovalGate`, `ToolInvocationScope` — are in the core package, so a
host's own adapter judges tool calls and results by the same rules.

## Native (In-Process) Tools

`AgentOptions.Tools` accepts a plain `IList<AITool>` — `McpPluginManager` is only one way to
populate it. If your app already references a library directly (no separate process needed), wrap
its methods with `Microsoft.Extensions.AI.AIFunctionFactory.Create(...)` and add them to the same
list; the agent loop, tool retrieval, and schema compression all treat these identically to
MCP-discovered tools since both are just `AITool` instances. This is exactly how `BuiltInTools`
(`ReadFile`, `WriteFile`, `ExecuteCommand`, ...) is implemented — see `Tools/BuiltInTools.cs`.

**Registering a tool here is not enough to make it run.** The agent loop only extracts
`FunctionCallContent` from the model's response — it does not itself invoke a matching tool. The
`IChatClient` you pass to the agent loop's constructor must be wrapped with function invocation for a
registered tool to ever actually execute. Use `UseToolInvocationPipeline`: it is `Microsoft.Extensions.AI`'s
function invocation with this library's guards on every call.

```csharp
using IronHive.Agent.Invocation;

var chatClient = baseChatClient.AsBuilder()
    .UseToolInvocationPipeline(ToolInvocationPipeline.CreateDefault())   // runs the tools, with the loop guards
    .UseTransientRetry()                                                 // each model request of a turn is retried on its own
    .Build();

public class SandboxTools(ISandboxRunner sandbox)
{
    [Description("Run a command in the sandbox and return its output.")]
    public Task<string> RunCommand(string command) => sandbox.RunAsync(command);
}

var sandboxTools = new SandboxTools(mySandboxRunner);
var agentLoop = new AgentLoop(chatClient, new AgentOptions
{
    Tools = [AIFunctionFactory.Create(sandboxTools.RunCommand)]
});
```

**A plain `UseFunctionInvocation()` runs the tools too, but without what the pipeline adds**: a model that repeats the
same call, the same error or the same result is not stopped before the iteration cap; a call with missing or unusable
arguments is not refused with a message the model can act on; there is no approval gate, no refusal kind on
`ToolCallResult`, and the loop's `IErrorRecoveryService` never sends a request that offers tools again. Moving over is
that one line; a limit you set in `UseFunctionInvocation(configure: …)` goes into the `configure` of
`UseToolInvocationPipeline`.

Without function invocation, the tool's schema still reaches the model and the model can
still request a call — but nothing executes it, and `ToolCallResult.Success` on the returned call is
`null` (unknown), not `true`. `AgentLoop`/`ThinkingAgentLoop` only know the real outcome when the
`IChatClient`'s function-invocation middleware appended a matching result to the same response: in
that case `Success` reflects whether the invocation actually succeeded, and `Result` carries the
real return value.

No MCP transport, child process, or server is required to expose an in-process capability as a
tool — that machinery exists only for tools that genuinely live in a separate process or remote
service.

## MCP Transport Options

`McpPluginManager` supports two transport types via `McpPluginConfig.Transport`:

| Transport | Value | When to use |
|-----------|-------|-------------|
| Stdio | `McpTransportType.Stdio` (default) | Spawns a local process over stdin/stdout |
| HTTP/SSE | `McpTransportType.Http` | Connects to a remote MCP server over HTTP or SSE |

```csharp
// Stdio transport (default) — spawns a local process
await manager.ConnectAsync("filesystem", new McpPluginConfig
{
    Transport = McpTransportType.Stdio,
    Command = "npx",
    Arguments = ["-y", "@modelcontextprotocol/server-filesystem", "/tmp"]
});

// HTTP/SSE transport — connects to a remote server
await manager.ConnectAsync("my-server", new McpPluginConfig
{
    Transport = McpTransportType.Http,
    Url = "http://localhost:3000/mcp",
    // Optional: custom headers sent with every request (e.g. session/tenant scoping)
    Headers = new Dictionary<string, string> { ["X-Session-Id"] = sessionId }
});
```

A stdio server inherits the app's environment, credentials included. `WithheldEnvironmentVariables` names the variables to start it
without. One that the plugin's own `Environment` sets is still passed, and one it names in `InheritedEnvironment` (`inheritEnv: [NAME]`
in a plugin file) is inherited, so a server that needs the app's key gets it without the key being written in the file:

```csharp
var manager = new McpPluginManager { WithheldEnvironmentVariables = () => ["OPENAI_API_KEY"] };
```

A server that is not ready when `ConnectAsync` runs (an HTTP server answering 401 until its credentials are set, a stdio process that
exits) is not forgotten: with `McpPluginConfig.AutoReconnect` on (the default) the failure is recorded in
`manager.PendingPlugins` (why, how many attempts, when the next is due) and `manager.PluginConnectionFailed` fires. Call
`await manager.ReconnectPendingAsync()` on a timer: it tries what is due (the wait doubles from 5 seconds to 5 minutes), raises
`PluginConnected` for each plugin that connects and costs nothing when nothing is pending. `await manager.ReconnectAsync(name)`
drops a connection that went bad and connects it again. A tool list the loop reads every turn must be able to change while
a turn runs - hand `AgentOptions.Tools` a `LiveToolList` and add or `Replace` a reconnected plugin's tools on it (`ironhive run
--server` does this; see the host README). `AutoReconnect: false` leaves a plugin alone.

In YAML plugin config (`transport` — or `type` — accepts `stdio`, `http`, `sse` or `streamable-http` case-insensitively;
without it, `command` means stdio and `url` means HTTP):

```yaml
plugins:
  remote-tool:
    transport: http
    url: http://localhost:3000/mcp
    headers:
      X-Session-Id: abc123
```

**A credential that expires** (an access token minutes old, refreshed by something else) cannot be a fixed `headers` value. Name
the header in `headerSources` instead (`McpPluginConfig.HeaderSources` in code): the manager reads its value before **every** HTTP
request of the plugin, so the plugin stays authenticated for longer than one token's life.

```yaml
plugins:
  remote-tool:
    url: https://tools.example.com/mcp
    headerSources:
      Authorization: file:/run/secrets/mcp-token   # the file holds the whole value: Bearer <token>; read before every request
      X-Api-Key: env:MCP_API_KEY                   # read on every request
      X-Auth: Bearer file:/var/run/secrets/token   # the file holds the token alone (a projected token); sent as Bearer <token>
```

`file:PATH` and `env:NAME` need no code (`McpHeaderSources.FromFile` / `FromEnvironment`); anything richer implements
`IMcpHeaderValueSource` (`ValueTask<string?> GetAsync(ct)`, called concurrently, cheap) — for example one that calls your token
endpoint and caches the token until shortly before it expires. A source with no value fails that request, naming the header (a
missing credential never becomes an unauthenticated call); values are never logged or quoted in errors. A header name is in
`headers` or in `headerSources`, not both (refused when read; `ArgumentException` in code). Editing either in the plugin file
reconnects the plugin (the hot reloader compares `headers` and `headerSources` too).

**A person signing in (OAuth).** A server that protects itself per the MCP authorization specification answers 401 with a
challenge. Give the manager `McpPluginManager.SignIn` (`McpSignInOptions`: the token folder and an `IMcpSignInPrompt` that
shows the page; with `AddIronHiveAgent`, register a `McpSignInOptions` in the container) and call `SignInAsync(name, config)` when the person asks to sign in: it sends them to the server's sign-in
page once, waits on a loopback address for the browser to come back (authorization code with PKCE), connects, and keeps the
tokens in one file per server URL, readable by the user only where the platform lets a file say so. Later connections use and
renew them without asking. It applies to an HTTP entry with an `oauth` block
and to one with no block, no `headers` and no `headerSources`; an entry that supplies its own headers is left alone, and an
`Authorization` header beside `oauth` is refused.

```yaml
plugins:
  hub:
    url: https://hub.example.com/mcp
    oauth:                 # every key is optional
      clientId: my-app     # without one the client registers itself
      callbackPort: 8123   # http://localhost:8123/callback; without one, a port derived from the URL (the same every run)
      scopes: [mcp]        # asked for only when the server names none
```

Only `SignInAsync` shows the page. `ConnectAsync`, a retry (`ReconnectAsync`, `ReconnectPendingAsync`), a reload, and a
connected plugin whose tokens stop working mid-session never do: a server that needs a new sign-in fails there with
`McpSignInRequiredException` - when there is no sign-in on disk to renew, before anything is registered with the authorization server (`McpSignInOptions.SignInHint` is
appended - what the reader should run, `{plugin}` in it becoming the plugin's name; a tool call returns it as its error), and connects on a later retry once the tokens are on disk. Several sessions may share the token folder: when two renew at once and the server honours one refresh token, the other uses what the first one wrote (it waits up to two seconds for it). `SignInAsync` on a manager whose `Prompt` is null
throws. While the page is open, only the answer to that sign-in (its `state`) ends the wait; `CallbackTimeout` (5 minutes)
bounds it, a sign-in address without a `state` is not opened, and a callback port that is taken is reported with the port.
`McpSignInTokens.Exists` / `Remove` are the sign-out; a connection that is already open keeps and renews the tokens it holds,
so removing them takes effect for connections made afterwards.
A host nobody watches keeps using `headerSources`.

The snippet an MCP server's documentation gives can be used as it is — an `mcpServers` object (Claude Desktop, Cursor
and others) or VS Code's `servers` object, in the same file or pasted into a host:

```csharp
McpPluginsConfig pasted = McpPluginsConfigLoader.Parse(pastedJson);   // or Parse(JsonElement)
foreach (var issue in pasted.Issues)
{
    // Refused: the entry is not in pasted.Plugins (both or neither of command/url, unknown type, wrong value type, ...)
    // Ignored: the entry was read, a key in it was not (an unknown key, the other transport's key under an explicit type)
    Console.WriteLine($"{issue.Entry ?? "(document)"}: {issue.Kind} - {issue.Message}");
}
```

The same reader serves IronHive's own `plugins` file, so its rules hold there too: keys are case-insensitive with one
spelling per shape (`type`/`transport`, `args`/`arguments`, `env`/`environment`, `cwd`/`workingDirectory`), an entry
without `timeoutMs` takes the document's `defaultTimeoutMs`, and `disabled: true` (or `enabled: false`) keeps an entry
but adds it to `ExcludePlugins`. Problems are reported per entry; only a document that is not a JSON object throws
(`JsonException`). `McpPluginHotReloader` passes a reloaded document's issues on `PluginReloadEventArgs.ConfigIssues`.

**What a server says about itself.** The `instructions` a server returns when it is connected (how to use it and its tools)
join the system instructions, one section per plugin under its name: `McpServerInstructions` is the contributor
(`ISystemInstructionContributor`), registered by `AddIronHiveAgent` over the container's `IMcpPluginManager`, which offers the text as
`ServerInstructions`. It is read every turn, so a reconnect or a dropped plugin shows from the next turn on; one server's text is cut at
`McpServerInstructionsOptions.MaxCharactersPerServer` (default 8,000). On by default - `serverInstructions: false` on an entry
(`McpPluginConfig.ServerInstructions`) leaves that server's text out.

**A server's `readOnlyHint` and permissions.** The permission policy judges an MCP tool by name (`McpTools` rules, then the default
action - `ask`, which an unattended run reads as a refusal). A server may declare a tool read-only (`readOnlyHint: true`), but that
is its own claim, so it counts only for a server the host names: `trustReadOnlyHints: true` on the entry (`McpPluginConfig.TrustReadOnlyHints`,
off by default). For such a server, a tool declared read-only is allowed when no rule speaks about it and the default would ask; a rule on the
tool (allow, ask or deny) and a default of `deny` still win, and a tool the server did not declare read-only is judged as before.
`McpPluginManager` answers `IsTrustedReadOnly(toolName)` from its last tool listing; the registered `ToolCallPolicy` is wired to it, and
a hand-built one takes it as the third constructor argument: `new ToolCallPolicy(evaluator, manager.IsMcpTool, manager.IsTrustedReadOnly)`.

`McpPluginsConfigLoader.LoadFromDefault(baseDirectory)` reads the first of `.ironhive/plugins.yaml`, `.ironhive/plugins.yml`,
`.ironhive/plugins.json` (then `plugins.yaml|yml|json`) under the directory (default: the current directory), or returns an
empty configuration. For hot reload, hand it to `new McpPluginHotReloader(pluginManager, config, watchDirectory)` and call
`InitializeAsync()`: it connects the configured plugins (when `AutoConnect` is on) and, while the file watcher is on
(`enableFileWatcher`, default `true`), re-reads the config when the file changes — connecting added plugins, disconnecting
removed or excluded ones and reconnecting changed ones. `ReloadAsync(newConfig)` applies a configuration on demand.

## MCP Tool-Call Guardrail (opt-in)

`McpPluginManager` accepts an optional `IMcpToolCallGuard` — when supplied, every `CallToolAsync` checks the request
before dispatch (`McpToolCallVerdict`: `Allow` or `Block(reason)`) and the result before returning it
(`ToolResultVerdict`: `Allow`, `Replace(sanitized)` or `Withhold(reason)`). Nothing changes if you don't pass one —
this is off by default, and `IronHive.Agent` itself references no guard engine.

The `IronHive.Agent.FluxGuard` package backs it with FluxGuard (server/tool allowlisting, dangerous-argument
detection, indirect-injection and sensitive-data checks on tool results):

```csharp
using FluxGuard.Remote.MCP;
using IronHive.Agent.FluxGuard;
using IronHive.Agent.Mcp;

var guardrail = new MCPToolValidator();
guardrail.RegisterServer(new MCPServerInfo { Name = "filesystem", IsTrusted = true });

var manager = new McpPluginManager(guard: new FluxGuardMcpToolCallGuard(guardrail));
await manager.ConnectAsync("filesystem", config);

// A call to an unregistered server, or one whose result trips the injection/sensitive-data
// checks, comes back as an error result (result.IsError == true) — the underlying tool call is
// never dispatched in the request-block case, and its result is never surfaced in the
// result-block case.
```

With DI, register FluxGuard's guardrail and then the guards: `services.AddFluxGuardMcpGuardrail();
services.AddIronHiveAgentFluxGuard();` — the `McpPluginManager` that `AddIronHiveAgent` registers picks up the
`IMcpToolCallGuard`, and the container's tool invocation pipeline the `IToolResultGuard`.

A guard that itself throws is treated as fail-closed (the call is blocked, not silently
dispatched unguarded) — see `McpPluginManager.CallToolAsync`'s XML doc remarks for the reasoning.

## Tool Invocation Pipeline

An `IAgentLoop` never runs tools itself; the function-invoking client it is given does. What it does hold is the catalog:
`loop.Tools` is the registered set (`AgentOptions.Tools`). A host resolves a request's per-turn tool names against it, so
the factory does not need to keep a copy. `OrchestratedAgentLoop` returns an empty catalog: its routed agents hold their own
tools. `UseToolInvocationPipeline()`
installs that client with one `FunctionInvoker`, a `ToolInvocationPipeline` folded from ordered middleware:

```csharp
services.AddIronHiveAgent();                 // registers the pipeline with its default loop guards
services.AddIronHiveAgentApprovalGate();     // opt-in permission gate (see Human Approval Gate)
services.AddToolInvocationMiddleware<AuditMiddleware>();   // your own steps, in registration order

var chatClient = inner.AsBuilder().UseToolInvocationPipeline().Build(serviceProvider);
var loop = new AgentLoop(chatClient, new AgentOptions { Tools = tools });
```

- **Invocation steps** (`IToolInvocationMiddleware.InvokeAsync(context, next, ct)`) run around each call, the first
  registered outermost. Call `next` to run the call. Return a result without calling it to short-circuit (a
  `ToolCallRefusal` is the model-readable «not run»). Set `context.Terminate` to end the request after this call. Don't
  throw for that: an exception is reported to the model as a failed call.
- **Result steps** (`IToolResultMiddleware.OnResultAsync(context, ct)`) see every result before the model does: right
  after an in-process tool returns (inside every invocation step), and, when a loop continues, each result a host
  supplied for a tool it runs itself (`context.IsHostResult`; see [Tools the host runs](#tools-the-host-runs)). A
  registered `IToolResultGuard` is applied as one of them.
- **A tool whose name the provider refuses** (an MCP server's `message.send` or `fs/read`; OpenAI, its compatible endpoints and
  Anthropic accept `[a-zA-Z0-9_-]{1,64}` only) makes every model request that offers it fail with HTTP 400. Add
  `.UseToolNameAlias()` right after `.UseToolInvocationPipeline(…)` and above `.UseTextToolCallRecovery()` (opt-in,
  `ToolNameAliasChatClient`): a name that already matches passes through untouched (the request is forwarded as the same
  objects); any other is offered under a stable alias (`message.send` → `message_send_` + ten hex characters of a hash of the
  name, `ToolNameAliasChatClient.AliasFor`) in the tool list, in a required-tool choice and in the earlier calls of the
  history, and the model's call comes back under the real name (a streamed call's first argument fragment too), so the loop,
  the approval gate, `propose_for_approval` pairing and a host's events see the real name. What sits below the step
  (per-round compaction, token budget, retry, telemetry) sees the alias. Two tools of one request that would share an alias
  fail the request with `InvalidOperationException` naming both, before anything is sent. `DefaultPlanExecutor` and the
  Ironbees adapter's own tool loop apply it themselves.
- **A call the model wrote as text** (open models behind an OpenAI-compatible server whose parser missed it: Hermes /
  Qwen `<tool_call>{"name": …, "arguments": …}</tool_call>`, Qwen3-Coder `<function=Name><parameter=x>…`) ends the turn as
  a «finished» answer unless something turns it back into a call. Add `.UseTextToolCallRecovery()` right after
  `.UseToolInvocationPipeline(…)` (opt-in, `TextToolCallRecoveryChatClient`): when the request offered tools and allows a
  call (not `ChatToolMode.None`), the response has no structured call and every block is complete and names an offered
  tool, the blocks become the calls and the function-invoking client runs them. Markup that cannot become a call is
  dropped and the text before it kept, with `response.AdditionalProperties[TextToolCallRecoveryChatClient.DroppedCallMarkupKey]`
  saying why (on the last update when streaming): `CallsNotAllowed` — a call written on a round that allows none, such as a
  last «answer now» round — or `Unterminated` — the response ends inside a block. A complete block naming an unknown tool
  passes through unchanged. A parameter is a string unless the tool's schema types it otherwise. Streaming holds text only
  from where a block may start.
- **A transient provider failure on one model call** (a 502/504 from a gateway, a refused or reset connection, a stream that
  ended before its first update) ends a long turn unless the call is tried again. Wrap the provider client in
  `new TransientRetryChatClient(providerClient)` (opt-in) before building the pipeline on it, or add `.UseTransientRetry()` as
  the builder's last step (after `.UseTextToolCallRecovery()`): inside function invocation each
  model call is retried once (`MaxRetries`) after the delay `ErrorRecoveryService` gives, up to `MaxDelay` (30 s). A provider that is
  busy (429, 503, 529) is asked again as often as fits `BusyPatience` (30 s in all), after the wait it asks for or else 1, 2, 4, … seconds. A streamed
  call that already passed an update on, and a refusal (401/403/402, an invalid request), are not retried.
- Without DI, build it yourself: `.UseToolInvocationPipeline(new ToolInvocationPipeline([gate, mine], [resultStep]))`.
  `ToolInvocationPipeline.CreateDefault()` is the default loop guards alone. `UseToolInvocationPipeline()` built without
  services that hold a pipeline throws instead of running tools unguarded.
- The Ironbees adapter (`ChatClientFrameworkAdapter`) runs its own tool loop through the same pipeline
  (`toolInvocationPipeline:`; `AddIronbees` passes the container's). `DefaultPlanExecutor` takes one too; given
  none, it runs `ToolInvocationPipeline.CreateDefault()` — the loop guards only, **no permission gate**. Pass the
  container's pipeline (`serviceProvider.GetRequiredService<ToolInvocationPipeline>()`) to keep the gate.
- **A tool can report how much work its call did** without putting it in what the model reads: inside the tool, call
  `ToolCallStats.Report("files_visited", count)` (overloads for `long`, `double`, `bool` and short `string`). The values land on
  that call's `ToolCallResult.Stats` — on the streamed result chunk and in the turn record — and the IronHive host forwards them
  on `tool_end`. They are never added to the result and never sent to the model. Bounded: at most `ToolCallStats.MaxEntries`
  keys, `MaxKeyLength` characters per key, `MaxStringLength` per string; past a bound a value is dropped, not truncated. A call
  that timed out keeps what it reported before it was stopped. Outside a pipeline-run call, reporting does nothing.

Default loop guards (`AddIronHiveAgent(o => o.ToolInvocation = new ToolInvocationOptions { ... })`):

| Guard | What the model gets | Option (default) |
|---|---|---|
| `InvalidArgumentsMiddleware` | a call whose arguments could not be parsed, that leaves out a required parameter, or whose value does not convert to its parameter's type (the tool's own conversion; `ToolArgumentConversion.FindUnconvertible(tool, arguments)` returns the `ToolArgumentMismatch` list without running the tool) is not run — ahead of the permission gate; the model reads what is wrong, and the same refusal three times in a row ends the request (`RepeatedErrorGuardMiddleware`) | `RefuseInvalidArguments` (true) |
| `RepeatedCallGuardMiddleware` | the same tool with identical arguments (or on the same target, for a tool that declares [target arguments](#target-arguments)), after that many successful runs in a row **that returned the same answer** (for a tool without target arguments — an identical status call whose answer moves is progress, not repetition), is not run again; the `MaxRefusedRepeats`-th refusal in a row of that call ends the request (`TurnStopReason.ToolTerminated` on a `RepeatedCall` refusal), so a stuck model does not spend the step budget | `MaxRepeatedCalls` (3; 0 = off) · `MaxRefusedRepeats` (2; 0 = keep refusing) |
| `RepeatedResultGuardMiddleware` | the same tool returning the same result to identical arguments (or the same target) on that many separate visits, with other calls in between and the content unchanged since — read-only and undeclared tools only (see [Read-only tools](#read-only-tools)) — is refused, so the model can move on; the `MaxRefusedRepeats`-th refusal ends the request (`TurnStopReason.ToolTerminated` on a `RepeatedResult` refusal that names the cause) — the shape of a working set larger than the masking budget (`ObservationMaskingProtectedTokens`), re-read in rotation until the step limit or written from memory; consecutive repeats are the call guard's, a changed result starts the count again | `MaxRepeatedResults` (3; 0 = off) · `MaxRefusedRepeats` |
| `RepeatedErrorGuardMiddleware` | the same tool failing with the same error that many times in a row ends the request (`Terminate`) with a result, not an exception | `MaxRepeatedErrors` (3; 0 = off) |

The error guard is the outermost of them: it counts what the others return. A failure is a call that throws, one stopped at its
time limit, one to a tool that was not offered, one refused for its arguments, **or a result that reports one**: an MCP result with `isError: true` is recognised out of
the box (keyed by its first text content), and `ToolInvocationOptions.FailureOf` (`Func<object?, string?>`, error text or
null) adds your own tools' convention — e.g. `FailureOf = r => r is string s && s.StartsWith("Error") ? s : null`. Both
guards use it: such a result counts toward `MaxRepeatedErrors` and never as a successful run for `MaxRepeatedCalls`.

A refusal alone often does not free a model that runs with reasoning off: it makes the same call again. `ReasoningWhenRepeating = ReasoningEffort.Medium`
raises the level of the one request after a repetition refusal, when the request sets a lower one (`AgentOptions.Reasoning`), and the next request goes back.
Off by default: the provider has to accept a changed level within a tool loop. It works under `UseToolInvocationPipeline`; `ChatClientFrameworkAdapter`,
which runs its own loop, does not apply it.

### Calls to a tool the request did not offer

A function-invoking client answers a call to a name that is not in the request's tools itself («Requested function "x"
not found.»), so on its own no guard would see it. Under `UseToolInvocationPipeline` such a call goes through the
pipeline too: an `UnknownToolFunction` stands in for the name (offered to the client through `AdditionalTools`, never
advertised to the model) and answers a `ToolCallRefusal` of kind `UnknownTool` with the same text. It counts as a failure
for `MaxRepeatedErrors`, so a model that keeps calling an invented or withdrawn tool is stopped at the third identical
call; one mistyped name that the model then corrects costs nothing. A middleware that acts on what a tool is (a permission
gate, an argument check) lets `UnknownToolFunction` pass — the built-in approval gate and argument check do.

### Time limit per tool call

`ToolInvocationOptions.MaxInvocationDuration` (null by default — no limit) bounds one tool call. Past it the call's
cancellation token is cancelled and the model reads a `ToolCallRefusal` of kind `TimedOut` naming the tool and the limit
(«'search_files' did not finish within 30 s and was stopped; ask for less at once …»), so it can narrow the request.
A tool that ignores its token is abandoned a few seconds later — it may keep running in the background, but the turn
goes on. Timeouts count as failures for `MaxRepeatedErrors`, so a model that repeats the same slow call is stopped.

```csharp
services.AddIronHiveAgent(o => o.ToolInvocation = new ToolInvocationOptions { MaxInvocationDuration = TimeSpan.FromSeconds(30) });

var build = AIFunctionFactory.Create((string target) => "built", "run_build")
    .WithMaxDuration(TimeSpan.FromMinutes(10));      // its own limit wins over the default
var shell = AIFunctionFactory.Create((string command) => "ok", "shell")
    .WithMaxDuration(Timeout.InfiniteTimeSpan);      // no limit
```

- Only the tool's own run is timed — the pipeline applies the limit innermost, so an approval gate waiting for a person
  does not use it up.
- A pipeline you assemble yourself takes the options as its third argument:
  `new ToolInvocationPipeline(steps, resultSteps, options)`; without it there is no default limit (a tool's own
  `WithMaxDuration` still applies).
- A streamed turn reports the timeout on the call's `ToolResult` chunk (`Success = false`, `RefusalKind = TimedOut`);
  between the call's `ToolCallDelta` and that chunk, a tool is running — not a silent model.
- `ToolInvocationHints.MaxDurationKey` (`"ironhive.invocation.maxduration"`) holds a tool's own limit (a `TimeSpan`, a
  number of seconds, or a string of either). An MCP server's `_meta` is **not** read for it: a server must not lift the
  limit its client set.

### Target arguments

By default two calls are "the same call" when the tool and every argument match. A tool whose arguments split into the
one that names what it acts on (a `path`, a `url`, a record id) and ones that only shape the answer (a question, a
format) can declare the first kind. The repeated-call and repeated-result guards then compare those alone, so a model
that keeps describing one image while it adds or drops a question is stopped like any other repeat:

```csharp
using IronHive.Agent.Invocation;

var describe = AIFunctionFactory.Create(
        (string path, string? question) => "...", "describe_image", "Describe an image, optionally answering a question about it.")
    .WithTargetArguments(["path"]);
```

- The refusal names the target ("already ran 3 times in a row on the same path, whatever the other arguments") and tells
  the model to move on to a different path. The `MaxRefusedRepeats`-th refusal ends the request, as before.
- Every name must be a parameter of the tool. `WithTargetArguments` throws otherwise, since an unknown name would make
  every call one target. It replaces any targets the tool already declares, and the tool is described and invoked
  unchanged. `ToolInvocationHints.GetTargetArguments(tool)` reads them.
- An MCP server declares them in a tool's `_meta` under `ToolInvocationHints.TargetArgumentsKey`
  (`"ironhive.invocation.target"`), as a string array or a comma-separated string. `McpPluginManager` carries them over;
  a name the tool's input schema does not declare is dropped.
- Declare targets only where a new value of every other argument still means "the same thing again". A read with an
  `offset` or a paged search moves on with each call and must not declare its `path`/`query` as the target.

### Read-only tools

`tool.WithReadOnly(false)` says a call can change something (a command, a write); `WithReadOnly(true)` says it only
reads. `RepeatedResultGuardMiddleware` leaves tools declared not read-only alone: re-running a check after an edit and
getting the same failure is the edit-and-check loop, not a re-read. Undeclared tools are guarded as before. An MCP tool
answers with its server's `readOnlyHint` (`ToolInvocationHints.IsReadOnly(tool)` finds it through wrappers too), and the
built-in tools declare it (`ReadFile`, `ListDirectory`, `GlobFiles`, `GrepFiles` read-only; the others not).

## In-Process Tool-Result Guard (opt-in)

In-process tools (a web page's text, a file's contents) return text the model then reads, which is the same prompt-injection surface an MCP result has. `IToolResultGuard` inspects every result before the model does. Each inspection gets a verdict: `Allow`, `Replace(sanitized)`, or `Withhold(reason)`.
- A withheld result becomes a `ToolCallRefusal` (`ToolCallRefusalKind.ResultWithheld`). The model reads «Tool result withheld by guard: …» and the loop reports the call with `Success = false`.
- A guard that throws withholds the result. This is fail-closed, the same rule as the MCP guardrail.

It runs as a result step of the [tool invocation pipeline](#tool-invocation-pipeline). With DI, register the guard
(`services.AddSingleton<IToolResultGuard>(...)`) and the container's pipeline applies it. Without DI, add a
`ToolResultGuardMiddleware`. The gate decides whether a call runs, and the guard decides what its result becomes:

```csharp
var pipeline = new ToolInvocationPipeline(
    [new ApprovalGateMiddleware(policy, approvalService)],
    [new ToolResultGuardMiddleware(guard)]);
var client = inner.AsBuilder().UseToolInvocationPipeline(pipeline).Build();
```

The same guard covers the Ironbees adapter and the results a host supplies before `ContinueAsync`. To reuse the FluxGuard guardrail you already give `McpPluginManager`, wrap it: `new McpGuardrailToolResultGuard(guardrail)` (`IronHive.Agent.FluxGuard` package). In-process tools are then reported to it under the server name `in-process`.

## Available Tools Context

After the agent loop factory filters tools via `IModeToolFilter.FilterTools()`, it should populate
`IAvailableToolsContext` so that tool implementations can generate context-aware error messages.

```csharp
// In your host's own agent loop factory (its IAgentLoopFactory.CreateAsync):
var filteredTools = modeToolFilter.FilterTools(allTools, modeManager.CurrentMode);

// Expose filtered tool names to tool implementations via DI
var context = serviceProvider.GetRequiredService<IAvailableToolsContext>();
context.SetAvailableTools(filteredTools.OfType<AIFunction>().Select(t => t.Name));
```

Tool implementations can then inject `IAvailableToolsContext` to produce accurate guidance:

```csharp
public class FileSystemTools(IAvailableToolsContext availableTools)
{
    [Description("Write content to a file.")]
    public string WriteFile(string path, string content)
    {
        if (content.Length == 0)
        {
            var hint = availableTools.IsAvailable("DeleteFile")
                ? "To delete a file, use the DeleteFile tool instead."
                : "To delete a file, use a dedicated delete operation.";
            return $"Error: empty content is not allowed. {hint}";
        }

        File.WriteAllText(path, content);
        return $"Wrote {content.Length} characters to {path}.";
    }
}

// Register it like any other in-process tool (see Native (In-Process) Tools)
var fileSystemTools = new FileSystemTools(availableToolsContext);
AITool[] tools = [AIFunctionFactory.Create(fileSystemTools.WriteFile)];
```

`IAvailableToolsContext` is registered as a singleton by `AddIronHiveAgent()`. Returns empty list
before `SetAvailableTools` is called (i.e., before the first agent loop is created).

## Tool Retrieval Scoring

`KeywordToolRetriever` (the dependency-free `IToolRetriever`) scores a tool by how much of **the
tool's own** name and description the query covers:

```
score = nameCoverage * 0.75 + descriptionCoverage * 0.25
```

- The score is **independent of query length**. Extra query tokens can only add matches, so a long
  system prompt or a large block of retrieved context no longer pushes every tool below
  `MinRelevanceScore`.
- The name and the description are normalised separately. Sharing one denominator would bury the
  name signal under a long description, penalising a well-documented tool.
- Name tokens may match by substring, but only from **3 characters up** — shorter tokens must match
  exactly, so a stopword such as `to` does not claim a match against `ListDirectory`.

Scores are on a different scale than before this rule; if you hand-tuned `MinRelevanceScore`,
re-check it against the default of `0.3`.

### Query and document embeddings

`EmbeddingToolRetriever` embeds tool descriptions with `IEmbeddingProvider.EmbedBatchAsync` and the turn it searches
with `IEmbeddingProvider.EmbedQueryAsync`. The query method defaults to `EmbedAsync`, which is right for a
symmetric model. A provider for an asymmetric model (E5, Nomic, a BGE query instruction) implements `EmbedQueryAsync`
with its query convention and applies its document convention in `EmbedAsync`; a provider that wraps another one
(`FallbackEmbeddingProvider`) forwards all three.

### Reserved scored-slot budget

Both `KeywordToolRetriever` and `EmbeddingToolRetriever` select `AlwaysInclude` pins first, then fill
the remaining budget with the top-scored tools. If a caller grows `AlwaysInclude` at runtime (e.g.
merging enabled-plugin tool names into the pin list on every turn), pins can accumulate past
`MaxTools` — and without a reserved floor, every extra pin silently shrinks the scored tail, down to
zero once pins alone reach `MaxTools`. `ToolRetrievalOptions.MinScoredSlots` guarantees the scored
tail at least this many slots regardless of how many pins already consumed the nominal `MaxTools`
budget:

```
floor        = min(MinScoredSlots, MaxTools)
scoredBudget = max(floor, MaxTools - pinnedCount)
```

- Pins can still exceed `MaxTools`; worst-case total selection size is `pinnedCount + MinScoredSlots`,
  not `pinnedCount` alone.
- The floor is clamped to `MaxTools`, so a caller that has deliberately lowered `MaxTools` (e.g. a
  small-context model capping tool-schema token cost) is respected rather than silently overridden.
- Default: `0` — reproduces the pre-existing behavior exactly (pins can shrink the scored tail to
  zero). Set it explicitly to opt into the reserved floor.

### Selection order, retrieval hints and the selection trace

Both retrievers select in this order:

1. **Pins** — `AlwaysInclude`, regardless of score.
2. **Exact names** — a tool the query names by its exact name (a whole word, case-insensitive, surrounding
   punctuation and backticks ignored: "use `GrepFiles`.") takes the first scored slots regardless of score or
   `MinRelevanceScore`, and is kept even past the scored budget.
3. **Scored tail** — the top-scored tools above `MinRelevanceScore`, within the budget above.
4. **Companions** — tools a selected tool declares it is used with, added outside the budget.

That order decides **which** tools are selected and is what `ToolRetrievalResult.Selections` reports. The tools are
**sent** ordinal by name (`SelectedTools`), so the same set always serialises identically whatever the scores, the
query, or the order of the catalog. A prefix-cached server (llama-server, vLLM) keeps its prompt cache as long as the
set holds — with a chat template that renders tools before the system text, even a reordering of the same set would
re-read the whole prompt. `McpPluginManager.GetToolsAsync` lists plugins in name order for the same reason.

**Sticky selection** (opt-in, `ToolRetrievalOptions.StickyToolLimit`): the set of tools a conversation already sent
is sent again **unchanged** for as long as it serves the request. Chat templates and prompt caches put the tools first,
so any change to the tool list re-reads the prompt after it — and a hybrid or recurrent model (which can only roll back
to a saved checkpoint) re-reads all of it. The set changes only when the request needs a tool it lacks: a pin, a tool
the request names exactly or by alias, or the request's best-scored tool when it is a confident match — it scores at
least `StickyChangeScore` (default 0.7; a generic follow-up's best match usually sits just above `MinRelevanceScore`,
and changing the set for it would cost a full re-read). Then the request's whole selection joins it,
after the carried tools; when that would exceed the limit, the selection starts over (one cache miss). Lower-ranked
tools a held request would have added are reported in `ToolRetrievalResult.Withheld`, not sent. `AgentLoop` and
`ThinkingAgentLoop` carry the list themselves (`ClearHistory` and `InitializeHistory` forget it); a caller driving a
retriever directly passes the previous result's tool names in `StickyTools`. Carried-only tools appear in
`Selections` as `Carried`. Leave it off (0, the default) when every request should get exactly its own selection.

```csharp
var options = new AgentOptions
{
    Tools = tools,
    ToolRetrievalOptions = new ToolRetrievalOptions { MaxTools = 8, StickyToolLimit = 24 },
};
```

**Tool search** (opt-in, `ToolRetrievalOptions.ToolSearch`): retrieval picks a request's tools before the model has spoken, so
after a miss - a request in another language than the tool descriptions, a verb the tool's name does not share - the model
says «I can't» about something the agent can do. With `ToolSearch = new ToolSearchOptions()`, a request that did not send the
whole catalog also offers the read-only tool `search_tools(query)`:

- It ranks the tools **not sent** with the loop's own retriever and answers `name: first line of the description`, best match
  first, for up to `MaxResults` (default 5). `MaxToolsPerTurn` (default 20) bounds what one turn can add.
- The model can call those tools from its **next** step, through the same guards and approval gate as any tool. They stay for the
  rest of the turn; the ones it called are carried into the next request as far as `StickyToolLimit` has room.
- `MinRelevanceScore` (default 0.001) keeps out tools the retriever did not match at all. `EmbeddingToolRetriever` scores are
  `(cosine + 1) / 2`, mostly 0.5 or more: raise it there, or a search always returns the nearest tools.
- `Availability` (`IToolAvailability`) names the tools a model may not have. Such a tool is never sent or callable, and a search
  answers `exists, not permitted here:` with your reason, so the model can say what to change.
- It needs a function-invoking client in the pipeline, and the name `search_tools` is reserved: a tool of your own of that name
  stays and no search tool is added. A search is one tool round of the turn.

```csharp
var options = new AgentOptions
{
    Tools = tools,
    ToolRetrievalOptions = new ToolRetrievalOptions
    {
        MaxTools = 8,
        StickyToolLimit = 24,
        ToolSearch = new ToolSearchOptions { Availability = new NoDeploys() },
    },
};

// The app's say over what a search may reach (here: one tool is off on this platform).
sealed class NoDeploys : IToolAvailability
{
    public ToolAvailability Check(AITool tool) =>
        tool.Name == "DeployRelease" ? ToolAvailability.Withheld("deploys are off on this platform") : ToolAvailability.Available;
}
```

A tool declares **retrieval hints** in `AITool.AdditionalProperties`, so they travel with the tool however it
was created:

```csharp
var restore = AIFunctionFactory.Create(RestoreFileVersion, "restore_file_version", "Restore a file to an earlier saved version.")
    .WithRetrievalHints(
        aliases: ["undo", "revert", "roll back", "put back"], // words people use instead of the name
        companions: ["list_file_versions"]);                   // selected along with it
```

- **Aliases** (`ToolRetrievalHints.AliasesKey`, `"ironhive.retrieval.aliases"`): a query holding an alias scores the
  tool as if it named it (full name coverage). A lexical scorer cannot otherwise get from "undo that" to
  `restore_file_version`. `EmbeddingToolRetriever` embeds the aliases with the description. The query must hold every
  word of a multi-word alias:
  - In most scripts, each word must appear as a whole word, with no substring matching.
  - A Hangul word of two or more syllables matches a query word it begins, since particles and endings attach to the
    word: `전사` matches `전사해줘`.
  - A Han, Hiragana or Katakana word matches anywhere in a query word, since those scripts write words without
    spaces: `文字起こし` matches `この動画を文字起こししてください`.
- **Companions** (`ToolRetrievalHints.CompanionsKey`, `"ironhive.retrieval.companions"`): the first
  `ToolRetrievalHints.MaxCompanionsPerTool` (3) declared names that are available, one level deep.
- A value is a sequence of strings or one comma-separated string (the form a string-only transport such as
  MCP `_meta` carries). `WithRetrievalHints` wraps an `AIFunction` or a declaration-only
  `AIFunctionDeclaration` without changing how it is described or invoked, and merges with hints already there.
- Hints an MCP server declares in a tool's `_meta` reach the retrievers through `McpPluginManager`. A host that lists
  tools with its own MCP clients uses the same bridge: `McpPluginManager.WithDeclaredHints(mcpClientTool)`, which carries
  [target arguments](#target-arguments) too.
  `ToolRetrievalHints.ParseValue(value)` reads a hint value the way the retrievers do.

`ToolRetrievalResult.Selections` records every selected tool with its reason (`Pinned`, `ExactName`, `Alias`,
`Scored`, `Companion`) and score, in selection order. To log what each request was sent, wrap the retriever:

```csharp
sealed class TracingRetriever(IToolRetriever inner, ILogger log) : IToolRetriever
{
    public async Task<ToolRetrievalResult> RetrieveAsync(string query, IList<AITool> tools,
        ToolRetrievalOptions? options = null, CancellationToken ct = default)
    {
        var result = await inner.RetrieveAsync(query, tools, options, ct);
        log.LogDebug("Tools: {Selections}", string.Join(", ", result.Selections.Select(s => $"{s.Name}={s.Reason}")));
        return result;
    }
}
```

## Background commands

A server the model starts and then tests against, a watcher, a build it does not want to wait for:

```csharp
using var background = new BackgroundCommands();       // stops what still runs when the session ends, or the process exits
var tools = BuiltInTools.GetAll("/work/project", options: null, new ShellToolOptions { Background = background });
```

`ExecuteCommand` then takes `background` (default `false`). With `true` it answers within half a second with an id and what the
command printed so far. `ReadCommandOutput(id, waitMs)` returns what is new since the last read and whether the command still
runs, with its exit code when it ended; it waits up to `waitMs` (default 1,000, at most 120,000) for the end. `StopCommand(id)`
stops it with the processes it started. Output that was not read is kept up to 50,000 characters, its beginning and its end; at most
16 commands run at once, and none has a standard input.

Permission rules judge a background command like any other, because it is the same tool; reading and stopping need no approval
unless a `Tools` rule says otherwise, but Planning mode permits only the reading. `Running` lists what runs, for a host that shows it. A process that a command itself detaches (`&`,
`nohup`, `start`) may outlive it: the tool tells the model not to do that.

## Permission Defaults

`PermissionConfigLoader` reads `.ironhive/permissions.yaml` (or `.yml`, `.json`). With no file, the defaults below apply. A file that exists but is not a permission configuration (malformed, no `permissions` section, a misspelled section or key, an action other than `allow`/`deny`/`ask`) throws `PermissionConfigException` rather than falling back to the defaults, which allow more than a restrictive file would.

When several rules of a section match, the highest `priority` decides; among rules of that priority the stricter action
wins - `deny`, then `ask`, then `allow` - whatever order they are listed in. So a `deny` you add to the built-in rules
holds against every rule of its own or a lower priority (the built-in `ask` rules use 5 and 10), and an exception to a
`deny` needs a higher priority than the `deny`.

`PermissionConfig.CreateDefault()` (the out-of-the-box default) ships the following rules:

**Read** — Allow `**/*`; Ask on any file with `.env` in its name (`**/*.env*`); Deny folders whose name ends in `secrets`
(`**/*secrets/**`)

In a path pattern (`Read`, `Edit`, `ExternalDirectory`) `*` stays inside one name, `**` crosses folders, and `**/` before a
name stands for whole folders - any number, none included: `**/tests/**` covers `tests/a.txt` and `src/tests/a.txt`, not
`contests/a.txt`. `Bash`, tool-name and MCP patterns are matched against a command line or a name, which is not a path:
there `*`, `**` and `**/` stand for any text and `?` for any one character, `/`, `\` and line breaks included, so a `deny` of `rm *` also refuses
`rm -rf /tmp/x` and a `*` deny also refuses a tool named `fs/read`. A rule is matched from the start of the text: `rm *`
says nothing about `echo done && rm x`.

Write path patterns with `/`; a lone `\` in a path pattern matches no path. On Windows a path may be written with `/` or `\`. On Linux and macOS a `\` is part of a name,
as it is for the file tools: `sub\x` is one file beside the folder `sub`, so a rule about `sub/**` does not cover it.
On Linux, where `SRC` and `src` are two names, an `allow` path rule matches letter case exactly; `ask` and `deny` ignore it,
as every rule does on Windows and macOS (a case-sensitive macOS volume is not detected).

A rule is matched against the file a path opens: `..`, Windows device prefixes (`\\?\C:\`, `\\.\C:\`, `\??\C:\`) and
NTFS stream names (`dir::$INDEX_ALLOCATION`) are resolved first. Some names cannot be resolved to a drive path - a network
share of a local folder (`\\localhost\C$`), a volume or `GLOBALROOT` name: no `Read` or `Edit` rule speaks about them, so
without an `ExternalDirectory` rule they get the default action, and a default of `Allow` becomes a question. `subst`
drives and mapped drives are judged by the text of the path. Behind `\\?\` and `\??\`, and before a stream suffix, Windows
keeps a name that ends in a dot or a space as written, so it is another file than its ordinary spelling: a rule for that
spelling cannot allow it (a `deny` for it still holds, and a default of `Allow` becomes a question). Where the model must stay
inside certain folders, set
`FileToolOptions.AllowedRoots`.

A symbolic link or a junction anywhere in a path is followed, and the place it leads to answers to the rules as well as the
path as written: the stricter verdict wins, so a refusal that names either one holds. A link inside the working directory
that points out of it is outside it (`OutsideWorkingDirectory`), and needs an `ExternalDirectory` rule for the real folder;
one that stays inside and leads to an allowed place works as before. An `ExternalDirectory` rule may name its folder
through a link (`/tmp` and `/var` are links on macOS): it speaks about the folder by that name and by its real path, as far as
the folders before the first wildcard go. A path outside the working directory that no rule names as written is decided by
the rule for where it leads, also where that allows more than the default action (not when the last name in the path is itself
the link: deleting or moving it changes the folder it is in). This also covers deleting or moving the link itself,
and `AllowedRoots`, which a path has to be under both as written and where it leads. Without `ReadRules`, a search does not
read a file that a link takes out of the folder searched (it names it, so the model can ask with `ReadFile`); with them,
`MayReturnContent` is asked about the matched path and about where the link leads, which may lie outside the folder searched.
`load_skill` does not follow a link out of a skill. Links that loop are never allowed. When the working directory is itself on a network share, links are
followed within that share; no other network name is opened to look for links. The check is made before the tool opens the
file, so a link changed in between is not seen, and a hard link is an ordinary file.

**Edit** — Allow `src/**/*` and `tests/**/*`; Ask on `*.json`, `*.yaml`, `*.yml`

**Bash** — Allow the exact line `git status`; Deny `rm -rf *`, `sudo *`, `curl * | *sh*`. Every other command is asked about unless
a rule denies it. `git`, `dotnet`, `npm` and `cargo` are not allowed with any arguments, because each of them starts other programs
from its arguments. To allow more, add a rule per command you accept, knowing what that command can run:
`permissions.Bash.Add(new PermissionRule { Pattern = "dotnet build", Action = PermissionAction.Allow })`.

An allow rule covers one command as written. A line that either shell the tool runs (`cmd.exe`, `bash`) could read as more
than that - `;`, `&`, `|`, `<`, `>`, a line break, a backtick, `$(`, `${` or `$[` - is asked about, even inside quotes (the
line is not parsed). Two rules are taken at their word: one that is the exact line, also beside a broader `allow` rule of the same
priority, and one made only of `*`. A `deny` or `ask` rule is matched against the whole line and against each command
it can see the line run: the pieces between those operators and inside `( )`, `{ }` and substitutions; each piece as written
and again behind every prefix that runs what follows it (`if`/`while`/`until`, `!`, `VAR=value`, `env`, `sudo`, `nice`,
`timeout`, `xargs`, `nohup`, `time`, `exec`, `eval`, `call`, …, and for a program that runs its arguments, after any of its
own options); and the string a literal `sh|bash -c`, `cmd /c` (after other
switches) or `pwsh -Command` is given, at any path. So `deny: git tag*` refuses `git status && git tag v2`,
`FOO=1 git tag v2` and `sh -c "git tag v2"`. The stricter verdict wins, unless the line is allowed by its exact text or by a rule made only of
`*` at a higher priority; a piece no rule names does not fall to the default action. Quotes are not parsed, so text after an operator
inside a quoted argument is read as a command too (`git commit -m "fix; sudo handling"` meets `deny: sudo *`). This is not a
sandbox: what a program builds and runs from its arguments (`git -c alias.x=!cmd`, encoded or generated commands, a prefix
this list does not name) is not seen - where a command must never run, do not offer the shell, or allow only named commands
and leave the default at `ask` or `deny`. A pattern is matched from the start of a command, so flags it does not place are
not found: write `git push *--force*` to refuse `git push origin main --force` as well as `git push --force`. What the program itself then does is not judged:
`git -c alias.x=!cmd x` runs another program and `git log --output=file` writes one.
`Bash` rules are matched against text; they do not confine what an allowed program does. `git show HEAD:.env`,
`git mv secrets public` or `dotnet run` read and move whatever the process can, and the `Read` and `Edit` rules and
`FileToolOptions.ReadRules` govern the **file tools only**. Where a file must stay unreadable to the model, do not offer the
shell, or deny `ExecuteCommand` under `Tools`.

Before any `Bash` rule, a few commands are refused outright and no rule can allow them: `rm -rf /` (or `/*`), a pipe straight into `sh`, `bash`, `zsh` or `dash`, `dd` or `>` onto a disk device, `mkfs`, `fdisk`, `format X:`, `chmod 777 /` and the fork bomb. They match the command itself — `rm -rf /tmp/build`, `| sha256sum` or `| sudo bash` are judged by the rules. Of the built-in rules, `curl * | *sh*` denies a pipe from `curl` into anything with `sh` in its name, `| sudo bash` and `| sha256sum` alike.

**McpTools** — Allow tools matching `*_help`, `*_get`, `*_list`. MCP tools keep the names their servers give them, so
these rules reach a tool the policy knows to be an MCP tool: one a connected plugin listed
(`IMcpPluginManager.IsMcpTool` — `AddIronHiveAgentApprovalGate()` wires the registered manager; without DI,
`new ToolCallPolicy(permissionConfig, manager.IsMcpTool)`), or any `mcp__*` name. Patterns match the tool's own name
(`summarize`, `*`).

**Tools** — every other tool, matched by function name: Allow the read-only built-ins
(`ListDirectory`, `GlobFiles`, `GrepFiles` and their snake_case spellings)

**Paths are judged as the tools will open them.** `Read` and `Edit` patterns match the path
*relative to* `PermissionConfig.WorkingDirectory` (default: the current directory — the file tools'
default too; `PermissionConfigLoader.LoadFromDefaultLocations(dir)` sets it to `dir`) after `.` and
`..` are resolved, so `src/a.cs`, `docs/../src/a.cs` and its absolute path get one answer, and
`src/../../x` is not covered by a rule for `src/**`. A path that resolves **outside** the working
directory is not covered by `Read`/`Edit` at all: `ExternalDirectory` rules decide (patterns match the
absolute path with `/` separators), else `DefaultAction`. `ListDirectory`, `GlobFiles` and `GrepFiles`
answer to the `Read` rules for the directory they are pointed at, as well as to their tool-name rule - the directory,
not what lies under it: `read: .config-folder/** deny` says nothing about `.`, so a search from `.` is allowed. What the
tools then show and read is left to `FileToolOptions.ReadRules`; pass the rules of the same evaluator:
`new FileToolOptions { ReadRules = new PermissionEvaluator(permissions).ToReadRules() }`. A denied folder is then neither
listed nor searched. A path the rules only ask about stays visible, but `GrepFiles` does not return its lines - `ReadFile`
would ask first - and its result names the files it did not search. The exception is a search that was itself asked about
(a folder outside the working directory, or one a rule asks about): files under that folder asked about on the same terms are
covered by that answer, so keep the approval gate in front of the tools. A `tools:` denial of `ReadFile` refuses that call
and is not a `Read` rule - deny `GrepFiles` too where no content may be returned. `EditFile` and the source of `MoveFile` answer to the `Read` rules as well as to the `Edit` rules, because an edit's
answer tells what a file holds and a move takes it to a path that may be read freely. A rule in `Tools` that names a file tool
(`ReadFile`, `WriteFile`, `EditFile`, `DeleteFile`, `MoveFile`, either spelling) and denies it refuses the call whatever the path
rules say; a `DefaultAction` of `Deny` is not such a rule - the path rules still decide for those five.
Give the permission layer the same working directory you give the tools.

**DefaultAction** — `Ask` for anything unmatched — including a tool no rule names, so an unknown
tool is asked about rather than run

**ReadOnlyTools** — names (patterns, like `Tools`) of *your* tools that only read. Planning mode offers and
permits them next to the built-in read-only tools (read, list, glob, grep, the advisor); without a declaration a host
tool never runs in Planning. This is a side-effect class, not a permission: `Tools` still decides `Allow` / `Ask` / `Deny`.

**AskBeforeDelete** — `true` (default): deleting a file the `Edit` rules allow still asks. `false`: the `Edit` rules
decide deletes as they decide writes.

**RestrictedBy** — a second, complete `PermissionConfig` every call has to pass as well (set in code; default `null`). Use it for
rules from a source that may tighten but must not loosen yours, such as a repository's own permission file:
`userRules.RestrictedBy = repositoryRules`. Each set judges the call on its own - its priorities, its `DefaultAction`, its
`AskBeforeDelete` - and the stricter verdict holds, so an `allow` in the second set grants nothing, whatever its priority. A set
that should only add a rule or two says `default_action: allow` (and `ask_before_delete: false`) for the rest; left out, its default is
to ask. Its paths are judged against the first set's `WorkingDirectory`, and its `ReadOnlyTools` do not widen Planning mode.
`ToolCallPolicy`, `ModeToolFilter`, `ToReadRules()` and `PermissionEvaluator` all follow it; an `IPermissionEvaluator` of your own that
wraps another passes on its `Layers`.

`AddIronHiveAgent()` reads a plain `PermissionConfig` registered in the container (not `IOptions<PermissionConfig>` —
`services.Configure<PermissionConfig>(...)` has no effect); with none registered, `PermissionConfig.CreateDefault()` applies.
To keep the defaults and add to them, register an edited copy:

```csharp
var permissions = PermissionConfig.CreateDefault();
permissions.ReadOnlyTools.AddRange(["read_current_tab", "list_saved_*"]);

// Override any category
permissions.McpTools.Add(new PermissionRule
{
    Pattern = "my_plugin_*",
    Action = PermissionAction.Allow,
    Priority = 5
});

services.AddSingleton(permissions);
```

`services.AddIronHiveAgentPermissions(config => ...)` registers the same way: it starts from
`PermissionConfig.CreateDefault()` and applies your changes on top (before 0.25.0 it started from an empty config and
dropped the default rules).
Its counterpart for compaction is `services.AddIronHiveAgentContext(config => ...)`, which registers the
`CompactionConfig` the container's compaction services read.

## Human Approval Gate

An `IToolCallPolicy` decides `Allow` / `Deny` / `Ask` for each call; `IHumanApprovalService` (the approver) answers
the `Ask`. The default policy, `ToolCallPolicy`, judges calls by the permission rules above; a host with its own rules (a
category table, trust tiers) registers its own `IToolCallPolicy` instead. What connects them to an actual tool call is
`ApprovalGateMiddleware`, a step of the [tool invocation pipeline](#tool-invocation-pipeline). The gate is opt-in: a
pipeline without it has no permission gate. With DI:

```csharp
services.AddIronHiveAgent();
services.AddIronHiveAgentApprovalGate();     // over the container's IToolCallPolicy, IHumanApprovalService and IModeManager

var chatClient = inner.AsBuilder().UseToolInvocationPipeline().Build(serviceProvider);
var loop = new AgentLoop(chatClient, new AgentOptions { Tools = tools });
```

Without DI: `new ToolInvocationPipeline([new ApprovalGateMiddleware(new ToolCallPolicy(permissionConfig), approvalService)])`;
pass `modeManager:` and `modeToolFilter:` too to enforce Planning mode.

**Planning mode is enforced at the gate.** When the gate has an `IModeManager` (with DI: whenever one is registered —
`AddIronHiveAgent` registers it) and the current mode is `Planning`, a tool `IModeToolFilter.IsToolPermitted` does not
permit for Planning (anything but the read-only tools) is denied whatever the policy says. Only Planning: `Idle` and
`HumanInTheLoop` are interaction states, so a host that never fires a mode trigger is not affected.

Then the gate runs `IToolCallPolicy.Evaluate` and acts on `RiskAssessment.Verdict`:

| Verdict | What happens |
|---|---|
| `Allow` | the tool runs |
| `Deny` | the tool does not run; the model receives `Permission denied: <reason>` as the result |
| `Ask` | `IHumanApprovalService.RequestApprovalAsync` is called; approval runs the tool (with `ModifiedArguments` applied if the approver edited them), rejection returns `Approval rejected: <reason>`, and `ApprovalResult.Defer(note)` returns `AwaitingApproval` — the call did not run, its outcome comes in a later message (the approver delivers it) |

A refusal is always a tool *result*, never an exception, so the model can read it and change course.
To leave a tool the rules can never let through out of what the model is offered, ask
`IToolCallPolicy.RefusesEveryCall(toolName)` when you build the tool list: `true` means no call of it can run, whatever its
arguments; one path or command that may be allowed or asked about makes it `false`.
An `Ask` verdict with **no approval service registered is refused**, not passed through — a gate that
lets "ask" through when nobody can be asked is a silent no-op. Either register an
`IHumanApprovalService`, set the rule (or `DefaultAction`) to `Allow`, or leave the gate out. A service that finds nobody to
ask (no terminal, no connected client) returns `ApprovalResult.NobodyToAsk(reason)`: the call is refused as
`ApprovalUnavailable`, which a reader can tell from a person's «no» (`Rejected`). The gate asks every time and
remembers nothing; see [Remembering «always approve»](#remembering-always-approve). An approver that judges one act at a time (a classifier or judge model answering for a person) returns `ApprovalResult.ApproveThisCallOnly()` (`ApprovalResult.ThisCallOnly`): its yes covers that call only, and a policy wrapped around the service must not widen it to the calls that follow. `ApprovalRequest.CallId` carries the
call's id, so an approver on a wire can pair its request with the call's start and end events. `ApprovalRequest.DelegatedBy`
names the delegate that asked when the call comes from a delegated run (`DelegationTools` enters
`DelegationScope.Enter(name)` around the run; nested delegation reports the innermost agent), and is null for the
session's own calls — a delegated agent's tools go through the same approval path, and this is how the person can tell who
wants to run them. A host with its own delegation tool enters `DelegationScope` the same way.
`ApprovalRequest.DeclaredHints` is what the tool's MCP server says about it (read-only, destructive, idempotent, reaches
outside) — null where the server said nothing, never the protocol's default. Show it to the person; it is the server's claim,
so it is a reason to ask, not a reason to allow. `ToolInvocationHints.GetDeclaredHints(tool)` reads the same when you build
your own policy.

Steps registered after the gate run only for calls it let through. The Ironbees adapter (`ChatClientFrameworkAdapter`,
`IronHive.Agent.Ironbees`) runs its own tool loop through the same pipeline, so a verdict means the same thing on both
paths; `AddIronbees` turns the gate on for the container's pipeline.

### Remembering «always approve»

Wrap your approver in `RememberingApprovalService` and an `ApprovalResult.AlwaysApprove` answer lasts for the calls to come:

```csharp
var memory = new ApprovalMemory();           // how long an «always» lasts: keep one per request, conversation or process
var approver = new RememberingApprovalService(
    approvalService,                         // asks the person
    memory,
    request => BuiltInApprovalScopes.For(request, workingDirectory));

foreach (var allowed in memory.List())       // what is allowed now
{
    Console.WriteLine($"{allowed.At:t} {allowed.Label}");
}

memory.Forget(memory.List()[0].Key);         // take one back; Clear() takes all back
```

Register `approver` as the container's `IHumanApprovalService`, or hand it to `ApprovalGateMiddleware`. The rules are read first: a
call they deny is refused whatever was allowed.

The function says what «always» covers for a call. `null` means the call is asked about every time. Your approver receives the
answer as `ApprovalRequest.AlwaysCovers`, so it can show the person `Description` before they choose, and leave the choice out
when it is `null`. `BuiltInApprovalScopes.For` covers one folder for the file and directory tools, one exact command for the
shell, and the whole tool for anything else. A link is followed: a file that really lies elsewhere is not covered by the folder it
is named in, and the person reads where it leads. Write your own for another unit:

```csharp
// One yes for every tool of an MCP server, and nothing else.
ApprovalScope? ByServer(ApprovalRequest request) =>
    request.ToolName.Split("__") is ["mcp", var server, _]
        ? ApprovalScope.Of($"server:{server}", $"the server {server}", $"every tool of {server}")
        : null;
```

A scope can need several things at once: a command line with one item per command is covered only when each of them is allowed.
A yes with `ThisCallOnly` or with edited arguments is never remembered.

### Showing the approver what the model weighed (opt-in)

A person asked to approve a call sees what the pipeline verified - the tool, its arguments, the risk assessment - and the
policy's description. To let them also see what the *model* weighed, add the tool to the loop:

```csharp
var tools = new List<AITool> { /* your tools */ ApprovalProposalTool.Create() };
var loop = new AgentLoop(chatClient, new AgentOptions { Tools = tools });
```

The model then calls `propose_for_approval` in the same step as the call that needs approval - naming that call's tool, with up
to 5 options (`id`, `label`, `rationale`), the id it recommends, or one question when it cannot recommend. For a call the policy
asks about, the gate hands the approver `ApprovalRequest.ModelProposal` (a `ModelAuthoredProposal`; null for every other call,
and always null in a loop without the tool). Read it as the model's *claim*:

- It is **information only**. The policy verdict is reached first and a proposal never changes it, never replaces the approval and
  never reaches `Description`, `Arguments` or `RiskAssessment`. Text in a tool result never becomes a proposal - only a call to
  the proposal tool does.
- Show it **apart** from the verified fields, as **plain text**: never as markup or a link, whatever it contains. The shape is
  closed (`ModelAuthoredProposal.MaxOptions` and the length constants); control and formatting characters (such as a
  right-to-left override) are removed, but links are not detected - rendering as text is the host's part.
- A proposal belongs to a call only when that is unambiguous: it names the call's tool, the step holds exactly one call to that
  tool, and exactly one valid proposal names it. Otherwise the call has none. A proposal that breaks the shape (too many options,
  a missing or repeated id, a recommendation naming no option) is not kept, and the tool's answer tells the model why.
- **Tell the model which calls need approval.** It cannot know which of its calls the policy asks about. Measured against a real
  model: it proposed for every call when the instructions named the tool ("Every WriteFile call needs the user's approval. In the
  same step as each WriteFile call, also call propose_for_approval with tool set to WriteFile, the alternatives you weighed and
  your recommendation"), and for none when they only said approval *may* be needed, or said nothing. The order of the two calls
  within the step does not matter - a model that writes first and proposes after is read the same.
- **With a permission file, `propose_for_approval` needs no rule.** A file that writes rules for other sections only (say `mcp_tools`)
  does not make the engine ask a person about the proposal tool - nor about `advisor`, `retrieve_tool_result` or `load_skill`, the other built-in
  tools that name no path of yours: with no `tools` rule about them they are allowed where the default action would only ask. A `tools` rule
  on the name (`allow`, `ask` or `deny`) and `default_action: deny` still win.
- **When the approval is an MCP server's question, not the engine's `Ask`** (the tool is allowed by the policy and the server answers
  the call with an `input_required` URL-mode elicitation, e.g. an external approval gate): the same proposal is on
  `McpCallInfo.ModelProposal`, the call-aware argument of `IMcpElicitationHandler.ElicitAsync(pluginName, call, request, ct)`.
  Same rule (the step's one valid proposal naming that call's tool), same bounds, read only when a handler is registered; it is
  null when the call is not tied to one in-flight call. A call the model makes to a tool from `GetToolsAsync` is tied to its
  call id the same way as one made through `CallToolAsync` (with a handler registered, the listed tools register the call while
  they run; their `GetService<McpClientTool>()` still answers). Show it as the model's claim, apart from the server's own message.
- To take the proposal from somewhere else, register your own `IApprovalProposalSource` (or pass one to
  `ApprovalGateMiddleware`); build its result with `ModelAuthoredProposal.TryCreate` so the bounds hold. Without DI, a custom
  loop calls `ApprovalGate.DecideAsync(tool, arguments, callId, proposalFactory, ct)`.

## Post-Turn Seam

The loop knows what a turn actually did — which tools it called, with what arguments, and what came
back — because it assembles exactly that to build the turn's history message. `ITurnObserver` hands
that record over instead of dropping it, so a consumer can check the model's closing narration against
it rather than rebuilding the correlation outside the loop.

```csharp
public sealed class ClaimChecker : ITurnObserver
{
    public ValueTask<string?> OnTurnCompletedAsync(TurnRecord turn, CancellationToken ct)
    {
        var claimedItSent = turn.Content.Contains("message sent", StringComparison.OrdinalIgnoreCase);
        var actuallySent = turn.ToolCalls.Any(c => c.ToolName == "send_message");

        return ValueTask.FromResult<string?>(
            claimedItSent && !actuallySent ? "_(no message was sent this turn)_" : null);
    }
}

var loop = new AgentLoop(chatClient, options, turnObservers: [new ClaimChecker()]);
```

**Observe and append, never edit.** The observer runs once the turn is complete, which on
`RunStreamingAsync` means every text delta has already been yielded and rendered — there is nothing
left to amend. What an observer returns is appended *after* the turn's output, identically on both
entry points, so a check does not silently stop firing when a consumer switches to streaming:

- `RunAsync` — appended to the end of `AgentResponse.Content`, and also exposed on its own as
  `AgentResponse.Addendum` so it can be told apart from the model's own words.
- `RunStreamingAsync` — carried as `AgentResponseChunk.Addendum` on the final chunk (the one that
  also carries `Turn`), never as a `TextDelta`, so a consumer that concatenates text deltas gets the
  model's words only and can render the note separately. (Before 0.11.0 it rode as the final chunk's
  `TextDelta`; a consumer that only summed text deltas saw it folded in.)

An addendum reaches the consumer, **not the conversation**: it is never written into history, because
the model did not say it and feeding a fabricated assistant utterance back into the next turn's
context would be worse than the claim it corrects.

`ThinkingAgentLoop` implements the same seam — it is a peer implementation of `IAgentLoop`, not a
wrapper around `AgentLoop`.

### Long single-message tasks

One user message followed by many tool rounds — read a document section by section, walk a folder — is one user turn,
so masking by user turns keeps every result of it at full size until the window overflows. Give recent results a **size
budget** instead, and let every model call of the turn pass through the context manager:

```csharp
var contextManager = ContextManager.ForModel("gpt-4o", new CompactionConfig
{
    ObservationMaskingProtectedTokens = 8_000,   // results past the newest 8k tokens become "[Masked: read_section {…} result, …]"
});
var client = chatClient.AsBuilder()
    .UseToolInvocationPipeline(ToolInvocationPipeline.CreateDefault())
    .UseToolRoundContext(contextManager)      // inside function invocation: sees each round
    .Build();
var loop = new AgentLoop(client, options, contextManager: contextManager);
```

Building the pipeline before the manager exists (a `ChatClientFactory` decorator shared by every client it creates)?
Add `.UseToolRoundContext()` with no argument after `UseToolInvocationPipeline()`; the loop binds its own `ContextManager`
when it is constructed over that client.

The budget is size, not rounds: a round of short results (a write answering "ok") costs little and does not push out the
larger reads before it, and the newest round's results are not masked. Pick the budget from the window when you
know it (a quarter of it, say) and a fixed size when you do not. A placeholder names the call — tool and arguments — and
says the content is no longer visible and that the tool can be called again with the same arguments, so a model that needs
it re-reads rather than guesses; a masked result keeps the same text on later rounds. The tool calls stay, so the model
still knows what it read; only results longer than `ObservationMaskingMinResultLength` are replaced, and only in the
request — `History` keeps them in full.
`ToolRoundContextChatClient` also applies tool-result compaction (`EnableToolResultCompaction`) per round.

The result of `load_skill` is instructions, not an observation, so neither step touches it: the newest of them stay whole as long
as together they fit a quarter of the window (`UnreducedToolResultTokens`). Add your own tools that return instructions to
`CompactionConfig.UnreducedToolResults`.

### Answers keep their question

When older conversation is compacted, a short reply («No.») and the assistant question before it are one unit: kept together, or
summarized together with one line per question and its answer. For a conversation whose important content is of another kind, say
what the summary has to preserve with `CompactionConfig.SummaryInstructions`; it replaces the built-in instructions.

The summary gets a quarter of what it replaces, up to half the compaction target and 2,000 tokens; the oldest user messages join it when they do not fit
beside it. On a small window that is still little: compacted to half its length, a short interview keeps most of its answers, not all of them.

When the window is known (`MaxContextTokens`, the model catalog, or learned from an overflow), the client also keeps a turn
from filling it, with or without a budget of your own: once a request - messages, instructions and tool definitions - passes
70% of the window, older results are masked until the newest fill 35% of it, and if that is not enough the older conversation
is compacted to half the window, which may call the summarizer. When the model asked for so much in one round that this is not
enough, the results of that round share what is left: small ones stay whole, larger ones keep their beginning and end, and the
note between them says what was left out (with `CompactedResultTool` registered, also how to read it). The local token count is corrected by what the provider reported
for the request before, so a tokenizer that cuts finer does not fill the window unnoticed. The latest user message is kept word for word. The rounds that follow start from the shortened messages, so
the beginning of the prompt stays the same and the provider's cache keeps working. `CompactionConfig.MakeRoomInsideTurn = false`
turns it off.

### Capping one turn's tool rounds

`FunctionInvokingChatClient.MaximumIterationsPerRequest` belongs to the client, so every turn that runs through it shares
one number. To bound a single turn lower — a quick lookup next to long tasks — put `UseTurnLimits()` directly under function
invocation and give that turn's options a cap:

```csharp
var client = chatClient.AsBuilder()
    .UseToolInvocationPipeline(ToolInvocationPipeline.CreateDefault(), c => c.MaximumIterationsPerRequest = 25)   // the ceiling for every turn
    .UseTurnLimits()                                                             // inside function invocation, above UseToolRoundContext
    .Build();
var loop = new AgentLoop(client, options);

var lookup = await loop.RunAsync("what is in config.json?", new ChatOptions().WithMaxIterations(3));   // ends after 3 tool rounds
var task = await loop.RunAsync("migrate the project");                                                    // runs to 25
```

At the cap the turn gets one more model call **without tools** and ends on its text answer, as at the client's own cap;
`StopReason` is `StepLimit` (and `AgentOptions.WrapUpAtStepLimit` applies). The client's value stays the ceiling: a turn
cap above it changes nothing. The cap is read from the request, so two turns running through one client at the same time keep
their own. Without `UseTurnLimits()` in the pipeline the value is ignored, and so is `StopReason`'s knowledge of it. After
host-run tools (`ContinueAsync`) the cap counts the rounds of the whole turn, while the client counts the continuation from zero.

### The same preparation in another pipeline

A loop that is not `AgentLoop` — your own, or a framework's that takes an M.E.AI `IChatReducer` — can send its message list
through the same manager: `chatClient.AsBuilder().UseChatReducer(contextManager.AsChatReducer()).Build()`
(`ContextManagerChatReducer`). Every call then sends the manager's preparation (tool-result compaction, observation masking,
compaction when over budget, goal reminder, instruction blocks); the caller's list is left as it is, and a list that was already
reduced reduces to the same request.

### When the context window is not known

A server that does not report its window (many OpenAI-compatible servers) leaves `MaxContextTokens` unset, and for a model
name the catalog does not know, the counter guesses 8192. Compacting against that guess summarizes far too early on a large
server. With `ToolRoundContextChatClient` in the pipeline (as above), `CompactionConfig.CompactOnOverflow` (default `true`)
waits for the server instead:

- while the window is a guess (`ContextManager.DefersCompactionToOverflow`), no pre-emptive compaction runs;
- a model call that fails with `ContextOverflowException` is compacted once (to `TargetRatio` of the window) and retried once;
  a second overflow propagates, and a streaming call is retried only if nothing was streamed yet;
- the window is learned from the error (`ContextWindow`, or else the size that overflowed as an upper bound), so later
  turns compact pre-emptively against it. `ContextManager.LearnContextWindow(tokens)` sets it directly.

Later tool rounds of the same turn reuse the compacted messages, so a turn compacts once. Set `CompactOnOverflow = false`
to keep compacting against the guess. With a known window nothing changes, except that an overflow that still happens is
caught the same way.

### Tools the host runs

Some tools can only run on the host — reading a browser tab, applying an edit in an IDE, asking the user to confirm.
Declare them without an implementation (`AIFunctionFactory.CreateDeclaration`). With function invocation on the
chat client, the loop stops at such a call: `AgentResponse.ToolCalls` names it and `History` ends with the pending
call. Run it, append the result, and continue:

```csharp
var options = new AgentOptions { Tools = [AIFunctionFactory.CreateDeclaration("read_page", "Reads one open tab's text.", schema)] };
var loop = new AgentLoop(chatClient.AsBuilder().UseToolInvocationPipeline(ToolInvocationPipeline.CreateDefault()).Build(), options);

var response = await loop.RunAsync("What is on tab web-1?", ct);
foreach (var call in response.ToolCalls)          // pending host tools
{
    var result = await host.RunAsync(call, ct);
    var history = loop.History.ToList();
    history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId!, result)]));
    loop.InitializeHistory(history);             // or a fresh loop, for a host that keeps the conversation itself
}
response = await loop.ContinueAsync(ct);         // no invented user message
```

`ContinueAsync` refuses a history that does not end with a result for every call of the last assistant message (or
with a user message, for a restored conversation) before calling the model. With `UseToolInvocationPipeline()` (not a
plain `UseFunctionInvocation()`), the results you appended then go through the pipeline's result stage (a registered
`IToolResultGuard` included) before the model reads them. Each is processed once: only the trailing tool messages are
read, and results the loop's own turns produced are skipped. Declarations keep their own name and
description everywhere the loop reads tools — Planning mode's `ReadOnlyTools`, tool retrieval, schema compression.
`OrchestratedAgentLoop` has no host tools to continue from and throws `NotSupportedException`. It also reports no
per-call records: tools run inside the Ironbees framework, whose adapter returns the agent's final text only, so its
`AgentResponse.ToolCalls` / `TurnRecord.ToolCalls` are empty even when tools ran, and its stream carries no `ToolCallDelta` or
`ToolResult` (no refusal kinds, no `ToolCallResult.Stats`). Use `AgentLoop` over a `UseToolInvocationPipeline()` client when a host
needs them.

### A host that keeps the conversation itself

A stateless host builds a loop per request, passes the conversation in, and records what the turn added.
`AgentResponse.Messages` and `TurnRecord.Messages` (on the stream's last chunk) are exactly those messages, in order: the user
message that started the turn (none for a continuation), then the assistant and tool messages. Append them; do not diff
`History`. The loop's own sending aids are not part of the turn: a compacted history and an injected goal reminder (a second
user-role message) stay inside the loop.

```csharp
var conversation = new List<ChatMessage>();     // the host's own record, loaded from its store
var question = "What changed since yesterday?";
var loop = new AgentLoop(chatClient, options);
loop.InitializeHistory(conversation);
await foreach (var chunk in loop.RunStreamingAsync(question, ct))
{
    if (chunk.Turn is { } turn) conversation.AddRange(turn.Messages);
}
```

### Reading the record without an observer

`RunStreamingAsync` always ends with one final chunk carrying `AgentResponseChunk.Turn`, whether or
not any observer is registered:

```csharp
await foreach (var chunk in loop.RunStreamingAsync(prompt, ct))
{
    if (chunk.Turn is { } turn)
    {
        logger.LogInformation("turn used {Count} tools", turn.ToolCalls.Count);
    }
}
```

`RunAsync` already returned `AgentResponse.ToolCalls`; the streaming path used to yield tool calls one
delta at a time and nothing consolidated.

### Each tool call's outcome as it finishes

When the chat client invokes tools (`UseFunctionInvocation()`), every call's outcome is also yielded on its own
chunk the moment it arrives — for a step timeline that says "reading the page… done" without waiting for the turn:

```csharp
await foreach (var chunk in loop.RunStreamingAsync(prompt, ct))
{
    if (chunk.ToolCallDelta is { } call) ShowStarted(call.Id, call.NameDelta);
    if (chunk.ToolResult is { } done) ShowFinished(done.CallId, done.Success);
}
```

`ToolResult.CallId` is the `ToolCallDelta.Id` of the same call, and the record is the one the final `Turn` carries.

`chunk.RequestUsage` is what one model request of the turn used, on its own chunk when the provider reports it — with the tokens read from and
written to the prompt cache where it says so. The final chunk's `Usage` is their sum; a cancelled turn has only the former.

### A tool call's arguments while the model writes them

For a call whose real output is one long argument (a whole document or app), set `AgentOptions.StreamToolArguments = true`.
The loop then also yields `ToolCallDelta` chunks with `IsComplete = false` while the model writes: same `Id`,
`NameDelta` on the first, and `ArgumentsDelta` the provider's raw partial JSON. The complete chunk still follows, and that
is what tools run on. It needs a chat client built on IronHive's bridge (`generator.AsChatClient(…)`) and a provider that
streams arguments (Chat Completions, Responses, Anthropic — with IronHive 0.56.0+ Anthropic marks the tools
`eager_input_streaming`, so a long argument streams as written instead of arriving whole at the end). Off by default; a
consumer that counts calls skips `IsComplete = false` chunks.

A thinking model's reasoning streams as `ThinkingDelta` chunks while it thinks (from `AgentLoop` and `ThinkingAgentLoop`
alike), whenever the chat client returns it as `TextReasoningContent` — so a host can show that the model is thinking.
The whole reasoning is also recorded on the turn: `TurnRecord.ThinkingContent` (streaming) and
`AgentResponse.ThinkingContent` (`RunAsync`).

```csharp
await foreach (var chunk in loop.RunStreamingAsync(prompt, ct))
{
    if (chunk.ToolCallDelta is { IsComplete: false } writing) ShowProgress(writing.Id, writing.ArgumentsDelta);
    else if (chunk.ToolCallDelta is { } call) ShowStarted(call.Id, call.NameDelta);
}
```

### `ToolCallResult.Success` is `bool?` on purpose

The loop **extracts** the calls the model requested — it does not invoke them. Unless the
`IChatClient` handed to the loop was built with `UseFunctionInvocation()`, there is no
`FunctionResultContent` to correlate against and the honest answer to "did it succeed" is unknown, so
`Success` is `null` rather than a guess. A call's presence and arguments are always populated; if your
check needs the outcome too, confirm your client wraps function invocation.

A call the tool invocation pipeline refused has `Success = false` and a `RefusalKind` (`Denied`, `ApprovalUnavailable`,
`Rejected`, `AwaitingApproval`, a loop guard, `InvalidArguments`, `ResultWithheld`, `TimedOut`); a tool that ran and failed has
`RefusalKind = null`. A tool that reports failure as its *result* instead of throwing is a failure too: an MCP result with
`isError: true` (as the protocol object, as the JSON an MCP client tool returns, or as an `McpToolResult`), or whatever
`ToolInvocationOptions.FailureOf` recognises, is reported with `Success = false` and its text as `Result` — by the same
recognition the repeated-call and repeated-error guards count a failure by, so the outcome a client reads and the one the
guards act on do not disagree. `ToolCallResultFactory.Extract(response, options)` takes the options for a host that builds
turn records itself; the loops use the options of the tool invocation pipeline their chat client carries.

## Tracing

Each turn is an `invoke_agent` span; the model calls and tool runs inside it become its children when the chat client
carries Microsoft.Extensions.AI's `UseOpenTelemetry()` — below the tool invocation pipeline, so every round is traced:

```csharp
var chatClient = inner.AsBuilder()
    .UseToolInvocationPipeline(ToolInvocationPipeline.CreateDefault())
    .UseOpenTelemetry(sourceName: "MyApp.GenAI")      // chat spans
    .Build();
var loop = new AgentLoop(chatClient, new AgentOptions { Name = "librarian", ModelId = "gpt-4.1" });

// OpenTelemetry SDK: listen to both sources.
// tracing.AddSource(AgentTelemetry.SourceName, "MyApp.GenAI");
```

- `invoke_agent {Name}` carries `gen_ai.operation.name`, `gen_ai.agent.name`, `gen_ai.request.model`,
  `gen_ai.usage.input_tokens` / `output_tokens` / `cache_read.input_tokens`, `ironhive.agent.tool_calls`,
  `ironhive.agent.stop_reason`, and on failure
  `error.type` with an error status. A streamed turn is one span from the first chunk to the last.
- Microsoft.Extensions.AI starts `execute_tool {tool}` on the current activity's source, so it is reported under
  `AgentTelemetry.SourceName` too.
- No span exists while nothing listens, and message content is never recorded.

## Moving from the IronHive message loop

An app that runs its tool rounds in IronHive's `IMessageService` (`MessageRequest` with `Tools`) moves to `AgentLoop` over
`ChatClientAdapter` (`generator.AsChatClient(model)` from `IronHive.Extensions.AI`, then `.UseFunctionInvocation()`):

| Message loop (`IronHive.Core`) | Agent loop |
|---|---|
| `MessageRequest.System` | `ChatOptions.Instructions` or a system message in the history |
| `MessageRequest.ThinkingEffort` | `AgentOptions.Reasoning = new ReasoningOptions { Effort = … }` (`XHigh` = `ReasoningEffort.ExtraHigh`); per turn `ChatOptions.Reasoning` |
| `MessageRequest.Suggestions` / `MessageResponse.Suggestions` | `AgentOptions.Suggestions` / `AgentResponse.Suggestions` (`TurnRecord.Suggestions` on a stream) |
| `MessageRequest.MaxTurns` | `FunctionInvokingChatClient.MaximumIterationsPerRequest` (at the cap the turn ends with `StopReason = StepLimit`, or is closed by `AgentOptions.WrapUpAtStepLimit`); lower for one turn: `.UseTurnLimits()` + `ChatOptions.WithMaxIterations(n)` ([Capping one turn's tool rounds](#capping-one-turns-tool-rounds)) |
| per-result limits (`ToolOptions.OnAfterInvoke` + `TextCompactor`) | `CompactionConfig.MaxToolResultChars` (head + tail lines kept; default 30,000 characters) |
| `ToolResultBudgetMiddleware(maxTotalChars)` — a call-wide total, then tools are withdrawn | `CompactionConfig.ObservationMaskingProtectedTokens` with `.UseToolRoundContext()` ([Long single-message tasks](#long-single-message-tasks)): every round of the turn is sent with the newest results whole and older ones masked (re-readable by the same call), so the request stays bounded without cutting the model off; the round cap above ends a turn that keeps calling |

## Requirements

- .NET 10.0+

## Related Projects

- [ironhive](https://github.com/iyulab/ironhive) - LLM abstraction layer
- [ironhive-host](https://github.com/iyulab/ironhive-host) - Agent host (CLI, server, embedding) using this agent engine
- [ironbees](https://github.com/iyulab/ironbees) - Multi-agent management

## License

MIT
