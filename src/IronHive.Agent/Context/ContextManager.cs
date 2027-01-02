using IndexThinking.Reduction;
using IronHive.Abstractions.Exceptions;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Context;

/// <summary>
/// Context usage statistics.
/// </summary>
public record ContextUsage
{
    /// <summary>
    /// Current token count in context.
    /// </summary>
    public int CurrentTokens { get; init; }

    /// <summary>
    /// Maximum allowed tokens.
    /// </summary>
    public int MaxTokens { get; init; }

    /// <summary>
    /// Usage percentage (0.0 to 1.0).
    /// </summary>
    public float UsagePercentage => MaxTokens > 0 ? (float)CurrentTokens / MaxTokens : 0;

    /// <summary>
    /// Whether compaction is needed.
    /// </summary>
    public bool NeedsCompaction { get; init; }

    /// <summary>
    /// Number of messages in history.
    /// </summary>
    public int MessageCount { get; init; }
}

/// <summary>
/// Warning when system prompt exceeds context budget.
/// </summary>
public record ContextFitWarning
{
    /// <summary>Token count of system messages.</summary>
    public required int SystemPromptTokens { get; init; }
    /// <summary>Maximum context tokens for the model.</summary>
    public required int MaxContextTokens { get; init; }
    /// <summary>Percentage of context consumed by system prompt.</summary>
    public float SystemPromptPercentage => MaxContextTokens > 0
        ? (float)SystemPromptTokens / MaxContextTokens : 0;
    /// <summary>Whether the system prompt alone exceeds 80% of context budget.</summary>
    public bool IsOverBudget => SystemPromptPercentage > 0.80f;
    /// <summary>
    /// Where those tokens come from: the system prompt and each contributed section by name, largest
    /// first — so an over-budget warning says which section to look at.
    /// </summary>
    public IReadOnlyList<ContextFitSection> Sections { get; init; } = [];
}

/// <summary>One system section and what it costs.</summary>
/// <param name="Name">"system prompt", "scratchpad", or an <see cref="ISystemInstructionContributor.Name"/>.</param>
/// <param name="Tokens">Tokens the section takes.</param>
public sealed record ContextFitSection(string Name, int Tokens);

/// <summary>
/// Manages context window for agent conversations.
/// Handles token counting, compaction triggering, goal reminders, and history management.
/// </summary>
public class ContextManager
{
    private readonly IContextTokenCounter _tokenCounter;
    private ICompactionTrigger _compactionTrigger;
    private IHistoryCompactor _historyCompactor;
    private int _overflowHandlers;
    private readonly GoalReminder _goalReminder;
    private readonly ToolResultCompactor? _toolResultCompactor;
    private readonly ToolResultMasker? _observationMasker;
    private readonly Scratchpad? _scratchpad;
    private ToolResultArchive? _archive;
    private readonly List<ISystemInstructionContributor> _instructionContributors = [];

    /// <summary>
    /// Marks a system message this manager composed for one turn. Such a message is not conversation:
    /// it is removed and recomputed every time history is prepared, so it can neither pile up when a
    /// caller stores the prepared history nor go stale.
    /// </summary>
    internal const string InjectedBlockKey = "ironhive.injected_instruction";

    /// <summary>
    /// Whether <paramref name="message"/> was composed by a context manager for one preparation (an instruction block,
    /// the scratchpad, the goal reminder) rather than written by the user or the model. Such a message is removed and
    /// recomposed on every preparation, and is not the user's request.
    /// </summary>
    public static bool IsInjected(ChatMessage message)
        => message.AdditionalProperties?.ContainsKey(InjectedBlockKey) == true;

    public ContextManager(
        IContextTokenCounter tokenCounter,
        ICompactionTrigger? compactionTrigger = null,
        IHistoryCompactor? historyCompactor = null,
        GoalReminderOptions? goalReminderOptions = null,
        ToolResultCompactor? toolResultCompactor = null,
        ToolResultMasker? observationMasker = null,
        Scratchpad? scratchpad = null,
        IEnumerable<ISystemInstructionContributor>? instructionContributors = null)
    {
        _tokenCounter = tokenCounter ?? throw new ArgumentNullException(nameof(tokenCounter));
        _compactionTrigger = compactionTrigger ?? new ThresholdCompactionTrigger();
        _historyCompactor = historyCompactor ?? new HistoryCompactor(tokenCounter);
        _goalReminder = new GoalReminder(goalReminderOptions);
        _toolResultCompactor = toolResultCompactor;
        _observationMasker = observationMasker;
        _scratchpad = scratchpad;
        if (instructionContributors is not null)
        {
            _instructionContributors.AddRange(instructionContributors);
        }
    }

