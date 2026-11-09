using Microsoft.Extensions.AI;

namespace IronHive.Agent.Context;

/// <summary>What the agent loops do to add <see cref="ToolSearchTool"/> to a retrieved request (shared by both loops).</summary>
internal static class ToolSearchSupport
{
    /// <summary>
    /// The loop's tools minus the ones <see cref="ToolSearchOptions.Availability"/> withholds (the same list when nothing is
    /// withheld or no availability is set): what retrieval, the carried set and the request are drawn from.
    /// </summary>
    public static IList<AITool>? Available(IList<AITool>? catalog, ToolSearchOptions? search)
    {
        if (catalog is null || search?.Availability is not { } availability)
        {
            return catalog;
        }

        var allowed = catalog.Where(tool => availability.Check(tool).IsAvailable).ToList();
        return allowed.Count == catalog.Count ? catalog : allowed;
    }

    /// <summary>
    /// Starts a request of the turn. A request that follows another user message than the previous one starts a new turn: what
    /// the model actually called of the tools the last turn's searches added is carried into the sticky set (when sticky
    /// selection is on and has room), and the widened set is forgotten.
    /// </summary>
    public static void BeginRequest(
        ToolSearchTurn turn, ChatMessage? latestUserMessage, IEnumerable<ChatMessage> history, StickyToolSelection sticky, ToolRetrievalOptions options)
    {
        var called = turn.Begin(latestUserMessage, history);
        if (called.Count > 0)
        {
            sticky.Carry(called, options);
        }
    }

    /// <summary>
    /// The request's <paramref name="tools"/> plus the tools earlier searches of this turn widened it with, plus the search tool,
    /// or <paramref name="tools"/> unchanged when the request already holds every available tool, when there is no function-invoking
    /// client to run what a search adds, or when the loop's tools already hold a tool named like the search tool.
    /// </summary>
    /// <param name="tools">What the request sends: the retrieval's selection, compressed when compression is on.</param>
    /// <param name="available">The loop's tools minus the withheld ones: the retrieval's catalog.</param>
    /// <param name="catalog">Every tool the loop was configured with, withheld ones too (a search names them).</param>
    /// <param name="retriever">Ranks the catalog tools the request left out.</param>
    /// <param name="options">The search options.</param>
    /// <param name="compression">The loop's schema compression, applied to the tools a search adds as to the first set.</param>
    /// <param name="turn">What this turn's searches have added.</param>
    /// <param name="canWiden">Whether a function-invoking client is in the chain: without one nothing can add or run a tool.</param>
    public static IList<AITool> WithSearchTool(
        IList<AITool> tools,
        IList<AITool> available,
        IList<AITool> catalog,
        IToolRetriever retriever,
        ToolSearchOptions options,
        ToolSchemaCompressionLevel compression,
        ToolSearchTurn turn,
        bool canWiden)
    {
        if (!canWiden || catalog.Any(t => t.Name == ToolSearchTool.ToolName) || tools.Any(t => t.Name == ToolSearchTool.ToolName))
        {
            return tools;
        }

        var sent = new HashSet<string>(tools.Select(t => t.Name), StringComparer.Ordinal);
        var widened = turn.Widened
            .Select(name => available.FirstOrDefault(t => t.Name == name))
            .Where(t => t is not null && sent.Add(t.Name))
            .Select(t => t!)
            .ToList();
        if (widened.Count > 0)
        {
            tools = [.. tools, .. compression == ToolSchemaCompressionLevel.None ? widened : ToolSchemaCompressor.CompressTools(widened, compression)];
        }

        if (available.All(t => sent.Contains(t.Name)))
        {
            return tools;
        }

        var session = new ToolSearchTool.Session(retriever, options, catalog, compression, turn);
        return [.. tools, session.Create()];
    }
}

/// <summary>What the searches of one turn have added: the turn is the requests that follow one user message.</summary>
internal sealed class ToolSearchTurn
{
    private readonly object _lock = new();
    private readonly List<string> _widened = [];
    private ChatMessage? _anchor;

    /// <summary>The names of the tools this turn's searches added, in order.</summary>
    public IReadOnlyList<string> Widened
    {
        get
        {
            lock (_lock)
            {
                return [.. _widened];
            }
        }
    }

    /// <summary>How many tools this turn's searches have added.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _widened.Count;
            }
        }
    }

    /// <summary>
    /// Starts a request. When <paramref name="latestUserMessage"/> is not the message the turn began with, the turn ends: the
    /// widened tools the <paramref name="history"/> shows the model called are returned and the widened set is cleared.
    /// </summary>
    public IReadOnlyList<string> Begin(ChatMessage? latestUserMessage, IEnumerable<ChatMessage> history)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_anchor, latestUserMessage))
            {
                return [];
            }

            _anchor = latestUserMessage;
            if (_widened.Count == 0)
            {
                return [];
            }

            var calledNames = history.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            var called = _widened.Where(calledNames.Contains).ToList();
            _widened.Clear();
            return called;
        }
    }

    /// <summary>Records the names a search added.</summary>
    public void Add(IEnumerable<string> names)
    {
        lock (_lock)
        {
            foreach (var name in names)
            {
                if (!_widened.Contains(name))
                {
                    _widened.Add(name);
                }
            }
        }
    }

    /// <summary>Forgets the turn (a cleared or replaced conversation).</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _anchor = null;
            _widened.Clear();
        }
    }
}
