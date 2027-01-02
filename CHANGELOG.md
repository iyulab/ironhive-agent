# Changelog

All notable changes to this project are documented in this file. Versions follow
[Semantic Versioning](https://semver.org/); while the major version is 0, a minor release may contain
breaking changes, and each one is marked **Breaking** with a migration note.

## [Unreleased]

### Fixed
- **Breaking (observed): on a small window a compaction's summary gets room for what it replaces.** It had what the kept messages left over, sometimes a few
  lines, while the oldest user messages stayed word for word. It now has a quarter of the messages being compacted, up to half the compaction target and
  2,000 tokens, and more of the oldest user messages join it. Large windows get the same room as before, except that `UseAnchoredCompaction` also
  reserves it there. The built-in instructions put the questions and answers first. Measured on 28 mock consultations (274 yes/no questions) and 22 written
  coding sessions (220), each compacted to half its length: a model could still tell 89% and 79% of the answers instead of 70% and 74%, and with
  `UseAnchoredCompaction` 84% and 81% instead of 76% and 79%. Migration: none; `SummaryInstructions` replaces the instructions.
- **A summary that is longer than twice what it was asked to stay under is cut to its first lines.** A model that fell into repeating itself wrote one of four times the
  window.

## [0.107.0] - 2027-01-02

### Added
- **`TransientRetryChatClient.BusyPatience`** (`UseTransientRetry(busyPatience: …)`): how long one model call waits in all for a provider that says it is busy.
- **`CompactionConfig.UnreducedToolResults`: tools whose results are instructions and are sent whole** (default `load_skill`), up to
  `UnreducedToolResultTokens` together (default a quarter of the window), newest first.
- **`CompactionConfig.SummaryInstructions` says what a compaction's summary has to preserve**, in place of the built-in instructions.

### Fixed
- **Breaking (observed): a busy provider (429, 503, 529) no longer ends a turn after one retry.** `TransientRetryChatClient` asks again for up to 30 seconds in
  all, after the wait the provider asks for or else 1, 2, 4, … seconds; a provider that asks for more than is left ends the call at once. Migration: none;
  `BusyPatience = TimeSpan.Zero` does not wait for a busy provider. `UseTransientRetry` has a new parameter before `recovery`; name that argument.
- **Breaking (observed): the text of a loaded skill is no longer cut or masked.** Tool-result compaction kept its first and last lines and observation masking
  replaced it, so on a small window a model worked from a skill with its middle missing. A skill larger than the limit above is still shortened, and so is
  one in a newest round that alone does not fit the window. The token-based compactor keeps the skill's call and result too (`ProtectedToolOutputs`).
  Migration: none; `UnreducedToolResults = []` reduces it as before.
- **Breaking (observed): compaction keeps a short answer with the question it answers.** User messages were kept and the questions summarized, which left a run of
  «No.» with nothing to say what each one answered. A reply of up to 300 characters after an assistant message that ends by asking something is now kept or
  summarized together with it, and the summary is asked for one line per question and answer. On 14 mock consultations compacted to half their length, a
  model could still tell 87% of 140 yes/no answers instead of 65% (85% instead of 66% with `UseAnchoredCompaction`). When room is short, answered questions
  join the summary before other user messages do. Migration: none.

### Dependencies
- Re-pinned `ModelContextProtocol` 2.4.1 -> 2.5.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.33.0 -> 0.34.0.
- Re-pinned sibling package(s) `FluxCurator.Core` 0.27.0 -> 0.30.0, `WebFlux` 0.35.0 -> 0.36.0.

## [0.106.0] - 2026-12-30

### Fixed
- **Breaking (observed): one round of several tool calls no longer overflows a known window.** The results of the newest round were always sent whole, so seven
  file listings asked for at once made a request of 17,800 tokens for a window of 16,384. When masking and compaction are not enough, the results of that round
  now share what is left: small ones stay whole, larger ones keep their beginning and end around a note that says what was left out and, with
  `CompactedResultTool`, how to read it. A request the server refused as too long is shortened the same way before the one retry. Migration: none;
  `CompactionConfig.MakeRoomInsideTurn = false` sends the round whole as before.
- **`retrieve_tool_result` returns at most a quarter of a known window per read, less beside a large prompt.** With the default limit of 30,000 characters one read could
  fill a small window. A longer result is read in parts, as before.
- **`retrieve_tool_result` gives the right result when a server uses a call id again.** Some servers start their ids again on every response; the second result under an
  id was kept only when it was longer than the first, and otherwise the first came back. It now has an id of its own.
- **A shortened tool result keeps its `Exception`, annotations and additional properties**, so a failed call still reads as failed. `RawRepresentation` is dropped, as before.

### Dependencies
- Re-pinned sibling package(s) `FluxCurator.Core` 0.25.0 -> 0.27.0, `FluxGuard.Remote` 0.32.0 -> 0.33.0, `IronProw.Core` 0.25.11 -> 0.26.0, `TokenMeter` 0.23.0 -> 0.24.0, `ToolCallParser` 0.7.0 -> 0.8.0, `WebFlux` 0.34.0 -> 0.35.0.

## [0.105.0] - 2026-12-29

### Security
- **Breaking (observed): deep research opens public internet addresses only: `DeepResearchOptions.PublicAddressesOnly`** (on by default). Search results decide
  which pages it reads, and a result could name, resolve to or redirect to a loopback, private or cloud-metadata address. Such a page is not requested; it is
  reported as not opened, with the reason. Migration: set it to `false` for an app that reaches the internet through a proxy (no proxy is used to read pages
  while it is on) or that researches an intranet. With `UseWebFluxPackage` it turns on
  `WebFluxConfiguration.Http.PublicAddressesOnly` for the whole app.

### Fixed
- **Breaking (observed): `HttpTimeout` and `MaxRetries` of deep research reach the clients that send its requests.** Both were built with an unnamed
  `HttpClient`, so neither option had an effect on them. A page that answers 5xx, 408 or 429, or does not connect, is now tried again up to `MaxRetries` times
  within `HttpTimeout`. A search query is repeated by the search step, as before. Migration: `MaxRetries = 0` tries once.
- **Breaking (observed): cancelling deep research while a page is read throws `OperationCanceledException`.** It was reported as a page that timed out.
  Migration: none for a caller that already handles its own cancellation.
- **Breaking (observed): a tool call cut off at the output limit is reported as refused, with `RefusalKind` `InvalidArguments`.** The model already read that
  refusal, but the turn's record said that the tool had failed and named no kind. Migration: count such a call as refused, not as failed.

### Dependencies
- `WebFlux` 0.33.0 -> 0.34.0.

## [0.104.0] - 2026-12-28

### Added
- **«Always approve» can be remembered for you: `RememberingApprovalService`.** Wrap any `IHumanApprovalService` in it with an `ApprovalMemory`
  (list what is allowed, take one back, clear; it lasts as long as you keep it) and a function that says what «always» covers for a call.
  `BuiltInApprovalScopes.For` is one for the built-in tools: a folder (a link is followed, so a file that really lies elsewhere is not covered by it), an
  exact command, or a whole tool. `ApprovalRequest.AlwaysCovers` tells the approver
  what to show the person. Off until you wrap your approver.
- **An approval request says what the tool's MCP server declares about it: `ApprovalRequest.DeclaredHints`** (read-only, destructive, idempotent, reaches
  outside; `null` where the server says nothing). `ToolInvocationHints.GetDeclaredHints(tool)` reads the same for any tool. It informs the person and changes
  no verdict.
- **An approval service can say that it had nobody to ask: `ApprovalResult.NobodyToAsk(reason)`.** The call is refused as
  `ToolCallRefusalKind.ApprovalUnavailable`, so a program reading the run does not take it for a person's «no» (`Rejected`), which was the only answer such a
  service could give. The message of that kind now begins «Approval required but there is nobody to ask:».
- **An app can start its stdio MCP servers without its own credentials: `McpPluginManager.WithheldEnvironmentVariables`** (unset by default: a server
  inherits every variable of the app, a provider's API key included). It names the variables to leave out and is asked each time a server is started. A
  variable the plugin's own `env` sets is still passed, and so is one it names in the new `inheritEnv` (`McpPluginConfig.InheritedEnvironment`).
- **A model stuck on one call can think about it: `ToolInvocationOptions.ReasoningWhenRepeating`** (off by default). The one request after a repetition
  refusal runs at that reasoning level when its own level is lower, and the next goes back. For a model that runs with reasoning off, a refusal alone often
  changes nothing. It applies to requests that set a level.

### Changed
- **Breaking (observed): a turn ended because its tool calls were cut off at the output limit says `OutputLimit`.** It said `ToolTerminated`, as for a model that
  repeats a mistake, so a caller could not tell that the limit was too low. Migration: handle `TurnStopReason.OutputLimit` there; raise `MaxOutputTokens`.
- **Breaking (observed): coming back for the same result a third time is refused once before it ends the request.** The model reads that it already has the
  result and can go on; the second refusal (`MaxRefusedRepeats`), of that call or right after it of another one, ends the request as before. Migration: `MaxRefusedRepeats = 1` ends it at once, for the
  repeated-call guard too.

### Security
- **Breaking (observed): a variable the shell tool removes takes its copies with it.** `RemoveEnvironmentVariables` hid a value by name only, so a line
  such as `BACKUP=${OPENAI_API_KEY}` in a `.env` file the host loaded gave the key to every command. A variable that equals a removed value (8 characters or
  more) or contains one (16 or more) is removed too; a value that is a folder takes nothing with it. `WithheldEnvironmentVariables` does the same for an MCP
  server. Migration: name a variable that commands need in the new `ShellToolOptions.KeepEnvironmentVariables`; a server names it in `inheritEnv`.

### Fixed
- **Re-reading a file after each edit no longer ends a request when the edits flip it between two contents.** The repeated-result guard counted every
  earlier read with the same content, so read, edit, read, undo, read ended the request on the third match with advice about masking. It now counts only
  the reads since the content last changed.
- **A model stuck on a refused call in an Ironbees agent is stopped.** `ChatClientFrameworkAdapter` recorded a refusal as plain text, so
  `MaxRefusedRepeats` never counted one and the agent repeated the call to its turn limit.
- **The README's tool examples use `UseToolInvocationPipeline`.** They showed a plain `UseFunctionInvocation()`, which runs the tools without the loop
  guards, the argument check, the approval gate and the retry of a request that offers tools. If your pipeline was copied from them, change that line.
- **A temporary file with a sign-in's tokens does not stay behind** when the process ended while it was writing them: the next write of that sign-in removes it.

### Dependencies
- Re-pinned sibling package(s) `FluxCurator.Core` 0.22.0 -> 0.25.0, `IndexThinking` 0.34.1 -> 0.34.2, `IronHive.Abstractions` 0.89.0 -> 0.90.0, `IronHive.Extensions.AI` 0.89.0 -> 0.90.0, `IronProw.Core` 0.25.9 -> 0.25.11, `TokenMeter` 0.21.0 -> 0.23.0, `WebFlux` 0.32.1 -> 0.33.0.

## [0.103.0] - 2026-12-24

### Added
- **A model can ask for a tool that tool retrieval left out: `ToolRetrievalOptions.ToolSearch`** (off by default). A request that did not send the whole
  catalog then also offers the read-only tool `search_tools(query)`. It answers with the best matches among the tools not sent, and the model can call them
  from its next step on, through the same approval as any tool. Tools the model called this way are carried into the next request within `StickyToolLimit`.
  `ToolSearchOptions` sets how many a search returns, the score a match needs and a limit per turn. The name `search_tools` is reserved: with a tool of your
  own of that name, or without a function-invoking client in the pipeline, nothing is offered.
- **`IToolAvailability`: an app names the tools a model may not have, and why.** Set as `ToolSearchOptions.Availability`; such a tool is never sent or
  callable, and a search says that it exists but is not permitted here, with the reason.

### Changed
- **`EmbeddingToolRetriever` embeds only tools that are new or whose text changed.** Asking about part of the catalog no longer shrinks the index for the next
  request, and concurrent callers share it safely. `RebuildIndexAsync` still replaces it.

### Dependencies
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.87.0 -> 0.88.0, `IronHive.Extensions.AI` 0.87.0 -> 0.88.0.
- Re-pinned sibling package(s) `IronProw.Core` 0.25.7 -> 0.25.8.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.88.0 -> 0.89.0, `IronHive.Extensions.AI` 0.88.0 -> 0.89.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.33.3 -> 0.34.0, `Ironbees.Core` 0.33.3 -> 0.34.0, `IronProw.Core` 0.25.8 -> 0.25.9.

## [0.102.0] - 2026-12-23

### Added
- **`AgentResponseChunk.RequestUsage`: what each model request of a streamed turn used, as soon as the provider says so.** A turn that is cancelled or fails has
  no final chunk, so until now nothing told what it had spent. The final chunk's `Usage` is their sum: add up one or the other.
- **The model can leave a command running: `ShellToolOptions.Background`.** Give the built-in tools a `BackgroundCommands` and `ExecuteCommand` takes
  `background=true`: it answers at once with an id, and `ReadCommandOutput` and `StopCommand` read and stop the command. Dispose the holder when the run or
  session ends; what still runs is stopped then, with the processes it started. Without a holder the tools are as before.
- **`ReadFile` shows an image to a model that can see it: `FileToolOptions.ReadsImages`.** For a PNG, JPEG, GIF or WebP file, told by its content, the result
  is the image. The host answers whether the provider and model in use take one; by default nothing is shown and the call says that the file is an image.
- **`CompactionConfig.MakeRoomInsideTurn` (default on): a long turn no longer runs into a window that is known.** History was prepared once per turn, so a
  single task of many tool calls filled the window and ended there. At 70% of the window older tool results are masked, then - if that is not enough - older
  conversation is compacted; later rounds start from the shortened messages, so the prompt cache keeps working. Tool definitions count too, and the size the provider
  reported for the request before corrects the local count. Needs
  `UseToolRoundContext()` in the pipeline; a window that is only a guess is not acted on.
- **`TokenUsage.CacheWriteInputTokens`, and `+` to add two usages.** Tokens written to the prompt cache are now part of the cost at their own rate; a session's
  estimated cost, and a budget in money, counted them as plain input, which is less than Anthropic charges.

### Changed
- **Breaking: `TokenUsage.CachedInputTokens` is `long?`, null when the provider did not report it.** A provider that says nothing and one that reports no cache hit
  both read as 0. Migration: `usage.CachedInputTokens ?? 0`.
- **`FileToolOptions` and `ShellToolOptions` are records**, so a host can take one and change a property with `with`.
- **Compaction without a summary model keeps what was said and called.** `[N earlier messages omitted]` was all that stood for them, so an agent working through
  a list no longer knew what it had done and started over. Under that line there is now one line for each text and tool call, newest kept first; tool results are
  not in it. Protected tool outputs give up to a quarter of the target for it, and for a model's summary.
- **`ReadFile` refuses a binary file of any size.** Only one over 1 MB was refused; a smaller one came back as unreadable characters.

### Fixed
- **After a context overflow in the middle of a turn, the task is still in the retried request.** With a large system prompt or a large newest tool result, compaction
  could replace the user's message with a note that earlier messages were left out.

## [0.101.0] - 2026-12-23

### Added
- **`UnknownFieldPolicy.Accept` also takes the other liberties of skills written for Claude Code.** A `name` that is not the folder's or is missing, a missing
  `description` (the first line of the body stands in), `when_to_use` (added to the description) and a list in `allowed-tools` no longer keep the skill out. The
  default, `Reject`, still follows the specification.

### Fixed
- **`load_skill` runs without an approval, and in planning.** The tool reads only inside the folder of a skill the host itself offered, but no rule spoke for
  it, so each use was asked about - and refused where nobody can answer, which left the skills of an unattended run unread. A rule of your own for
  `load_skill` still decides.
- **A delegated agent reads the text of a tool result that is a list of content.** An MCP tool that answers with several parts, or with an image, was given to
  the delegated model as the name of a .NET type; it now reads the text parts, with each image named, as the session's own agent does.

### Dependencies
- Re-pinned sibling package(s) `TokenMeter` 0.20.0 -> 0.21.0.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.86.1 -> 0.87.0, `IronHive.Extensions.AI` 0.86.1 -> 0.87.0.
- Re-pinned sibling package(s) `IronProw.Core` 0.25.6 -> 0.25.7.

## [0.100.0] - 2026-12-22

### Added
- **A set of permission rules can be restricted by a second one that can only tighten it: `PermissionConfig.RestrictedBy`.** Each set
  judges a call on its own and the stricter verdict holds, so an `allow` in the second set grants nothing whatever its priority,
  and its default action and `AskBeforeDelete` count too. It is for rules that come with a repository, under the rules of the
  person who runs the agent. `ToolCallPolicy`, `ModeToolFilter`, `ToReadRules()` and `PermissionEvaluator` follow it. It is set in
  code; a permission file that holds it is refused. `IPermissionEvaluator.Layers` lists the sets an evaluator answers from, with a
  default implementation (the evaluator alone), so an evaluator of your own keeps compiling; one that wraps another passes its
  layers on.

### Changed
- **Breaking: `GrepFiles` searches with a regular expression.** `error|timeout` and `^import` used to be looked for as those
  characters, and the answer was «No matches found». A line that holds the pattern as plain text still matches, so
  `items[0]` finds `items[0]`; the new `literal` argument searches for the text only. A pattern that is not a valid expression is
  searched for as text and the result says so. A line it takes too long on is named instead of being read as no match, and a
  search that spends ten seconds matching stops and says where. Code that
  calls `ToolProvider.GrepFiles` with a positional cancellation token names it now: `cancellationToken: token`.
- **`ReadFile` reads a text file over 1 MB in parts instead of refusing it.** A range of lines comes back as asked; without one, the
  first lines come back. A result stops at 50,000 characters and says which line to go on from. A binary file that large is
  still refused.

### Fixed
- **On Linux and macOS the shell tool hands the command over as written.** A `\"` inside the command closed the quotes around it, so
  `echo "a\"b"` reached the shell as something else.
- **`ExecuteCommand` refuses a negative timeout before it starts the command.** It used to fail afterwards and leave the command running.

### Dependencies
- **Security: `YamlDotNet` 18.1.1 -> 18.1.2.** A short YAML document could end the process with a stack overflow that no `catch` can stop (GHSA-r5w3-c3gf-w53h).
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.33.2 -> 0.33.3, `Ironbees.Core` 0.33.2 -> 0.33.3, `IronHive.Abstractions` 0.86.0 -> 0.86.1, `IronHive.Extensions.AI` 0.86.0 -> 0.86.1, `IronProw.Core` 0.25.5 -> 0.25.6, `WebFlux` 0.32.0 -> 0.32.1.

## [0.99.0] - 2026-12-20

### Added
- **A policy can say that no call of a tool could pass: `IToolCallPolicy.RefusesEveryCall(toolName)`.** A host uses it to leave
  such a tool out of the list it offers the model. `ToolCallPolicy` answers from the rules (a tool denied by name; a file tool or the
  shell whose rules deny every path or command, inside the working directory and outside it) and says `false` whenever a call may
  still be allowed or asked about. `IPermissionEvaluator.DeniesEvery(permissionType)` is the question it puts to the rules. Both have
  a default implementation that answers `false`, so a policy or an evaluator of your own keeps compiling.

### Changed
- **Breaking (by observation): a `deny` or `ask` shell rule now judges each command it can see a line run, not only the
  line as a whole.** `deny: git tag*` refuses `git status && git tag v2`, `echo $(git tag v2)`, `FOO=1 git tag v2`,
  `if git tag v2; then …`, `sudo git tag v2`, `eval "git tag v2"` and `sh -c "git tag v2"` / `cmd /d /c git tag v2`, which it
  used to let through under a broader allow; the stricter verdict wins and names the rule that matched, unless the line is
  allowed by its exact text (or a rule made only of `*`) at a higher priority. The README lists the forms it sees; it is not a sandbox. Migration: a line
  that reached a denied or asked command only as one step of a chain now gets that verdict - allow that exact line at a
  higher priority if it should run. Quotes are not parsed, so text after `;`, `&`, `|` or `(` inside a quoted argument (a
  commit message) is read as a command too and can be refused where it was asked about before. A pattern still matches from
  the start of a command: write `git push *--force*` to catch a flag placed after other arguments.

### Dependencies
- Re-pinned sibling package(s) `IronProw.Core` 0.25.4 -> 0.25.5.

## [0.98.0] - 2026-12-19

### Added
- **A person can sign in to an MCP server that protects itself (OAuth, per the MCP authorization specification).** Give the
  manager `McpPluginManager.SignIn` (`McpSignInOptions`: token folder, `IMcpSignInPrompt`; with `AddIronHiveAgent`, a
  registered `McpSignInOptions`) and call
  `McpPluginManager.SignInAsync(name, config)` for an HTTP entry with an `oauth` block (`clientId`, `callbackPort`, `scopes` -
  all optional; `McpPluginConfig.OAuth`) or with no block and no headers: it opens the server's sign-in page once, receives the
  answer on `http://localhost:<port>/callback`, and keeps the tokens per server URL in a file only the user reads (where the platform lets a file say so); later connections
  renew them silently. Only `SignInAsync` asks - `ConnectAsync`, retries, reloads and a connected plugin's own requests fail
  with `McpSignInRequiredException` instead (with no sign-in on disk to renew, before anything is registered with the authorization server)
  (`McpSignInOptions.SignInHint` is appended; `{plugin}` in it becomes the plugin's name). `McpSignInTokens.Exists` / `Remove`
  sign out. Sessions that share a token folder keep working when the server rotates the refresh token: one that loses a
  renewal to another uses the tokens that one wrote.

### Changed
- **Breaking: the `oauth` key of an HTTP plugin entry is read, not ignored.** Three entries that connected before are now
  refused: one with an `oauth` block on a manager without `McpPluginManager.SignIn` (the plugin fails with an
  `ArgumentException` that names it), one with an `Authorization` header (`headers` or `headerSources`) beside `oauth`, and one
  whose `oauth` is not an object (or whose `callbackPort` / `clientId` / `scopes` have the wrong shape). Migration: remove the
  block from entries that authenticate with their own headers, or give the manager `SignIn` (with `AddIronHiveAgent`, register a
  `McpSignInOptions`). The other plugins of the file
  are not affected.

### Dependencies
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.30.0 -> 0.32.0, `IronHive.Abstractions` 0.85.0 -> 0.86.0, `IronHive.Extensions.AI` 0.85.0 -> 0.86.0, `IronProw.Core` 0.25.1 -> 0.25.4, `TokenMeter` 0.19.0 -> 0.20.0.

## [0.97.0] - 2026-12-18

### Added
- **Breaking** (by observation): **what a connected MCP server says about itself now reaches the model.** The `instructions` a
  server returns on connect were dropped; they now join the system instructions, one section per plugin under its name
  (`McpServerInstructions`, registered by `AddIronHiveAgent`; `IMcpPluginManager.ServerInstructions`). One server's text is cut at
  8,000 characters (`McpServerInstructionsOptions.MaxCharactersPerServer`). On by default, so an app on `AddIronHiveAgent` whose
  MCP servers return instructions sends one more system message and lists one more `ContextManager.InstructionContributors` entry.
  Migration: `serverInstructions: false` on a plugin entry (`McpPluginConfig.ServerInstructions`) leaves that server out. A
  plugin manager that does not implement the new member offers nothing.

## [0.96.1] - 2026-12-18

### Fixed
- **An MCP tool call over HTTP is no longer cut after 100 seconds.** The plugin's `HttpClient` kept its default time limit, so a
  call whose server answers only when it is done failed at 100 s whatever the host allowed a tool call - and the server may
  have done the work. The client now has no limit of its own; connecting is bounded by `McpPluginConfig.TimeoutMs` and a
  call by the caller's token (the host's tool-call timeout).

## [0.96.0] - 2026-12-17

### Changed
- **Breaking** (by observation): **a model that keeps sending the same unusable arguments ends the request after three refusals**
  (`TurnStopReason.ToolTerminated` on a `RepeatedError` refusal; `MaxRepeatedErrors`), instead of going on until the
  iteration limit. `RepeatedErrorGuardMiddleware` now counts `InvalidArguments` refusals, and is the first of the default
  guards rather than the last. Migration: a pipeline built by hand puts `RepeatedErrorGuardMiddleware` before
  `InvalidArgumentsMiddleware` to get the same; code that reads the order of `InvocationMiddleware` expects the new one.

### Added
- **`ToolInvocationPipeline.Options` is public.** A host that runs a call outside the loop passes it to
  `ToolCallResultFactory.Extract`, so a result that `ToolInvocationOptions.FailureOf` counts as a failure is judged the same way
  there as in a live turn.

## [0.95.0] - 2026-12-15

### Added
- **An MCP result says whether the server answered.** `McpToolResult.Delivery` (`McpCallDelivery`): `Answered` — the server
  returned a result, a protocol error or a question for a person (an error result is its verdict); `NoAnswer` — the request
  may have reached the server but no answer came (a lost connection, a time limit), so nothing says what it did; `NotSent` —
  the plugin was not connected or the guard blocked the request. `McpToolResult.Error(message, delivery)` sets it; a result
  built without it says `Unspecified`.

### Changed
- **Breaking (observed result): a call whose argument does not convert to its parameter's type is refused before anything runs.** `InvalidArgumentsMiddleware` now tries each argument with the tool's own serializer options against the parameter types of `AIFunction.UnderlyingMethod` (`"ten"` for an `int`, `1.5` for an `int`, a number for a `string`). Such a call used to pass the permission gate and fail inside the marshaller with a `JsonException`. It is now a `ToolCallRefusal` (`InvalidArguments`) that names the parameter and its type, and the permission gate never sees it. A value the tool itself accepts still runs (`"10"` for an `int` under the default options, `null` for a value type). A tool with no underlying method is not type-checked. `ToolInvocationOptions.RefuseInvalidArguments = false` turns the check off together with the existing ones.

### Added
- **`ToolArgumentConversion.FindUnconvertible(tool, arguments)` tells, without running the tool, which arguments do not bind to their parameters.** It returns a `ToolArgumentMismatch` (name, type) for each. A host that catches a `JsonException` from a tool can use it to tell a call that never ran from an error the tool body threw.

### Dependencies
- Re-pinned sibling package(s) `FluxCurator.Core` 0.21.0 -> 0.22.0, `FluxGuard.Remote` 0.29.0 -> 0.30.0, `IronProw.Core` 0.25.0 -> 0.25.1, `TokenMeter` 0.18.0 -> 0.19.0, `WebFlux` 0.31.0 -> 0.32.0.

## [0.94.0] - 2026-12-13

### Changed
- **Delegation no longer needs Ironbees: a model can hand a sub-task to a fresh agent loop.** `DelegationTools` and
  `DelegationOptions` move to `IronHive.Agent` (namespace unchanged, `IronHive.Agent.Delegation`) and take a delegate,
  `IDelegateRunner`. `AgentLoopRunner` runs each call in a new `IAgentLoop` built by a callback (its own conversation,
  tools and model; disposed after the call; `MaxToolTurns` travels as the turn's tool-round cap; `ReportUsage = false`
  for a loop that already records into the parent's limiter or tracker, so its usage is not counted twice). The depth, concurrency,
  usage-limit, approval-scope and partial-answer behaviour is the same for every delegate.
  **Breaking**: `DelegationTools.Create(IAgentOrchestrator, …)` is removed from `IronHive.Agent.Ironbees`. Migration:
  `DelegationTools.Create(orchestrator, agent, options)` → `DelegationTools.Create(new IronbeesAgentRunner(orchestrator, agent), options)`
  (for a list, wrap each `DelegatedAgent`). An agent that is not loaded or has no description now fails when the
  `IronbeesAgentRunner` is created, with the same message.

### Added
- **`IDelegateRunner`, `DelegateRunResult` and `AgentLoopRunner`** (in `IronHive.Agent`) and **`IronbeesAgentRunner`**
  (in `IronHive.Agent.Ironbees`): the delegates `DelegationTools` turns into tools. A host can write its own runner.

### Dependencies
- Re-pinned `IronHive.Abstractions` and `IronHive.Extensions.AI` 0.84.1 -> 0.85.0.

## [0.93.0] - 2026-12-11

### Added
- **A running turn can take the person's message without being cancelled.** `IAgentLoop.Steer(ChatMessage)` (implemented by
  `AgentLoop`; the interface default returns `false`) accepts a user message while a turn runs and applies it at the next
  round boundary: after every tool call of the current round has finished — none is interrupted or left without a
  result — or after the answer being written. The turn then runs another round with it. Streamed turns report it as
  `AgentResponseChunk.SteerApplied`; it is kept in `History` and `TurnRecord.Messages`; the rounds it adds count against
  the turn's own tool-round cap, and a turn that reaches that cap across its rounds reports `StepLimit`. `false` means no
  turn is running. A turn that ends with calls waiting for the host, with its rounds spent, or because a tool or guard
  ended it does not run again: the next turn starts with the message. A message the turn could not apply (exception,
  cancellation) stays at the end of `History`.

### Fixed
- **A recursive `ListDirectory` outside the working directory no longer reads the same links again for every entry and
  every external-directory rule.** The walk now reads each name once, as `GlobFiles` and `GrepFiles` already did; what it
  shows is unchanged.

### Dependencies
- Re-pinned third-party packages: `Microsoft.Bcl.Memory` 11.0.0 -> 11.0.1, `Microsoft.Extensions.AI` 11.0.0 -> 11.1.0, `Microsoft.Extensions.AI.Abstractions` 11.0.0 -> 11.1.0, `Microsoft.Extensions.AI.OpenAI` 11.0.0 -> 11.1.0, `Microsoft.Extensions.Caching.Memory` 11.0.0 -> 11.0.1, `Microsoft.Extensions.DependencyInjection` 11.0.0 -> 11.0.1, `Microsoft.Extensions.FileSystemGlobbing` 11.0.0 -> 11.0.1, `Microsoft.Extensions.Http` 11.0.0 -> 11.0.1, `Microsoft.Extensions.Http.Resilience` 11.0.0 -> 11.1.0, `Microsoft.Extensions.Logging.Abstractions` 11.0.0 -> 11.0.1, `Microsoft.Extensions.Options` 11.0.0 -> 11.0.1, `ModelContextProtocol` 2.4.0 -> 2.4.1, `YamlDotNet` 18.1.0 -> 18.1.1.
- Re-pinned sibling package(s) `IndexThinking` 0.34.0 -> 0.34.1, `Ironbees.Autonomous` 0.33.1 -> 0.33.2, `Ironbees.Core` 0.33.1 -> 0.33.2, `IronHive.Abstractions` 0.83.0 -> 0.84.1, `IronHive.Extensions.AI` 0.83.0 -> 0.84.1.

## [0.92.0] - 2026-12-10

### Added
- **A host can keep a variable out of the model's commands when it learns the name after the tools are built.** `ShellToolOptions.MoreEnvironmentVariablesToRemove` is asked before each command, and `McpHeaderSources.EnvironmentVariableOf(source)` gives the variable a plugin's header source reads (`env:NAME`, with or without a scheme word). The callback's result is read while the command is being prepared, so return a snapshot or a concurrent collection. A `file:` header source names no variable: keeping the model's commands away from that file is the host's rule to write.

### Fixed
- **A retrieval alias matches a word that starts a line.** `KeywordToolRetriever` split the query only at spaces and punctuation, so a word after a line break, a tab or a non-breaking space was glued to the word before it: a Hangul alias ("규칙") never matched "규칙을" on the line after a context line, and an English alias missed a word that opened a line. Any whitespace now ends a word. Tool names and descriptions are split the same way, so a description that spans lines now counts its words one by one.

## [0.91.0] - 2026-12-08

### Changed
- **Breaking: a path that goes through a symbolic link or a junction answers to the rules for where it leads, as well as for how it is written.** `PermissionEvaluator` (so `ToolCallPolicy` and `ToReadRules()`) and `FileToolOptions.AllowedRoots` looked at the text of a path only: a link inside the working directory that points out of it gave the file tools what lies behind it. Now the stricter of the two verdicts wins. A link that leads out is `OutsideWorkingDirectory` and needs an `ExternalDirectory` rule for the real folder, and under `AllowedRoots` it needs a root for it. Deleting or moving such a link is judged the same way. Links that cannot be followed (a loop) are never allowed. `GrepFiles` no longer returns the lines of a file that a link takes out of the folder searched (it names the file instead); with `ReadRules`, the rules are asked about where the link leads as well as about the matched path (so a `MayReturnContent` of your own can be given a file outside the searched folder), and an approval given for a search does not cover it. `load_skill` refuses a file that a link inside a skill points out to. An `ExternalDirectory` rule whose folder is itself reached through a link (`/tmp` and `/var` on macOS) also speaks about that folder by its real path: a refusal did not hold for it. Outside the working directory, a path that no rule names as written is decided by the rule for where it leads, also where that allows more than the default action. Not covered: a link changed between the check and the call, and hard links. Migration: where a link is meant to lead out (a linked package folder, a data folder mounted by a link), name the real folder in an `ExternalDirectory` rule, and in `AllowedRoots` where that is set.

## [0.90.0] - 2026-12-07

### Added
- **A header source can put a scheme before the value it reads.** `headerSources` accepts one word before the source (`Authorization: Bearer file:/var/run/secrets/token`; in code `McpHeaderSources.WithScheme`), so a file that holds a token alone - a Kubernetes projected token - needs no process that rewrites it with the scheme. A source with no value still fails the request. Values without a scheme word read as before.

### Changed
- **Breaking: with IronProw.Core 0.25.0, `ProviderKind.Frontier` is `ProviderKind.Cloud`.** Code that names the old member no longer compiles. Migration: replace `ProviderKind.Frontier` with `ProviderKind.Cloud`.
- With FluxGuard 0.29.0 (which `IronHive.Agent.FluxGuard` carries), FluxGuard's local input pipeline blocks fewer inputs: punctuation such as the middle dot no longer counts as a look-alike letter, and Cyrillic or Greek letters count only inside words that also hold a Latin letter. The tool-call and tool-result checks of `IronHive.Agent.FluxGuard` do not run that pipeline and judge as before.

### Dependencies
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.28.0 -> 0.29.0, `Ironbees.Autonomous` 0.33.0 -> 0.33.1, `Ironbees.Core` 0.33.0 -> 0.33.1, `IronHive.Abstractions` 0.82.0 -> 0.83.0, `IronHive.Extensions.AI` 0.82.0 -> 0.83.0, `IronProw.Core` 0.24.0 -> 0.25.0.

## [0.89.0] - 2026-12-04

### Fixed
- **A `file:` header source sends the value the file holds now.** It kept the value it read first while the path's last-write time and length stayed the same, so a credential refreshed by swapping a link - a Kubernetes projected token or secret volume, where the path and its metadata never change - was sent stale for the life of the process, and so was a rewrite that kept both. The file is now read before every request; a missing file still fails the request. Affects 0.82.0 through 0.88.0.

### Added
- **`IMcpPluginManager.ElicitationCompleted` reports a server's `notifications/elicitation/complete` to the host.** A wait still open inside its turn was already ended by the manager, which sent the call again; a call that was *released* (`CallAwaitingInput`, `mcp.elicitation.deferAfterSeconds`) has no wait left, so nothing heard the notification and only a host's own answer could send it again. The event carries the plugin and the elicitation id (`McpElicitationCompletedEventArgs`) and is raised for every such notification, also one no wait holds, so a host that keeps released calls can find the one on that question and call `ReissueAsync`. A subscriber that throws is logged and does not reach the server's notification dispatch. The interface member has an empty default, so a manager that does not hear notifications needs no change.

### Dependencies
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.81.0 -> 0.82.0, `IronHive.Extensions.AI` 0.81.0 -> 0.82.0.

## [0.88.0] - 2026-12-02

### Dependencies
- **Breaking: the `Microsoft.Extensions.*` 11 line.** Re-pinned `Microsoft.Extensions.AI` 10.11.0 -> 11.0.0, `Microsoft.Extensions.AI.Abstractions` 10.11.0 -> 11.0.0, `Microsoft.Extensions.AI.OpenAI` 10.11.0 -> 11.0.0, `Microsoft.Extensions.DependencyInjection` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Options` 10.0.14 -> 11.0.0, `Microsoft.Extensions.FileSystemGlobbing` 10.0.14 -> 11.0.0, `Microsoft.Bcl.Memory` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Http` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Http.Resilience` 10.11.0 -> 11.0.0, `Microsoft.Extensions.Caching.Memory` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Logging.Abstractions` 10.0.14 -> 11.0.0. The packages keep their `net10.0` target; on a .NET 10 runtime an app now loads the 11.0 builds of `System.Text.Json`, `System.Diagnostics.DiagnosticSource` and the other packages these depend on, app-local over the runtime's own. Migration: a consumer that pins any of these at 10.x directly gets NU1605 on restore - move those pins to 11.0.0 in the same change.
- Re-pinned sibling package(s) `FluxCurator.Core` 0.20.0 -> 0.21.0, `FluxGuard.Remote` 0.27.0 -> 0.28.0, `IndexThinking` 0.33.0 -> 0.34.0, `Ironbees.Autonomous` 0.32.0 -> 0.33.0, `Ironbees.Core` 0.32.0 -> 0.33.0, `IronHive.Abstractions` 0.79.0 -> 0.81.0, `IronHive.Extensions.AI` 0.79.0 -> 0.81.0, `IronProw.Core` 0.21.0 -> 0.24.0, `TokenMeter` 0.17.0 -> 0.18.0, `WebFlux` 0.30.0 -> 0.31.0.

## [0.87.0] - 2026-11-29

### Added
- **`ProgramResolver` finds a program named without a folder on `PATH` only.** `ProgramResolver.Resolve("git")` returns the full path or throws a `FileNotFoundException` that asks for a full path; `TryResolve` does not throw. An empty or relative `PATH` entry (the current folder) is never searched, `PATHEXT` applies on Windows, and a name with a folder part is returned as written. A host that starts programs itself can use it instead of passing the bare name to `Process.Start`.

### Fixed
- **Breaking by observation: a program named without a folder is the one on `PATH`, never a same-named file in the working folder.** Until now an MCP stdio plugin whose `command` was a bare name (`npx`, `uvx`, `git`) ran a file of that name in the process's current folder when there was one, on Linux, macOS and Windows alike, and so did the programs the shell tool's commands start on Windows. Now on Linux and macOS the plugin's command is replaced by its full path from `PATH`, and a name that is on no `PATH` folder fails when the plugin connects, with a message that asks for a full path (on Windows too, where a command that is on no `PATH` folder, such as `server.exe` in the plugin's own folder, now needs its full path or `.
ame`). On Windows the plugin is started through the system folder's `cmd.exe` (the MCP SDK named it without a folder) with `NoDefaultCurrentDirectoryInExePath=1` in the plugin's environment, and the shell tool starts the system folder's `cmd.exe` with the same variable, so a command the model runs finds a program on `PATH` only; a program in the working folder is started as `.\name`. **Migration**: a plugin or command that relied on a bare name finding a file in the working folder gives the full path or `.\name`. What the library does not do: it does not set the variable for its host process, so on Windows the `cmd.exe` of other code of the host is the host's to protect (`IronHive.Cli` sets it for itself, see its changelog).