    /// <summary>
    /// The contributors whose sections are added after the system prompt, in the order they apply.
    /// The scratchpad, when configured, is composed after them.
    /// </summary>
    public IReadOnlyList<ISystemInstructionContributor> InstructionContributors => _instructionContributors;

    /// <summary>
    /// Adds a contributor. Its section appears from the next prepared turn on.
    /// </summary>
    public void AddInstructionContributor(ISystemInstructionContributor contributor)
    {
        ArgumentNullException.ThrowIfNull(contributor);
        _instructionContributors.Add(contributor);
    }

    /// <summary>
    /// Gets the token counter being used.
    /// </summary>
    public IContextTokenCounter TokenCounter => _tokenCounter;

    /// <summary>
    /// Gets the goal reminder component.
    /// </summary>
    public GoalReminder GoalReminder => _goalReminder;

    /// <summary>
    /// Gets the scratchpad component, if configured.
    /// </summary>
    public Scratchpad? Scratchpad => _scratchpad;

    /// <summary>
    /// Gets the maximum context tokens.
    /// </summary>
    public int MaxContextTokens => _tokenCounter.MaxContextTokens;

    /// <summary>
    /// Compact when the server reports an overflow rather than pre-emptively against a guessed window
    /// (<see cref="CompactionConfig.CompactOnOverflow"/>). Set by <see cref="ForModel(string, CompactionConfig, IChatClient?)"/>.
    /// </summary>
    public bool CompactOnOverflow { get; init; }

    /// <summary>
    /// The share of the window a compaction reduces the history to (<see cref="CompactionConfig.TargetRatio"/>). Default 0.70.
    /// </summary>
    public float TargetRatio { get; init; } = 0.70f;

    /// <summary>
    /// <c>true</c> while pre-emptive compaction is withheld: <see cref="CompactOnOverflow"/> is on, the window is still a guess
    /// (<see cref="IContextTokenCounter.IsContextWindowEstimated"/>), and a <see cref="ToolRoundContextChatClient"/> bound to this
    /// manager will catch the overflow. Without such a client nothing would catch it, so the guess is used as before.
    /// </summary>
    public bool DefersCompactionToOverflow
        => CompactOnOverflow && Volatile.Read(ref _overflowHandlers) > 0 && _tokenCounter.IsContextWindowEstimated;

    // Rebuilds the parts sized from the window (the token-based trigger and compactor clamp their budgets to it) once the
    // window is learned. Null for a manager assembled by hand; its parts are the caller's.
    internal Func<int, (ICompactionTrigger Trigger, IHistoryCompactor Compactor)>? RebuildForWindow { get; init; }

    internal void AttachOverflowHandler() => Interlocked.Increment(ref _overflowHandlers);

    /// <summary>
    /// Replaces the guessed window with <paramref name="tokens"/> learned from the server, and resizes the window-sized
    /// compaction parts to it. Returns <c>false</c> when the token counter cannot learn a window.
    /// </summary>
    public bool LearnContextWindow(int tokens)
    {
        if (!_tokenCounter.LearnContextWindow(tokens))
        {
            return false;
        }

        if (RebuildForWindow is { } rebuild)
        {
            var (trigger, compactor) = rebuild(tokens);
            _compactionTrigger = trigger;
            _historyCompactor = compactor;
        }

        return true;
    }

    /// <summary>
    /// Compacts a request the server refused as too long, and learns the window from the refusal: the window it states,
    /// or else the size that overflowed (an upper bound; a smaller real window is learned on the next overflow).
    /// </summary>
    internal async Task<IReadOnlyList<ChatMessage>> CompactAfterOverflowAsync(
        IReadOnlyList<ChatMessage> messages,
        ContextOverflowException overflow,
        CancellationToken cancellationToken,
        int fixedTokens = 0)
    {
        var window = overflow.ContextWindow is > 0 and var stated
            ? stated
            : overflow.RequestTokens is > 0 and var sent ? sent : _tokenCounter.CountTokens(messages);
        var counted = _tokenCounter.CountTokens(messages) + fixedTokens;
        LearnContextWindow(window);

        var compacted = await CompactAroundTaskAsync(messages, (int)(window * TargetRatio), _ => _historyCompactor, cancellationToken);
        if (!MakeRoomInsideTurn)
        {
            return compacted;
        }

        // The refusal may say how many tokens the server saw: the window in this counter's tokens.
        var finer = overflow.RequestTokens is > 0 and var seen ? Math.Clamp((double)seen / Math.Max(1, counted), 1, 3) : 1;
        return FitNewestRound(compacted, fixedTokens, (int)(window / finer), TargetRatio);
    }

