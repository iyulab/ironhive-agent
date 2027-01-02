namespace IronHive.Agent.Context;

/// <summary>
/// Configuration for context compaction.
/// </summary>
public class CompactionConfig
{
    /// <summary>
    /// Number of tokens to protect at the end of the history (most recent).
    /// Default: 40,000 tokens.
    /// </summary>
    public int ProtectRecentTokens { get; set; } = 40_000;

    /// <summary>
    /// Minimum number of tokens that must be available for pruning.
    /// Compaction only occurs if there are at least this many tokens to prune.
    /// Default: 20,000 tokens.
    /// </summary>
    public int MinimumPruneTokens { get; set; } = 20_000;

    /// <summary>
    /// Tools whose calls and results the token-based compactor keeps whole (compared without regard to case); the calls
    /// and results of other tools are summarized with the rest of the older conversation — the model can call them again.
    /// User messages are always kept. When what is kept still exceeds the target, the oldest of these groups are
    /// summarized too. Default: the built-in file-reading tools (<c>ReadFile</c>, <c>GrepFiles</c>, <c>GlobFiles</c>) and
    /// their snake_case spellings, and <c>load_skill</c>.
    /// </summary>
    public List<string> ProtectedToolOutputs { get; set; } = ["ReadFile", "GrepFiles", "GlobFiles", "read_file", "grep", "glob", Skills.SkillsLoader.LoadToolName];

    /// <summary>
    /// Tools whose results are instructions rather than observations (compared without regard to case): tool-result compaction
    /// and observation masking leave them whole, newest first, as long as together they fit <see cref="UnreducedToolResultTokens"/>.
    /// A model that has lost the middle of a file it read can read it again; one that has lost the middle of its instructions does
    /// not know that a step is missing. Default: <c>load_skill</c>.
    /// </summary>
    public List<string> UnreducedToolResults { get; set; } = [Skills.SkillsLoader.LoadToolName];

    /// <summary>
    /// The most tokens the results of <see cref="UnreducedToolResults"/> may take together and stay whole; one that does not fit is
    /// reduced like any other result. They do not count against <see cref="ObservationMaskingProtectedTokens"/>.
    /// <c>null</c> (default): a quarter of the context window.
    /// </summary>
    public int? UnreducedToolResultTokens { get; set; }

    /// <summary>
    /// What the summarizer is told to preserve when older conversation is compacted, in place of the built-in instructions - for a
    /// conversation whose important content is of another kind, such as an interview or a form. The length limit and the
    /// conversation itself are always added. <c>null</c> (default): the built-in instructions.
    /// </summary>
    public string? SummaryInstructions { get; set; }

    /// <summary>
    /// Target compression ratio when compacting (0.0-1.0).
    /// After compaction, the context should be approximately this percentage of max tokens.
    /// Default: 0.70 (70%).
    /// </summary>
    public float TargetRatio { get; set; } = 0.70f;

    /// <summary>
    /// Whether to use token-based compaction instead of percentage-based.
    /// When true, uses ProtectRecentTokens and MinimumPruneTokens.
    /// When false, uses traditional percentage-based threshold.
    /// </summary>
    public bool UseTokenBasedCompaction { get; set; } = true;

    /// <summary>
    /// Threshold percentage for percentage-based compaction (legacy mode).
    /// Only used when UseTokenBasedCompaction is false.
    /// </summary>
    public float ThresholdPercentage { get; set; } = 0.92f;

    /// <summary>
    /// Whether to mask old tool observations before compaction.
    /// When enabled, older tool results are replaced with compact placeholders,
    /// reducing token usage before the compaction step.
    /// </summary>
    public bool EnableObservationMasking { get; set; } = true;

    /// <summary>
    /// Number of recent user turns to protect from observation masking.
    /// A "turn" starts with a user message and includes all subsequent messages
    /// until the next user message.
    /// </summary>
    public int ObservationMaskingProtectedTurns { get; set; } = 3;

    /// <summary>
    /// Minimum result character length to trigger observation masking.
    /// Results shorter than this threshold are kept as-is to avoid
    /// increasing token count with placeholder text.
    /// </summary>
    public int ObservationMaskingMinResultLength { get; set; } = 200;

    /// <summary>
    /// Size budget, in tokens, for the most recent tool results, measured from the newest result back across turn
    /// boundaries. <c>null</c> (default): off, only user turns protect. When set, the results that fit the budget are sent
    /// whole and every older result is masked even inside a protected turn, so a long single-message task (read a document
    /// section by section, walk a folder) keeps only as much recent output at full size as the budget allows. The unit is
    /// size, not rounds: a round of short results (a write that answers "ok") costs little and does not push out a larger
    /// result before it. The newest round's results are not masked. A masked result names the call that produced it
    /// and says it can be fetched again with the same call. Masking inside one turn needs the model calls of that turn to
    /// pass through the context manager — add <see cref="ToolRoundContextChatClient"/> inside function invocation
    /// (<c>.UseFunctionInvocation().UseToolRoundContext(contextManager)</c>). Measured with the manager's token counter.
    /// </summary>
    public int? ObservationMaskingProtectedTokens { get; set; }

    /// <summary>
    /// Mask only when the tool results past the protection boundary add up to at least this many tokens (default 2,000;
    /// 0 masks at every move). Masking changes the prompt from the first newly masked result on, so a provider's prompt
    /// cache misses from there — and each new turn moves the boundary by one turn. Waiting until enough has piled up masks
    /// several turns' results at once and keeps the prompt prefix stable in between, at the cost of sending up to this many
    /// tokens a little longer. Results already masked do not count. The turn boundary only: an
    /// <see cref="ObservationMaskingProtectedTokens"/> budget is always enforced. Measured with the manager's token counter.
    /// </summary>
    public int ObservationMaskingMinimumClearTokens { get; set; } = 2_000;

