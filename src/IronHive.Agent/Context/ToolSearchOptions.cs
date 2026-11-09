using Microsoft.Extensions.AI;

namespace IronHive.Agent.Context;

/// <summary>
/// Lets a model widen its own tool set inside a turn: with these options on, the loop adds the <c>search_tools</c> tool
/// (<see cref="ToolSearchTool"/>) to every request that retrieval narrowed, so a model that cannot find what it needs
/// among the tools it was sent can ask the rest of the catalog for it instead of concluding that the capability does not exist.
/// </summary>
/// <remarks>
/// <para>
/// Retrieval picks the tools of a request before the model has spoken, so a miss (a request in another language than the tool
/// descriptions, a verb the tool's name does not share) has no way back. <c>search_tools(query)</c> is that way back: it ranks
/// the catalog tools <i>not sent</i> with the loop's own <see cref="IToolRetriever"/> (the model's query, not the user's
/// sentence), answers their names and one-line descriptions, and the tools it returns can be called from the model's next step
/// of the same turn. Tools the model went on to call are carried into the next request when
/// <see cref="ToolRetrievalOptions.StickyToolLimit"/> has room.
/// </para>
/// <para>
/// Widening grants no permission: a widened tool is an ordinary tool of the turn, so the approval gate and the loop guards apply
/// to each call. What an app does not want a model to reach at all is declared with <see cref="Availability"/>.
/// </para>
/// <para>
/// A search is one tool round of the turn: it counts against <c>MaximumIterationsPerRequest</c> and a per-turn round cap like any
/// other tool call. The widened set belongs to the turn (the requests that follow one user message, including a continuation
/// after tools the host runs), and <see cref="MaxToolsPerTurn"/> bounds it. Two searches in one step are served one after the other;
/// a tool a search adds can be called from the next step, not from the step that searched.
/// </para>
/// <para>
/// The name <c>search_tools</c> is reserved while this is on: when the loop's tools already hold a tool of that name the search
/// tool is not added (a duplicate name makes a provider refuse the whole request), and the catalog's own tool stays.
/// </para>
/// <para>Off by default: <see cref="ToolRetrievalOptions.ToolSearch"/> is null, and then no request differs from before.</para>
/// </remarks>
public sealed record ToolSearchOptions
{
    private int _maxResults = 5;
    private int _maxToolsPerTurn = 20;
    private float _minRelevanceScore = 0.001f;

    /// <summary>The most tools one search returns (and adds to the turn); at least 1. Default: 5.</summary>
    public int MaxResults
    {
        get => _maxResults;
        init => _maxResults = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxResults must be at least 1.");
    }

    /// <summary>
    /// The relevance score (0.0 to 1.0, the retriever's own scale) a tool must reach to be returned by a search. A search is
    /// the model asking for more, so it ranks by score and returns the best <see cref="MaxResults"/>; the floor only keeps out
    /// tools the retriever did not match at all. Default: 0.001 - any tool scored above zero. A fixed floor is a poor filter
    /// here: <see cref="KeywordToolRetriever"/> weighs a description match at a quarter of the score and divides by the number of
    /// words in the description, so the right tool for a short query can score 0.06 (a floor of 0.1 answered "no tool matches"
    /// while it was the only one that scored). <see cref="EmbeddingToolRetriever"/> scores are <c>(cosine + 1) / 2</c>, mostly at
    /// or above 0.5, so with it any floor below about 0.5 filters nothing and a search always returns the nearest tools; raise it
    /// for the embedder in use to have "nothing matches" answers.
    /// </summary>
    public float MinRelevanceScore
    {
        get => _minRelevanceScore;
        init => _minRelevanceScore = value is >= 0f and <= 1f
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "MinRelevanceScore must be between 0 and 1.");
    }

    /// <summary>
    /// The most tools searches may add to one turn in total, at least 1; a search after that answers that the limit is reached.
    /// Default: 20.
    /// </summary>
    public int MaxToolsPerTurn
    {
        get => _maxToolsPerTurn;
        init => _maxToolsPerTurn = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "MaxToolsPerTurn must be at least 1.");
    }

    /// <summary>
    /// The app's say over which of the loop's tools a model may reach; null (the default) makes every tool available. A tool it
    /// withholds is filtered out of the loop's tools before retrieval - never advertised, pinned, carried or callable - and the
    /// search names it as «exists, not permitted here» with the reason, so the model can tell the person what to change. It is
    /// asked once per tool per request, so keep it cheap and let it not throw: an exception fails the request.
    /// </summary>
    public IToolAvailability? Availability { get; init; }
}

/// <summary>An app's decision on whether a model may reach a tool of the loop (<see cref="ToolSearchOptions.Availability"/>).</summary>
public interface IToolAvailability
{
    /// <summary>Says whether the model may reach <paramref name="tool"/>, and if not, why.</summary>
    /// <param name="tool">A tool of the loop's catalog.</param>
    ToolAvailability Check(AITool tool);
}

/// <summary>The answer of an <see cref="IToolAvailability"/>: available (also the default value), or withheld with a reason the model may relay.</summary>
public readonly record struct ToolAvailability
{
    private const int MaxReasonLength = 200;

    /// <summary>True when the model may reach the tool.</summary>
    public bool IsAvailable => Reason is null;

    /// <summary>Why the tool is withheld, for the model to tell the person; null when <see cref="IsAvailable"/>.</summary>
    public string? Reason { get; private init; }

    /// <summary>The tool may be reached.</summary>
    public static ToolAvailability Available => default;

    /// <summary>
    /// The tool may not be reached here, for <paramref name="reason"/> (shown to the model and, through it, the person; line
    /// breaks are replaced by spaces and the text is cut at 200 characters).
    /// </summary>
    /// <param name="reason">A short reason; keep it free of anything that must not reach the model.</param>
    public static ToolAvailability Withheld(string reason)
    {
        var text = string.Join(' ', (reason ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (text.Length > MaxReasonLength)
        {
            var cut = char.IsHighSurrogate(text[MaxReasonLength - 1]) ? MaxReasonLength - 1 : MaxReasonLength;
            text = text[..cut];
        }

        return new ToolAvailability { Reason = text.Length == 0 ? "not permitted" : text };
    }
}