    /// <summary>
    /// Compacts a request in the middle of a turn, keeping its latest user message - what the model is working on - word for word.
    /// The compactors keep the newest messages, and after a few tool rounds the task is no longer one of them.
    /// </summary>
    private async Task<IReadOnlyList<ChatMessage>> CompactAroundTaskAsync(
        IReadOnlyList<ChatMessage> messages, int targetTokens, Func<int, IHistoryCompactor> compactorFor, CancellationToken cancellationToken)
    {
        var at = messages.Count - 1;
        while (at >= 0 && (messages[at].Role != ChatRole.User || IsInjected(messages[at])))
        {
            at--;
        }

        if (at < 0)
        {
            return (await compactorFor(targetTokens).CompactAsync(messages, targetTokens, cancellationToken)).CompactedHistory;
        }

        // A short reply is the task only together with the question it answers.
        var from = at > 0 && HistoryCompactorBase.IsAnswer(messages[at - 1], messages[at]) ? at - 1 : at;
        List<ChatMessage> task = [.. messages.Skip(from).Take(at - from + 1)];
        var target = Math.Max(1, targetTokens - _tokenCounter.CountTokens(task));
        List<ChatMessage> rest = [.. messages.Take(from), .. messages.Skip(at + 1)];
        var compacted = (await compactorFor(target).CompactAsync(rest, target, cancellationToken)).CompactedHistory;

        // Back in front of the first message that came after it; what replaced the others stands before both.
        var after = messages.Skip(at + 1).ToHashSet<ChatMessage>(ReferenceEqualityComparer.Instance);
        var index = 0;
        while (index < compacted.Count && !after.Contains(compacted[index]))
        {
            index++;
        }

        return [.. compacted.Take(index), .. task, .. compacted.Skip(index)];
    }

    /// <summary>
    /// Whether requests inside a turn are reduced near a known window (<see cref="CompactionConfig.MakeRoomInsideTurn"/>, which
    /// <see cref="FromConfig"/> carries here). Default <c>false</c> for a manager assembled by hand.
    /// </summary>
    public bool MakeRoomInsideTurn { get; init; }

    // Null: masking is off, so room is made by compaction alone.
    internal int? RoomMaskingMinResultLength { get; init; }

    private const double RoomTrigger = 0.70;
    private const double RoomEnough = 0.60;
    private const double RoomTarget = 0.50;
    private const double RoomResults = 0.35;
    private const double RoomRecent = 0.30;
    private const double RoomRecentLeast = 0.10;
    private const double RoomNote = 0.25;
    private const double RoomFull = 0.90;
    private const double RoomRead = 0.25;

    // The compactor of the once-per-turn preparation keeps half the window and leaves alone what would free less than a quarter
    // of it: between the two it has nothing to do at three quarters full, which is when room is needed. This one takes
    // how many of the newest tokens to leave alone. Null for a manager assembled by hand.
    internal Func<int, IHistoryCompactor>? RoomCompactor { get; init; }