    /// <summary>
    /// Goal reminder options for a context manager built from this config (<see cref="ContextManager.ForModel(string, CompactionConfig, Microsoft.Extensions.AI.IChatClient?)"/>).
    /// <c>null</c> (default): the reminder's own defaults (on, after 6 messages). Set <c>new GoalReminderOptions { Enabled = false }</c>
    /// to turn it off.
    /// </summary>
    public GoalReminderOptions? GoalReminder { get; set; }

    /// <summary>
    /// Whether to compact large tool results via head+tail truncation.
    /// When enabled, tool results exceeding <see cref="MaxToolResultChars"/> are compacted
    /// before other context management steps.
    /// </summary>
    public bool EnableToolResultCompaction { get; set; } = true;

    /// <summary>
    /// Maximum tool result character count before compaction triggers.
    /// Default: 30,000.
    /// </summary>
    public int MaxToolResultChars { get; set; } = DefaultMaxToolResultChars;

    internal const int DefaultMaxToolResultChars = 30_000;

    /// <summary>
    /// Number of lines to keep from the beginning of a compacted tool result.
    /// Default: 50.
    /// </summary>
    public int ToolResultKeepHeadLines { get; set; } = 50;

    /// <summary>
    /// Number of lines to keep from the end of a compacted tool result.
    /// Default: 20.
    /// </summary>
    public int ToolResultKeepTailLines { get; set; } = 20;

    /// <summary>
    /// Whether to use anchored compaction, which preserves structured state information
    /// (goal, modified files, errors, decisions) across compaction rounds.
    /// Prevents silent information drift during LLM-based summarization. User messages are kept verbatim; the state
    /// block and the summary stand in for the rest.
    /// When true, overrides UseTokenBasedCompaction for the compactor selection.
    /// </summary>
    public bool UseAnchoredCompaction { get; set; }

    /// <summary>
    /// Maximum character count for the anchor state block (<see cref="UseAnchoredCompaction"/>). Anchors are merged
    /// across compaction rounds, so without a limit the block grows for the whole session. Over the limit, the oldest
    /// entries are left out first: completed steps, then errors, modified files and key decisions; failed approaches
    /// (which keep the model from repeating them) go last. Zero or less means no limit. Default: 2000.
    /// </summary>
    public int MaxAnchorStateChars { get; set; } = 2000;

    /// <summary>
    /// Optional override for the model's maximum context token count.
    /// When set, this value takes precedence over the hardcoded model context size dictionary.
    /// Use this for local/custom models whose context window is not in the built-in lookup table.
    /// </summary>
    public int? MaxContextTokens { get; set; }

    /// <summary>
    /// When the model's context window is not known — <see cref="MaxContextTokens"/> is not set and the model is not in the
    /// catalog, so the counter falls back to a guess — do not compact pre-emptively against the guess. Instead, when a model
    /// call fails with <c>ContextOverflowException</c>, compact that request once and retry it, and learn the window from the
    /// error (its stated window, or else the size that overflowed) so later turns compact against the real number.
    /// A second overflow on the retry propagates.
    /// <para>
    /// Needs a <see cref="ToolRoundContextChatClient"/> in the chat pipeline (<c>.UseFunctionInvocation().UseToolRoundContext()</c>)
    /// — that is where overflows are caught, on every model call including each tool round. Without one, the manager keeps
    /// compacting pre-emptively against the guess. When the window is known, compaction stays pre-emptive; an overflow that still
    /// happens (a configured window larger than the server's) is caught and handled the same way. Default: <c>true</c>.
    /// </para>
    /// </summary>
    public bool CompactOnOverflow { get; set; } = true;

    /// <summary>
    /// Make room inside a turn when a request comes close to a window that is known (<see cref="MaxContextTokens"/> is set, the
    /// model is in the catalog, or the window was learned). History is prepared once per turn; the tool rounds that follow only
    /// add to it, and one long run reached the window with nothing left to do about it. At 70% of the window - messages,
    /// instructions and tool definitions counted - the older tool results are replaced with placeholders until the newest ones
    /// fill 35% of it, and if that is not enough the older conversation is compacted to half the window (the summarizer, when one
    /// is configured, is called for that). When the newest round of tool calls alone is too large for what is left, its results are
    /// shortened to their beginning and end, the largest first; a <see cref="CompactedResultTool"/> reads the rest. What is sent then stays the same for the turn's later rounds, so the provider's prompt
    /// cache keeps working. Only the requests are reduced. Needs a <see cref="ToolRoundContextChatClient"/> in the pipeline.
    /// Default: <c>true</c>.
    /// </summary>
    public bool MakeRoomInsideTurn { get; set; } = true;

    /// <summary>
    /// A copy with the protected and minimum-prune token counts replaced — every other setting carried over (a member-wise
    /// copy, so a setting added later cannot be left out the way a hand-written copy lets it).
    /// </summary>
    internal CompactionConfig WithProtect(int protectRecentTokens, int minimumPruneTokens)
    {
        var copy = (CompactionConfig)MemberwiseClone();
        copy.ProtectRecentTokens = protectRecentTokens;
        copy.MinimumPruneTokens = minimumPruneTokens;
        return copy;
    }
}