## [0.86.0] - 2026-11-28

### Fixed
- **Breaking by observation: on Linux, an `allow` path rule matches letter case exactly.** Path rules ignored case on every system, while `SRC` and `src` are two folders there: an allow for `src/**` admitted a write to `SRC/planted.txt`, which created that other folder, and an `ExternalDirectory` allow did the same outside the working directory. `ask` and `deny` path rules keep ignoring case (the stricter reading), command and tool-name rules are unchanged, and Windows and macOS judge as before (a case-sensitive macOS volume is not detected). Migration: where an allow rule on Linux was meant to cover another spelling, write that spelling.
- **Breaking by observation: on Linux and macOS, a `\` in a path is part of a file name for the permission rules, as it is for the file tools.** The rules read `\` as a folder separator on every system, while the tools open it as a character of a name. With an `Edit` rule that allowed `sub/**` and refused the rest, a write to `sub\planted.txt` was allowed and created a file of that name beside the folder `sub`, outside it; reading it was allowed the same way, an `ask` rule on `**/secret*` did not cover a file named `secret\x`, and an `ExternalDirectory` allow admitted such a name outside the folder it allowed. A path is now judged as the file the tool opens, and in a path pattern `*`, `?` and `**/` treat only `/` as the separator, so `sub/*` also covers a file in `sub` whose name holds a `\`. The other side of the same change: a `deny` or `ask` about a folder no longer reaches a file whose name only looks as if it were inside it (a file named `secrets\key` is not in `secrets`). A lone `\` in a path pattern matches no path, as before - write patterns with `/`. Migration: where a path with `\` on Linux or macOS was meant to name a folder, write it with `/`. Windows is unchanged by this entry.
- **Breaking by observation: on Windows, a name that is kept as written is no longer allowed by the rules for its ordinary spelling.** Windows keeps a trailing dot or space behind `\\?\` and `\??\` (`\\?\C:\work\src.\file` is in a folder `src.` beside `src`), also when only the working directory carries the prefix and the path is relative, and before a stream suffix (`src.::$INDEX_ALLOCATION\file` writes into `src.`; `notes.md.::$DATA` writes `notes.md.`). The rules read each of these as the trimmed name, so an allow for `src/**` or `notes.md` admitted a write that created that other folder or file. Such a path now gets no more than a name the rules cannot resolve: the stricter of the verdict for the ordinary spelling and the default action, with a default of `Allow` becoming a question. A `deny` for the ordinary spelling still refuses it, and the directory tools and the read filter put that verdict about the folder itself to the gate; where no rule decided that verdict, answering the question does not release the lines of the files under the folder (a folder and a file that the same rule asks about are one question, as before). Prefixed paths and stream suffixes whose names read the same without them, and `\\.\` paths, are judged as before.

## [0.85.0] - 2026-11-26

### Added
- **An approver can say its yes covers this one call only.** New `ApprovalResult.ThisCallOnly` (default `false`: what an approval covers stays the approver's own policy) and `ApprovalResult.ApproveThisCallOnly()`. An approver that judges one act at a time - a classifier or judge model answering for a person - sets it so that a policy wrapped around `IHumanApprovalService` (for example "one yes covers the rest of this request's writes") does not widen the yes to calls the approver never saw; the next call is put to the approver again. `ApprovalGate` itself never remembers an approval, so it behaves as before.

### Changed
- **Breaking:** **Among matching rules of equal priority, the stricter action now wins: `deny`, then `ask`, then `allow`.** Before, the rule listed first won. The built-in rules are listed first and everything defaults to priority 0, so a `deny` added to `PermissionConfig.CreateDefault()` - for example `read: private/**`, a `tools:` rule for `GrepFiles` or an `McpTools` rule for one tool - was ignored and the call was allowed. It now holds against every rule of its own or a lower priority; the built-in `ask` rules use priority 5 (`*.json`, `*.yaml`) and 10 (`.env` files), so a `deny` over files they cover needs at least that priority. Migration: where a rule listed earlier was meant as an exception to a later `ask` or `deny` of the same priority, give the exception a higher `priority`. A higher priority still decides first: an `allow` with a higher priority than a `deny` wins also on the lines its wildcard now newly reaches (see the next entry), so read such pairs again.
- **Breaking:** **In a tool-name rule (`Tools`, `McpTools`, `ReadOnlyTools`), `*` now stands for any text and `?` for any one character, `/` and `\` included.** A server may name a tool `fs/read`, and a catch-all `*` deny did not refuse it: with `defaultAction: allow` it ran. **Allow rules widen the same way:** the built-in `*_get`, `*_list` and `*_help` MCP allows and the `glob*` / `grep*` read-only names now also cover names with a separator, as they already covered any other name with that ending or start. Migration: where an allow rule must not reach such a name, name the tools it covers.
- **Breaking:** **In a `Bash` rule, `*` now stands for any text and `?` for any one character, `/`, `\` and line breaks included.** A command line was matched like a path, so a wildcard stopped at the first `/` or `\`: with `defaultAction: allow`, `deny "rm *"` refused `rm x` and let `rm -rf /tmp/x` and `rm C:\temp\x` run, an `ask` rule was skipped the same way, and the built-in denies for `rm -rf *` and `sudo *` did not match a line with a path. **Your own `allow` rules widen too:** `dotnet test *` now also covers `dotnet test tests/App/App.csproj` (a line with a shell control operator or a line break is still asked about). In path rules (`Read`, `Edit`, `ExternalDirectory`) `*` and `?` still stay inside one name (for `**/` see below); `**` now also covers a name that holds a line break, in `allow` rules as in `deny` rules. A rule that newly reaches a line also takes the place of the default action: under `defaultAction: deny`, a line that an `allow` or `ask` rule now reaches is allowed or asked about instead of refused. The built-in deny `curl * | *sh*` now reaches lines with a URL too, so it also refuses a pipe from `curl` into anything with `sh` in its name, such as `sha256sum` or `jq .published`, with no way to approve it; if you need such pipes, replace that rule in your rules with denies for the shells you want refused. Migration: read your `Bash` allow rules again; where a rule was meant to cover only arguments without a path, replace it with the exact lines.
- **Breaking:** **The default rules no longer allow `git *`, `dotnet *`, `npm *` or `cargo *`.** `PermissionConfig.CreateDefault()` allows one shell line, `git status`; every other command is asked about unless a `deny` refuses it, and where nobody can answer it is refused. Those four rules let a command run with no approval start any other program (`git -c alias.x=!cmd x`, `npm exec`, `dotnet run`), and the default `Edit` rules let a model write the code that `dotnet run` would then execute. A permission file, a `permissions` section, or a `PermissionConfig` you build from nothing replaces the defaults entirely. Configurations that start from the defaults get the new list: no configuration at all, a `CreateDefault()` you add rules to, and `AddIronHiveAgentPermissions(...)`. Migration: for an unattended run, or to keep fewer questions, add the rules you accept - for example `new PermissionRule { Pattern = "dotnet build", Action = PermissionAction.Allow }` for one exact line, or `"dotnet *"`, knowing that it allows running any program the arguments name and that it now also covers arguments with paths (see the wildcard entry above), so it allows more than the old rule did.

### Fixed
- **A path written as blanks is judged as the folder the tool opens.** The evaluator read a path of spaces as "no path" and answered with the default action, while on Windows the file tools resolve it to the working directory. With rules that ask about the working directory, `GrepFiles` with `path: " "` ran without the question and counted as a search that had been asked about, so it returned lines of files the same rules ask about; a `read` rule about the folder was skipped the same way.
- **The shell rules of `PermissionConfig.CreateRestrictive()` no longer let `git difftool -x <program>` or `git log --output=<file>` run without asking.** Its allow rules `git diff*` and `git log*` also matched `git difftool -x <program>`, which runs that program, and `git log --output=<file>`, which writes a file although the set has no `Edit` rule. The set now allows the exact line `git status` and nothing else in the shell. **Breaking by observation:** `git diff` and `git log` ask under this set (unattended, they are refused). Migration: add a rule for each exact line you need, for example `new PermissionRule { Pattern = "git log -5", Action = PermissionAction.Allow }` - a prefix such as `git log*` brings the writing option back.
- **A `Bash` allow rule no longer reaches past a shell control operator.** A rule matched the command line as text, so `git *` in the default rules also allowed `git status & type .env`, `git log; shutdown -h now`, a second line after a line break and `git commit -m "$(whoami)"` - run without a question, as long as the line had no `/` or `\`. A line with `;`, `&`, `|`, `<`, `>`, a line break, a backtick, `$(`, `${` or `$[` (through the last two bash runs a command with none of the others in the line) that an allow rule matched is now asked about; a rule that is the exact line (also beside a broader `allow` rule of the same priority - beside an `ask` or `deny` of that priority the stricter one wins, so give the exact line a higher priority), or made only of `*`, still allows it, and `deny` rules read the whole line. The line is not parsed, so a quoted operator is asked about too. This does not confine what an allowed program does by itself (`git show HEAD:.env`): the `Read` rules govern the file tools only. **Breaking by observation:** piped, chained and redirected commands that ran without a question are asked about, and are refused where nobody can answer. Migration: allow the exact line, or approve it.
- **A recursive listing no longer runs until it is out of memory when the folder holds a link back up the tree, and a glob or a search no longer walks through such a link.** `ListDirectory(recursive: true)`, `GlobFiles` and `GrepFiles` do not enter a link to a directory (a symbolic link or a junction) below the folder they start in. A link passed as the path itself is entered. A tree that holds a link back to an ancestor used to end a recursive listing in an `OutOfMemoryException` (measured on .NET 10 / Windows). A folder removed while a walk runs is left out instead of failing the call. A folder that is a volume mount point may be reported by the file system as a link and then is not entered either (not verified). **Breaking by observation:** (1) files reached only through a directory link (a monorepo that links its packages, `linked-pkg/*.txt`) no longer appear in a recursive listing or in glob and search results - migration: point the call at the linked folder (`path`), or at the folder it links to; (2) the output has new text: the `[DIR]` line of a link ends with `(directory link, not listed here - list '<path>' to see inside)`, a glob or a search that the pattern would have taken into a link ends with a blank line and `Note: directory links were not entered: <paths>` (also after `No files found` / `No matches found`), and a truncated listing adds such a note for links past the rows shown - migration: read result rows up to the first blank line, and match the no-result lines by their start; the paths in the notes are relative to the working directory; (3) with read rules set (`ReadFilter` in 0.84.0), a recursive listing now comes out in the same order as without them (a folder's entries before its subfolders'), so past the 500-row cap different rows are shown than in 0.84.0 - migration: do not rely on that order.
- **In a path rule, `**/` no longer matches the middle of a folder or file name.** `**/` was read as "any text", dropping the `/` after it, so `**/tests/**` also matched `contests/a.txt` and `src/**/generated.txt` matched `src/not-generated.txt` - an `allow` rule reached further than it said. In `Read`, `Edit` and `ExternalDirectory` patterns, `**/` before a name now stands for whole folders, none included. In a pattern that ends in `**/`, and in `Bash`, tool-name and MCP patterns, `**/` is not read as folders. The default `Read` rules are rewritten as `**/*.env*` (ask) and `**/*secrets/**` (deny) and cover what they covered before. **Breaking by observation:** a rule of yours that relied on the wider match - an `allow` that now asks, or a `deny` such as `**/secrets/**` that no longer covers `mysecrets/`, or `**/.env*` that no longer covers `prod.env.local` - decides differently. Migration: say it in the name: `**/*secrets/**` covers every folder whose name ends in `secrets`, `**/*.env*` every file with `.env` in its name.
- **A rule is matched against the file a path opens, not the spelling.** On Windows, a `deny` or `ask` was passed by writing another name of the same file: `secrets::$INDEX_ALLOCATION\key.txt` (also `secrets:$I30:$INDEX_ALLOCATION\...`) opened a file in a folder that `**/secrets/**` denied, and the default `Read` rules **allowed it without a question** (published 0.84.0); a device prefix (`\\?\C:\...`, `\\.\C:\...`, `\??\C:\...`, also in forms such as `\\.\.\C:\...`) was judged as a path on another root, where no `Read` or `Edit` rule applied. Stream names and device prefixes are now resolved before a rule is matched. Names that cannot be resolved to a drive path - a network share of a local folder, a volume or `GLOBALROOT` name - are not covered by a `DefaultAction` of `Allow` on its own: without an `ExternalDirectory` rule they are asked about. **Breaking by observation:** under a default of `Allow`, a network path outside the working directory is now asked about. Migration: allow it with an `externalDirectory` rule.
- **`GrepFiles` no longer answers "No matches found" about files it never read.** It searched the first 50 files the pattern matched and said nothing about the rest, so a match in the 51st file was reported as no match. It now reads up to 2,000 files as text, line by line, opens at most 5,000 files in a call (a tree of build output is mostly binary), says how many matched files it did not look at when it stops at either limit, and names the files it could not read. Like `grep -I`, it does not read through a binary file (one with a zero byte in its first 8 KB, UTF-16 and UTF-32 text with a byte order mark excepted) and names the ones it left out; reading the binaries under a build folder as lines took 43 s and 1 GB of allocations over 1,059 files. **Breaking by observation:** a search whose pattern matches more than 50 files now returns matches it used to miss and reads more files - narrow `filePattern` or `path` where that costs too much; a file with a stray zero byte near its start is no longer searched.
- **A search no longer returns lines of a file that `ReadFile` would ask a person about.** A search from the working directory is allowed by the rules for that directory, and it returned the matching lines of every file under it - with the default rules, the values in a `.env` file, without any question. With `FileToolOptions.ReadRules` set from `ToReadRules()`, `GrepFiles` does not read a file the `Read` rules would ask about (by a rule, or by a default of `Ask`) and names it in a note after the results; `ReadFile` asks for it. A search that was itself asked about covers the files under that folder asked about on the same terms - not what a pattern such as `../*` reaches outside it. Listings and `GlobFiles` still show those files by name. **Breaking** — `FileToolOptions.ReadFilter` (`Func<string, bool>`) is replaced by `FileToolOptions.ReadRules` (`FileReadRules`, with `IsVisible` and `MayReturnContent(searchDirectory, file)`, both required), and `ToReadFilter()` by `ToReadRules()`. Migration: `ReadFilter = evaluator.ToReadFilter()` becomes `ReadRules = evaluator.ToReadRules()`; a hand-written filter becomes `new FileReadRules { IsVisible = filter, MayReturnContent = (_, _) => true }`, which searches every visible file as before. **Breaking by observation:** under a default of `Ask` with no `Read` rule that allows a file (for example `PermissionConfig.CreateRestrictive()` outside `src/`, `tests/` and `docs/`), a search names the file instead of returning its lines.
- **`EditFile` and the source of `MoveFile` answer to the `Read` rules.** A move was judged by the source's `Edit` rules and the destination's, so a file the rules refused to read could be moved to a path where reading it was allowed; an edit's answer ("the text occurs 3 times") told what a refused file held. Both now take the stricter of the two verdicts: `Read` deny refuses the call, `Read` ask asks. Where one question stands for several verdicts - these two tools, or a directory tool asked about both by name and by folder - its `Reason` now names the others too. **Breaking by observation:** such calls that ran without a question before now ask or are refused. `WriteFile` is unchanged.

## [0.84.0] - 2026-11-23

### Added
- **A host can keep a folder out of what the directory tools list and search.** New `FileToolOptions.ReadFilter` (`Func<string, bool>?`, default none: hides nothing) is asked about the absolute path of every file and - with a trailing directory separator - every directory that `ListDirectory`, `GlobFiles` and `GrepFiles` would show; `false` leaves it out, a hidden directory is not entered, and a call pointed straight at one is refused with a reason (`... is not available to this tool`) instead of returning an empty list. `PermissionEvaluatorExtensions.ToReadFilter(evaluator)` is the filter that follows the evaluator's `Read` rules: only `Deny` hides (a listing cannot ask a question per entry; `ReadFile` still asks about an `Ask` path).
- **A tool call that waits for a person can be released after a time and sent again with the answer, if the host's handler opts in.** `IMcpElicitationHandler.DeferAfter` (a default interface member answering `null`, so existing handlers are unchanged): when a server answers a `tools/call` with `input_required` and the person has not answered within that time, the call ends as *awaiting* - `McpToolResult.AwaitingInput` (`McpAwaitingInput`: plugin, tool, the call's exact arguments, the server's `requestState`, what was asked, the model's call id; `IsError` is `false` and `Content` is a placeholder, so a host that opts in checks the member before reading `Content`), `IMcpPluginManager.CallAwaitingInput` is raised with the same entry, and the model's own call reads `awaiting_input` - so the turn can go on. `IMcpPluginManager.ReissueAsync(entry, answers)` sends the call again with the stored arguments and state and one answer per request (`cancel` for one without an answer; answers are checked against their form schema); the server judges the state, a refusal is the result, a second question ends as awaiting again, and the host's guard checks the re-issued call like any other. Only a call that is the plugin's only one in flight is released (a second call could take the wrong state), and a request the server sent on its own is never released; a handler that answers in the last moment completes the call instead. Without `DeferAfter` a call waits for the person as before.

### Fixed
- **A `Read` rule that closes a folder is no longer bypassed by a search that starts above it.** The rules judge a directory tool by the directory it is pointed at, so `read: .config-folder/** deny` said nothing about `.` and `GrepFiles` / `GlobFiles` / `ListDirectory` from `.` returned the denied folder's files and lines. Pass `ReadFilter = permissionEvaluator.ToReadFilter()` in `FileToolOptions` to apply the rules to what the tools return. Under a `DefaultAction` of `Deny` a folder that no rule names stays visible (Read patterns are written for files) while the files no rule allows are left out.
- **A `tools:` denial of a file tool, a directory tool or the shell is no longer ignored, in either spelling.** A rule naming `ReadFile`, `WriteFile`, `EditFile`, `DeleteFile`, `MoveFile`, `ListDirectory`, `GlobFiles`, `GrepFiles` or `ExecuteCommand` (PascalCase or snake_case; the shell also as `shell`) with `deny` now refuses the call; before, the tool-name verdict was consulted only for tools with no dedicated category and, for the directory tools, only in the spelling of the call, so `DeleteFile` / `MoveFile` ran under the `Edit` rules, a denied `ReadFile` / `WriteFile` / `EditFile` under the path rules, a denied `ExecuteCommand` under the `Bash` rules and a `list_directory` denial did not stop `ListDirectory`. The two spellings are one question: the matching rule with the highest priority in either spelling decides (an `allow` of `read_file` above a catch-all `*` deny keeps the tool), and a deny and an allow of equal priority fail closed. A `DefaultAction` of `Deny` with no rule about the tool still leaves the path rules in charge, as before; a catch-all `*` deny now also refuses these tools.
- **Breaking by observation:** a configuration that already wrote such a denial (and relied on it being ignored) now gets refused calls; and with `ReadFilter` set, listings, matches and search results omit the denied paths. Migration: remove the `tools:` denial you did not mean, or widen the `read:` rule.

### Dependencies
- Re-pinned sibling package(s) `IronProw.Core` 0.19.0 -> 0.20.0.
- Re-pinned sibling package(s) `FluxCurator.Core` 0.19.0 -> 0.20.0, `Ironbees.Autonomous` 0.31.0 -> 0.32.0, `Ironbees.Core` 0.31.0 -> 0.32.0, `IronHive.Abstractions` 0.76.0 -> 0.79.0, `IronHive.Extensions.AI` 0.76.0 -> 0.79.0, `IronProw.Core` 0.20.0 -> 0.21.0, `TokenMeter` 0.16.0 -> 0.17.0, `WebFlux` 0.29.0 -> 0.30.0.

## [0.83.0] - 2026-11-12

### Added
- **A tool whose name a provider refuses no longer makes every model request that offers it fail.** An MCP server's tool called `message.send` (or `fs/read`) went to the provider as is, and OpenAI, its compatible endpoints and Anthropic answer HTTP 400 to a function name outside `[a-zA-Z0-9_-]{1,64}` - for the whole request, so no turn could use that connector at all. New opt-in `.UseToolNameAlias()` (`ToolNameAliasChatClient`, directly under function invocation, above `.UseTextToolCallRecovery()`) offers such a tool under a stable alias (`message_send_` and ten hex characters of a hash of the name; `ToolNameAliasChatClient.AliasFor`), maps the model's call - a streamed call's first argument fragment included - back to the real name, and leaves a name that already matches untouched (a request whose names are all safe is forwarded as the same objects, so nothing a working consumer sees changes). Two tools of one request that would share an alias fail the request with an `InvalidOperationException` naming both. The model-written approval proposal (`propose_for_approval`) for an aliased tool is paired with the real tool. `DefaultPlanExecutor` and the Ironbees adapter's own tool loop (`ChatClientFrameworkAdapter`) apply the step themselves; a host that builds its own pipeline adds it. What sits below the step (per-round compaction, token budget, retry, telemetry) sees the alias.
- **A turn can carry its own cap on tool rounds.** `.UseTurnLimits()` (a `TurnLimitChatClient` directly under function invocation) plus `ChatOptions.WithMaxIterations(n)` end that turn after `n` rounds of model calls with tools - the request that follows offers no tools, as at the client's own cap - while `FunctionInvokingChatClient.MaximumIterationsPerRequest` stays the ceiling for every turn and two turns running through one client at the same time keep their own caps. `TurnStopReason.StepLimit` (and `AgentOptions.WrapUpAtStepLimit`) apply to a turn that used its own cap. Without `UseTurnLimits()` in the pipeline the value is ignored. After host-run tools (`ContinueAsync`) the cap counts the rounds of the whole turn.
- **A server can ask a person for a few values with a form, if the host's handler opts in.** `IMcpElicitationHandler.SupportsForms` (a default interface member answering `false`, so existing handlers compile and behave unchanged) makes `McpPluginManager` advertise form mode next to URL mode and route form requests to the handler, which answers with `ElicitResult.Content`. New `ElicitationFormContent.Validate(request, content)` checks an answer against the request's flat schema (required fields, no unknown fields, string length and `email` / `uri` / `date` / `date-time` formats, number range and whole numbers, booleans, single- and multi-select enums); the manager applies it to what a handler returns and forwards an `accept` that fails it as `cancel`. A handler that does not opt in is never asked a form; a server that sends one anyway reads `decline`. Secrets are not collected in a form - servers use URL mode for them.
- **The model can ask the person a question with choices.** New opt-in tool `AskUserTool.Create(handler, isPersonAvailable)` (`ask_user`, read-only; `AskUserOption`): a short question, 1 to 8 options, `allowOther`, `multiple`; it rides the same form bridge as an MCP server's form-mode question with `AskUserTool.AskerName` as the asker, and the model reads the answer as short JSON. It refuses (`Not asked ...`) when nobody can answer or the handler cannot show forms. Not offered unless you add it to the loop's `Tools`. **Breaking by observation:** a plugin named `model` no longer connects - `AskUserTool.AskerName` is reserved for questions the model asks, so a server of that name could not be told apart from the model (rename the plugin).

### Fixed
- **A permission file that does not list the built-in text tools no longer makes the approval-proposal tool wait for its own approval.** With `chatBehavior.approvalProposals` on and a permission file that wrote rules for other sections only (for example `mcp_tools`), the model's `propose_for_approval` call fell to the default action and asked a person, so the MCP call it was meant to accompany never reached the server. The three built-in tools that touch no path and only return or carry text (`propose_for_approval`, `advisor`, `retrieve_tool_result`) are now allowed when no `tools` rule speaks about them and the default action would only ask; a rule on the tool (allow, ask or deny) and a default action of `deny` still win, and the file tools (`read_file`, `glob*`, `grep*`, `list_directory`) are not affected. **Breaking by observation (a loosening):** a host whose permission file had no `tools` rule for `advisor` or `retrieve_tool_result` was asked about those calls and no longer is; add a `tools` rule with `action: ask` for the name to keep asking.

### Dependencies
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.30.1 -> 0.31.0, `Ironbees.Core` 0.30.1 -> 0.31.0, `IronProw.Core` 0.18.0 -> 0.19.0, `WebFlux` 0.28.0 -> 0.29.0.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.75.0 -> 0.76.0, `IronHive.Extensions.AI` 0.75.0 -> 0.76.0.

## [0.82.0] - 2026-11-09

### Added
- **An MCP server's `readOnlyHint` can reach the permission decision, for a server the host trusts.** `McpPluginConfig.TrustReadOnlyHints` (`trustReadOnlyHints` in the plugin file; off by default) marks a server whose read-only declaration is believed: `IMcpPluginManager.IsTrustedReadOnly(toolName)` (a default interface member answering `false`, so existing implementations compile unchanged; `McpPluginManager` answers from its last tool listing) and a new `ToolCallPolicy(evaluator, isMcpTool, isTrustedReadOnly)` constructor, which the registered policy uses. A tool such a server declared read-only is now allowed when no `McpTools` rule speaks about it and the default action would only ask - an unattended run no longer refuses it. A rule on the tool (allow, ask or deny) and a default action of `deny` still win; other annotations are not read; a server without the option behaves as before.
- **The model's proposal also reaches the person when the approval is an MCP server's question about the call, not the engine's own `Ask`.** `McpCallInfo.ModelProposal` (an init property - the two-argument shape is unchanged) is filled when the plugin is asked to run a call made from a function-invocation turn, with the same rule and bounds as `ApprovalRequest.ModelProposal` (the call's tool is named by exactly one valid `propose_for_approval` in the same step). An `IMcpElicitationHandler` that overrides the call-aware `ElicitAsync` sees it next to the question; it is read only when a handler is registered, and a failure to read is a proposal not made, never a failed call. Opt-in exactly as before (the loop must offer `ApprovalProposalTool`).
- **An MCP HTTP plugin can use a credential that expires.** `McpPluginConfig.HeaderSources` (`headerSources` in a plugin file) names headers whose value is read from an `IMcpHeaderValueSource` before every request instead of fixed at connect time. Built in, no code: `file:PATH` (the file's text, re-read when it changes - a sidecar that rewrites a token file keeps the plugin authenticated) and `env:NAME`; `McpHeaderSources.FromFile`/`FromEnvironment` are the same in code, and `IMcpHeaderValueSource` is the seam for a source that calls a token endpoint. A source with no value fails the request naming the header, never the value; a header in both `headers` and `headerSources` is refused. A plugin without `headerSources` connects exactly as before.

### Fixed
- **Editing `headers` in a plugin file now reconnects the plugin.** The hot reloader's comparison ignored `headers`, so a changed header was never applied to a connected plugin until it was disconnected by other means.
- **Breaking** (observable): **A tool call whose MCP result is an error (`isError: true`) is now reported with `Success = false`, not `true`.** The loops set `ToolCallResult.Success` from "no exception and no refusal" only, so a tool that reported failure as its result - an MCP server refusing the call, or a result a host's `ToolInvocationOptions.FailureOf` recognises - ended as `Success = true` on the per-call chunk and in the turn record, while the repeated-call and repeated-error guards already counted the same result as a failure. A client that renders the outcome (`tool_end.success` on the host protocol), a session that stores `is_error`, and `run`'s `failed_tool_calls` now read the failure; the `Result` text is unchanged. Migration: none needed unless code relied on `Success == true` for an `isError` result - read the call's `Result` or the MCP content instead. `ToolCallResultFactory.Extract`/`ForArrivedResults` gained overloads taking the `ToolInvocationOptions` whose `FailureOf` applies; the loops pass the options of the tool invocation pipeline their chat client carries.
- **A server's question about a call the model made now says which call it is.** The handler of an MCP elicitation (`IMcpElicitationHandler.ElicitAsync(pluginName, call, request, ct)`) was told the call - its tool, the model's call id, the model's proposal - only when the call went through `McpPluginManager.CallToolAsync`; a call the model makes to a tool from `GetToolsAsync` (the way a loop runs MCP tools) reached the server directly, so `call` was `null` and a client could not tie the question to the call that asked it (no `call_id` on the question, no proposal). With a handler registered, the listed tools now register the call while they run; a tool's `GetService<McpClientTool>()`, name, description, schema and hints are unchanged, and a manager without a handler lists the servers' own tools as before.

### Changed
- **Deep research no longer assumes Korean when no language is given.** `ResearchRequest.Language`, `QueryExpansionOptions.Language`, `ReportGenerationOptions.Language` and `AnalysisOptions.Language` default to empty (they were `"ko"`), and an empty value means "answer in the language of the user's question": the query-decomposition prompt says so instead of naming a language, and the other prompts use their English system prompt. **Breaking** (by observation): a caller that never set `Language` and relied on Korean output now gets the language of its question - set `Language = "ko"` to keep the old behaviour. A named language works as before. The prompt bodies themselves are still written in Korean; `Language` directs the output language, it does not translate the pipeline.

### Dependencies
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.26.0 -> 0.27.0, `IronHive.Abstractions` 0.73.0 -> 0.75.0, `IronHive.Extensions.AI` 0.73.0 -> 0.75.0.
- Re-pinned third-party packages: `ModelContextProtocol` 2.3.0 -> 2.3.1.
- Re-pinned third-party packages: `ModelContextProtocol` 2.3.1 -> 2.4.0, `OpenAI` 2.14.0 -> 2.15.0.
- Re-pinned third-party packages: `Polly` 8.9.0 -> 8.9.1, `Polly.Extensions` 8.9.0 -> 8.9.1.

## [0.81.0] - 2026-11-03

### Added
- **An approval request can carry what the model weighed, typed as the model's own.** `ApprovalRequest.ModelProposal` (a
  `ModelAuthoredProposal`: up to 5 options with id, label and rationale, a recommended option id, or one criterion question) is
  filled when the model calls the new opt-in `ApprovalProposalTool` (`propose_for_approval`) in the same step as the call that
  needs approval. It is bounded, plain text with control and formatting characters removed, never part of `Description`,
  `Arguments` or `RiskAssessment`, and information only: it never changes a verdict or stands in for the approval. A loop
  that does not add the tool sees no change. `IApprovalProposalSource` is the seam for another source (the built-in
  `ToolCallProposalSource` is the default); `ApprovalGate.DecideAsync` gained an overload taking the proposal as a factory
  that is read only for an `Ask` verdict. The tool name `propose_for_approval` is on the read-only list, so the default
  policy and planning mode allow it. A model uses the tool when its instructions name the tools whose calls need approval - it
  cannot know which they are, and proposed for none when told only that approval may be needed.

## [0.80.0] - 2026-11-01

### Fixed
- **Breaking** (observable): **`ErrorRecoveryService` now classifies a transport failure as `ErrorCategory.Network` whatever shape the operating system hands over.** A connection reset reaches the caller as an `HttpIOException` on one OS and as a plain `IOException` over a `SocketException` on another (errno 54 on macOS); the second used to read as `FileSystem` ("File system error. Retrying operation.") and, wrapped in another exception, as `Unknown`. A `SocketException` or `HttpRequestException` anywhere in the inner-exception chain is now `Network`; an `IOException` with none stays `FileSystem`. Migration: a host that filtered or reported `ErrorCategory.FileSystem` to catch dropped connections should use `Network`.

### Removed
- **`DiffPlex` is no longer a dependency of `IronHive.Agent`**: no code in the package used it. Consumers that took it transitively and use DiffPlex types must reference it themselves.

### Dependencies
- Re-pinned third-party packages: `Polly` 8.8.0 -> 8.8.1, `Polly.Extensions` 8.8.0 -> 8.8.1.
- Re-pinned third-party packages: `Polly` 8.8.1 -> 8.9.0, `Polly.Extensions` 8.8.1 -> 8.9.0.

## [0.79.0] - 2026-10-28

### Added
- **`IMcpElicitationHandler` can be told which tool call a server's request belongs to.** A new overload
  `ElicitAsync(pluginName, McpCallInfo? call, request, ct)` (a default interface member that forwards to the existing one, so no
  handler has to change) receives the call the plugin was running when it asked - its tool name and the model's call id (the
  function-invocation turn's `CallId`) - when the plugin had exactly one call in flight; with none or several it receives `null`
  rather than a guess. A host that shows a person what they are asked to approve can now tie the question to the call.

### Dependencies
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.72.0 -> 0.73.0, `IronHive.Extensions.AI` 0.72.0 -> 0.73.0.

## [0.78.0] - 2026-10-28

### Changed
- **A URL-mode elicitation wait ends when the MCP server reports the step done.** A server that sends `notifications/elicitation/complete` for an
  elicitation (an approval finished on another device, a closed screen, no host attached) no longer leaves the tool call stopped until the host answers
  or the host's timeout: the wait ends, and the call is sent again with the server's `requestState` (the server decides the outcome). The token passed to
  `IMcpElicitationHandler.ElicitAsync` is now also cancelled by this, and the handler's return value is then ignored — a handler that waits on a person
  must honour its token (the host's own does). A server that never sends the notification behaves as before.

### Dependencies
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.71.0 -> 0.72.0, `IronHive.Extensions.AI` 0.71.0 -> 0.72.0.

## [0.77.0] - 2026-10-26

### Added
- **An MCP plugin that could not be connected, or was lost, is connected again** (`McpPluginConfig.AutoReconnect`, on by default, was parsed
  from `autoReconnect` but never read; it is now honoured). `IMcpPluginManager` gains `PendingPlugins` (why it failed, attempts, next
  attempt), `ReconnectPendingAsync()` (tries what is due; the wait doubles from 5 s to 5 min), `ReconnectAsync(name)` and the
  `PluginConnectionFailed` event. A plugin that `ConnectAsync` could not reach stays pending instead of being forgotten; the caller still sees
  the exception. `McpPluginManager` takes an optional `TimeProvider`.
- **`LiveToolList`**: an `IList<AITool>` whose reads see one snapshot and whose changes replace it (`Replace` swaps a plugin's tools as one
  change), so tools can be added to the list a running loop reads every turn without disturbing a turn in flight.

### Changed
- **Breaking** (implementers): `IMcpPluginManager` has four new members (`PendingPlugins`, `ReconnectPendingAsync`, `ReconnectAsync`,
  `PluginConnectionFailed`). A class that implements the interface itself adds them; `McpPluginManager` has them.

### Dependencies

- Re-pinned third-party packages: 7 .NET servicing pins (Microsoft.Bcl, Microsoft.Extensions) 10.0.13 -> 10.0.14 (the 10.0.14 security servicing release).

## [0.76.0] - 2026-10-26

### Added
- **A model that keeps calling a tool the request did not offer is stopped by the loop guards.** Under
  `UseToolInvocationPipeline` a call to an unknown name goes through the tool-invocation pipeline: `UnknownToolFunction`
  stands in for it and answers a `ToolCallRefusal` of the new kind `ToolCallRefusalKind.UnknownTool` whose text is the
  «Requested function "x" not found.» the model read before, and `RepeatedErrorGuardMiddleware` counts it — the third
  identical unknown call ends the request with a `RepeatedError` refusal (before: the model repeated it until the step limit).
  The approval gate and the argument check let it pass. **Breaking** for a switch over `ToolCallRefusalKind` without a
  default arm: add `UnknownTool`.

### Changed
- **Breaking** (behaviour): `IronHive.DeepResearch` chunk `TokenCount` values come from FluxCurator's per-character-kind estimate (o200k_base ratios) instead of a local
  rule — Korean text counts about 2.5× more tokens than before (it was read near English), English about the same. No code change;
  limits compared with these counts are reached sooner on Korean text.

### Dependencies
- `WebFlux` 0.27.0 -> 0.28.0; `FluxCurator.Core` 0.19.0 referenced directly by `IronHive.DeepResearch`.
- Re-pinned sibling package(s) `IronProw.Core` 0.17.0 -> 0.18.0.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.70.0 -> 0.71.0, `IronHive.Extensions.AI` 0.70.0 -> 0.71.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.30.0 -> 0.30.1, `Ironbees.Core` 0.30.0 -> 0.30.1, `TokenMeter` 0.15.0 -> 0.16.0.

## [0.75.0] - 2026-10-24

### Removed
- **Breaking: `IronHive.Agent.Memory` is no longer published, and `ISessionMemoryService` (with `MemoryRecallResult` / `MemoryItem`) is
  removed from `IronHive.Agent`.** Nothing in the agent loop or the context manager read the seam, so a registered memory service was never
  consulted. The last `IronHive.Agent.Memory` version stays on nuget.org, marked deprecated. Migration: call MemoryIndexer's
  `IMemoryService` directly where you used `SessionMemoryService`, and give the agent what it recalls through an
  `ISystemInstructionContributor` or the turn's instructions. `IronHive.Agent` no longer depends on MemoryIndexer.

### Dependencies
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.69.0 -> 0.70.0, `IronHive.Extensions.AI` 0.69.0 -> 0.70.0.

## [0.74.0] - 2026-10-23

### Fixed
- **Breaking: a turn's model request is no longer sent again after a failure once a tool ran during it.** The loop's error-recovery
  retry (`errorRecovery:` on `AgentLoop` / `ThinkingAgentLoop`) wrapped the whole function-invoking request, so a transient failure in a
  later tool round replayed every earlier round: a tool that writes, deletes or hands out the next item ran twice, and the model started
  over against the changed state. Now the request is retried only when no tool ran in the failed attempt (read from the chat client's
  `ToolInvocationPipeline`, new `InvocationCount`); otherwise the failure surfaces. A failing model call inside the request is retried by
  `UseTransientRetry()`, which sits inside function invocation. Without a `ToolInvocationPipeline` a request that offers tools is not
  retried at all (whether a tool ran cannot be told). Migration: add `UseTransientRetry()` (last, around the provider client) if you
  relied on the turn-level retry for failures between tool rounds.

### Changed
- **Breaking: at the iteration cap, a call the model already made to one of `StepLimitWrapUp.ToolNames` runs instead of receiving
  `UnrunCallNotice`.** A model whose last tool-less request still came back with the finished write (e.g. recovered from text by
  `UseTextToolCallRecovery()`) no longer has to write it a second time in the closing request. The call goes through the chat client's
  `ToolInvocationPipeline` (permission rules, guards and result checks apply as to any call); calls to other tools still get the notice;
  the closing request follows unless the call ended the turn (`FunctionInvocationContext.Terminate` → `TurnStopReason.ToolTerminated`).
  A streamed turn reports the call's result as a `ToolResult` chunk. Migration: none, unless you relied on finishing calls at the cap
  being refused.

### Added
- **Ironbees agents with tool execution take the host's tool decisions.** `IronbeesOptions.FileTools` (`FileToolOptions` — allowed
  roots, a write interceptor) and `IronbeesOptions.ShellTools` (`ShellToolOptions` — the environment variables the commands do not
  see) reach the built-in tools `AddIronbees` offers when `EnableToolExecution` is on. Before, those tools always ran with the
  defaults, so a host could not keep its API keys out of an Ironbees agent's `env`.

### Dependencies
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.25.1 -> 0.26.0.

## [0.73.0] - 2026-10-23

### Added
- **An MCP server that needs a person before a tool call can finish can ask one** — `IMcpElicitationHandler`. A server
  that answers `tools/call` with `input_required` (a URL-mode elicitation and a `requestState` — MCP multi round-trip
  requests) or sends `elicitation/create` was reported as a failed tool call: the client advertised no elicitation
  capability and had nobody to ask. With a handler (`new McpPluginManager(handler, logger, guard)`, or an
  `IMcpElicitationHandler` service registered before `AddIronHiveAgent`), `McpPluginManager` advertises URL-mode
  elicitation, passes the server's message, URL and id to the handler, and the MCP client re-sends the call with the
  server's state when the handler returns `accept` (`decline` / `cancel` go back to the server). Without a handler nothing
  changes.
- **A turn that reaches the iteration cap can be closed instead of ending with its work lost** —
  `AgentOptions.WrapUpAtStepLimit` (`StepLimitWrapUp`, opt-in). At the cap `FunctionInvokingChatClient` asks the model once
  more without tools, so an agent whose work only counts once a final tool runs (a write, a submit) could not finish, and a
  «try again» re-read everything. With a wrap-up, `AgentLoop` answers any call the model still made at the cap with
  `UnrunCallNotice` (it is not run), adds `Instruction` as a user message, and makes one closing request offering only
  `ToolNames` (none = text only). The turn's record covers both requests and reports the new
  `TurnStopReason.WrappedUp` when the closing request finished (otherwise its own stop reason). `WrappedUp` appears only
  when the option is set. `ThinkingAgentLoop` refuses the option (`NotSupportedException`) rather than ignoring it.
- **`UseTransientRetry()` installs `TransientRetryChatClient` on a `ChatClientBuilder`**, like `UseTextToolCallRecovery()`.
  Call it last, so the retry sits around the provider client inside function invocation; `maxRetries`, `maxDelay` and the
  failure classifier are parameters.

### Fixed
- **A call refused for a missing required argument no longer tells the model its arguments «could not be parsed».** The
  `InvalidArguments` refusal now reads `Tool call not run: <tool> needs 'path', which the call did not include. …`; a call
  whose arguments did not parse still reads `Tool call not run: its arguments could not be parsed (…)`. The
  `ToolCallRefusalKind.InvalidArguments` documentation names both causes.

### Dependencies
- `ModelContextProtocol` 2.2.0 -> 2.3.0, `Microsoft.Extensions.AI.OpenAI` 10.10.1 -> 10.11.0, `Microsoft.Extensions.Http.Resilience` 10.6.0 -> 10.11.0, `Polly` / `Polly.Extensions` 8.6.6 -> 8.8.0. Test tooling: xunit.v3 4.0.2, MTP HangDump / TrxReport 2.5.1.

## [0.72.0] - 2026-10-23

### Removed
- **Breaking: the unused DeepResearch interfaces `ISufficiencyEvaluator`, `IResearchOrchestrator` and `IReportGenerator` are gone.**
  No type in the package implemented or accepted them. Migration: use `DeepResearcher`.

### Changed
- **Breaking: a tool call that leaves out a required argument is refused before the permission gate, naming the argument.**
  Before, a call such as `WriteFile` with `{}` reached the gate, which cannot judge a write that names no path. The gate then
  asked, and with no approver (a headless run) the model read «requires approval but there is no interactive console» rather
  than what was missing. The first pipeline step now answers it: a `ToolCallRefusal` of kind `InvalidArguments` that names the
  missing parameters from the tool's schema. The step is renamed to match. Migration: `ArgumentParseFailureMiddleware` →
  `InvalidArgumentsMiddleware`, `ToolInvocationOptions.RefuseUnparseableArguments` → `RefuseInvalidArguments` (same default, true).

### Added
- **A model call that fails for a transient reason can be retried without ending the turn** — `TransientRetryChatClient`
  (`IronHive.Agent.Invocation`), placed around the provider client inside function invocation, tries a call again once
  (`MaxRetries`) when it fails with what `ErrorRecoveryService` classifies as a network failure, a timeout or a rate limit whose
  wait fits `MaxDelay` (30 s): a 502/504 from a gateway, a refused or reset connection, a response stream that ended before its
  first update. A streamed call that has already passed an update on is not retried; a refusal (401/403/402, an invalid request)
  never is.
- **A host can keep its own secrets out of the shell tool's commands** — `ShellToolOptions.RemoveEnvironmentVariables`, passed to
  `BuiltInTools.GetAll(workingDirectory, fileOptions, shellOptions)` or `new ToolProvider(workingDirectory, fileOptions, shellOptions)`,
  takes the named variables out of every `ExecuteCommand` child's environment (a model running `env` no longer prints a provider API
  key the host holds there into the tool result). Everything else is still inherited; the default removes nothing.

### Dependencies
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.25.0 -> 0.25.1, `TokenMeter` 0.14.0 -> 0.15.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.29.1 -> 0.30.0, `Ironbees.Core` 0.29.1 -> 0.30.0, `IronHive.Abstractions` 0.68.0 -> 0.69.0, `IronHive.Extensions.AI` 0.68.0 -> 0.69.0, `IronProw.Core` 0.16.2 -> 0.17.0, `WebFlux` 0.26.1 -> 0.27.0.

## [0.71.0] - 2026-10-20

### Fixed
- **MCP tools are judged by the `mcp_tools` permission rules under the names their servers give them.** The rules reached a tool only by an `mcp__` name prefix, which the plugin manager's tools never carry, so an `mcp_tools` allow rule never matched and every MCP tool fell to `tools` / the default action. `IMcpPluginManager.IsMcpTool(name)` says which names a connected plugin listed, and `ToolCallPolicy` takes it (`new ToolCallPolicy(config, manager.IsMcpTool)`; `AddIronHiveAgentApprovalGate` wires the registered manager). **Breaking**: a rule for an MCP tool written under `tools` (the workaround) no longer applies once the manager is wired — move it to `mcp_tools`; an `IMcpPluginManager` implementation adds `IsMcpTool`.
- **A permissions file with its rules at the top level says where they go.** `LoadFromYaml` named a .NET type («Property 'default_action' not found on type …»); it now says the rules belong under a top-level `permissions:` section.
- **`McpPluginManager` and `ResearchSession` implement `IDisposable` as well** — a container disposed with `Dispose()` (a `using` provider or scope) no longer throws «only implements IAsyncDisposable» when it created one.
- **The packages link to the repository as their project site** (`PackageProjectUrl`), and `IronHive.Agent` has search tags.

### Changed
- **`TextToolCallRecoveryChatClient` reads the markup with `ToolCallParser`'s `ToolCallMarkup`** — the same Hermes /
  Qwen 2.5 / Qwen3-Coder grammar, now in one package other hosts can use for their own leak checks. No change in which
  blocks become calls.

### Dependencies
- New dependency `ToolCallParser` 0.7.0.
- .NET runtime packages 10.0.12 -> 10.0.13 (the 10.0 servicing band; `Microsoft.Extensions.*` and their siblings move together).
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.24.0 -> 0.25.0.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.67.0 -> 0.68.0, `IronHive.Extensions.AI` 0.67.0 -> 0.68.0.
- Re-pinned sibling package(s) `TokenMeter` 0.13.1 -> 0.14.0.

## [0.70.1] - 2026-10-19

### Dependencies
- Re-pinned sibling package(s) `IndexThinking` 0.31.0 -> 0.33.0. No source changes. **Take it with IndexThinking 0.33.0:** 0.70.0 was
  compiled against a `ThinkingChatClient` constructor that 0.33.0 removed, so 0.70.0 with IndexThinking 0.33.0 fails at run time (`MissingMethodException`).

## [0.70.0] - 2026-10-18

### Added
- **An approval request names the delegated agent that asked: `ApprovalRequest.DelegatedBy`.** A delegated run calls its
  tools through the session's approval path, so the approver used to see a delegated agent's call exactly like the session's
  own. `DelegationTools` now runs each delegation inside `DelegationScope.Enter(agentName)` (new, beside
  `ToolInvocationScope`), and `ApprovalGate` copies `DelegationScope.AgentName` into the request — the innermost agent under
  nested delegation, null outside a delegated run. A host with its own delegation tool enters the scope the same way.

## [0.69.0] - 2026-10-18

### Added
- **A `ContextManager` as an M.E.AI `IChatReducer`: `contextManager.AsChatReducer()` (`ContextManagerChatReducer`).** A
  pipeline other than `AgentLoop` — `ChatClientBuilder.UseChatReducer(…)`, or a framework that takes a reducer — sends its
  message list through the manager's whole preparation (tool-result compaction, observation masking, compaction when over
  budget, goal reminder, instruction blocks). The caller's list is not changed; reducing a reduced list gives the same request.

### Changed
- **`ContextTokenCounter` counts a local Gemma or Qwen model with that tokenizer's ratios** (IndexThinking
  `ApproximateTokenCounter.ForModel`). With the o200k-fitted ratios a JSON tool result counted a fifth to a quarter low for
  these models, so compaction and masking budgets on a small local window let that much more through. Counts for ids naming
  `gemma` or `qwen` (e.g. `gguf:qwen3-fast`) rise, most on JSON and code; other models are unchanged.

### Dependencies
- Re-pinned sibling package(s) `IndexThinking` 0.30.0 -> 0.31.0.

## [0.68.0] - 2026-10-18

### Added
- **Follow-up suggestions on the agent loop: `AgentOptions.Suggestions`.** Set it (`SuggestionOptions` from
  `IronHive.Abstractions.Messages`) and every call asks the model to end its answer with a suggestion block — a question
  and a few answers the user can pick — exactly as `MessageRequest.Suggestions` does on the IronHive message loop. The
  blocks are taken out of the answer text, streamed or not, and out of the history the next turn sends, and come back as
  `AgentResponse.Suggestions` and `TurnRecord.Suggestions` (on a stream, in the closing chunk's `Turn`). Both
  `AgentLoop` and `ThinkingAgentLoop`. A host moving from the message loop maps `MessageRequest.Suggestions` →
  `AgentOptions.Suggestions` and `MessageResponse.Suggestions` → `AgentResponse.Suggestions`.

### Dependencies
- IronHive 0.67.0 (the suggestion protocol is public there: `SuggestionCollector`).

## [0.67.1] - 2026-10-18

### Fixed
- **`IronHive.Agent.Memory` works with MemoryIndexer 0.40.0.** MemoryIndexer 0.40.0 adds a `sourceRef` parameter to
  `IMemoryService.RememberAsync`, so 0.67.0 (built against 0.39.0) fails with `MissingMethodException` when an application
  resolves MemoryIndexer 0.40.0. This release is built against it; move `IronHive.Agent.Memory` together with MemoryIndexer.

### Dependencies
- Re-pinned sibling package(s) `MemoryIndexer` 0.39.0 -> 0.40.0.

## [0.67.0] - 2026-10-18

### Changed
- **The anchored compactor says where an error came from.** An «Errors» entry found in a tool result names the call that
  reported it — `LeaseQuorumLostException (from ReadFile logs/start.log)`, `CS0246 (from run_build)` — so a later question
  such as «which exception did the first log report» is answerable from the state block alone. One entry per code: a code
  first mentioned in a message gains its source when a tool result reports it.

### Fixed
- **A history summary no longer says an error never happened when the tool result named it on its last line.** The
  summarizer was shown the first 600 characters of each tool result, so the outcome a build, a test run or a log puts at its
  end never reached it — one summary wrote «no explicit error codes have occurred» beside a state block that listed the
  exception, and the model believed the summary. Results are shown by their start and their end, and the anchored compactor
  tells the summarizer the facts its state block keeps word for word (paths, references, errors — not the user's goal) so the
  summary does not contradict them.

## [0.66.0] - 2026-10-17

### Added
- **History compaction keeps the paths, links and IDs a later turn has to repeat exactly.** The anchored compactor's state block
  has a «References» section (`ConversationAnchors.References`): paths a tool read or listed (a modifying tool's path stays under
  «Files modified»), URLs from tool arguments and from user and assistant messages, GUIDs and full 40-character commit hashes —
  word for word, merged across compactions, and dropped after errors when the block is over its size limit. Tool results are not
  scanned (a search returns dozens of links); short hashes and `#123` numbers are not kept.

### Changed
- **Old tool results are masked in batches, so the prompt prefix — and a provider's prompt cache — stays stable between
  them.** Each new turn moved the masking boundary by one turn and masked that turn's results, so the prompt changed three
  turns back on every turn. `CompactionConfig.ObservationMaskingMinimumClearTokens` (default 2,000) waits until the results
  past the boundary add up to that many tokens and masks them together. An `ObservationMaskingProtectedTokens` budget is
  still enforced at once. Set it to 0 for the previous behaviour.
- **History compaction keeps more of what failed.** The anchored compactor's «Errors» list read .NET analyzer codes only
  (`CS`/`CA`/`IDE`/`SA` + digits); it now also keeps NuGet, MSBuild and SDK codes (`NU1102`, `MSB4018`, `NETSDK1045`),
  TypeScript (`TS2304`) and Rust (`E0425`) codes, exception and error type names (`FileNotFoundException`, `TypeError`) and HTTP
  error statuses (`HTTP/1.1 404`) from messages and tool results — known forms only, so hashes, dates and version strings are not
  kept — and records each once.

### Dependencies
- IndexThinking 0.30.0 (a stored placeholder or trimmed result is not reduced again).
- Re-pinned sibling package(s) `MemoryIndexer` 0.38.0 -> 0.39.0.

## [0.65.0] - 2026-10-17

### Changed
- **Breaking: observation masking is IndexThinking's `ToolResultMasker`; `ObservationMasker` is removed.** The rule
  `ContextManager` masks old tool results with (outside the newest user turns, or past `ObservationMaskingProtectedTokens`)
  now lives in IndexThinking, shared with its `ContextBudgetChatReducer`, so an M.E.AI pipeline that reduces with it masks
  a result to the same placeholder. Placeholders and the `retrieve_tool_result` id are unchanged. Migration: the
  `ContextManager` constructor's `observationMasker` parameter takes `IndexThinking.Reduction.ToolResultMasker`
  (`new ToolResultMasker(protectedTurns, minimumResultLength, protectedTokens, tokenCounter)` — its token counter is an
  IndexThinking `ITokenCounter`, default the same approximate counter `ContextTokenCounter` uses); `CompactionConfig` /
  `ContextManager.ForModel` users change nothing. A token budget without a counter is no longer refused.
- **Tool-result compaction is IndexThinking's `ToolResultTrimmer`** — the rule `ToolResultCompactor` applied (first 50 and
  last 20 lines past 30 000 characters) now lives there, shared with IndexThinking's `ContextBudgetChatReducer`, so any
  M.E.AI pipeline that reduces with it trims a result the same way. Output is unchanged; an invalid limit now names the
  trimmer's parameter (`maxChars`, `keepHeadLines`, `keepTailLines`).

### Dependencies
- Re-pinned sibling package(s) `IndexThinking` 0.27.0 -> 0.29.0.
- Re-pinned sibling package(s) `MemoryIndexer` 0.37.1 -> 0.38.0.

## [0.64.0] - 2026-10-17

### Added
- **A masked or shortened tool result can be read back by id: `CompactedResultTool`.** Register
  `CompactedResultTool.Create(contextManager)` in the loop's `Tools` and the model gets `retrieve_tool_result(id, offset?)`:
  the context manager keeps the original of each result it masks or shortens (also inside a turn), and the placeholder
  names the tool and the id instead of asking for the same call again — the call may have side effects or answer
  differently by now. A long original comes back in parts of at most `MaxToolResultChars`. Without the tool nothing is kept
  and the placeholders are unchanged. The tool is read-only for planning mode and approval rules.

### Changed
- **Breaking: compaction no longer rewrites the loop's history.** `AgentLoop` and `ThinkingAgentLoop` kept what context
  management prepared — summaries, masked and trimmed tool results, the goal reminder — as their history, so the originals
  were gone for good (only a repeated tool call could bring a result back, which a tool with side effects cannot).
  `History` now keeps every message as it happened; what is sent is a reduced view kept apart and extended turn by turn (a
  summary is made once, not redone from the whole history). Migration: code that persisted `History` to keep a session
  small now persists the full conversation — trim it yourself, or persist the turn's `Messages` as before; the goal reminder
  (`ContextManager.IsInjected`) is no longer in `History`.
- **A history compacted twice carries one summary.** A summary or an «earlier messages omitted» marker was kept with the
  system messages, so each compaction added one and they piled up at the front; it now opens the conversation the next
  compaction reduces, and the summarizer folds it into the new summary (it reads it as «earlier summary»).
- **The summarizer reads tool calls and results.** It read message text only, so the file paths, ids, error codes and
  outputs of tool rounds never reached a summary; each call (name and arguments) and each result now goes in, cut to a few
  hundred characters. The anchored compactor also takes error codes from tool results into its state block. The prompts
  asked for a quarter of the target length (`targetTokens / 4`, a leftover of a characters-to-tokens conversion); they now
  ask for the target.
- **Breaking: `ContextTokenCounter` counts a message the way IndexThinking 0.27.0 does.** Its own message count charged a
  tool call 10 tokens of structure and each image 85, and its text estimate undercounted Korean by about a quarter and JSON by
  a third; it now returns `ApproximateTokenCounter.Count(message)` - text, tool calls and results (content results by their
  parts), reasoning text, 1,000 per image, ratios fitted to o200k - so the agent's budgets and the chat client's window check
  agree. Counts grow for most histories, so compaction starts earlier. `ToolResultText.ImageTokens` and
  `ToolResultText.ImageCount` are removed. Migration: use `ApproximateTokenCounter.ImageTokens`; for an image count, count
  the image `DataContent` parts of the result.

### Dependencies
- IndexThinking 0.27.0.

## [0.63.0] - 2026-10-16

### Added
- **An approver can defer a call instead of holding it: `ApprovalResult.Defer(note)`.** The gate does not run the call and
  returns a `ToolCallRefusal` of the new kind `ToolCallRefusalKind.AwaitingApproval` — the model reads that the call has not
  run, is waiting for approval and that its outcome arrives in a later message — so the turn can end while a person takes
  hours to answer. The approver delivers the outcome itself (IronHive.Host does this for `run --server`). A `switch` over
  `ToolCallRefusalKind` without a default arm needs the new member.

### Dependencies
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.28.1 -> 0.29.0, `Ironbees.Core` 0.28.1 -> 0.29.0.
- Re-pinned sibling package(s) `MemoryIndexer` 0.33.0 -> 0.34.0.
- `Microsoft.Extensions.AI` / `.Abstractions` 10.10.x -> 10.11.0 (the floor MemoryIndexer 0.35.0 sets).
- Re-pinned sibling package(s) `MemoryIndexer` 0.34.0 -> 0.35.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.21.0 -> 0.22.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.22.0 -> 0.22.1.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.65.1 -> 0.66.0, `IronHive.Extensions.AI` 0.65.1 -> 0.66.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.22.1 -> 0.23.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.23.0 -> 0.23.1.
- Re-pinned sibling package(s) `MemoryIndexer` 0.35.0 -> 0.36.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.23.1 -> 0.24.0, `MemoryIndexer` 0.36.0 -> 0.37.0.
- Re-pinned sibling package(s) `MemoryIndexer` 0.37.0 -> 0.37.1.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.66.0 -> 0.66.1, `IronHive.Extensions.AI` 0.66.0 -> 0.66.1.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.29.0 -> 0.29.1, `Ironbees.Core` 0.29.0 -> 0.29.1, `IronProw.Core` 0.16.1 -> 0.16.2.

## [0.62.0] - 2026-10-14

### Added
- **`TextToolCallRecoveryChatClient.DroppedCallMarkupKey`**: when the client drops call markup from the text (below), the
  response's `AdditionalProperties` (the last update's, when streaming) carries the reason — `CallsNotAllowed` or
  `Unterminated` — so a host can say the model tried to keep working instead of answering.

### Fixed
- **`UseTextToolCallRecovery()` no longer turns text into a call on a request that allows none.** Under
  `ChatToolMode.None` (tools listed, no call offered — a last «answer now» round) a complete block became a call and the
  function-invoking client ran it on the round meant to end the turn. The block is now dropped and only the text before it
  is the answer.
- **Call markup that can never become a call no longer reaches the reader as answer text.** A response that ends inside a
  block (`…one more time.<tool_call>\n<function=` — the server stopped mid-call) passed through as it was; the text before
  the block is now the answer, streaming and non-streaming. Prose that names the format («the format is `<tool_call>`,
  followed by JSON») and complete blocks naming an unknown tool still pass through.
- **`OrchestratedAgentLoop.RunStreamingAsync` ends with the turn's record, and stores the turn.** The stream carried only
  the text deltas, so a consumer reading the final chunk's `Turn` (as every `IAgentLoop` stream ends) got nothing, and with
  a conversation store the streamed turn was never appended — only `RunAsync` stored it. Both paths now do the same.

### Dependencies
- Re-pinned sibling package(s) `TokenMeter` 0.13.0 -> 0.13.1.

## [0.61.0] - 2026-10-13

### Added
- **A tool call the model wrote as text can be run as the call it meant: `UseTextToolCallRecovery()`**
  (`TextToolCallRecoveryChatClient`, opt-in). When an OpenAI-compatible server's parser misses a call, it arrives as
  assistant text — Hermes / Qwen `<tool_call>{json}</tool_call>` or Qwen3-Coder `<function=…><parameter=…>` — and the turn
  ended as completed with the work undone. Placed right after `UseToolInvocationPipeline(…)`, it turns complete blocks that
  name an offered tool into calls, which the function-invoking client then runs; anything else passes through. Streaming
  and non-streaming.

### Fixed
- **A shell command stopped by its timeout has exited when the timeout is reported.** `ExecuteCommand` killed the process
  tree and threw at once, while the process could still be running; on Windows it still held its working directory, so
  the next command there, or deleting the directory, could fail with «being used by another process». It now waits up to
  5 s for the process to exit before throwing.

### Dependencies
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.64.0 -> 0.65.0, `IronHive.Extensions.AI` 0.64.0 -> 0.65.0, `Iyu.Conventions.Testing` 0.9.0 -> 0.10.0.
- Re-pinned sibling package(s) `IronProw.Core` 0.16.0 -> 0.16.1, `Iyu.Conventions.Testing` 0.10.0 -> 0.10.1.
- Re-pinned sibling package(s) `Iyu.Conventions.Testing` 0.10.1 -> 0.11.0, `Iyu.Conventions.Testing.Snippets` 0.10.1 -> 0.11.0, `TokenMeter` 0.12.0 -> 0.13.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.28.0 -> 0.28.1, `Ironbees.Core` 0.28.0 -> 0.28.1, `IronHive.Abstractions` 0.65.0 -> 0.65.1, `IronHive.Extensions.AI` 0.65.0 -> 0.65.1, `WebFlux` 0.26.0 -> 0.26.1.

## [0.60.2] - 2026-10-12

### Fixed
- **`ErrorRecoveryService` keeps the retry hint IronHive's provider exceptions carry.** `RateLimitException.RetryAfter` and
  `ProviderHttpException.RetryAfter` now reach `ErrorOccurrence.RetryAfter` (and so the recommended wait) without an IronProw
  failure reader registered. Before, the built-in reader read only an `HttpRequestException`'s status, so a rate limit's
  hint was dropped, and from IronHive 0.64.0 on (every provider raises `ProviderHttpException`) a 503's hint would have been too.

### Dependencies
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.62.0 -> 0.63.0, `IronHive.Extensions.AI` 0.62.0 -> 0.63.0.
- Re-pinned sibling package(s) `Iyu.Conventions.Testing` 0.6.0 -> 0.7.0, `MemoryIndexer` 0.32.0 -> 0.33.0.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.63.0 -> 0.64.0, `IronHive.Extensions.AI` 0.63.0 -> 0.64.0.

## [0.60.1] - 2026-10-12

### Fixed
- **The loop guards count only the current request.** `RepeatedResultGuardMiddleware`, `RepeatedCallGuardMiddleware` and
  `RepeatedErrorGuardMiddleware` read every tool call of the conversation, so asking again in a later message («list it
  again») could end that request as a loop on its first call, because earlier requests had already made the same call.
  They now count the calls since the user's latest message; an injected goal reminder does not start a new request.
- **`DefaultTaskPlanner` numbers steps by position.** A plan the model numbered from 0 came back with two steps sharing one
  `Index` (0, 1, 2 → 1, 1, 2), so step events could not tell them apart. `PlanStep.Index` is now always the 1-based position
  in the plan, and each `DependsOn` is translated through the model's own numbering (a dependency that names no step, or the
  step itself, is dropped).
- **`PlanAndExecuteOrchestrator` skips a step whose dependency failed, as documented.** It read `DependsOn` as list
  positions, while steps name each other by `Index`; with a planner's 1-based plan it checked the step after the one named.

### Dependencies
- Re-pinned sibling package(s) `MemoryIndexer` 0.31.0 -> 0.32.0.
- Re-pinned sibling package(s) `TokenMeter` 0.11.0 -> 0.12.0.

## [0.60.0] - 2026-10-11

### Removed
- **Breaking: three public components that no loop or factory ever used are gone** — `PromptCacheManager`,
  `PromptCachingOptions`, `CacheSavingsEstimate` and `CacheControl` (they wrote a cache hint into message properties that no
  provider reads, so nothing was cached); `McpToolDiscovery`, `PluginInfo` and `DiscoveredTool` (the loop takes MCP tools from
  `IMcpPluginManager`, and tool retrieval selects among them); `ScratchpadPlanTracker` (no plan executor reads a scratchpad).
  The README no longer lists prompt caching. Migration: delete the use; for MCP tools call `IMcpPluginManager.GetToolsAsync`.

### Changed
- **Breaking: `DefaultPlanExecutor` streams a step's text and reports its tool calls.** It now yields a `StepProgressEvent` for every
  text delta and a `StepToolCallEvent` (tool name, whether it succeeded) for every tool call once its result is in, before
  the `StepCompletedEvent`; before, it yielded only the completed event, so a host showing progress saw nothing until the step
  ended. A step that fails mid-stream keeps the text streamed so far in its `Output`. The model is now called with
  `GetStreamingResponseAsync`. Migration: a host that maps plan events with a catch-all arm adds a `StepToolCallEvent` arm (and expects `StepProgressEvent` text); a chat client that implements only `GetResponseAsync` must implement streaming.

### Documentation
- **The README says how to combine providers with `FallbackChatClientProvider`** and that it picks one provider on first
  use rather than failing over per call.

### Dependencies
- Re-pinned sibling package(s) `IndexThinking` 0.25.0 -> 0.25.1.
- Re-pinned sibling package(s) `IndexThinking` 0.25.1 -> 0.26.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.27.0 -> 0.28.0, `Ironbees.Core` 0.27.0 -> 0.28.0, `WebFlux` 0.25.0 -> 0.26.0.

### Changed
- **The nuget.org «Release Notes» of every package link to the GitHub release of its version**, whose notes are this CHANGELOG's section for that version.

## [0.59.0] - 2026-10-11

### Added
- **A turn reports the messages it added to the conversation.** `AgentResponse.Messages` and `TurnRecord.Messages` list the user
  message that started the turn (none for a continuation), then the assistant and tool messages, in order. A host that keeps
  the conversation itself appends them instead of diffing `History`. An injected goal reminder and compaction are not included.
  `AgentLoop` and `ThinkingAgentLoop` fill them on both paths; `OrchestratedAgentLoop` fills `AgentResponse.Messages` with the
  prompt and the final text.

## [0.58.0] - 2026-10-11

### Added
- **`IAgentLoop.Tools` returns the tools registered on the loop.** These are the catalog a per-turn `ChatOptions.Tools`
  override selects from, for example when a host resolves a request's tool names. Before, a host holding only the loop
  had no access to them, and each factory kept its own copy. `AgentLoop` and `ThinkingAgentLoop` return a snapshot of
  `AgentOptions.Tools`; `OrchestratedAgentLoop` returns an empty list, because its routed agents hold their own tools.
  **Breaking** for a class that implements `IAgentLoop`. Migration: add `Tools` and return the tools you register, or `[]`.
  NSubstitute doubles are unaffected.

### Changed
- **`OrchestratedAgentLoop` says that it reports no tool calls.** Its tools run inside the Ironbees framework, which returns the
  final text only, so `ToolCalls` is empty and the stream has no tool chunks even when tools ran — now documented on the type
  and in the README (no behaviour change).

### Dependencies
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.61.0 -> 0.62.0, `IronHive.Extensions.AI` 0.61.0 -> 0.62.0.

## [0.57.0] - 2026-10-11

### Added
- **A tool can report how much work its call did, outside what the model reads.** `ToolCallStats.Report(key, value)` (numbers,
  flags, short labels) from inside a tool run through `ToolInvocationPipeline` puts the values on that call's new
  `ToolCallResult.Stats` — on the streamed result chunk and the turn record — and never in the result text or anything sent to
  the model. Bounded per call (`MaxEntries` 16, `MaxKeyLength` 64, `MaxStringLength` 256; past a bound a value is dropped). A
  call that timed out keeps what it reported before it was stopped.
- **MCP plugin documents can be the `mcpServers` snippet an MCP server's docs give.** `McpPluginsConfigLoader.Parse(string)`
  / `Parse(JsonElement)` read IronHive's `plugins`, the de facto `mcpServers` object and VS Code's `servers` object (also in
  `.ironhive/plugins.json` / `.yaml`), and report what they refused or ignored per entry in the new
  `McpPluginsConfig.Issues` (`McpConfigIssue`: entry, `Refused` / `Ignored`, message) instead of failing at connect time.
  `PluginReloadEventArgs.ConfigIssues` carries them on hot reload. `disabled: true` / `enabled: false` adds the entry to
  `ExcludePlugins`.

### Changed
- **Breaking: an MCP plugin entry's transport is inferred, and an entry that cannot connect is left out.** Without
  `transport`/`type`, an entry with `url` is now HTTP (it was read as a stdio plugin with no command), and an entry with
  both `command` and `url`, neither, an unknown transport, or a value of the wrong type is refused and reported in
  `Issues` instead of being returned. Migration: if a refused entry appears in `Issues`, add the missing `command`/`url`
  or a `type`.
- **The packages from this repository depend on each other at exactly the same version** (`[x.y.z]`), not a floor.
  A consumer that moves one of them while a family member it depends on resolves at an older version now gets restore warning NU1608 naming
  the pair (an error where warnings are errors) — before, the mixed versions restored silently and could fail at run time.
  A member that reaches you only through another package's floor is not covered: pin every member you load and move them together.

### Fixed
- **A plugins file's `defaultTimeoutMs` now applies.** Every entry without its own `timeoutMs` used to be read as 30000,
  so the document default never reached any plugin.

### Dependencies
- Re-pinned sibling package(s) `WebFlux` 0.24.0 -> 0.25.0.

## [0.56.1] - 2026-10-10

### Fixed
- **A stream that fails after it started is `Network`, not `Unknown` or `FileSystem`.** `ErrorRecoveryService` read IronHive's
  `ProviderResponseException` without a documented status (a stream that ended without its completion signal, a vendor error
  with no status) as `Unknown`, and a connection reset mid-stream (`HttpIOException`, an `IOException`) as `FileSystem` — so
  the host's `ErrorEvent.Code` said `unknown` or `file_system` for a failure a retry can clear. Both are `Network` now; an
  ordinary `IOException` is still `FileSystem`.

## [0.56.0] - 2026-10-10

### Changed
- **Breaking: a research cancelled mid-run no longer ends as a finished report.** `ResearchOrchestrator` stopped its
  iteration and search-retry loops on cancellation and went on to write the report from what it had gathered.
  `ExecuteAsync` now returns its partial result (`IsPartial`, «Research was cancelled.»), as it already did for a cancel
  before the start; `ExecuteStreamAsync` throws `OperationCanceledException`. Migration: a caller that treated a report
  produced after cancelling as complete handles the partial result (or the exception on the streaming path).
- **`ErrorRecoveryService` reads a mid-stream provider failure as the HTTP error it stands for.** IronHive 0.61.0's
  `ProviderResponseException.EquivalentStatusCode` decides the category the way that status would (no failure reader
  needed): Anthropic's mid-stream `overloaded_error` (529) is `RateLimit` and waited, OpenAI's `server_error` (500) is
  `Network` and retried; `ErrorOccurrence.HttpStatusCode` carries the status. Before, they fell to message-text heuristics
  (usually `Unknown`).
- **HTTP 529 is `RateLimit`** (Anthropic «overloaded»), like 429 and 503 — before, it was `InvalidInput`.

### Dependencies
- Re-pinned sibling package(s) `WebFlux` 0.23.0 -> 0.24.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.25.0 -> 0.26.0, `Ironbees.Core` 0.25.0 -> 0.26.0, `IronHive.Abstractions` 0.59.1 -> 0.60.0, `IronHive.Extensions.AI` 0.59.1 -> 0.60.0.
- Re-pinned sibling package(s) `TokenMeter` 0.8.0 -> 0.9.0.
- Re-pinned sibling package(s) `TokenMeter` 0.9.0 -> 0.10.0.
- Re-pinned sibling package(s) `TokenMeter` 0.10.0 -> 0.11.0.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.60.0 -> 0.61.0, `IronHive.Extensions.AI` 0.60.0 -> 0.61.0, `IronProw.Core` 0.15.12 -> 0.16.0, `Ironbees.Core` 0.26.0 -> 0.27.0, `Ironbees.Autonomous` 0.26.0 -> 0.27.0.

## [0.55.1] - 2026-10-09

### Fixed
- **`ErrorRecoveryService` classifies IronHive's typed failures by their type.** A `ContextOverflowException` is now
  `ErrorCategory.ContextLimit` and a `RateLimitException` is `RateLimit` whatever their message says (before, only
  `BillingException` was matched by type; the other two fell to message-text heuristics and usually came out `Unknown`).
  The type is also found inside wrapping exceptions, and it outranks a status code or message text.

## [0.55.0] - 2026-10-09

### Added
- **A tool call can have a time limit.** `ToolInvocationOptions.MaxInvocationDuration` (null by default) bounds one call:
  past it the tool's token is cancelled and the model reads a `ToolCallRefusal` of the new kind `TimedOut` naming the tool
  and the limit; a tool that ignores its token is abandoned a few seconds later and the turn goes on. A tool carries its
  own limit with `tool.WithMaxDuration(...)` (`Timeout.InfiniteTimeSpan` for none), which wins over the default. Timeouts
  count toward `MaxRepeatedErrors`, so a model repeating the same slow call is stopped. Only the tool's run is timed —
  an approval wait around it is not. A streamed turn shows it on the call's `ToolResult` chunk (`RefusalKind = TimedOut`).
- **A turn can start from a `ChatMessage`.** `IAgentLoop.RunAsync(ChatMessage, …)` / `RunStreamingAsync(ChatMessage, …)`
  take a user message that carries more than text — an image, a page, an audio clip next to the request — and append it
  to the history like a string prompt (goal reminder, compaction and contributors unchanged). `OrchestratedAgentLoop`
  takes a text-only message and refuses one whose image it would have to drop (`NotSupportedException`).
- **Breaking: `IAgentLoop` has two new members** (`RunAsync(ChatMessage, ChatOptions?, CancellationToken)`,
  `RunStreamingAsync(ChatMessage, ChatOptions?, CancellationToken)`; the shorter overloads have default implementations).
  Migration: a class that implements `IAgentLoop` itself adds them — typically `_history.Add(message)` and the same turn
  as the string overload. Mocks (`Substitute.For<IAgentLoop>()`) need nothing.
- **Breaking: `ToolCallRefusalKind` has a new member, `TimedOut`.** Migration: a `switch` over the kind without a default
  arm handles it. `new ToolInvocationPipeline(steps, resultSteps)` gains an optional third argument (`options`) —
  recompile; pass your `ToolInvocationOptions` there for the default time limit.

### Fixed
- **An image a user sends with the request counts toward the context budget.** A `DataContent`/`UriContent` image in a
  user message was estimated at 0 tokens (only tool-result images were charged), so compaction started later than it
  should for image-heavy conversations.

### Changed
- **Breaking** — `RunStreamingAsync(string …)` checks an empty prompt when it is called, not when enumeration starts —
  the same `ArgumentException`, thrown earlier. Migration: code that called it with a possibly empty prompt and caught the
  exception around the `await foreach` catches it around the call.

### Dependencies
- Re-pinned sibling package(s) `TokenMeter` 0.7.10 -> 0.8.0.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.59.0 -> 0.59.1, `IronHive.Extensions.AI` 0.59.0 -> 0.59.1.

## [0.54.0] - 2026-10-09

### Fixed
- **Breaking: an account that cannot pay is no longer waited out as a rate limit.** `ErrorRecoveryService` put an exhausted quota
  (OpenAI `insufficient_quota`, which arrives as HTTP 429) under `RateLimit` → `WaitAndRetry`, and a 402 under
  `InvalidInput` → «Trying alternative approach». Both are now the new `ErrorCategory.Billing` → `Escalate` with no retry
  delay — from IronHive's `BillingException`, a 402 status, or the `insufficient_quota` code in a message.
  Migration: code that reads `ErrorOccurrence.Category` sees `Billing` where it saw `RateLimit` (exhausted quota) or
  `InvalidInput` (402).

### Dependencies
- Re-pinned sibling package(s) `IronHive.Abstractions` / `IronHive.Extensions.AI` 0.58.0 -> 0.59.0.
- Re-pinned sibling package(s) `WebFlux` 0.22.4 -> 0.23.0.

## [0.53.0] - 2026-10-09

### Added
- **`IEmbeddingProvider.EmbedQueryAsync` — searches embed their query on the query side.** An asymmetric embedding model
  (E5 `query: `/`passage: `, Nomic, a BGE query instruction) embeds a search differently from the text it is compared
  against. `EmbeddingToolRetriever` now embeds the turn it searches with `EmbedQueryAsync` and the tool descriptions with
  `EmbedBatchAsync`; `FallbackEmbeddingProvider` forwards the query method; `EmbeddingServiceAdapter` sends MemoryIndexer's
  `GenerateQueryEmbeddingAsync` to it, and `IronbeesEmbeddingProviderAdapter` sends Ironbees' `GenerateQueryEmbeddingAsync`
  (the agent-selection request) to it. The method defaults to `EmbedAsync`, so a symmetric provider needs no change.

### Removed
- **Breaking: `IAgentEmbeddingProvider` is gone — `EmbeddingServiceAdapter` takes an `IEmbeddingProvider`.** The memory
  adapter had its own embedding interface beside the one the tool retriever and the Ironbees adapter use, with no query
  role. Migration: implement `IronHive.Agent.Providers.IEmbeddingProvider` (`EmbedBatchAsync` takes an
  `IReadOnlyList<string>` and returns `float[][]`; add `ProviderName`, `IsAvailable`, `DisposeAsync`) or pass the provider
  you already register for tool retrieval.
- **Breaking: `IRerankProvider`, `RerankResult` and `FallbackRerankProvider` are removed.** No retriever, loop or tool
  in this library reranks, and the only implementations registered them where nothing resolved them. Migration: call a
  reranker (for example `LMSupply.Reranker`) directly.

### Dependencies
- Re-pinned sibling package(s) `Ironbees.Core` 0.24.6 -> 0.25.0, `Ironbees.Autonomous` 0.24.6 -> 0.25.0.

## [0.52.7] - 2026-10-08

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.24.5 -> 0.24.6, `Ironbees.Core` 0.24.5 -> 0.24.6, `MemoryIndexer` 0.30.0 -> 0.31.0, `TokenMeter` 0.7.9 -> 0.7.10. No source changes.

## [0.52.6] - 2026-10-08

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.29.0 -> 0.30.0. No source changes.

## [0.52.5] - 2026-10-07

### Changed
- **Log messages no longer carry user, operator or tool text.** DeepResearch logs the length of a query or prompt
  instead of the query (17 messages, including the Tavily provider's API error body), and the approval gate and the
  tool-result guard log that a tool was denied, rejected or withheld without the reason text (an operator's rejection
  logs only whether a reason was given). The reasons still reach the model and the caller through the refusal; logs
  leave a host's per-user boundary and outlive a deletion request. A test over every shipped log template keeps it so.
- Re-pinned sibling package(s) `MemoryIndexer` 0.28.0 -> 0.29.0.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.57.0 -> 0.58.0, `IronHive.Extensions.AI` 0.57.0 -> 0.58.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.24.4 -> 0.24.5, `Ironbees.Core` 0.24.4 -> 0.24.5, `IronProw.Core` 0.15.11 -> 0.15.12, `WebFlux` 0.22.3 -> 0.22.4.

## [0.52.4] - 2026-10-07

### Changed
- Re-pinned sibling package(s) `IronProw.Core` 0.15.10 -> 0.15.11, `MemoryIndexer` 0.27.0 -> 0.28.0. No source changes.

## [0.52.3] - 2026-10-07

### Changed
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.56.0 -> 0.57.0, `IronHive.Extensions.AI` 0.56.0 -> 0.57.0. No source changes.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.24.3 -> 0.24.4, `Ironbees.Core` 0.24.3 -> 0.24.4, `IronProw.Core` 0.15.9 -> 0.15.10.

## [0.52.2] - 2026-10-07

### Fixed
- **The plain `AgentLoop` records a thinking model's reasoning on the turn.** `TurnRecord.ThinkingContent` (the closing
  chunk of `RunStreamingAsync`, and what turn observers receive) and `AgentResponse.ThinkingContent` (`RunAsync`) hold
  the reasoning the chat client returned as `TextReasoningContent`, as `ThinkingAgentLoop` already did. Since 0.52.0 the
  plain loop streamed it as `ThinkingDelta` but left the record `null`, so a host that stores turns lost it.

## [0.52.1] - 2026-10-07

### Changed
- Re-pinned sibling package(s) `IronProw.Core` 0.15.8 -> 0.15.9, `WebFlux` 0.22.2 -> 0.22.3. No source changes.

## [0.52.0] - 2026-10-07

### Changed
- **`AgentLoop.RunStreamingAsync` streams a thinking model's reasoning as `ThinkingDelta`.** Reasoning that the chat client
  returns as M.E.AI `TextReasoningContent` (Chat Completions `reasoning_content`, e.g. llama.cpp/GPUStack, vLLM; Anthropic
  thinking) now arrives as `ThinkingDelta` chunks while the model thinks, as it already did from `ThinkingAgentLoop`.
  Before, the plain loop dropped it, so a host showed nothing during a long thinking phase and could not tell a thinking
  model from a stalled server. The reasoning is not part of `TextDelta` or the turn's `Content`. A consumer that handles
  `ThinkingDelta` (or ignores chunks it does not read) needs no change.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.55.1 -> 0.56.0, `IronHive.Extensions.AI` 0.55.1 -> 0.56.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.24.2 -> 0.24.3, `Ironbees.Core` 0.24.2 -> 0.24.3, `IronProw.Core` 0.15.7 -> 0.15.8.

## [0.51.1] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.24.1 -> 0.24.2, `Ironbees.Core` 0.24.1 -> 0.24.2, `IronHive.Abstractions` 0.55.0 -> 0.55.1, `IronHive.Extensions.AI` 0.55.0 -> 0.55.1, `IronProw.Core` 0.15.6 -> 0.15.7, `WebFlux` 0.22.1 -> 0.22.2. No source changes.

## [0.51.0] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.24.0 -> 0.24.1, `Ironbees.Core` 0.24.0 -> 0.24.1, `IronProw.Core` 0.15.5 -> 0.15.6.

### Added
- **A tool call's arguments can stream while the model writes them.** With `AgentOptions.StreamToolArguments = true`,
  `RunStreamingAsync` (both `AgentLoop` and `ThinkingAgentLoop`) also yields `ToolCallDelta` chunks with
  `IsComplete = false` — same `Id`, `NameDelta` on the first, `ArgumentsDelta` the provider's raw partial JSON — before the
  complete chunk, which still follows and is what tools run on. Needs a chat client built on IronHive's bridge and a
  provider that streams arguments (Chat Completions, Responses, Anthropic). Off by default.

### Dependencies
- IronHive.Abstractions 0.55.0; `IronHive.Extensions.AI` 0.55.0 is now referenced (the fragment content type).

## [0.50.2] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `IronProw.Core` 0.15.4 -> 0.15.5, `WebFlux` 0.22.0 -> 0.22.1. No source changes.

## [0.50.1] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.23.0 -> 0.24.0, `Ironbees.Core` 0.23.0 -> 0.24.0. No source changes.

## [0.50.0] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.20.0 -> 0.21.0, `IndexThinking` 0.24.2 -> 0.25.0, `IronHive.Abstractions` 0.53.1 -> 0.54.0, `WebFlux` 0.21.1 -> 0.22.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.22.1 -> 0.23.0, `Ironbees.Core` 0.22.1 -> 0.23.0, `IronProw.Core` 0.15.3 -> 0.15.4, `MemoryIndexer` 0.26.1 -> 0.27.0.

### Removed
- **Breaking: public types that nothing used are removed.** No code path in this library constructed, returned or accepted them, and no implementation existed where they were interfaces. Code that never named them is unaffected; code that did can delete the reference - there was no behaviour behind it.
  Removed: `SearchBatch` (DeepResearch).

## [0.49.2] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.53.0 -> 0.53.1, `WebFlux` 0.21.0 -> 0.21.1.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.22.0 -> 0.22.1, `Ironbees.Core` 0.22.0 -> 0.22.1, `IronProw.Core` 0.15.2 -> 0.15.3, `MemoryIndexer` 0.26.0 -> 0.26.1.

### Fixed
- **Breaking** (released as a patch) — **cancelling a call now cancels it.** 29 method(s) that take a `CancellationToken` caught every exception to
  return a fallback (`null`, an empty result, a failure value) or to log and continue, and treated the caller's own
  cancellation the same way. They now let the caller's `OperationCanceledException` through; other failures behave
  as before. Affected: MCP plugin loading and tool discovery, the chat client factory and fallback provider, history compaction, and the DeepResearch agents, query expander and Tavily search.
  Migration: code that relied on a cancelled call returning `null`, an empty result or a failure value now
  receives `OperationCanceledException` — catch it where a cancellation is expected.

## [0.49.1] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.25.0 -> 0.26.0. No source changes.

## [0.49.0] - 2026-10-06

### Fixed
- **Cancelling a turn stops the shell command it is running.** `ExecuteCommand` waited only for its own timeout (30 s
  by default), so a cancelled turn left the command running until then. It now kills the process tree and throws
  `OperationCanceledException` as soon as the invocation's token is canceled. `ReadFile`, `WriteFile`, `EditFile`,
  `GrepFiles` and `ManageTodo` take the token too (bound from the tool invocation; the model does not see it), and
  `GrepFiles` no longer swallows a cancellation as an unreadable file.
- **DeepResearch: `ResumeAsync` and `IResearchSession.FinalizeAsync` can be canceled.** `ResumeAsync` dropped its
  token and the session ran the rest of the research with none, so a resumed research could not be stopped.

### Removed
- **Breaking:** `IResearchSession.ContinueAsync`. Its only implementation threw `NotImplementedException`; finish a
  session with `FinalizeAsync`.

### Changed
- **Breaking:** `IResearchSession.GetCheckpointAsync`, `AddQueryAsync` and `FinalizeAsync` take an optional
  `CancellationToken`.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.52.0 -> 0.53.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.18 -> 0.22.0, `Ironbees.Core` 0.21.18 -> 0.22.0, `IronProw.Core` 0.15.1 -> 0.15.2.

## [0.48.4] - 2026-10-05

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.19.1 -> 0.20.0, `IronProw.Core` 0.15.0 -> 0.15.1, `MemoryIndexer` 0.24.0 -> 0.25.0, `WebFlux` 0.20.0 -> 0.21.0. No source changes.

## [0.48.3] - 2026-10-05

### Changed
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.51.1 -> 0.52.0, `IronProw.Core` 0.14.3 -> 0.15.0, `MemoryIndexer` 0.23.2 -> 0.24.0. No source changes.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.17 -> 0.21.18, `Ironbees.Core` 0.21.17 -> 0.21.18.

## [0.48.2] - 2026-10-05

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.16 -> 0.21.17, `Ironbees.Core` 0.21.16 -> 0.21.17, `IronHive.Abstractions` 0.51.0 -> 0.51.1, `IronProw.Core` 0.14.2 -> 0.14.3, `MemoryIndexer` 0.23.1 -> 0.23.2, `WebFlux` 0.19.6 -> 0.20.0. No source changes.

## [0.48.1] - 2026-10-05

### Fixed
- **DeepResearch's «WebFlux content extractor is not registered» exception is in English** (it was Korean). A
  convention test now scans every Agent and DeepResearch assembly's log templates and exception messages for non-ASCII
  text, replacing two tests that looked for Hangul in log templates only.

## [0.48.0] - 2026-10-05

### Changed
- **An identical call repeated with the same answer is still stopped as before; an identical call whose answer moves now
  runs.** `RepeatedCallGuardMiddleware` counts a run toward `MaxRepeatedCalls` only when it returned what the run after
  it returned (the text the model sees), for tools without target arguments. A status poll that advances (a download at
  10 %, 40 %, 70 %…) is progress and is no longer refused on the fourth call; a loop of the same call
  with the same result stops exactly as before, and a tool with target arguments keeps counting whatever it returns
  (an image described again with a different question is still the same image). The cost of the line: a tool whose answer differs on every call (a clock) is now bounded
  by the loop's step budget rather than by this guard.
- `RepeatedResultGuardMiddleware` and `RepeatedCallGuardMiddleware` share one definition of «the same result».
- The guards' acceptance envelope — the sequences they must stop and must let through, with where each was seen — is
  now one test table (`LoopGuardEnvelopeTests`); a guard change adds its row there.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.19.0 -> 0.19.1, `IndexThinking` 0.24.1 -> 0.24.2, `IronHive.Abstractions` 0.50.0 -> 0.51.0, `TokenMeter` 0.7.8 -> 0.7.9, `WebFlux` 0.19.5 -> 0.19.6.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.15 -> 0.21.16, `Ironbees.Core` 0.21.15 -> 0.21.16, `IronProw.Core` 0.14.1 -> 0.14.2, `MemoryIndexer` 0.23.0 -> 0.23.1.


### Dependencies
- Microsoft.Extensions.AI 10.10.0, Microsoft.Extensions.AI.Abstractions 10.10.1, Microsoft.Extensions.AI.OpenAI 10.10.1, OpenAI 2.14.0; Microsoft.Bcl.Memory 10.0.12.

## [0.47.0] - 2026-10-04

### Changed
- **The repeated-result guard no longer ends the edit-and-check loop.** `RepeatedResultGuardMiddleware` stops a model
  that keeps fetching content it already has; it also stopped a model that edited a file and re-ran the same check,
  when the check printed the same failure three times. A tool declared not read-only (a command, a write) is now
  outside that guard: running it again after other calls is not a re-read, and the same output is information.
  Consecutive identical calls are still refused by `RepeatedCallGuardMiddleware`. Tools that declare nothing are
  guarded as before.
- Re-pinned sibling package(s) `MemoryIndexer` 0.22.0 -> 0.23.0.

### Added
- **Tools declare whether they can change anything:** `tool.WithReadOnly(bool)` and
  `ToolInvocationHints.IsReadOnly(tool)` (`true`, `false`, or `null` when undeclared). An MCP tool answers with its
  server's `readOnlyHint` annotation, also through a wrapper. The built-in tools declare it: `ReadFile`,
  `ListDirectory`, `GlobFiles`, `GrepFiles` are read-only; `WriteFile`, `EditFile`, `DeleteFile`, `MoveFile`,
  `ExecuteCommand` and the todo tool are not.

### Fixed
- **The always-refused shell commands are the dangerous command itself, not anything that starts like it.** They were
  matched as substrings, so `rm -rf /tmp/build` was refused as «remove root», `| sha256sum` as «pipe into a shell», and
  `dd if=/dev/zero of=out.bin` as a disk write — whatever the permission rules allowed. Now `rm -rf /` (and `/*`), a
  pipe into `sh`/`bash`, `dd`/`>` onto a disk device, `mkfs`, `fdisk`, `format X:`, `chmod 777 /` and the fork bomb are
  refused; a command that only resembles one goes to the rules like any other (still asked about as Critical when a
  human decides).
- **`WriteFile` keeps an existing file's encoding and line endings, as `EditFile` does.** Overwriting a UTF-8 file with
  a byte-order mark, or a UTF-16 file, wrote plain UTF-8; content written with `\n` into a `\r\n` file changed every
  line ending; and `append: true` added UTF-8 bytes to a UTF-16 file. Content that itself carries `\r\n` is written as
  given, and a new file is still UTF-8 without a mark.

## [0.46.0] - 2026-10-04

### Added
- **`AgentOptions.Reasoning`: how much the model reasons, set once for every model call of every turn.** Both loops send
  it (`new ReasoningOptions { Effort = ReasoningEffort.Low }`); a per-turn `ChatOptions.Reasoning` replaces it for that
  turn. Until now a loop could only set reasoning per turn, so a host had to pass the same override on every call or
  leave a reasoning model to think without bound — tens of thousands of tokens on one call.

## [0.45.1] - 2026-10-04

### Changed
- Re-pinned sibling package(s) `IronProw.Core` 0.14.0 -> 0.14.1. No source changes.

## [0.45.0] - 2026-10-04

### Added
- **A tool can declare the arguments that name what a call acts on, and the loop guards then stop a model that keeps
  acting on one target while varying the rest.** `tool.WithTargetArguments(["path"])` (or `_meta`
  `"ironhive.invocation.target"` on an MCP tool): `RepeatedCallGuardMiddleware` and `RepeatedResultGuardMiddleware`
  compare those arguments alone, so describing one image again and again with and without a question is refused on the
  fourth call and ended on the second refusal. Undeclared tools keep full-argument comparison. A name the tool does not
  have is rejected (`ArgumentException`), or dropped when it comes from MCP `_meta`. `ToolInvocationHints` reads them.

### Changed
- **Breaking:** `McpPluginManager.WithDeclaredRetrievalHints` is renamed `WithDeclaredHints`, since it now carries target
  arguments as well as retrieval hints. Migration: rename the call.

## [0.44.0] - 2026-10-04

### Added
- **`ToolCallResult.RefusalKind`: a call the tool pipeline refused is told apart from a tool that ran and failed, and
  the refusals from each other.** All have `Success = false`; `RefusalKind` is the `ToolCallRefusalKind` (`Denied`,
  `ApprovalUnavailable`, `Rejected`, a loop guard, `InvalidArguments`, `ResultWithheld`), `null` when nothing refused
  the call. A host reporting a run's outcome can count permission refusals separately from guard stops.

### Fixed
- **A turn cut off at the function-invocation cap reports `StopReason.StepLimit`, not `Completed`.** At
  `MaximumIterationsPerRequest` Microsoft.Extensions.AI invokes the last round's calls and asks the model once more
  without tools, so the turn ended on text with no call pending and read as finished. The loop now counts the turn's
  tool-call rounds against the cap of the `FunctionInvokingChatClient` in its chain (streaming and non-streaming).
- **A turn whose answer was cut off and continued keeps its tool calls** (`ThinkingAgentLoop`, through IndexThinking
  0.24.1): `AgentResponse.ToolCalls` and the history held only the combined answer.

### Dependencies
- IndexThinking 0.24.0 -> 0.24.1.

## [0.43.1] - 2026-10-04

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.14 -> 0.21.15, `Ironbees.Core` 0.21.14 -> 0.21.15, `IronHive.Abstractions` 0.49.0 -> 0.50.0, `IronProw.Core` 0.13.8 -> 0.14.0. No source changes.

## [0.43.0] - 2026-10-04

### Changed
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.48.0 -> 0.49.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.13 -> 0.21.14, `Ironbees.Core` 0.21.13 -> 0.21.14, `IronProw.Core` 0.13.7 -> 0.13.8, `MemoryIndexer` 0.21.0 -> 0.22.0.

### Fixed
- **A tool result that is content — an MCP tool returning an image — is measured, masked, compacted and recorded as
  its text with the image named, not as a type name.** The MCP client hands the loop an image result as a list of
  text and image content; the token counter, observation masking, result compaction, the advisor's transcript and
  `ToolCallResult.Result` all read a result through `ToString()`, which for that list is
  `System.Collections.Generic.List`1[…]`. A masked or compacted image result therefore lost its text, the turn
  record named a type, and the budget was charged for the type name instead of the image.
- **`McpPluginManager.CallToolAsync` drops no images.** It kept the text blocks only; `McpToolResult.Images` now carries
  the result's images (decoded, in order). A guard replacement stands for the whole result, so its images are not kept.

### Added
- **`ToolResultText.Of(result)`** (`IronHive.Agent.Context`) — the text of a function result as the loop reads it:
  text parts, images as `[image image/png, 12.3 KB]`, never the bytes. `ToolResultText.ImageCount`, `ImageTokens`.
- **`McpToolResult.Images`**.

## [0.42.5] - 2026-10-04

### Changed
- Re-pinned sibling package(s) `IronProw.Core` 0.13.6 -> 0.13.7. No source changes.

## [0.42.4] - 2026-10-03

### Changed
- Re-pinned sibling package(s) `IronProw.Core` 0.13.5 -> 0.13.6. No source changes.

## [0.42.3] - 2026-10-03

### Changed
- Re-pinned sibling package(s) `IronProw.Core` 0.13.4 -> 0.13.5. No source changes.

## [0.42.2] - 2026-10-03

### Changed
- Re-pinned sibling package(s) `IronProw.Core` 0.13.3 -> 0.13.4. No source changes.

## [0.42.1] - 2026-10-03

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.18.2 -> 0.19.0, `IronProw.Core` 0.13.2 -> 0.13.3. No source changes.

## [0.42.0] - 2026-10-03

### Added
- **A request ends when the model keeps coming back for a result it already has.** `RepeatedResultGuardMiddleware`, in
  the default pipeline (`AddIronHiveAgent`, `ToolInvocationPipeline.CreateDefault()`), ends the request when the same tool
  returns the same result to identical arguments on `ToolInvocationOptions.MaxRepeatedResults` (default 3) separate
  visits, with other calls in between. The turn ends as `TurnStopReason.ToolTerminated` on a `ToolCallRefusal` of the new
  kind `RepeatedResult`, whose message names the likely cause. This is the shape of a working set larger than
  `ObservationMaskingProtectedTokens`: each read pushed an older one out, the model re-read them in rotation until the
  step limit, and once it stopped re-reading it wrote from memory. Consecutive repeats stay with the repeated-call guard,
  and a re-read whose result changed does not count. Set `MaxRepeatedResults = 0` to turn it off. A host that builds its
  own pipeline adds `new RepeatedResultGuardMiddleware(options)` after `RepeatedCallGuardMiddleware`.

### Changed
- **Masking inside one turn is driven by size, so short results no longer push out the reads still in use.**
  `CompactionConfig.ObservationMaskingProtectedRounds` counted tool rounds: in a turn that read several sources and then
  wrote one output per source, each write round (answering "ok") pushed the reads out, and the model wrote from
  placeholders. It is replaced by `ObservationMaskingProtectedTokens`, a token budget measured from the newest result
  back (with the manager's token counter): the results that fit are sent whole, older ones are masked, and the newest
  round's results are always whole. A result once masked stays masked with the same text as rounds are added.
  **Breaking** — **Migration:** replace `ObservationMaskingProtectedRounds = N` with
  `ObservationMaskingProtectedTokens` set to the room you want for recent results — for a known window, a fraction of
  it (for example a quarter); without one, a fixed size such as 8,000. `new ObservationMasker(…, protectedRounds)`
  becomes `new ObservationMasker(…, protectedTokens, tokenCounter)`.
- **A masked result names the call that produced it and says how to get it back.** The placeholder was
  `[Masked: tool result, N chars, ~M lines]`; it now repeats the call's arguments (cut at 200 characters) and says the
  content is no longer visible and that the tool can be called again with the same arguments — a model that needs it
  re-reads instead of guessing. This applies to masking across user turns too.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.47.0 -> 0.48.0.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.12 -> 0.21.13, `Ironbees.Core` 0.21.12 -> 0.21.13, `IronProw.Core` 0.13.1 -> 0.13.2.

- **A built-in tool that fails throws instead of returning "Error…" text.** `ReadFile`, `WriteFile`, `EditFile`,
  `DeleteFile`, `MoveFile`, `ListDirectory`, `GlobFiles`, `GrepFiles`, `ExecuteCommand` and `ManageTodo` returned
  failures as ordinary results, which the library's own guards counted as successes: a model retrying the same failing
  call ran to the iteration cap. They now throw (`FileNotFoundException`, `DirectoryNotFoundException`,
  `InvalidOperationException`, `ArgumentException`, `KeyNotFoundException`, `TimeoutException` for a command that timed
  out, carrying what it printed so far), so `RepeatedErrorGuardMiddleware` ends the request when the same failure
  repeats. The model reads the message when `IncludeDetailedErrors` is set. A path outside `AllowedRoots` is still a
  refusal returned as text. **Breaking** — **Migration:** code that calls `ToolProvider`/`TodoTool` methods directly
  and reads an "Error…" result catches the exception instead.
- **`UseToolInvocationPipeline` sends a failing tool's message to the model by default.** It sets
  `FunctionInvokingChatClient.IncludeDetailedErrors = true` (Microsoft.Extensions.AI's default is `false`, which tells
  the model only "Function failed"), so a model whose call failed — a wrong path, an `oldText` that is not unique — can
  correct it instead of retrying blind. This matches the Ironbees adapter, which always passed the message. Tools you
  register yourself are covered too: an exception whose message must not reach the model should be caught in the tool,
  or turn the default off with `UseToolInvocationPipeline(configure: c => c.IncludeDetailedErrors = false)`.
- **The anchored compactor keeps user messages word for word.** With `UseAnchoredCompaction`, the state block and the
  summary replaced everything older than the protected region, user messages included — and a summary can change what
  the user said: an instruction meant for one turn ("do not write any file yet") came back as a standing rule, and the
  model refused a later request to write. User messages now stay verbatim, in order; the state block and the summary
  stand in only for assistant replies and tool calls with their results. When the user messages alone exceed the
  target, the oldest join the summary first, as in the token-based compactor. Without a summarizer (or when it fails)
  the newest of the rest that fit are kept alongside them. A cancelled summarization now cancels the compaction instead
  of falling back to truncation.

### Fixed
- **Token estimates count Korean, Japanese and Chinese text at its own density, and count a message's text once.**
  `ContextTokenCounter` estimated every text at four characters per token, so CJK text — about one to one and a half
  characters per token — was counted at a quarter to a third of its size, and every budget and compaction threshold
  measured with it let that much more through. It now estimates per script with IndexThinking's
  `ApproximateTokenCounter`. A message's text was also counted twice (its `Text` and again from its `TextContent`);
  it is counted once, so user and assistant text now reads at about half its previous count (tool results were counted
  once already), and a conversation of mostly text compacts later than before.
- **Compaction no longer leaves a tool result without its call, or drops what the user said without a trace.** The
  default token-based compactor kept every tool result but kept a tool call only when its tool was in
  `ProtectedToolOutputs` — whose defaults (`read_file`, `grep`, `glob`) matched none of the built-in tools — so the
  compacted history carried results with no call before them. When those results filled the target it also dropped
  the older user and assistant messages with no summary and no marker, though a summarizer was configured: a decision
  the user made early in a session was gone, and the model said it had never been told. Compactors now move an
  assistant message that calls tools together with the results that answer it, cut the protected recent region
  between such groups, and drop any unpaired call or result from what they return. The token-based compactor keeps
  user messages and the groups of `ProtectedToolOutputs`, summarizes the rest (or, without a summarizer, says how many
  messages it left out), and when the kept groups alone exceed the target the oldest protected tool groups, then the
  oldest user messages, join the summary so the compaction reaches its target. `ProtectedToolOutputs` defaults now
  include the built-in names (`ReadFile`, `GrepFiles`, `GlobFiles`); results of other tools are summarized — the
  model can call them again.

## [0.41.0] - 2026-10-03

### Added
- **A model stuck re-issuing a refused call ends the request instead of the step budget.** The repeated-call guard
  refused an identical call past `MaxRepeatedCalls`, but a model that kept asking received a refusal every time until
  the function-invoking client's iteration limit — measured at 33 refusals in a row, ending as `StepLimit` ("needed
  more steps"). The new `ToolInvocationOptions.MaxRefusedRepeats` (default 2) ends the request on that many refusals in
  a row of the same call: the turn ends as `TurnStopReason.ToolTerminated` on a `ToolCallRefusal` of kind
  `RepeatedCall` that names the tool. 0 keeps the previous behaviour.

## [0.40.0] - 2026-10-02

### Changed
- **A failed delegated run throws instead of returning text.** `DelegationTools` returned "Delegation to 'x' failed: …"
  as an ordinary result, which no loop guard recognises as a failure: on a real model a delegation failing with "Model
  not found" was called again with reworded tasks until the iteration cap. It now throws an `InvalidOperationException`
  naming the agent and the cause, so the tool loop reports it to the model like any failing tool (the message with
  `IncludeDetailedErrors`) and `RepeatedErrorGuardMiddleware` ends the request when the same failure repeats. Refusals
  (depth, usage limit) still return text. **Migration:** code that invoked a delegation tool directly and read the
  failure text catches the exception instead.

## [0.39.1] - 2026-10-02

### Changed
- Re-pinned sibling package(s) `IndexThinking` 0.23.1 -> 0.24.0, `Ironbees.Autonomous` 0.21.11 -> 0.21.12, `Ironbees.Core` 0.21.11 -> 0.21.12, `IronHive.Abstractions` 0.46.1 -> 0.47.0, `IronProw.Core` 0.13.0 -> 0.13.1, `MemoryIndexer` 0.20.3 -> 0.21.0. No source changes.

## [0.39.0] - 2026-10-02

### Changed
- **A held tool set changes only for a confident match.** With `ToolRetrievalOptions.StickyToolLimit` on, a request's
  best-scored tool now changes the carried set only when it scores at least the new
  `ToolRetrievalOptions.StickyChangeScore` (default 0.7, just under the keyword retriever's name weight — the request
  covers the tool's whole name, or most of its name and description). Before, the best of whatever was left changed it:
  a generic follow-up such as "What can you help me with?" still has a best-scored tool, typically just above
  `MinRelevanceScore`, and each such change re-read the whole prompt on a hybrid-memory model. Pins, exact names and
  aliases change the set as before; a tool below the bar is reported in `Withheld` with its score. **Migration:** set
  `StickyChangeScore` to `MinRelevanceScore` (or 0) for the 0.37 rule; with `EmbeddingToolRetriever` tune it together
  with `MinRelevanceScore`, since its scores are `(cosine + 1) / 2`.

## [0.38.0] - 2026-10-02

### Added
- **`EditFile` built-in tool — change part of a file without rewriting it.** `EditFile(path, oldText, newText,
  replaceAll = false)` replaces exact text. `oldText` must occur exactly once unless `replaceAll`; zero or several matches
  are an error that leaves the file untouched (a match that differs only in whitespace is named as such). Line endings in
  the arguments are taken as the file's own, and the file's encoding and byte-order mark are kept, so only the replaced
  text changes. Measured before it existed: changing one value in a 1,400-line file through `WriteFile` took a 27B model
  a median of 243 s and 18k output tokens. It honours `FileToolOptions.AllowedRoots`, goes through the write
  interceptor, and the default tool-call policy judges it as an edit; planning mode leaves it out.

## [0.37.0] - 2026-10-02

### Changed
- **Sticky tool selection holds the set instead of growing it.** With `ToolRetrievalOptions.StickyToolLimit` on, the
  tools a conversation already sent are now sent again unchanged while they serve the request; the set changes only
  for a pin, a tool named exactly or by alias, or the request's best-scored tool. Before, every request's lower-ranked
  newcomers were appended, so the set grew on most messages — and since chat templates put the tools first, each
  growth re-read the prompt; on a hybrid or recurrent model, all of it, with no cache at all until the set stopped
  growing. Lower-ranked tools a held request would have added are not sent. **Migration:** none for callers; a trace
  that needs them reads the new `ToolRetrievalResult.Withheld`.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.46.0 -> 0.46.1.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.10 -> 0.21.11, `Ironbees.Core` 0.21.10 -> 0.21.11, `IronProw.Core` 0.12.2 -> 0.13.0.

### Added
- **`ToolRetrievalResult.Withheld`** — the tools a request selected but did not send because sticky selection held the
  carried set, each with the reason it was selected.

## [0.36.2] - 2026-10-02

### Changed
- Re-pinned sibling package(s) `IronProw.Core` 0.12.1 -> 0.12.2, `MemoryIndexer` 0.20.2 -> 0.20.3. No source changes.

## [0.36.1] - 2026-10-02

### Fixed
- **`DeleteFile` and `MoveFile` no longer invite a guess when the request is ambiguous.** Their descriptions now tell
  the model to act on the one file the request identifies and, when the name is not at the given path or several files
  could match, to change nothing and ask which one. Measured on a 27B model asked to "Delete temp.txt." with two
  candidates: 3 of 12 runs deleted both before, 0 of 12 after; a rename that needs the tools still uses them.

## [0.36.0] - 2026-10-02

### Added
- **Sticky tool selection for prefix-cached servers** (opt-in, `ToolRetrievalOptions.StickyToolLimit`). Tools a
  conversation already sent stay selected and go first, in the order first sent; newly selected tools follow. A local
  server whose chat template renders tools before the system text then re-reads from the first new tool instead of the
  whole prompt on every message. Over the limit the selection starts over. `AgentLoop` and `ThinkingAgentLoop` keep the
  list per conversation; direct retriever callers pass it in `ToolRetrievalOptions.StickyTools`. New
  `ToolSelectionReason.Carried` marks a tool kept only for that reason.
- **`DeleteFile` and `MoveFile` built-in tools.** An agent asked to rename a class could only empty the old file with
  `WriteFile`, leaving an empty file behind. `MoveFile(source, destination, overwrite = false)` refuses to replace an
  existing file unless told to and creates the destination directory; neither tool touches directories. Both honour
  `FileToolOptions.AllowedRoots` (a move checks both ends); the write interceptor does not run for them. The default
  tool-call policy judges `DeleteFile` as a delete (asks by default, `AskBeforeDelete`) and `MoveFile` as a delete of the
  source plus an edit of the destination, taking the stricter verdict. Planning mode leaves both out (not read-only).

### Changed
- **Selected tools are sent in a stable order: ordinal by name.** `KeywordToolRetriever` and `EmbeddingToolRetriever`
  used to return `SelectedTools` in selection order (pins, exact names, the scored tail by score, companions), so the
  same set came back reordered whenever the query moved the scores — and a prefix-cached local server re-read the whole
  prompt on every reordering. The selection order and its reasons are unchanged in `Selections`. A caller that read
  `SelectedTools[0]` as the top-ranked tool reads `Selections[0]` instead.
- **`McpPluginManager.GetToolsAsync` lists plugins in name order.** With two or more plugins the catalog came back in a
  different order on every process start.

## [0.35.1] - 2026-10-02

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.18.1 -> 0.18.2, `Ironbees.Autonomous` 0.21.9 -> 0.21.10, `Ironbees.Core` 0.21.9 -> 0.21.10, `IronHive.Abstractions` 0.45.4 -> 0.46.0, `IronProw.Core` 0.11.0 -> 0.12.1, `WebFlux` 0.19.4 -> 0.19.5. No source changes.

## [0.35.0] - 2026-10-02

### Changed
- **The loop reads a provider refusal the way the IronProw gateway does.** `ErrorRecoveryService` now uses
  `IronProw.Core`'s `IHttpFailureReader` and `DefaultErrorClassifier` instead of its own status table, so the agent
  retries exactly the statuses the gateway retries (408, 500, 502, 504) plus capacity (429, 503), which a single provider
  can only wait out. Other statuses are not retried — **501 and 505 no longer are** (they were treated as transient).
  New dependency: `IronProw.Core` (no ONNX or provider SDKs).

### Fixed
- **An OpenAI SDK refusal is classified by its status.** `ClientResultException` (System.ClientModel) was not read at
  all, so a 401 through the OpenAI provider fell through to message matching and was retried. It is now read like an
  `HttpRequestException` with a status.
- **A rate limit waits as long as the provider asked.** The `Retry-After` / `retry-after-ms` hint sets the retry delay
  (capped at `ErrorRecoveryConfig.MaxRetryDelay`); without a hint the delay is the exponential backoff as before.

### Added
- `ErrorOccurrence.HttpStatusCode` and `ErrorOccurrence.RetryAfter`.
- `ErrorRecoveryService(config, failureReaders)`: extra `IHttpFailureReader`s for provider-specific exceptions;
  `AddIronHiveAgent()` passes every registered `IHttpFailureReader`, the same registrations the IronProw gateway reads.

## [0.34.2] - 2026-10-02

### Fixed
- **A provider refusal is not retried as a network error.** `ErrorRecoveryService` read every `HttpRequestException` as a
  network failure, so the loop's one transient retry also spent a call (and a backoff) on a bad key (401/403), a rejected
  request (400, 404, 422 …) — the same request gets the same answer. The status now decides: 401/403 → authentication
  (escalate), 429 → rate limit, 408 and 5xx → retry, other 4xx → invalid input (no retry). Without a status (connection
  reset) it is still a network error.
- Every package now carries the `LICENSE` text, not only the MIT expression.

## [0.34.1] - 2026-10-01

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.19.3 -> 0.19.4. No source changes.

## [0.34.0] - 2026-10-01

### Added
- **AGENTS.md support**: `AgentsMdInstructions` (an `ISystemInstructionContributor`) adds the `AGENTS.md` files that apply
  to a working directory — from the repository root (the directory holding `.git`) down to it, root first so the nearest
  file comes last and wins where they disagree, as the AGENTS.md convention has it. Files above the repository are not
  read; outside a repository only the working directory's own file is. Read again every turn; `AgentsMdOptions.MaxCharacters`
  (default 32,000) leaves out the farthest files first.

## [0.33.0] - 2026-10-01

### Added
- **A usage limit can stop a turn between its tool rounds, not only before the next turn.** `UsageLimitChatClient`
  (`UseUsageLimit()` on a `ChatClientBuilder`, placed inside function invocation) checks the `IUsageLimiter` before each
  model call and records each call's usage after it. `AgentLoop` and `ThinkingAgentLoop` bind their limiter to it when
  the pipeline contains one unbound (as `ToolRoundContextChatClient` is bound), and then stop recording usage at the end
  of the turn. Before, a turn of many tool rounds ran past the limit and only the next turn was refused.

## [0.32.0] - 2026-10-01

### Added
- **Every turn says why it ended**: `AgentResponse.StopReason` and `TurnRecord.StopReason` (`TurnStopReason`) —
  `Completed`, `OutputLimit` (cut at the output-token limit), `ContentFilter`, `ToolTerminated` (a tool step such as
  the repeated-error guard ended the request), `AwaitingHostTools` (declaration-only tools to run, then `ContinueAsync`)
  and `StepLimit` (the function-invoking client's iteration limit left tool calls unrun). Read from what the turn
  actually produced, streamed or not; also on the `invoke_agent` span as `ironhive.agent.stop_reason`.
- **`AgentOptions.MaxTurnDuration`**: the longest one turn may run, model calls and tools together. A turn past it is
  cancelled and throws `TimeoutException`; the caller's own cancellation still throws `OperationCanceledException`.

## [0.31.0] - 2026-10-01

### Added
- **Every agent turn is an OpenTelemetry `invoke_agent` span** (GenAI semantic conventions) on the `IronHive.Agent`
  source (`AgentTelemetry.SourceName`): agent name, model, token usage (incl. cache reads), tool-call count, and the
  exception type with an error status when the turn throws. With `UseOpenTelemetry()` on the chat client, the model
  calls (`chat`) and tool runs (`execute_tool`) of the turn nest under it. No span is created while nothing listens.
- **`AgentOptions.Name`**: the agent's name on its spans.

## [0.30.0] - 2026-10-01

### Added
- **The repeated-error guard now sees a failure a tool reports as its result.** An MCP tool reports failure as an
  `isError: true` result and never throws, so a model repeating the same failing MCP call used to run until the iteration
  limit; it now ends after `MaxRepeatedErrors` identical failures, like a throwing tool. Recognised out of the box: MCP
  `CallToolResult`, the `JsonElement` an MCP client tool returns for it, and `McpToolResult`.
- **`ToolInvocationOptions.FailureOf`** (`Func<object?, string?>`): tells the loop guards how your own tools report
  failure as a value (return the error text, or null). A JSON string result arrives as a `string`.

### Fixed
- **A failing call repeated with the same arguments is no longer refused as "already ran successfully".** The
  repeated-call guard counted result-carried failures as successful runs.

## [0.29.0] - 2026-10-01

### Changed
- **Breaking: a tool call's verdict comes from `IToolCallPolicy`, not `IModeToolFilter`.** `IModeToolFilter.AssessRisk` is
  removed; `IToolCallPolicy.Evaluate(toolName, arguments)` returns the same `RiskAssessment` (`Allow` / `Deny` / `Ask`).
  `ToolCallPolicy` is the default (the permission rules, as before) and `AddIronHiveAgent` /
  `AddIronHiveAgentApprovalGate` register it unless you registered your own. `IModeToolFilter` keeps `FilterTools` and
  `IsToolPermitted`. Migration: an `IModeToolFilter` that overrode `AssessRisk` becomes an `IToolCallPolicy` registered in
  the container.
- **Breaking: `ApprovalGateMiddleware` and `ApprovalGate` take the policy.** Constructors are
  `(IToolCallPolicy policy, IHumanApprovalService? approver = null, ILogger? logger = null, IModeManager? modeManager = null,
  IModeToolFilter? modeToolFilter = null)`. Migration: `new ApprovalGateMiddleware(new ModeToolFilter(config), approver)`
  becomes `new ApprovalGateMiddleware(new ToolCallPolicy(config), approver)`.
- **Planning mode is enforced at the gate.** With a mode manager (with DI, whenever `IModeManager` is registered), a tool
  that is not read-only is denied while the mode is `Planning`, whatever the policy says. Idle and HumanInTheLoop are
  not verdicts, so a host that never fires a mode trigger is unaffected.
- **Read-only tools have one list.** Planning's read-only test (`IPermissionEvaluator.IsReadOnlyTool`) and the default
  `Tools` allow rules read the same built-in list; Planning now also permits the advisor and any `glob*` / `grep*` name.
- **Breaking: `IPermissionEvaluator.EvaluateDelete(filePath)`** (new member) — the `Edit` verdict, asked about when
  `PermissionConfig.AskBeforeDelete` (new, default `true`) is on. Before, every allowed delete was asked about with no way to
  turn it off. A custom evaluator implements the new member (delegating to `EvaluateEdit` keeps the old edit verdict).
- Re-pinned sibling package(s) `IndexThinking` 0.23.0 -> 0.23.1, `IronHive.Abstractions` 0.45.3 -> 0.45.4.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.8 -> 0.21.9, `Ironbees.Core` 0.21.8 -> 0.21.9.

### Added
- **`ApprovalRequest.CallId`**: the model's call id, so an approver on a wire can pair its request with the call's events.

## [0.28.0] - 2026-10-01

### Added
- **`McpPluginManager.WithDeclaredRetrievalHints(McpClientTool)` and `ToolRetrievalHints.ParseValue(object?)` are public**,
  so a host that lists MCP tools through its own clients carries `_meta` retrieval hints with one call.

### Fixed
- **Retrieval aliases match Korean, Japanese and Chinese requests.** An alias word had to be a whole word of the query.
  In Korean, particles and endings are written attached to the word (`전사` appears as `전사해줘`), and Han and Kana
  write words without spaces, so an alias in those scripts never matched a real request. Now:
  - A Hangul alias word of two or more syllables matches a query word it begins.
  - A Han or Kana alias word matches anywhere in a query word.
  - Other scripts keep the whole-word rule.

## [0.27.0] - 2026-09-30

### Added
- **Every tool call can run through one ordered pipeline.** `chatClient.AsBuilder().UseToolInvocationPipeline().Build(serviceProvider)`
  replaces `UseFunctionInvocation()` and sets a single `FunctionInvoker`: a `ToolInvocationPipeline` folded from the
  registered `IToolInvocationMiddleware` steps (around each call, first registered outermost) and
  `IToolResultMiddleware` steps (over each result, before the model reads it). A step short-circuits by returning a
  result without calling `next`, and ends the request with `FunctionInvocationContext.Terminate`. Register steps with
  `AddToolInvocationMiddleware<T>()` / `AddToolResultMiddleware<T>()`; `AddIronHiveAgent` registers the pipeline. Without
  DI, use `UseToolInvocationPipeline(new ToolInvocationPipeline(...))`. Building `UseToolInvocationPipeline()` with services
  that hold no pipeline throws rather than running tools unguarded.
- **The permission gate is a pipeline step you turn on.** `services.AddIronHiveAgentApprovalGate()` (or
  `new ApprovalGateMiddleware(filter, approvalService)`). Without it there is no gate; with it and no
  `IHumanApprovalService`, an `Ask` verdict is still refused.
- **Results a host supplies are guarded like in-process ones.** When the loop's chat client uses
  `UseToolInvocationPipeline()`, `ContinueAsync` / `ContinueStreamingAsync` (both loops) put the results appended in
  the trailing tool messages through the pipeline's result stage before the model reads them. Each result is processed
  once: earlier history and results the loop's own turns produced are not processed again.
- **A registered `IToolResultGuard` guards the container's pipeline.** It runs as a `ToolResultGuardMiddleware` result
  step (usable directly without DI), so the same guard covers a function-invoking client and the Ironbees adapter.
- **Default loop guards in the pipeline.** Registered by `AddIronHiveAgent` (and in `ToolInvocationPipeline.CreateDefault()`),
  tuned by `AgentServicesOptions.ToolInvocation` (`ToolInvocationOptions`):
  - a call whose arguments could not be parsed is not run, and the model reads the parse error
    (`RefuseUnparseableArguments`, on);
  - the same tool with identical arguments is not run again after 3 successful runs in a row (`MaxRepeatedCalls`);
  - the same tool failing with the same error 3 times in a row ends the request with a result instead of another retry
    (`MaxRepeatedErrors`).

  They are on by default because they only act on a loop that is already stuck, and they apply only where the pipeline
  is used: a plain `UseFunctionInvocation()` client behaves as before. Set a count to 0 to turn a guard off.
  `ToolCallRefusalKind` gains `InvalidArguments`, `RepeatedCall` and `RepeatedError`.
- **`DefaultPlanExecutor` takes a `ToolInvocationPipeline`** (optional; its tool calls default to the loop guards).
- **The Ironbees adapter stops a run that a tool call terminated.** When a step sets `Terminate`, the run ends after
  that tool turn. A streamed run ends with `FinishReason` `tool_terminated`
  (`ChatClientFrameworkAdapter.ToolTerminatedFinishReason`). Later calls of the same turn are answered as not run.

### Changed
- **The Ironbees adapter runs every tool call through the pipeline** instead of its own copy of the gate and guard,
  so any registered step applies there too. `AddIronbees` passes the container's pipeline and turns the permission gate
  on for it (`AddIronHiveAgentApprovalGate`), which keeps the adapter gated as before. That gate also applies to other
  clients built from the same container with `UseToolInvocationPipeline()`.
- **Breaking:** `ChatClientFrameworkAdapter`'s constructor takes `toolInvocationPipeline` in place of
  `permissionEvaluator`, `modeToolFilter`, `approvalService` and `toolResultGuard` (`maxToolTurns` moves after it).
  Migration: pass `new ToolInvocationPipeline([new ApprovalGateMiddleware(filter, approvalService)], [new ToolResultGuardMiddleware(guard)])`.
- **The adapter's single-client constructor honours tool calls.** `ChatClientFrameworkAdapter(IChatClient)` left the
  tool-turn limit at 0, so a run given tools through `AgentRunOptions.Tools` stopped before its first model call; it now
  uses the default limit (20).
- **Documentation comments describe behaviour only.** Code comments, build-file comments and test descriptions state
  what the code does and the condition that triggers it; references to internal tracking ids and tools are removed.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.18.0 -> 0.18.1, `IronHive.Abstractions` 0.45.2 -> 0.45.3.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.7 -> 0.21.8, `Ironbees.Core` 0.21.7 -> 0.21.8, `MemoryIndexer` 0.20.1 -> 0.20.2, `WebFlux` 0.19.2 -> 0.19.3.

### Removed
- **Breaking: `ApprovalGatedFunctionInvoker.Create`** (and the class). Migration: register the gate with
  `services.AddIronHiveAgentApprovalGate()`, or add `new ApprovalGateMiddleware(filter, approvalService)` to a
  `ToolInvocationPipeline`; a former `inner` invoker becomes a later `IToolInvocationMiddleware`.
- **Breaking: `ToolResultGuardedFunctionInvoker.Create`** (and the class). Migration: register the `IToolResultGuard`
  in the container, or add `new ToolResultGuardMiddleware(guard)` to a pipeline's result steps.
- **Breaking: `ToolResultGuardedFunctionInvoker.ApplyAsync`.** Migration: a host's own tool loop calls
  `pipeline.ProcessResultAsync(new ToolResultContext { ... })`, or `new ToolResultGuardMiddleware(guard).OnResultAsync(...)`.

## [0.26.0] - 2026-09-30

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.17.1 -> 0.18.0, `IronHive.Abstractions` 0.45.1 -> 0.45.2.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.6 -> 0.21.7, `Ironbees.Core` 0.21.6 -> 0.21.7, `WebFlux` 0.19.1 -> 0.19.2.

### Added
- **A tool can declare retrieval aliases and companion tools.** `tool.WithRetrievalHints(aliases:, companions:)`
  (or the `ToolRetrievalHints.AliasesKey` / `CompanionsKey` entries in `AITool.AdditionalProperties`, as a string
  sequence or one comma-separated string). A query holding an alias scores the tool as if it named it, so "undo
  that" reaches `restore_file_version`. A selected tool brings up to three declared companions along, outside the
  scored budget. `EmbeddingToolRetriever` embeds the aliases with the description.
- **A tool the query names exactly takes the first scored slots**, regardless of score and even when pins have
  used up the budget.
- **`ToolRetrievalResult.Selections`** lists every selected tool with its reason (`Pinned`, `ExactName`, `Alias`,
  `Scored`, `Companion`) and score. It is empty by default for other `IToolRetriever` implementations.

### Fixed

- **The shell tool keeps the end of long output.** Only the first 50,000 characters of each stream were kept, so
  the end of a long build, test run or script (where the error and the summary are) never reached the model. Each
  stream now keeps its first 20,000 and last 30,000 characters with a `[... N characters omitted ...]` marker. A
  command that times out also returns what it printed so far instead of only the timeout message.

## [0.25.6] - 2026-09-30

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.17.0 -> 0.17.1 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.25.5] - 2026-09-30

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.20.0 -> 0.20.1 — re-consumption of already-consumed iyulab packages. No source changes.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.5 -> 0.21.6, `Ironbees.Core` 0.21.5 -> 0.21.6 — re-consumption of already-consumed iyulab packages.
- Re-pinned sibling package(s) `WebFlux` 0.19.0 -> 0.19.1 — re-consumption of already-consumed iyulab packages.

## [0.25.4] - 2026-09-29

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.18.0 -> 0.19.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.25.3] - 2026-09-29

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.17.0 -> 0.18.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.25.2] - 2026-09-29

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.4 -> 0.21.5, `Ironbees.Core` 0.21.4 -> 0.21.5, `IronHive.Abstractions` 0.45.0 -> 0.45.1 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.25.1] - 2026-09-29

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.16.0 -> 0.17.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.25.0] - 2026-09-29

### Added
- **`ContextManager.FromConfig(tokenCounter, config, summarizer, contributors)`** builds a context manager that applies every
  `CompactionConfig` setting on a token counter you supply. `ForModel(name, config)` and the container registration both use it.
- **`PermissionConfigLoader.TryLoadFromDefaultLocations(dir, out config)`** loads the project permission file and says whether
  there was one, so a host with its own source of rules can fall back to it instead of to the built-in default.

### Fixed
- **The container's `ContextManager` applies the registered `CompactionConfig` in full.** `AddIronHiveAgent` built it with the bare
  constructor: of the config registered with `AddIronHiveAgentContext` only the trigger and compactor settings applied. Observation
  masking, tool-result compaction, the goal-reminder settings, `CompactOnOverflow` (now on by default, as documented) and
  `TargetRatio` never did, and `MaxContextTokens` did not reach the container's token counter.
- **`AddIronHiveAgentPermissions(configure)` starts from the default rules** (`PermissionConfig.CreateDefault()`). It started from an
  empty config, so configuring one rule silently dropped every default rule. **Behaviour change** for code that relied on the
  empty start: clear the lists in `configure` to get it back.
- **README:** the permissions example (`Configure<PermissionConfig>` had no effect), deep-research entry point and Tavily key,
  `[AIFunction]` (no such attribute), missing `using`s, MCP config file locations and hot reload, webhooks, planning, `AddIronbees`
  options, and the compaction default (token-based, not a 92% threshold) are now accurate.

## [0.24.1] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.44.0 -> 0.45.0 — re-consumption of already-consumed iyulab packages.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.3 -> 0.21.4, `Ironbees.Core` 0.21.3 -> 0.21.4 — re-consumption of already-consumed iyulab packages.

### Fixed
- **The packages carry the README**, so their nuget.org page shows it.

## [0.24.0] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.19.17 -> 0.20.0 — re-consumption of already-consumed iyulab packages.

### Fixed
- **The anchored compaction state block stays within `CompactionConfig.MaxAnchorStateChars`.** Anchors are merged across
  compaction rounds, and the block grew for the whole session whatever the setting said. Over the limit, the oldest entries
  are now left out first: completed steps, then errors, modified files and key decisions, with failed approaches last.
  `ConversationAnchors.FormatStateBlock(maxChars)` does the same for a caller.

### Removed
- **Breaking: `CompactionConfig.ToolSchemaCompression`.** Nothing read it. Tool schemas are compressed by
  `AgentOptions.ToolSchemaCompression`, the one the loops apply. Delete the `CompactionConfig` assignment; set the level on
  the loop's options if you have not already.

## [0.23.0] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.43.1 -> 0.44.0 — re-consumption of already-consumed iyulab packages.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.2 -> 0.21.3, `Ironbees.Core` 0.21.2 -> 0.21.3 — re-consumption of already-consumed iyulab packages.

### Added
- **Compaction waits for the server when the context window is not known (`CompactionConfig.CompactOnOverflow`, default
  on).** When `MaxContextTokens` is unset and the model is not in the catalog, the counter guesses 8192, and the loop
  summarized the history from about the third turn on a server with a far larger window. With `ToolRoundContextChatClient` in
  the pipeline, pre-emptive compaction is now withheld while the window is a guess. A model call that fails with
  `ContextOverflowException` is compacted once and retried once, and the window is learned from the error for the rest of the
  session (`ContextManager.LearnContextWindow`, `IContextTokenCounter.IsContextWindowEstimated`). Without that client, or with
  a known window, compaction stays pre-emptive as before.

### Fixed
- **`CompactionConfig.TargetRatio` is honoured.** Compaction always reduced the history to 70 % of the window whatever the
  setting said; it now uses the configured ratio (default still 0.70).

## [0.22.0] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.43.0 -> 0.43.1 — re-consumption of already-consumed iyulab packages.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.1 -> 0.21.2, `Ironbees.Core` 0.21.1 -> 0.21.2 — re-consumption of already-consumed iyulab packages.

### Added

- **A pipeline built before the loop's `ContextManager` exists can still mask per tool round.** `UseToolRoundContext()`
  (no argument) adds an unbound `ToolRoundContextChatClient`, which passes requests through until it is bound. `AgentLoop`
  and `ThinkingAgentLoop` bind their own manager when they are constructed over a client that contains one (found through
  `GetService`). This is the shape of a `ChatClientFactory` decorator, which is shared by every client the factory creates,
  while the manager is made per loop. `ToolRoundContextChatClient.Bind` / `.ContextManager` are public. Binding a second
  loop's manager to a client already bound to another throws: one pipeline serves one loop's context.
- `CompactionConfig.GoalReminder` (`GoalReminderOptions?`) reaches `ContextManager.ForModel`. Before, turning the reminder
  off meant not using `ForModel`.
- `ContextManager.IsInjected(message)`: whether a message was composed by the manager for one preparation.

### Fixed

- **The goal reminder no longer piles up or points at an old question.** It was appended as a user message on every model
  call and kept (three calls → three reminders), it named the session's *first* question as the "current goal", and tool
  retrieval read it as the user's request (a turn asking for `GrepFiles` retrieved tools for turn 1's question). The
  reminder is now marked as injected and recomposed on each preparation (at most one), it names the latest user request,
  and the loops skip it when they read the request.

## [0.21.0] - 2026-09-28

### Added

- **Observation masking inside one turn: `CompactionConfig.ObservationMaskingProtectedRounds` and
  `ToolRoundContextChatClient` (`.UseToolRoundContext(contextManager)`).** A task that is one user message followed by
  many tool rounds (reading a long document, walking a folder) is a single user turn, so
  `ObservationMaskingProtectedTurns` protected all of its results and every earlier result was re-sent at full size on
  every round until the model's window overflowed. With `ObservationMaskingProtectedRounds = N`, tool results older than
  the last N rounds are masked even inside the protected turn (the calls stay). Those rounds run inside
  `FunctionInvokingChatClient`, out of the loop's reach, so `UseToolRoundContext(contextManager)` placed after
  `UseFunctionInvocation()` applies the context manager's cheap reductions (tool-result compaction, masking — no LLM
  call) to each round's request. The loop's `History` keeps the full results. Default off: behaviour unchanged.
- `ContextManager.ReduceToolResults(history)`: those reductions as one call (also used by `PrepareHistoryAsync`).

## [0.20.0] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.42.0 -> 0.43.0 — re-consumption of already-consumed iyulab packages.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.21.0 -> 0.21.1, `Ironbees.Core` 0.21.0 -> 0.21.1 — re-consumption of already-consumed iyulab packages.

### Added

- **`IAgentLoop.ContinueAsync` / `ContinueStreamingAsync`: continue a conversation after the host has run a tool.**
  A tool declared without an implementation (`AIFunctionFactory.CreateDeclaration`) stops the turn with its call
  pending; the host runs it, appends a `Tool` message with the `FunctionResultContent`, and continues from that history
  without inventing a user message. Both have an overload with per-turn `ChatOptions` overrides (same merge as
  `RunAsync`). A history that does not end with a result for every pending call (or with a user message) is refused
  before the model is called, naming the calls still missing. Implemented by `AgentLoop` and `ThinkingAgentLoop`;
  `OrchestratedAgentLoop` throws `NotSupportedException` (the orchestrator has no host tools to continue from).
  **Breaking for your own `IAgentLoop` implementations:** add the four members.

### Fixed

- **Declaration-only tools (the host runs them) are known by their own name and description throughout the loop.**
  Planning mode matched a tool against `PermissionConfig.ReadOnlyTools` by name, but a tool created with
  `AIFunctionFactory.CreateDeclaration` was known by its CLR type name, so a host tool declared read-only was refused in
  Planning. Keyword and embedding tool retrieval scored such a tool without its name or description, and tool schema
  compression left it uncompressed. All of these now read `AITool.Name` / `Description`, and compression returns a
  compressed declaration (still nothing to invoke).

## [0.19.13] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.19.16 -> 0.19.17 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.12] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.19.15 -> 0.19.16 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.11] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.19.14 -> 0.19.15 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.10] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.19.13 -> 0.19.14 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.9] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.19.12 -> 0.19.13 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.8] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.19.11 -> 0.19.12 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.7] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.20.4 -> 0.21.0, `Ironbees.Core` 0.20.4 -> 0.21.0, `IronHive.Abstractions` 0.41.0 -> 0.42.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.6] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.19.10 -> 0.19.11 — re-consumption of already-consumed iyulab packages.

### Fixed
- **`McpPluginHotReloader` can be disposed synchronously.** It implemented only `IAsyncDisposable`, so a host that
  disposed it with `using` or registered it in a synchronously disposed container scope got an exception instead of
  the watcher stopping and the plugins disconnecting. It now implements `IDisposable` too, blocking on `DisposeAsync`.

## [0.19.5] - 2026-09-26

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.19.9 -> 0.19.10 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.4] - 2026-09-26

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.20.3 -> 0.20.4, `Ironbees.Core` 0.20.3 -> 0.20.4, `IronHive.Abstractions` 0.40.0 -> 0.41.0, `MemoryIndexer` 0.19.8 -> 0.19.9 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.3] - 2026-09-26

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.19.7 -> 0.19.8 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.2] - 2026-09-26

### Changed
- Re-pinned sibling package(s) `IndexThinking` 0.22.1 -> 0.23.0, `Ironbees.Autonomous` 0.20.2 -> 0.20.3, `Ironbees.Core` 0.20.2 -> 0.20.3, `IronHive.Abstractions` 0.39.0 -> 0.40.0, `MemoryIndexer` 0.19.6 -> 0.19.7 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.1] - 2026-09-26

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.20.1 -> 0.20.2, `Ironbees.Core` 0.20.1 -> 0.20.2, `IronHive.Abstractions` 0.38.0 -> 0.39.0, `MemoryIndexer` 0.19.5 -> 0.19.6 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.19.0] - 2026-09-25

0.18.0 was never published; its changes ship in 0.19.0.

### Added
- `TokenUsage.CachedInputTokens`, `TokenUsage.From(UsageDetails?)` (the one mapping the loops and tools share) and
  `TokenUsage.CostAt(ModelInfo?)`; `SessionUsage.TotalCachedInputTokens`.
- **`ApprovalGate`/`GateDecision`, `ToolInvocationScope` and `ToolResultGuardedFunctionInvoker.ApplyAsync` are public** —
  the rules a tool loop applies (permission verdict before a call, the conversation a tool sees, the result guard after
  it). The Ironbees adapter uses them from its own package, and a host's own loop can judge calls the same way.

### Fixed
- **Prompt-cache reads are priced at the cache-read rate** in the usage tracker, the turn guards' usage limiter and the
  advisor/delegation tools. A provider reports cache reads as part of the input (`UsageDetails.CachedInputTokenCount`),
  and every input token was priced at the full input rate, so a session with cache hits reported and budgeted a cost up
  to ten times too high — since IronHive 0.37.0 counts Anthropic's cache reads in the input, on every provider.
- **`IronHive.Agent` and `IronHive.DeepResearch` declare their license (MIT).** Their packages carried no license
  metadata, so nuget.org showed none and license scanners reported them as unlicensed.

### Changed
- **Breaking: long-term memory moved to a new package, `IronHive.Agent.Memory`.** `IronHive.Agent` no longer references
  MemoryIndexer, so a host that does not use memory no longer ships it. `SessionMemoryService`, `EmbeddingServiceAdapter`
  and `TextCompletionServiceAdapter` are now in `IronHive.Agent.Memory` (same namespace, `IronHive.Agent.Memory`); the
  interfaces `ISessionMemoryService` and `IAgentEmbeddingProvider` stay in `IronHive.Agent`. Migration: add
  `IronHive.Agent.Memory` if you construct any of the three classes.
- **Breaking: the MCP tool-call guard is an IronHive.Agent seam; FluxGuard moved to `IronHive.Agent.FluxGuard`.**
  `McpPluginManager` takes an `IMcpToolCallGuard` (`guard:`) instead of FluxGuard's `IMCPGuardrail` (`guardrail:`),
  so `IronHive.Agent` no longer references FluxGuard.Remote, whose ONNX Runtime natives every host shipped. Request
  and result checks, the fail-closed policy and the error texts are unchanged. Migration:
  `new McpPluginManager(guard: new FluxGuardMcpToolCallGuard(guardrail))`, or with DI
  `services.AddIronHiveAgentFluxGuard()` after registering the guardrail (a registered `IMCPGuardrail` is no longer
  injected by itself). `McpGuardrailToolResultGuard` moved to the same package (namespace `IronHive.Agent.FluxGuard`).
- **Breaking: the Ironbees integration moved to `IronHive.Agent.Ironbees`.** `IronHive.Agent` no longer references
  Ironbees.Core, whose ONNX Runtime natives and Azure.AI.ContentSafety every host shipped. Moved (same namespaces,
  `IronHive.Agent.Ironbees` and `IronHive.Agent.Delegation`): `ChatClientFrameworkAdapter`, `ChatClientLLMAdapter`,
  `AddIronbees`/`IronbeesOptions`, `OrchestratedAgentLoop`, `DelegationTools`, `DelegatedAgent`, `DelegationOptions`.
  Migration: add `IronHive.Agent.Ironbees` if you use any of them.
- **Breaking: `OpenAICompatibleEmbeddingProvider` no longer implements Ironbees' `IEmbeddingProvider`** (its
  `GenerateEmbeddingAsync`/`GenerateEmbeddingsAsync` are gone; `EmbedAsync`/`EmbedBatchAsync` and `ModelName` remain).
  To give it to Ironbees, wrap it: `new IronbeesEmbeddingProviderAdapter(provider, modelName)`.
- **Breaking: a permission file that cannot be read throws `PermissionConfigException` instead of becoming the
  defaults.** A malformed file, one without a `permissions` section, a misspelled section or key (`raed:`) or an
  unknown action (`dney`) used to yield `PermissionConfig.CreateDefault()` (or, for YAML, silently drop the misspelled
  section's rules, or read the action as `ask`) — the defaults allow more than a restrictive file would, so a typo
  widened what the agent may do. YAML is now read with YamlDotNet (the same keys); an unsupported file extension passed
  to `Load` throws `ArgumentException`. A missing file still yields the defaults.
- **`IronHive.Agent` no longer references `MemoryIndexer.Sdk`**, which nothing in it used. It brought SQLite,
  OpenTelemetry (with an OTLP exporter) and ModelContextProtocol server packages into every host. A host that uses the
  SDK's storage wiring references `MemoryIndexer.Sdk` itself.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.19.4 -> 0.20.0, `Ironbees.Core` 0.19.4 -> 0.20.0, `IronHive.Abstractions` 0.37.0 -> 0.38.0 — re-consumption of already-consumed iyulab packages. No source changes.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.20.0 -> 0.20.1, `Ironbees.Core` 0.20.0 -> 0.20.1, `MemoryIndexer` 0.19.4 -> 0.19.5 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.17.1] - 2026-09-24

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.19.3 -> 0.19.4, `Ironbees.Core` 0.19.3 -> 0.19.4, `IronHive.Abstractions` 0.36.0 -> 0.37.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.17.0] - 2026-09-24

### Added
- **`IToolResultGuard` — in-process tool results can be inspected before the model reads them.** Before, only MCP
  results went through a guard (`IMCPGuardrail`), and in-process tools reached the model unguarded.
  - `ToolResultGuardedFunctionInvoker.Create(guard)` installs the guard on a function-invoking client and composes
    behind `ApprovalGatedFunctionInvoker` through its `inner` argument.
  - The Ironbees adapter takes a `toolResultGuard` constructor argument; `AddIronbees` resolves it from DI.
  - A verdict allows the result, replaces it with a sanitized text, or withholds it. A withheld result is a
    `ToolCallRefusal` with the new `ToolCallRefusalKind.ResultWithheld`, so the call reports `Success = false`.
  - A guard that throws withholds the result (fail-closed, as on the MCP path).
  - `McpGuardrailToolResultGuard` reuses a FluxGuard `IMCPGuardrail` for in-process results.

## [0.16.1] - 2026-09-24

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.19.2 -> 0.19.3, `Ironbees.Core` 0.19.2 -> 0.19.3, `IronHive.Abstractions` 0.35.0 -> 0.36.0, `MemoryIndexer` 0.19.3 -> 0.19.4, `MemoryIndexer.Sdk` 0.19.3 -> 0.19.4, `WebFlux` 0.15.0 -> 0.16.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.16.0] - 2026-09-24

### Added
- **`AgentResponseChunk.ToolResult` — each tool call's outcome the moment it arrives.** `RunStreamingAsync` (and
  `ThinkingAgentLoop`'s) used to report a call's start (`ToolCallDelta`) and then nothing about it until the final
  `Turn`. It now yields a chunk carrying the `ToolCallResult` (`CallId` = the earlier `ToolCallDelta.Id`, name,
  arguments, result text, `Success`) as soon as the function-invocation middleware returns it — built by the same rule
  as the turn record's entry, so the two agree. Consumers that ignore the member are unaffected.
- **Host-declared read-only tools: `PermissionConfig.ReadOnlyTools`.** Name patterns (matched like `Tools`) of the
  host's own tools that only read; Planning mode offers and permits them next to the built-in read-only file tools.
  Before, a host tool could never run in Planning. It declares a side-effect class only — whether a call is allowed,
  asked about or denied stays with `Tools`. Readable from a permission file too (`readOnlyTools` in JSON,
  `read_only_tools:` list in YAML).

### Changed
- **Breaking** — `IPermissionEvaluator` gains `bool IsReadOnlyTool(string toolName)`. A custom evaluator adds it
  (return `false` to keep the old Planning behaviour).

## [0.15.10] - 2026-09-24

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.19.1 -> 0.19.2, `Ironbees.Core` 0.19.1 -> 0.19.2, `IronHive.Abstractions` 0.34.0 -> 0.35.0, `MemoryIndexer` 0.19.2 -> 0.19.3, `MemoryIndexer.Sdk` 0.19.2 -> 0.19.3, `TokenMeter` 0.7.7 -> 0.7.8 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.15.9] - 2026-09-24

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.19.0 -> 0.19.1, `Ironbees.Core` 0.19.0 -> 0.19.1, `TokenMeter` 0.7.6 -> 0.7.7, `WebFlux` 0.14.1 -> 0.15.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.15.8] - 2026-09-24

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.18.0 -> 0.19.0, `Ironbees.Core` 0.18.0 -> 0.19.0, `IronHive.Abstractions` 0.33.1 -> 0.34.0, `MemoryIndexer` 0.19.0 -> 0.19.2, `MemoryIndexer.Sdk` 0.19.0 -> 0.19.2, `TokenMeter` 0.7.5 -> 0.7.6 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.15.7] - 2026-09-23

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.17.3 -> 0.18.0, `Ironbees.Core` 0.17.3 -> 0.18.0, `MemoryIndexer` 0.18.5 -> 0.19.0, `MemoryIndexer.Sdk` 0.18.5 -> 0.19.0, `WebFlux` 0.14.0 -> 0.14.1 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.15.6] - 2026-09-23

### Changed
- Re-pinned sibling package(s) `IndexThinking` 0.22.0 -> 0.22.1, `MemoryIndexer` 0.18.4 -> 0.18.5, `MemoryIndexer.Sdk` 0.18.4 -> 0.18.5 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.15.5] - 2026-09-23

### Fixed
- **`FallbackChatClientProvider.GetAvailableModelsAsync` lists the models of the providers it holds.** It fell through to
  `IChatClientProvider`'s default and returned an empty list. It now returns the models of every available provider, in
  chain order, each entry naming its `Provider`.
- **`ChatClientLLMAdapter` (the Ironbees adapter over `IChatClientFactory`) carries usage, reasoning and the finish reason
  on the structured surface.** `RunStructuredAsync` and `StreamStructuredAsync` fell through to Ironbees' interface
  defaults: the result's `Usage` was always null although the chat response reported it, and the stream forwarded text
  only. `RunStructuredAsync` now returns `Usage`; `StreamStructuredAsync` emits `ThinkingChunk` for streamed reasoning,
  `UsageChunk`, and the finish reason on the closing `CompletionChunk`. Per-invoke `AgentRunOptions` are refused as before.

## [0.15.4] - 2026-09-23

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.17.2 -> 0.17.3, `Ironbees.Core` 0.17.2 -> 0.17.3, `IronHive.Abstractions` 0.33.0 -> 0.33.1 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.15.3] - 2026-09-23

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.18.3 -> 0.18.4, `MemoryIndexer.Sdk` 0.18.3 -> 0.18.4, `WebFlux` 0.13.0 -> 0.14.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.15.2] - 2026-09-22

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.12.0 -> 0.13.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.15.1] - 2026-09-22

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.18.2 -> 0.18.3, `MemoryIndexer.Sdk` 0.18.2 -> 0.18.3 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.15.0] - 2026-09-21

### Added
- **Agent Skills loader (`IronHive.Agent.Skills`).** A consumer that wants `SKILL.md` bundles no longer
  builds discovery, prompt injection and the load tool itself. `SkillDiscovery.Discover(SkillsConfig)`
  finds skills under the configured roots and validates the frontmatter as the specification's
  reference validator does — name pattern/length and directory match (NFKC), description 1–1024,
  compatibility ≤ 500, `metadata` string→string, no unknown keys — reporting what it rejects in
  `Diagnostics` instead of throwing. `SkillsLoader` turns the result into progressive disclosure that is
  enforceable: `Contributor` (an `ISystemInstructionContributor`, so it survives compaction and does not
  depend on the host's prompt) lists name + description; `LoadTool` (`load_skill`) returns the body, or a
  file inside the skill's directory, and refuses any path that resolves outside it. `SkillsConfig`:
  `Roots` (first root wins a name collision; the shadowed skill is reported), `Enabled` (also the
  order and the drop order), `Exclude`, `Filter`, `MaxMetadataCharacters` (default 12 000; what does
  not fit is dropped from the tail into `Dropped`, and stays loadable by name). `AddAgentSkills(config)`
  registers the loader and its contributor. Text only; `allowed-tools` is parsed and exposed, not enforced.
  `SkillsConfig.UnknownFields` decides what an undefined frontmatter key does — `Reject` (default, the
  validator's behaviour) or `Accept` with a warning diagnostic; a real skill tree measured here had 7 of 22
  skills carrying client-specific keys (`argument-hint`, `when_to_use`, …), which the strict default keeps out.
- **`ISystemInstructionContributor` — add a section to the system instructions without replacing the
  system prompt.** Until now the only way to tell the agent something more was `AgentOptions.SystemPrompt`,
  a whole-prompt replacement: adding one paragraph meant copying the host's default prompt, and the
  copy went stale whenever the host changed it. Register a contributor (in the container, or with
  `ContextManager.AddInstructionContributor`) and `ContextManager` adds its text as a system message
  after the system prompt on every prepared turn — contributors in order, then the scratchpad. Sections
  are recomputed each turn and are not stored in the conversation, so they are always current and
  survive compaction. With no contributor the prepared history is what it was. An agent loop that runs
  without a `ContextManager` does not apply contributors.
- `ContextFitWarning.Sections` — the system prompt and each contributed section with its token cost,
  largest first, so an over-budget warning says which section caused it. `ValidateContextFit` now
  judges the sections that will be sent, not only the stored system messages.
- **`FileToolOptions.AllowedRoots` — a boundary for the built-in file tools.** The working directory
  was never one: it is where relative paths start, and absolute paths or `..` left it freely. A host can
  now declare the directories `ReadFile`, `WriteFile`, `ListDirectory`, `GlobFiles` and `GrepFiles` may
  touch; a path that resolves outside all of them is refused with a message that tells the model it is
  a policy boundary rather than returning content, and glob / grep results found through a climbing
  pattern (`../**`) are held to it too. The check is made where the path is resolved, on the path the
  tool will actually open. **Default: empty — no boundary, behaviour unchanged.** Not covered, and said
  so in the XML docs: symbolic links and junctions are not followed, and `ExecuteCommand` is a shell
  that no path check confines.
- **`IFileWriteInterceptor` — a hook around the built-in `WriteFile` tool.** Set
  `FileToolOptions.WriteInterceptor` (`new ToolProvider(workingDirectory, options)` or
  `BuiltInTools.GetAll(workingDirectory, options)`) and it runs around every write: it receives the absolute path the tool resolved and a delegate that
  performs the write, may decline to call it, and may return text appended to the tool's success
  message. This is how a host attaches snapshots, auditing or a policy check to file writes without
  keeping its own copy of the file tools. Without an interceptor nothing changes.

### Fixed
- **Path rules judge the path the tool will open, not the text the model typed.** The permission
  layer matched the unresolved argument: with `Read: src/** -> Allow` and a default of `Deny`,
  `src/../../outside.txt` was **allowed** and the tool then opened a file outside the working
  directory; `public/../secrets/key.pem` slipped past a `secrets/**` deny; an absolute path to a file
  inside the working directory matched no relative rule. Paths are now resolved the way the file
  tools resolve them (against the new `PermissionConfig.WorkingDirectory`, default: the current
  directory) and matched as working-directory-relative paths, so every spelling of one file gets one
  answer.
- **`ExternalDirectory` rules are consulted.** Nothing called them. A path that resolves outside the
  working directory is now judged by them — and *not* by `Read`/`Edit`, whose catch-all `**/*` used
  to cover it — falling back to `DefaultAction`. **Behaviour change with the default configuration:**
  a read that climbs out of the working directory is asked about instead of allowed.
  `PermissionResult.OutsideWorkingDirectory` says when this happened.
- **`ListDirectory`, `GlobFiles` and `GrepFiles` answer to the `Read` rules** for the directory they
  search, in addition to their tool-name rule. A directory closed to `ReadFile` could be read through
  `GrepFiles`.
- **The scratchpad block no longer piles up.** The agent loops store the prepared history and prepare it
  again on the next turn, so every turn added another copy of the scratchpad's system message. Blocks
  that `ContextManager` composes are now marked, removed and recomputed on each preparation.

### Changed
- `BuiltInTools.GetAll` returns a mutable list, so a host can append its own tools to it.

## [0.14.8] - 2026-09-22

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.11.0 -> 0.12.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.14.7] - 2026-09-21

### Fixed
- **Correction to the 0.14.6 notes below.** They said the extraction timeout "now reaches the
  crawler". It did not: WebFlux 0.10.0's HTTP crawlers read neither timeout option, so through
  0.14.6 the configured value was enforced only by the extractor's own outer cancellation, exactly
  as before. WebFlux 0.11.0 (re-pinned here) is the release that honours `CrawlOptions.TimeoutMs`
  on every HTTP request. What a caller of `WebFluxIntegratedContentExtractor` observes is unchanged
  either way — a slow page fails after about `ContentExtractionOptions.Timeout` — because the
  outer cancellation is still in place with the same value.

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.18.1 -> 0.18.2, `MemoryIndexer.Sdk` 0.18.1 -> 0.18.2, `WebFlux` 0.10.0 -> 0.11.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.14.6] - 2026-09-21

### Fixed
- *(Corrected in 0.14.7 — the first sentence was wrong; see above.)* **The extraction timeout now reaches the crawler.** `WebFluxIntegratedContentExtractor` passed it as `CrawlOptions.Timeout`,
  a second spelling WebFlux never read (removed in WebFlux 0.10.0), so each request ran on the crawler's own 30-second default
  and only the outer cancellation enforced the configured value. It is now passed as `TimeoutMs`.

### Changed
- Re-pinned sibling package(s) `MemoryIndexer` 0.18.0 -> 0.18.1, `MemoryIndexer.Sdk` 0.18.0 -> 0.18.1, `WebFlux` 0.9.0 -> 0.10.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.14.5] - 2026-09-20

### Changed
- `TextCompletionServiceAdapter` no longer maps `TopP`, `PresencePenalty` or `FrequencyPenalty`.
  MemoryIndexer never populated them, so they always arrived null, and they are removed from
  `TextCompletionOptions` in MemoryIndexer 0.18.0. `Temperature`, `MaxTokens` and `StopSequences`
  are unchanged.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.16.0 -> 0.17.0, `MemoryIndexer` 0.17.16 -> 0.18.0, `MemoryIndexer.Sdk` 0.17.16 -> 0.18.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.14.4] - 2026-09-20

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.8.0 -> 0.9.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.14.3] - 2026-09-20

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.15.1 -> 0.16.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.14.2] - 2026-09-20

### Changed
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.32.0 -> 0.33.0, `WebFlux` 0.7.4 -> 0.8.0 — re-consumption of already-consumed iyulab packages. No source changes.
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.17.1 -> 0.17.2, `Ironbees.Core` 0.17.1 -> 0.17.2 — re-consumption of already-consumed iyulab packages. No source changes.

### Fixed
- **DeepResearch with `UseWebFluxPackage = true` extracted a placeholder sentence instead of the
  page.** The WebFlux-backed extractor preferred the crawler registered under the key
  `"Intelligent"`, which in WebFlux up to 0.7.x made no request and returned
  `"Basic Intelligent crawl result for {url}"` as a successful page. The extractor now fetches
  through the HTTP crawler. `UseWebFluxPackage` is off by default, so only consumers that turned it
  on were affected. The "no crawler registered" exception message is now in English.

## [0.14.1] - 2026-09-19

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.16.0 -> 0.17.1, `Ironbees.Core` 0.16.0 -> 0.17.1, `IronHive.Abstractions` 0.31.0 -> 0.32.0 — re-consumption of already-consumed iyulab packages. No source changes.

## [0.14.0] - 2026-09-19

### Changed
- Re-pinned sibling package(s) `Ironbees.Autonomous` 0.15.0 -> 0.16.0, `Ironbees.Core` 0.15.0 -> 0.16.0 — re-consumption of already-consumed iyulab packages. No source changes.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.30.0 -> 0.31.0 — re-consumption of already-consumed iyulab packages. No source changes.

### Fixed

- **DeepResearch judges sufficiency against `DeepResearchOptions.SufficiencyThreshold`.** The setting reached a field
  nothing read, and the judgement compared against a hardcoded 0.8, so research stopped at 0.8 whatever the host set.
  `SufficiencyScore` now carries the `Threshold` it was judged against.
- **`DeepResearchOptions.MinSourcesBeforeReport` takes effect.** While fewer sources have been collected than it asks for,
  research keeps iterating as long as the analysis still has a gap to search, even when the score is already
  sufficient. With no gap left there is nothing more to search, so research stops.
- **Streaming research (`ExecuteStreamAsync`) retries a search that found nothing and records failed queries**, the same
  as `ExecuteAsync`. Before this it searched once and dropped the failures.

### Removed

- **Breaking: options that nothing read.** `DeepResearchOptions.CheckpointBasePath` (there is no persistent checkpoint store) and
  `SessionExpiration` (there is no session store) are gone. `DefaultMaxIterations` and `DefaultMaxSourcesPerIteration` duplicated
  `ResearchRequest.MaxIterations` / `MaxSourcesPerIteration`, which are what run. `AnalysisOptions.EnableFindingVerification` had no
  verification step behind it. `ContentEnrichmentOptions.ContinueOnError` and `SearchExecutionOptions.ContinueOnError` described
  what always happens: a failed source or query is recorded and the rest continue. `ResearchRequest.OutputFormat` /
  `ReportGenerationOptions.OutputFormat` and the `OutputFormat` enum are gone too: reports are always Markdown, and no renderer
  existed for Html, Pdf or Json. Migration: delete the assignments. None of them changed behaviour.

## [0.13.0] - 2026-09-19

### Fixed

- **DeepResearch results report the tokens the run used.** `ResearchMetadata.TokenUsage` came from a field nothing
  wrote, so every result said 0 tokens. The built-in text-generation adapters now record each call into the run.
  `ResearchMetadata.EstimatedCost` is now `decimal?` and null — the run cannot price calls whose model it does not
  know, and a 0 read as «free».
- **`ThinkingAgentLoop` now enforces a configured usage limit and retries a transient failure once**, the
  same way `AgentLoop` always did. It had no way to receive either, so a session limit was silently ignored
  on the thinking path. The constructor takes two new optional parameters, `errorRecovery` and
  `usageLimiter`; both loops now share one implementation of these per-turn safeguards.
- **A streamed turn reports the usage of every model call it made, not just the last.** Under function invocation a
  turn makes several model calls, each reporting its usage; both loops kept only the last one, so a streamed turn
  with a tool call under-reported (and under-counted against a usage limit). The usage is now summed, as
  `ToChatResponse` does.
- **`ChatClientFrameworkAdapter` honours an agent's `tools` list.** An Ironbees agent that named its tools got the
  whole tool pool on this adapter (only the older `capabilities` filter was applied). It now gets exactly the named
  tools, and a name the pool does not provide fails the run with that name instead of leaving the tool silently out.

### Added

- **`ChatClientFrameworkAdapter` implements the structured run and stream.** Per-request `MaxTokens`, `MaxToolTurns`,
  `ThinkingEffort` (sent as `ChatOptions.Reasoning`) and `Tools` are applied; `Suggestions` is refused. Before, every
  per-request option threw `NotSupportedException` on this adapter. Results report summed usage, the number of model
  round-trips, and whether the run stopped at its tool-turn limit (`AgentRunResult.TurnLimitReached`; the stream ends
  with an unsuccessful `CompletionChunk` whose finish reason is `tool_turn_limit`).

- **Delegation: an Ironbees named agent as a tool the model can call** (`IronHive.Agent.Delegation`).
  `DelegationTools.Create(orchestrator, DelegatedAgent)` returns an `AIFunction` that runs the named agent on the
  sub-task it is given, with a per-delegation model, reasoning level, output cap and tool-turn limit. `DelegationOptions`
  bounds nesting depth (followed across agents), concurrency across a set of tools, and counts the delegated usage —
  priced on the delegated model — against the parent's usage limit. A refused or failed delegation, and a run cut off
  at its turn limit, come back as results the calling model can read.
- **Advisor: a tool that consults a stronger model** (`AdvisorTool.Create(advisorClient, AdvisorOptions)`). It takes
  no arguments; calling it sends the conversation so far, rendered as a transcript (tool results cut, reasoning left
  out), to the advisor model — with no tools — and returns its review. The conversation comes from
  `FunctionInvokingChatClient.CurrentContext`, from the Ironbees adapter's own tool loop, or from
  `AdvisorOptions.Conversation`. `MaxCalls`, `UsageLimiter` and `UsageTracker` bound and account for consultations.
  The default permission rules allow a tool named `advisor` (read-only); delegation tools are not allowed by default,
  since what they can do depends on the delegated agent's tools.

### Removed

- **Breaking: `ChatClientOptions` and `HistoryCompactorOptions.TargetCompressionRatio`.** The record was referenced by
  nothing; the compactor never read the ratio. An options roster test (`Iyu.Conventions.Testing`) now fails when a public
  option nothing reads is added.
- **Breaking: DeepResearch options nothing read** — `DeepResearchOptions.UseSmallModelForAnalysis`,
  `AnalysisModelId`, `SynthesisModelId`, `DefaultMaxBudget` and `ResearchRequest.MaxBudget`. Every research step ran
  on the one registered text-generation service whatever these said, and no budget was ever checked. Migration: delete
  the assignments; choose the model where you register the text-generation service.
- **Breaking: `ISubAgentService`, `SubAgentService`, `SubAgentTool`, `SubAgentType`, `SubAgentConfig`,
  `SubAgentContext`, `SubAgentResult` and `BuiltInTools.GetAll(workingDirectory, ISubAgentService)`.** The service
  set limits it never passed to the run, reported zero turns, could not be cancelled, and offered only two fixed
  profiles. Migration: define `explore`/`general` (or any) agents in Ironbees with the `tools` they may use, and
  expose them with `DelegationTools.Create`; code that called `ExploreAsync`/`GeneralAsync` directly calls
  `IAgentOrchestrator.ProcessStructuredAsync(task, new ProcessOptions { AgentName = "explore" })`.

### Changed
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.29.1 -> 0.29.2 — re-consumption of already-consumed iyulab packages. No source changes.
- Re-pinned sibling package(s) `IndexThinking` 0.21.2 -> 0.22.0 — re-consumption of already-consumed iyulab packages. No source changes.
- Re-pinned sibling package(s) `IronHive.Abstractions` 0.29.2 -> 0.30.0 — re-consumption of already-consumed iyulab packages. No source changes.

- Re-pinned `Ironbees.Core` and `Ironbees.Autonomous` 0.14.12 -> 0.15.0.

## [0.12.12] - 2026-09-19

This file starts at 0.12.12. Changes in earlier releases were not recorded here; the commit history is
the record for them.