    /// <summary>
    /// A shorter form of a request that has come close to the window, or <c>null</c> when it has not (or when the window is only
    /// a guess). <paramref name="fixedTokens"/> is what the request carries besides its messages. <paramref name="crowdedAt"/> is
    /// the size an earlier attempt could not get below the trigger: the next one waits until a tenth of the window was added.
    /// </summary>
    internal async Task<(IReadOnlyList<ChatMessage> Messages, int? CrowdedAt)?> MakeRoomAsync(
        IReadOnlyList<ChatMessage> messages, int fixedTokens, int? crowdedAt, CancellationToken cancellationToken)
    {
        if (!MakeRoomInsideTurn || _tokenCounter.IsContextWindowEstimated)
        {
            return null;
        }

        // What no reduction takes away: the prompt, the tools and the task.
        var task = messages.LastOrDefault(m => m.Role == ChatRole.User && !IsInjected(m));
        Volatile.Write(ref _irreducibleTokens, fixedTokens + _tokenCounter.CountTokens([.. messages.Where(m => m.Role == ChatRole.System || ReferenceEquals(m, task))]));

        // The window in this counter's tokens: a provider whose tokenizer cuts finer fills it earlier than the count says.
        var window = (int)(_tokenCounter.MaxContextTokens / _reportedPerCounted);
        var tokens = _tokenCounter.CountTokens(messages) + fixedTokens;
        var crowded = crowdedAt is { } before && tokens < before + (window / 10);
        if (tokens <= window * (crowded ? RoomFull : RoomTrigger))
        {
            return null;
        }

        var shorter = messages;
        if (RoomMaskingMinResultLength is { } minimum)
        {
            // Crowded and nearly full: everything but the newest round.
            var masker = new ToolResultMasker(
                protectedTurns: int.MaxValue, minimum, crowded ? 0 : (int)(window * RoomResults), new ContextTokenCounterAdapter(_tokenCounter));
            shorter = ReduceAround(messages, aside => masker.Mask(aside, _archive));
            tokens = _tokenCounter.CountTokens(shorter) + fixedTokens;
        }

        if (!crowded && tokens > window * RoomEnough)
        {
            var target = Math.Max(1, (int)(window * RoomTarget) - fixedTokens);
            var system = _tokenCounter.CountTokens([.. shorter.Where(m => m.Role == ChatRole.System)]);
            shorter = await CompactAroundTaskAsync(shorter, target, RoomFor, cancellationToken);

            // The newest messages get what the system prompt and the task leave of the target, within bounds; a part of it is for
            // the summary or note that stands for the others.
            IHistoryCompactor RoomFor(int left) => RoomCompactor?.Invoke(
                Math.Clamp((int)((left - system) * (1 - RoomNote)), (int)(window * RoomRecentLeast), (int)(window * RoomRecent))) ?? _historyCompactor;
            tokens = _tokenCounter.CountTokens(shorter) + fixedTokens;
        }

        // Only a round that does not fit is cut. One that fits is worth more whole: a model given a part of a file reads the rest in
        // pieces, and each piece pushes the one before it out of the window.
        if (tokens > window * RoomFull)
        {
            shorter = FitNewestRound(shorter, fixedTokens, window, RoomTrigger);
            tokens = _tokenCounter.CountTokens(shorter) + fixedTokens;
        }

        return (shorter, tokens <= window * RoomTrigger ? null : crowded ? crowdedAt : tokens);
    }

    /// <summary>
    /// Shortens the newest round's results when the request is still over <paramref name="share"/> of the window: they get what
    /// everything else leaves of it. Where the rest is already past the share they get a tenth of the window, as far as that fits.
    /// </summary>
    private IReadOnlyList<ChatMessage> FitNewestRound(IReadOnlyList<ChatMessage> messages, int fixedTokens, int window, double share)
    {
        var total = _tokenCounter.CountTokens(messages) + fixedTokens;
        if (total <= window * share)
        {
            return messages;
        }

        var results = NewestRoundFitter.NewestResults(messages).Sum(r => _tokenCounter.CountTokens(ToolResultText.Of(r.Result)));
        var others = total - results;
        var budget = Math.Max((window * share) - others, Math.Min(window * RoomRecentLeast, (window * RoomFull) - others));
        return NewestRoundFitter.Fit(messages, (int)Math.Max(0, budget), _tokenCounter.CountTokens, _archive);
    }

    /// <summary>
    /// How many of <paramref name="part"/>'s characters one read of a kept result returns: at most a quarter of a known window, and
    /// no more than there can be room for beside the prompt, the tools and the task (a tenth of the window at least), so that a
    /// single read is not shortened again.
    /// </summary>
    private int ReadableLength(string part)
    {
        if (!MakeRoomInsideTurn || _tokenCounter.IsContextWindowEstimated)
        {
            return part.Length;
        }

        var window = _tokenCounter.MaxContextTokens / _reportedPerCounted;
        var room = (window * RoomEnough) - Volatile.Read(ref _irreducibleTokens);
        var limit = Math.Max(1, Math.Clamp(room, window * RoomRecentLeast, window * RoomRead));
        var length = part.Length;
        for (var tokens = _tokenCounter.CountTokens(part); tokens > limit && length > 1; tokens = _tokenCounter.CountTokens(part[..length]))
        {
            length = Math.Max(1, (int)(length * 0.95 * limit / tokens));
        }

        return length < part.Length && length > 1 && char.IsHighSurrogate(part[length - 1]) ? length - 1 : length;
    }

    // How many tokens the provider reported for one this manager counted, in the latest request it reported. Never below 1: a provider
    // that leaves cached tokens out of its number reports too few.
    private double _reportedPerCounted = 1;
    private int _irreducibleTokens;
    private const int LeastTokensToCompare = 1_000;

    /// <summary>Compares what the provider says a request held with what this manager counts for it.</summary>
    internal void ObserveInputTokens(IReadOnlyList<ChatMessage> sent, int fixedTokens, long reported)
    {
        var counted = _tokenCounter.CountTokens(sent) + fixedTokens;
        if (counted >= LeastTokensToCompare)
        {
            _reportedPerCounted = Math.Clamp((double)reported / counted, 1, 3);
        }
    }

