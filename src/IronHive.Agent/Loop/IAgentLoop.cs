using IronHive.Extensions.AI;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Loop;

/// <summary>
/// Agent loop interface for handling conversation cycles.
/// Implements "nO" style single-threaded master loop pattern.
/// </summary>
public interface IAgentLoop
{
    /// <summary>
    /// Runs the agent loop with the given prompt.
    /// </summary>
    /// <param name="prompt">User input prompt</param>
    /// <param name="cancellationToken">Cancellation token for graceful shutdown</param>
    /// <returns>Agent response</returns>
    Task<AgentResponse> RunAsync(string prompt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the agent loop with the given prompt, overriding per-turn chat options.
    /// </summary>
    /// <param name="prompt">User input prompt</param>
    /// <param name="overrideOptions">
    /// Per-turn <see cref="ChatOptions"/> overrides. <see cref="ChatOptions.Temperature"/>,
    /// <see cref="ChatOptions.MaxOutputTokens"/> and <see cref="ChatOptions.Tools"/> replace the
    /// loop's configured defaults for this turn only when set; unset fields fall back to the loop's
    /// own configuration. <see cref="ChatOptions.AdditionalProperties"/> entries are merged into the
    /// loop's own, with entries on <paramref name="overrideOptions"/> winning on key conflicts. Pass
    /// <c>null</c> for the same behavior as the two-argument overload.
    /// </param>
    /// <param name="cancellationToken">Cancellation token for graceful shutdown</param>
    /// <returns>Agent response</returns>
    Task<AgentResponse> RunAsync(string prompt, ChatOptions? overrideOptions, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the agent loop with streaming output.
    /// </summary>
    /// <param name="prompt">User input prompt</param>
    /// <param name="cancellationToken">Cancellation token for graceful shutdown</param>
    /// <returns>Async enumerable of response chunks</returns>
    IAsyncEnumerable<AgentResponseChunk> RunStreamingAsync(string prompt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the agent loop with streaming output, overriding per-turn chat options.
    /// </summary>
    /// <param name="prompt">User input prompt</param>
    /// <param name="overrideOptions">
    /// Per-turn <see cref="ChatOptions"/> overrides — same merge semantics as the
    /// <see cref="RunAsync(string, ChatOptions?, CancellationToken)"/> overload.
    /// </param>
    /// <param name="cancellationToken">Cancellation token for graceful shutdown</param>
    /// <returns>Async enumerable of response chunks</returns>
    IAsyncEnumerable<AgentResponseChunk> RunStreamingAsync(string prompt, ChatOptions? overrideOptions, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a turn from a user message that can carry more than text — an image to look at, a document page, an audio
    /// clip next to the request (<see cref="DataContent"/>, <see cref="UriContent"/>). The message is appended to the
    /// history exactly as a string prompt is (a string prompt is this with one <see cref="TextContent"/>); the goal
    /// reminder, compaction and turn contributors apply unchanged.
    /// </summary>
    /// <param name="message">A <see cref="ChatRole.User"/> message with at least one content part.</param>
    /// <param name="overrideOptions">Per-turn <see cref="ChatOptions"/> overrides — same merge semantics as the string overload.</param>
    /// <param name="cancellationToken">Cancellation token for graceful shutdown</param>
    /// <exception cref="ArgumentException"><paramref name="message"/> is not a user message, or has no content.</exception>
    Task<AgentResponse> RunAsync(ChatMessage message, ChatOptions? overrideOptions, CancellationToken cancellationToken = default);

    /// <summary><see cref="RunAsync(ChatMessage, ChatOptions?, CancellationToken)"/> with the loop's own options.</summary>
    Task<AgentResponse> RunAsync(ChatMessage message, CancellationToken cancellationToken = default)
        => RunAsync(message, overrideOptions: null, cancellationToken);

    /// <summary>
    /// Streaming counterpart of <see cref="RunAsync(ChatMessage, ChatOptions?, CancellationToken)"/>.
    /// </summary>
    IAsyncEnumerable<AgentResponseChunk> RunStreamingAsync(ChatMessage message, ChatOptions? overrideOptions, CancellationToken cancellationToken = default);

    /// <summary><see cref="RunStreamingAsync(ChatMessage, ChatOptions?, CancellationToken)"/> with the loop's own options.</summary>
    IAsyncEnumerable<AgentResponseChunk> RunStreamingAsync(ChatMessage message, CancellationToken cancellationToken = default)
        => RunStreamingAsync(message, overrideOptions: null, cancellationToken);

    /// <summary>
    /// Gives a running turn a message from the person — «not that site, the other one» — without cancelling it. The
    /// message is applied at the next point where the conversation can take it: after the tool calls of the current round
    /// have all finished (none is interrupted or left without a result), or after the answer being written, and the turn
    /// goes on for another round with it. It is kept in <see cref="History"/> as a user message, appears in the turn's
    /// <see cref="TurnRecord.Messages"/>, and a streamed turn reports it as <see cref="AgentResponseChunk.SteerApplied"/>.
    /// The rounds it adds count against the turn's limits. If the turn ends without applying it (an exception, a
    /// cancellation) it stays at the end of <see cref="History"/>, so the next turn or <see cref="ContinueAsync(CancellationToken)"/>
    /// answers it. Safe to call from another thread while the turn runs.
    /// </summary>
    /// <param name="message">A <see cref="ChatRole.User"/> message with at least one content part.</param>
    /// <returns>
    /// True when the running turn took the message. False when no turn is running or this loop does not take messages
    /// mid-turn (the default): send it as the next turn instead.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="message"/> is not a user message, or has no content.</exception>
    bool Steer(ChatMessage message)
    {
        UserTurn.Checked(message);
        return false;
    }

    /// <summary>
    /// Continues the conversation from the current <see cref="History"/> without adding a user message:
    /// the second half of a host-executed tool round trip. A tool declared without an implementation
    /// (<c>AIFunctionFactory.CreateDeclaration</c>) stops the turn with its call pending in <see cref="History"/>
    /// and in <see cref="AgentResponse.ToolCalls"/>. The host runs it, appends a <see cref="ChatRole.Tool"/> message
    /// with a <see cref="FunctionResultContent"/> per pending call (to this loop's history through
    /// <see cref="InitializeHistory"/>, or to a fresh loop's for a stateless host), and calls this.
    /// When the loop's chat client runs tools through a <see cref="Invocation.ToolInvocationPipeline"/>
    /// (<c>UseToolInvocationPipeline()</c>), the appended results go through its result stage first — a registered
    /// tool-result guard included — each result once; results the loop's own turns produced are not processed again.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The history does not end with results for every call of the last assistant message, or with a user message.
    /// </exception>
    Task<AgentResponse> ContinueAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="ContinueAsync(CancellationToken)"/> with per-turn <see cref="ChatOptions"/> overrides: same merge
    /// semantics as <see cref="RunAsync(string, ChatOptions?, CancellationToken)"/>.
    /// </summary>
    Task<AgentResponse> ContinueAsync(ChatOptions? overrideOptions, CancellationToken cancellationToken = default);

    /// <summary>
    /// Streaming counterpart of <see cref="ContinueAsync(CancellationToken)"/>. The history is checked when
    /// enumeration starts.
    /// </summary>
    IAsyncEnumerable<AgentResponseChunk> ContinueStreamingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Streaming counterpart of <see cref="ContinueAsync(ChatOptions?, CancellationToken)"/>.
    /// </summary>
    IAsyncEnumerable<AgentResponseChunk> ContinueStreamingAsync(ChatOptions? overrideOptions, CancellationToken cancellationToken = default);

    /// <summary>
    /// Initializes the conversation history with existing messages.
    /// Used for session restoration/resumption.
    /// </summary>
    /// <param name="messages">Messages to initialize the history with</param>
    void InitializeHistory(IEnumerable<ChatMessage> messages);

    /// <summary>
    /// Gets the current conversation history.
    /// </summary>
    IReadOnlyList<ChatMessage> History { get; }

    /// <summary>
    /// The tools registered on this loop — the catalog a per-turn <see cref="ChatOptions.Tools"/> override selects from
    /// (for example, a host resolving a request's tool names). Tool retrieval may narrow a turn's set further; this is the
    /// whole registered set, not one turn's. Empty when the loop has none of its own.
    /// </summary>
    IReadOnlyList<AITool> Tools { get; }

    /// <summary>
    /// Clears the conversation history (keeps system prompt if configured).
    /// </summary>
    void ClearHistory();

    /// <summary>
    /// Asynchronously gets the current conversation history.
    /// Override this in implementations that use async storage backends.
    /// </summary>
    Task<IReadOnlyList<ChatMessage>> GetHistoryAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(History);

    /// <summary>
    /// Asynchronously clears the conversation history.
    /// Override this in implementations that use async storage backends.
    /// </summary>
    Task ClearHistoryAsync(CancellationToken cancellationToken = default)
    {
        ClearHistory();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Asynchronously initializes the conversation history with existing messages.
    /// Override this in implementations that use async storage backends.
    /// </summary>
    Task InitializeHistoryAsync(IEnumerable<ChatMessage> messages, CancellationToken cancellationToken = default)
    {
        InitializeHistory(messages);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Agent response containing the result of a conversation turn.
/// </summary>
public record AgentResponse
{
    /// <summary>
    /// The text content of the response.
    /// </summary>
    public required string Content { get; init; }

    /// <summary>
    /// Whether the response contains text output.
    /// <c>false</c> when the model produced only thinking/tool content with no visible text (thinking-only turn).
    /// </summary>
    public bool HasTextOutput { get; init; }

    /// <summary>
    /// Tool calls made during this turn.
    /// </summary>
    public IReadOnlyList<ToolCallResult> ToolCalls { get; init; } = [];

    /// <summary>
    /// Token usage statistics.
    /// </summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>
    /// Thinking/reasoning content extracted from the response (if available).
    /// </summary>
    public ThinkingContent? ThinkingContent { get; init; }

    /// <summary>
    /// Text an <see cref="ITurnObserver"/> asked to append after this turn's output, or <c>null</c>
    /// when no observer appended anything.
    /// </summary>
    /// <remarks>
    /// It is already included at the end of <see cref="Content"/>, so a consumer that only renders
    /// Content still shows it. This property is what lets a consumer tell the appended text apart
    /// from what the model itself wrote; the addendum is never written into conversation history.
    /// </remarks>
    public string? Addendum { get; init; }

    /// <summary>
    /// The follow-up suggestions the model ended its answer with, when <see cref="AgentOptions.Suggestions"/> is set and the
    /// model wrote any; <c>null</c> otherwise. Their blocks are not part of <see cref="Content"/>.
    /// </summary>
    public IReadOnlyList<IronHive.Abstractions.Messages.Suggestion>? Suggestions { get; init; }

    /// <summary>Why the turn ended (it ended without an error; a failed turn throws).</summary>
    public TurnStopReason StopReason { get; init; }

    /// <summary>
    /// The messages this turn added to the conversation, as <see cref="TurnRecord.Messages"/> describes: the user
    /// message that started it (absent for a continuation), then the model's assistant and tool messages.
    /// </summary>
    public IReadOnlyList<ChatMessage> Messages { get; init; } = [];
}

/// <summary>
/// Thinking/reasoning content from the LLM's chain-of-thought process.
/// </summary>
public record ThinkingContent
{
    /// <summary>
    /// The thinking/reasoning text content.
    /// </summary>
    public string? Content { get; init; }

    /// <summary>
    /// Estimated token count for the thinking content.
    /// </summary>
    public int? TokenCount { get; init; }
}

/// <summary>
/// Streaming response chunk.
/// </summary>
public record AgentResponseChunk
{
    /// <summary>
    /// Text content chunk.
    /// </summary>
    public string? TextDelta { get; init; }

    /// <summary>
    /// Reasoning the model streams while it thinks, as it arrives — set when the model returns its reasoning
    /// (M.E.AI <see cref="Microsoft.Extensions.AI.TextReasoningContent"/>: Chat Completions <c>reasoning_content</c>,
    /// Anthropic thinking, the streaming reasoning separator), from <see cref="AgentLoop"/> and
    /// <see cref="ThinkingAgentLoop"/> alike. <see cref="ThinkingAgentLoop"/> also yields the turn-end thinking it
    /// extracts (metadata, <c>&lt;think&gt;</c> tags). Never part of <see cref="TextDelta"/>.
    /// </summary>
    public string? ThinkingDelta { get; init; }

    /// <summary>
    /// Tool call in progress.
    /// </summary>
    public ToolCallChunk? ToolCallDelta { get; init; }

    /// <summary>
    /// A tool call that just finished: its outcome, on its own chunk, the moment the result arrives.
    /// <see cref="ToolCallResult.CallId"/> is the <see cref="ToolCallChunk.Id"/> of the call's earlier
    /// <see cref="ToolCallDelta"/>, and the record is built by the same rule as the matching entry of the final
    /// <see cref="Turn"/>. Results arrive only when the chat client invokes tools (function-invocation middleware);
    /// otherwise no chunk carries this.
    /// </summary>
    public ToolCallResult? ToolResult { get; init; }

    /// <summary>
    /// Final token usage (only set on last chunk).
    /// </summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>
    /// What one model request of the running turn used, as soon as the provider reported it. The final chunk's
    /// <see cref="Usage"/> is the sum of these - add up one or the other, not both. A turn that is cancelled or fails has no
    /// final chunk, so these are all that says what it spent.
    /// </summary>
    public TokenUsage? RequestUsage { get; init; }

    /// <summary>
    /// The completed turn's record — the text it produced and the tools that produced it. Set only on
    /// the final chunk, which the loop always emits once the stream ends.
    /// </summary>
    /// <remarks>
    /// The non-streaming path always returned <see cref="AgentResponse.ToolCalls"/>; the streaming
    /// path used to yield tool calls one delta at a time and never a consolidated record, so every
    /// consumer that wanted "what did this turn actually do" rebuilt the correlation itself. If an
    /// <see cref="ITurnObserver"/> appended text, that text rides on this same final chunk as
    /// <see cref="Addendum"/>, while <see cref="TurnRecord.Content"/> stays the model's own text.
    /// </remarks>
    public TurnRecord? Turn { get; init; }

    /// <summary>
    /// Text an <see cref="ITurnObserver"/> asked to append after this turn's output. Set only on the
    /// final chunk (the one carrying <see cref="Turn"/>), and only when an observer appended
    /// something; <c>null</c> on every other chunk.
    /// </summary>
    /// <remarks>
    /// It is the streaming counterpart of <see cref="AgentResponse.Addendum"/>. It is deliberately
    /// not delivered as a <see cref="TextDelta"/>: a consumer that renders, aggregates or persists the
    /// model's text must be able to tell an observer's note apart from what the model wrote without
    /// re-deriving it from the concatenated string. Like the non-streaming addendum it is never
    /// written into conversation history.
    /// </remarks>
    public string? Addendum { get; init; }

    /// <summary>
    /// A message given to the running turn through <see cref="IAgentLoop.Steer"/>, at the point it was applied: the deltas
    /// after this chunk answer it.
    /// </summary>
    public ChatMessage? SteerApplied { get; init; }
}

/// <summary>
/// Result of a tool call execution.
/// </summary>
public record ToolCallResult
{
    /// <summary>
    /// The provider's id for this call — the same value a streaming <see cref="ToolCallChunk.Id"/>
    /// carried, so a consumer can pair the call it saw start with the outcome reported here.
    /// </summary>
    public string? CallId { get; init; }

    /// <summary>
    /// Name of the tool that was called.
    /// </summary>
    public required string ToolName { get; init; }

    /// <summary>
    /// Arguments passed to the tool.
    /// </summary>
    public required string Arguments { get; init; }

    /// <summary>
    /// Result returned by the tool.
    /// </summary>
    public required string Result { get; init; }

    /// <summary>
    /// Whether the tool call succeeded, or <c>null</c> if the outcome is unknown.
    /// </summary>
    /// <remarks>
    /// An <see cref="IAgentLoop"/> only extracts this call from the model's response — it does not
    /// invoke the tool itself. This is <c>null</c> unless the underlying <c>IChatClient</c> was
    /// wrapped with Microsoft.Extensions.AI's function-invocation middleware
    /// (<c>UseFunctionInvocation()</c>), in which case it reflects whether that middleware's
    /// invocation actually succeeded. A call the permission gate refused
    /// (<see cref="Mode.ToolCallRefusal"/>) is <c>false</c>: it produced a result the model can read,
    /// but the tool did not run.
    /// </remarks>
    public bool? Success { get; init; }

    /// <summary>
    /// Why the tool invocation pipeline refused the call, or <c>null</c> when it did not
    /// (<see cref="Mode.ToolCallRefusal"/>): a permission rule (<see cref="Mode.ToolCallRefusalKind.Denied"/>), a denied or
    /// unavailable approval, a loop guard, unparseable arguments, or a guard that withheld the result. <see cref="Success"/>
    /// is <c>false</c> for every one of them; this tells them apart from a tool that ran and failed, and from each other.
    /// </summary>
    public Mode.ToolCallRefusalKind? RefusalKind { get; init; }

    /// <summary>
    /// What the tool reported about its own work during this call (<see cref="Invocation.ToolCallStats"/>) — items
    /// visited, bytes read, why it stopped — or <c>null</c> when it reported nothing. Never part of <see cref="Result"/>
    /// and never sent to the model; bounded by <see cref="Invocation.ToolCallStats.MaxEntries"/> and the other limits there.
    /// </summary>
    public IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Stats { get; init; }
}

/// <summary>
/// A streaming tool-call chunk carried inside <see cref="AgentResponseChunk.ToolCallDelta"/>.
/// </summary>
/// <remarks>
/// <para>
/// By default the built-in <see cref="AgentLoop"/> and <see cref="ThinkingAgentLoop"/> emit one chunk per call with
/// <see cref="IsComplete"/> = <c>true</c>: the chat client has already accumulated the streaming fragments into the
/// materialised <see cref="Microsoft.Extensions.AI.FunctionCallContent.Arguments"/>, so <see cref="ArgumentsDelta"/>
/// parses as JSON.
/// </para>
/// <para>
/// With <see cref="AgentOptions.StreamToolArguments"/> on (and a chat client built on IronHive's bridge), the call is
/// also streamed while the model writes it: chunks with <see cref="IsComplete"/> = <c>false</c> and the same
/// <see cref="Id"/>, <see cref="NameDelta"/> on the first only, <see cref="ArgumentsDelta"/> the provider's raw
/// partial JSON — then the complete chunk as above. A consumer that only cares about calls can skip
/// <see cref="IsComplete"/> = <c>false</c> chunks.
/// </para>
/// <para>
/// Use <see cref="ToolCallChunkFactory.FromFunctionCall"/> to build chunks from
/// provider-produced <see cref="Microsoft.Extensions.AI.FunctionCallContent"/>; it encodes the
/// canonical "complete-in-one-chunk, JSON-serialised arguments" contract.
/// </para>
/// </remarks>
public record ToolCallChunk
{
    /// <summary>
    /// Stable identifier for the tool call. All chunks that belong to the same tool call
    /// — including intermediate deltas and the final completion chunk — share the same
    /// <see cref="Id"/>.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Tool name. When <see cref="IsComplete"/> is <c>true</c> (the default, and the only
    /// mode produced by the built-in loops) this is the complete tool name. When
    /// <see cref="IsComplete"/> is <c>false</c> this may be a partial fragment that consumers
    /// must accumulate across chunks that share the same <see cref="Id"/>.
    /// </summary>
    public string? NameDelta { get; init; }

    /// <summary>
    /// Tool arguments serialized as JSON.
    /// <para>
    /// When <see cref="IsComplete"/> is <c>true</c> (the default, and the only mode produced
    /// by the built-in loops) this is the complete, parseable JSON for the tool call
    /// — consumers may feed it straight into <c>JsonDocument.Parse</c>.
    /// </para>
    /// <para>
    /// When <see cref="IsComplete"/> is <c>false</c> this is an opaque fragment of the
    /// provider's raw stream and consumers must accumulate across subsequent chunks
    /// (sharing the same <see cref="Id"/>) before attempting to parse.
    /// </para>
    /// </summary>
    public string? ArgumentsDelta { get; init; }

    /// <summary>
    /// Whether this chunk carries the complete tool call. When <c>true</c>,
    /// <see cref="NameDelta"/> is the final name and <see cref="ArgumentsDelta"/> is valid,
    /// fully-formed JSON (or <c>null</c> for calls with no arguments).
    /// When <c>false</c>, the chunk carries a partial fragment and consumers must
    /// accumulate further chunks with the same <see cref="Id"/>.
    /// Defaults to <c>true</c> so existing emitters remain source-compatible.
    /// </summary>
    public bool IsComplete { get; init; } = true;
}

/// <summary>
/// Token usage statistics.
/// </summary>
public record TokenUsage
{
    /// <summary>
    /// Number of tokens in the input/prompt.
    /// </summary>
    public long InputTokens { get; init; }

    /// <summary>
    /// Number of tokens in the output/completion.
    /// </summary>
    public long OutputTokens { get; init; }

    /// <summary>
    /// How many of <see cref="InputTokens"/> the provider read from its prompt cache (billed at the cache-read rate).
    /// Null when the provider did not report it.
    /// </summary>
    public long? CachedInputTokens { get; init; }

    /// <summary>
    /// How many of <see cref="InputTokens"/> the provider wrote to its prompt cache (billed at the cache-write rate).
    /// Null when the provider did not report it - several cache without saying what they wrote.
    /// </summary>
    public long? CacheWriteInputTokens { get; init; }

    /// <summary>
    /// Total tokens used.
    /// </summary>
    public long TotalTokens => InputTokens + OutputTokens;

    /// <summary>
    /// The usage a <see cref="UsageDetails"/> reports, or null for none. <see cref="UsageDetails.CachedInputTokenCount"/>
    /// is part of <see cref="UsageDetails.InputTokenCount"/>, as it is here.
    /// </summary>
    public static TokenUsage? From(UsageDetails? usage)
        => usage is null
            ? null
            : new TokenUsage
            {
                InputTokens = usage.InputTokenCount ?? 0,
                OutputTokens = usage.OutputTokenCount ?? 0,
                CachedInputTokens = usage.CachedInputTokenCount,
                CacheWriteInputTokens = usage.AdditionalCounts is { } counts
                    && counts.TryGetValue(ChatClientAdapter.CacheWriteInputTokenCountKey, out var written) ? written : null,
            };

    /// <summary>The usage of both. A cache count stays null only when neither reported it.</summary>
    public static TokenUsage operator +(TokenUsage left, TokenUsage right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return new TokenUsage
        {
            InputTokens = left.InputTokens + right.InputTokens,
            OutputTokens = left.OutputTokens + right.OutputTokens,
            CachedInputTokens = Sum(left.CachedInputTokens, right.CachedInputTokens),
            CacheWriteInputTokens = Sum(left.CacheWriteInputTokens, right.CacheWriteInputTokens),
        };
    }

    /// <summary>The usage of both, for a language without operators.</summary>
    public static TokenUsage Add(TokenUsage left, TokenUsage right) => left + right;

    private static long? Sum(long? left, long? right) => left is null && right is null ? null : (left ?? 0) + (right ?? 0);

    /// <summary>
    /// The cost of this usage at <paramref name="pricing"/>'s rates: input read from and written to the prompt cache at the
    /// cache rates (the input rate when the catalog has none), the rest of the input and the output at their rates. Null when
    /// the model's pricing is unknown.
    /// </summary>
    public decimal? CostAt(TokenMeter.ModelInfo? pricing)
    {
        var cached = Math.Clamp(CachedInputTokens ?? 0, 0, InputTokens);
        var written = Math.Clamp(CacheWriteInputTokens ?? 0, 0, InputTokens - cached);
        return pricing?.CalculateCost((int)(InputTokens - cached - written), (int)OutputTokens, (int)cached, (int)written);
    }
}