    /// <summary>What a request carries besides its messages: the instructions and the definitions of the tools it offers.</summary>
    internal int CountFixedTokens(ChatOptions? options)
    {
        if (options is null)
        {
            return 0;
        }

        var total = _tokenCounter.CountTokens(options.Instructions ?? string.Empty);
        foreach (var tool in options.Tools ?? [])
        {
            total += _tokenCounter.CountTokens(tool.Name) + _tokenCounter.CountTokens(tool.Description);
            if (tool is AIFunctionDeclaration function)
            {
                total += _tokenCounter.CountTokens(function.JsonSchema.GetRawText());
            }
        }

        return total;
    }

    private bool NeedsCompaction(int currentTokens)
        => !DefersCompactionToOverflow && _compactionTrigger.ShouldCompact(currentTokens, _tokenCounter.MaxContextTokens);

    /// <summary>
    /// Gets the current context usage.
    /// </summary>
    public ContextUsage GetUsage(IReadOnlyList<ChatMessage> history)
    {
        var currentTokens = _tokenCounter.CountTokens(history);

        return new ContextUsage
        {
            CurrentTokens = currentTokens,
            MaxTokens = _tokenCounter.MaxContextTokens,
            NeedsCompaction = NeedsCompaction(currentTokens),
            MessageCount = history.Count
        };
    }

    /// <summary>
    /// Checks if compaction should be triggered.
    /// </summary>
    public bool ShouldCompact(IReadOnlyList<ChatMessage> history)
    {
        return NeedsCompaction(_tokenCounter.CountTokens(history));
    }

    /// <summary>
    /// Compacts the history if needed.
    /// </summary>
    /// <param name="history">The conversation history.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Compacted history if compaction was performed, otherwise original history.</returns>
    public async Task<CompactionResult> CompactIfNeededAsync(
        IReadOnlyList<ChatMessage> history,
        CancellationToken cancellationToken = default)
    {
        var currentTokens = _tokenCounter.CountTokens(history);

        if (!NeedsCompaction(currentTokens))
        {
            return new CompactionResult
            {
                CompactedHistory = history,
                OriginalTokens = currentTokens,
                CompactedTokens = currentTokens,
                MessagesCompacted = 0
            };
        }

        // Reduce to TargetRatio of the window to leave room for future messages
        var targetTokens = (int)(_tokenCounter.MaxContextTokens * TargetRatio);

        return await _historyCompactor.CompactAsync(history, targetTokens, cancellationToken);
    }

    /// <summary>
    /// Forces compaction to a specific target.
    /// </summary>
    public Task<CompactionResult> CompactAsync(
        IReadOnlyList<ChatMessage> history,
        int targetTokens,
        CancellationToken cancellationToken = default)
    {
        return _historyCompactor.CompactAsync(history, targetTokens, cancellationToken);
    }

    /// <summary>
    /// Estimates how many more tokens can be added before compaction is triggered.
    /// </summary>
    public int GetRemainingTokens(IReadOnlyList<ChatMessage> history)
    {
        var currentTokens = _tokenCounter.CountTokens(history);
        var thresholdTokens = (int)(_tokenCounter.MaxContextTokens * _compactionTrigger.ThresholdPercentage);
        return Math.Max(0, thresholdTokens - currentTokens);
    }

    /// <summary>
    /// Sets the goal from the first user message in the history.
    /// </summary>
    public void SetGoalFromHistory(IReadOnlyList<ChatMessage> history)
    {
        // The latest request, not the first: in a conversation every turn has its own, and the reminder must not point
        // the model back at turn 1's question.
        _goalReminder.SetGoalFromLatestUserMessage(history);
    }

    /// <summary>
    /// Sets the current goal explicitly.
    /// </summary>
    public void SetGoal(string goal)
    {
        _goalReminder.CurrentGoal = goal;
    }

    /// <summary>
    /// The cheap per-request reductions: compacts large tool results and masks old observations, when enabled. No LLM
    /// call, no injected blocks — safe to run before every model call, which is what
    /// <see cref="ToolRoundContextChatClient"/> does for the tool rounds inside a turn. Returns
    /// <paramref name="history"/> itself when nothing changed.
    /// </summary>
    public IReadOnlyList<ChatMessage> ReduceToolResults(IReadOnlyList<ChatMessage> history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var archive = _archive;
        return ReduceAround(history, messages =>
        {
            var compactedResults = _toolResultCompactor?.CompactToolResults(messages, archive) ?? messages;
            return _observationMasker?.Mask(compactedResults, archive) ?? compactedResults;
        });
    }

    /// <summary>
    /// The tools whose results <see cref="ReduceToolResults"/> leaves whole (<see cref="CompactionConfig.UnreducedToolResults"/>).
    /// Default: <c>load_skill</c>.
    /// </summary>
    public IReadOnlyCollection<string> UnreducedToolResults { get; init; } = [Skills.SkillsLoader.LoadToolName];

    /// <summary>
    /// The most tokens those results may take together (<see cref="CompactionConfig.UnreducedToolResultTokens"/>);
    /// <c>null</c>: a quarter of the context window.
    /// </summary>
    public int? UnreducedToolResultTokens { get; init; }

    private const double UnreducedShare = 0.25;

    /// <summary>
    /// Runs <paramref name="reduce"/>, which replaces tool results one for one, with the results that stay whole set aside: an empty
    /// result stands in for each, so it is neither cut nor counted against a budget, and the original goes back in its place.
    /// </summary>
    private IReadOnlyList<ChatMessage> ReduceAround(
        IReadOnlyList<ChatMessage> history, Func<IReadOnlyList<ChatMessage>, IReadOnlyList<ChatMessage>> reduce)
    {
        var whole = ResultsLeftWhole(history);
        if (whole.Count == 0)
        {
            return reduce(history);
        }

        var standIns = new Dictionary<AIContent, AIContent>(ReferenceEqualityComparer.Instance);
        var aside = history.Select(message =>
        {
            if (!message.Contents.Any(whole.Contains))
            {
                return message;
            }

            var copy = message.Clone();
            copy.Contents = [.. message.Contents.Select(content =>
            {
                if (!whole.Contains(content))
                {
                    return content;
                }

                var standIn = new FunctionResultContent(((FunctionResultContent)content).CallId, string.Empty);
                standIns[standIn] = content;
                return standIn;
            })];
            return copy;
        }).ToList();

        var reduced = reduce(aside);
        if (ReferenceEquals(reduced, aside))
        {
            return history;
        }

        return [.. reduced.Select((message, i) =>
        {
            if (ReferenceEquals(message, aside[i]))
            {
                return history[i];
            }

            if (message.Contents.Any(standIns.ContainsKey))
            {
                message.Contents = [.. message.Contents.Select(content => standIns.GetValueOrDefault(content, content))];
            }

            return message;
        })];
    }

    private HashSet<AIContent> ResultsLeftWhole(IReadOnlyList<ChatMessage> history)
    {
        var whole = new HashSet<AIContent>(ReferenceEqualityComparer.Instance);
        if (UnreducedToolResults.Count == 0)
        {
            return whole;
        }

        // In order, because some servers start their call ids again on every response.
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var results = new List<FunctionResultContent>();
        foreach (var content in history.SelectMany(message => message.Contents))
        {
            if (content is FunctionCallContent { CallId: not null } call)
            {
                names[call.CallId] = call.Name;
            }
            else if (content is FunctionResultContent { CallId: not null } result
                && names.TryGetValue(result.CallId, out var name) && UnreducedToolResults.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(result);
            }
        }

        var left = UnreducedToolResultTokens ?? (int)(_tokenCounter.MaxContextTokens * UnreducedShare);
        foreach (var result in Enumerable.Reverse(results))
        {
            var tokens = _tokenCounter.CountTokens(ToolResultText.Of(result.Result));
            if (tokens <= left)
            {
                left -= tokens;
                whole.Add(result);
            }
        }

        return whole;
    }

    /// <summary>
    /// Turns on keeping the originals of the results this manager masks or shortens, read back by
    /// <paramref name="toolName"/> (<see cref="CompactedResultTool"/>). Idempotent: the first call's archive is kept.
    /// </summary>
    internal ToolResultArchive EnableResultRetention(string toolName)
    {
        var archive = new ToolResultArchive(toolName, _toolResultCompactor?.MaxResultChars ?? CompactionConfig.DefaultMaxToolResultChars, ReadableLength);
        return Interlocked.CompareExchange(ref _archive, archive, null) ?? archive;
    }

    /// <summary>Forgets the kept originals — the loop's history they came from was cleared or replaced.</summary>
    internal void ClearRetainedResults() => _archive?.Clear();

    /// <summary>
    /// Prepares the history for sending to the model.
    /// Applies observation masking, compaction if needed, and injects goal reminder.
    /// </summary>
    public async Task<IReadOnlyList<ChatMessage>> PrepareHistoryAsync(
        IReadOnlyList<ChatMessage> history,
        CancellationToken cancellationToken = default)
    {
        // Step 0: drop the blocks a previous preparation composed. Callers store the prepared history
        // (the agent loops do), and without this every turn would add another copy of each block.
        history = RemoveInjectedBlocks(history);

        // Step 0a/0b: Compact large tool results, then mask old observations (cheap, always run if enabled)
        var maskedHistory = ReduceToolResults(history);

        // Step 1: Compact if needed
        var compactionResult = await CompactIfNeededAsync(maskedHistory, cancellationToken);
        var preparedHistory = compactionResult.CompactedHistory;

        // Step 2: Inject goal reminder if needed
        preparedHistory = _goalReminder.InjectReminderIfNeeded(preparedHistory);

        // Step 3: Compose the contributed instruction blocks (contributors in order, then the scratchpad).
        // Insert after leading system messages for cross-provider compatibility
        // (OpenAI, Anthropic, Gemini all expect system messages at the start)
        var blocks = ComposeInstructionBlocks();
        if (blocks.Count > 0)
        {
            var result = new List<ChatMessage>(preparedHistory.Count + blocks.Count);
            var insertAt = 0;
            while (insertAt < preparedHistory.Count && preparedHistory[insertAt].Role == ChatRole.System)
            {
                insertAt++;
            }
            result.AddRange(preparedHistory.Take(insertAt));
            result.AddRange(blocks);
            result.AddRange(preparedHistory.Skip(insertAt));
            preparedHistory = result;
        }

        return preparedHistory;
    }

    private List<ChatMessage> ComposeInstructionBlocks()
    {
        var blocks = new List<ChatMessage>();

        foreach (var contributor in _instructionContributors)
        {
            var text = contributor.GetInstructions();
            if (!string.IsNullOrWhiteSpace(text))
            {
                blocks.Add(InjectedBlock(contributor.Name, text));
            }
        }

        if (_scratchpad?.HasContent == true)
        {
            blocks.Add(InjectedBlock("scratchpad", _scratchpad.ToContextBlock()));
        }

        return blocks;
    }

    private static ChatMessage InjectedBlock(string name, string text)
        => new(ChatRole.System, text)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [InjectedBlockKey] = name },
        };

    private static IReadOnlyList<ChatMessage> RemoveInjectedBlocks(IReadOnlyList<ChatMessage> history)
    {
        var any = false;
        foreach (var message in history)
        {
            if (message.AdditionalProperties?.ContainsKey(InjectedBlockKey) == true)
            {
                any = true;
                break;
            }
        }

        return any
            ? [.. history.Where(m => m.AdditionalProperties?.ContainsKey(InjectedBlockKey) != true)]
            : history;
    }

    /// <summary>
    /// Validates whether the system prompt fits within the context budget.
    /// Returns a warning if system messages consume more than 80% of max context tokens.
    /// Returns null if within budget.
    /// </summary>
    public ContextFitWarning? ValidateContextFit(IReadOnlyList<ChatMessage> history)
    {
        // Judge what the model will actually be sent: the stored system messages plus the sections
        // contributed for the coming turn - whether or not the caller passed a prepared history.
        var systemMessages = RemoveInjectedBlocks(history)
            .Where(m => m.Role == ChatRole.System)
            .Concat(ComposeInstructionBlocks())
            .ToList();
        if (systemMessages.Count == 0)
        {
            return null;
        }

        var systemTokens = systemMessages.Sum(m => _tokenCounter.CountTokens(m));
        var maxTokens = _tokenCounter.MaxContextTokens;

        if ((float)systemTokens / maxTokens <= 0.80f)
        {
            return null;
        }

        return new ContextFitWarning
        {
            SystemPromptTokens = systemTokens,
            MaxContextTokens = maxTokens,
            Sections =
            [
                .. systemMessages.Select(m => new ContextFitSection(
                    m.AdditionalProperties?.TryGetValue(InjectedBlockKey, out var name) == true && name is string s
                        ? s
                        : "system prompt",
                    _tokenCounter.CountTokens(m)))
                    .OrderByDescending(section => section.Tokens),
            ],
        };
    }

    /// Clamps token-based compaction parameters to fit within the actual context window.
    /// Without this, defaults (ProtectRecentTokens=40_000) exceed small-context models
    /// (e.g. 32K), making prunableTokens permanently negative and compaction non-functional.
    private static (int protect, int prune) ClampToContext(int protect, int prune, int maxCtx)
    {
        if (maxCtx <= 0)
        {
            return (protect, prune);
        }

        return (Math.Min(protect, maxCtx / 2), Math.Min(prune, maxCtx / 4));
    }

    /// <summary>
    /// Creates a context manager with default settings for a model.
    /// </summary>
    public static ContextManager ForModel(string modelName, IChatClient? summarizer = null)
    {
        var tokenCounter = new ContextTokenCounter(modelName);
        var compactionTrigger = new ThresholdCompactionTrigger(0.92f);
        var historyCompactor = new HistoryCompactor(tokenCounter, summarizer);

        return new ContextManager(tokenCounter, compactionTrigger, historyCompactor);
    }

    /// <summary>
    /// Creates a context manager with the specified compaction configuration.
    /// </summary>
    /// <param name="modelName">Model name for token counting.</param>
    /// <param name="config">Compaction configuration.</param>
    /// <param name="summarizer">Optional chat client for LLM-based summarization.</param>
    public static ContextManager ForModel(
        string modelName,
        CompactionConfig config,
        IChatClient? summarizer = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        return FromConfig(new ContextTokenCounter(modelName, config.MaxContextTokens), config, summarizer);
    }

    /// <summary>
    /// Creates a context manager that applies every <see cref="CompactionConfig"/> setting — compaction trigger and
    /// compactor, tool-result compaction, observation masking, the goal reminder, <see cref="CompactOnOverflow"/> and
    /// <see cref="TargetRatio"/> — on the given token counter. <see cref="ForModel(string, CompactionConfig, IChatClient?)"/>
    /// and the container registration (<c>AddIronHiveAgent</c>) both build through this.
    /// </summary>
    /// <param name="tokenCounter">Token counter; its <see cref="IContextTokenCounter.MaxContextTokens"/> sizes the trigger.</param>
    /// <param name="config">Compaction configuration.</param>
    /// <param name="summarizer">Optional chat client for LLM-based summarization.</param>
    /// <param name="instructionContributors">System instruction sections added to every prepared history.</param>
    public static ContextManager FromConfig(
        IContextTokenCounter tokenCounter,
        CompactionConfig config,
        IChatClient? summarizer = null,
        IEnumerable<ISystemInstructionContributor>? instructionContributors = null)
    {
        ArgumentNullException.ThrowIfNull(tokenCounter);
        ArgumentNullException.ThrowIfNull(config);

        IHistoryCompactor CompactorFor(int protectTokens, int pruneTokens) =>
            config.UseAnchoredCompaction ? new AnchoredHistoryCompactor(tokenCounter, config.WithProtect(protectTokens, pruneTokens), summarizer) { SummaryInstructions = config.SummaryInstructions }
            : config.UseTokenBasedCompaction ? new TokenBasedHistoryCompactor(tokenCounter, config.WithProtect(protectTokens, pruneTokens), summarizer) { SummaryInstructions = config.SummaryInstructions }
            : new HistoryCompactor(tokenCounter, summarizer) { SummaryInstructions = config.SummaryInstructions };

        (ICompactionTrigger Trigger, IHistoryCompactor Compactor) WindowSized(int maxContextTokens)
        {
            var (protect, prune) = ClampToContext(config.ProtectRecentTokens, config.MinimumPruneTokens, maxContextTokens);
            return (config.UseAnchoredCompaction || config.UseTokenBasedCompaction
                    ? new TokenBasedCompactionTrigger(protect, prune)
                    : new ThresholdCompactionTrigger(config.ThresholdPercentage),
                CompactorFor(protect, prune));
        }

        var (compactionTrigger, historyCompactor) = WindowSized(tokenCounter.MaxContextTokens);

        ToolResultCompactor? toolResultCompactor = config.EnableToolResultCompaction
            ? new ToolResultCompactor(
                config.MaxToolResultChars,
                config.ToolResultKeepHeadLines,
                config.ToolResultKeepTailLines)
            : null;

        // The masking rule is IndexThinking's; it measures its token budget with this manager's counter.
        ToolResultMasker? observationMasker = config.EnableObservationMasking
            ? new ToolResultMasker(
                config.ObservationMaskingProtectedTurns,
                config.ObservationMaskingMinResultLength,
                config.ObservationMaskingProtectedTokens,
                new ContextTokenCounterAdapter(tokenCounter),
                config.ObservationMaskingMinimumClearTokens)
            : null;

        return new ContextManager(
            tokenCounter, compactionTrigger, historyCompactor,
            goalReminderOptions: config.GoalReminder,
            toolResultCompactor: toolResultCompactor,
            observationMasker: observationMasker,
            instructionContributors: instructionContributors)
        {
            CompactOnOverflow = config.CompactOnOverflow,
            MakeRoomInsideTurn = config.MakeRoomInsideTurn,
            RoomMaskingMinResultLength = config.EnableObservationMasking ? config.ObservationMaskingMinResultLength : null,
            TargetRatio = config.TargetRatio,
            UnreducedToolResults = config.UnreducedToolResults,
            UnreducedToolResultTokens = config.UnreducedToolResultTokens,
            RebuildForWindow = WindowSized,
            RoomCompactor = recent => CompactorFor(Math.Min(config.ProtectRecentTokens, recent), pruneTokens: 0),
        };
    }
}
