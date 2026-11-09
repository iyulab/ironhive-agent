using System.ComponentModel;
using System.Text;
using IronHive.Agent.Invocation;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Context;

/// <summary>
/// The tool a model uses to ask the catalog for tools that retrieval left out of its request (<see cref="ToolSearchOptions"/>).
/// </summary>
/// <remarks>
/// <para>
/// The loops add it (declared read-only) to a request when <see cref="ToolRetrievalOptions.ToolSearch"/> is set, a
/// function-invoking client is in the chain and the request left tools out. A call ranks those tools with the loop's retriever and
/// answers each as <c>name: first line of its description</c>, best match first; the tools it returns are added to the
/// function-invoking client's tool list for the turn (<see cref="FunctionInvokingChatClient.CurrentContext"/>), so the model's
/// next step can see and call them through the same invocation pipeline and approval gate as any tool. A tool the app withholds
/// (<see cref="IToolAvailability"/>) is named «exists, not permitted here» with its reason and is never added. The names are the
/// ones the model sees: a name that needs an alias (<see cref="ToolNameAliasChatClient"/>) is listed by its alias.
/// </para>
/// </remarks>
public static class ToolSearchTool
{
    /// <summary>The tool's name; reserved while <see cref="ToolSearchOptions"/> is on.</summary>
    public const string ToolName = "search_tools";

    /// <summary>The longest description line returned per tool; longer text is cut.</summary>
    public const int MaxDescriptionLength = 160;

    private const int MaxQueryEcho = 100;

    internal const string Description =
        "Find more tools. The tools you were given are the ones most likely to matter for this request, but there are more. " +
        "If none of your tools can do what you need, call this with a short description of what you need to do and what it is " +
        "about, in the words of the request (for example \"look up the price of a product\" or \"convert a PDF to text\"): the " +
        "tools it returns become available for you to call in your next step. " +
        "Search before you tell the person you cannot do something. If a tool is listed as not permitted here, say so and why.";

    /// <summary>The state of one request's search: what the catalog holds and what this turn's searches have added.</summary>
#pragma warning disable CA1001 // The semaphore is only awaited, never waited on by handle: there is nothing to release.
    internal sealed class Session(
        IToolRetriever retriever,
        ToolSearchOptions options,
        IList<AITool> catalog,
        ToolSchemaCompressionLevel compression,
        ToolSearchTurn turn)
    {
        // Searches are served one at a time (a parallel step may call the tool twice): each reads what the request offers,
        // ranks, and replaces the request's tool list, so no tool is added twice and no list is changed while it is read.
        private readonly SemaphoreSlim _gate = new(1, 1);

        public AITool Create() =>
            AIFunctionFactory.Create(SearchAsync, new AIFunctionFactoryOptions { Name = ToolName, Description = Description })
                .WithReadOnly(true);

        private async Task<string> SearchAsync(
            [Description("What you need to be able to do, in a few words.")] string query,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return "Not searched: say in a few words what you need to be able to do.";
            }

            if (FunctionInvokingChatClient.CurrentContext?.Options is not { } chatOptions)
            {
                return "Not searched: no tool can be added here.";
            }

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await SearchLockedAsync(query.Trim(), chatOptions, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<string> SearchLockedAsync(string query, ChatOptions chatOptions, CancellationToken cancellationToken)
        {
            var offered = new HashSet<string>((chatOptions.Tools ?? []).Select(t => t.Name), StringComparer.Ordinal);
            var notOffered = new List<AITool>();
            var seen = new HashSet<string>(offered, StringComparer.Ordinal) { ToolName };
            foreach (var tool in catalog)
            {
                if (seen.Add(tool.Name))
                {
                    notOffered.Add(tool);
                }
            }

            if (notOffered.Count == 0)
            {
                return "Every tool you can use is already in your list.";
            }

            var verdicts = new Dictionary<string, ToolAvailability>(StringComparer.Ordinal);
            if (options.Availability is { } availability)
            {
                foreach (var tool in notOffered)
                {
                    verdicts.TryAdd(tool.Name, availability.Check(tool));
                }
            }

            bool Withheld(AITool tool) => verdicts.TryGetValue(tool.Name, out var verdict) && !verdict.IsAvailable;

            // No budget of its own: every tool above the floor is ranked, and the order below decides what is returned.
            var result = await retriever.RetrieveAsync(
                query,
                notOffered,
                new ToolRetrievalOptions { MaxTools = notOffered.Count, MinRelevanceScore = options.MinRelevanceScore },
                cancellationToken).ConfigureAwait(false);

            var ranked = Rank(result);
            var found = ranked.Where(t => !Withheld(t)).ToList();
            var withheld = ranked.Where(Withheld).ToList();
            var room = Math.Max(0, options.MaxToolsPerTurn - turn.Count);
            var adding = found.Take(Math.Min(options.MaxResults, room)).ToList();

            var text = new StringBuilder();
            if (adding.Count > 0)
            {
                Add(chatOptions, adding);
                text.AppendLine("These tools are now available; call them in your next step, not in this one:");
                foreach (var tool in adding)
                {
                    text.Append("- ").Append(ToolNameAliasChatClient.AliasFor(tool.Name)).Append(": ").AppendLine(FirstLine(tool.Description));
                }
            }
            else if (found.Count > 0)
            {
                text.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"No more tools can be added in this turn (limit {options.MaxToolsPerTurn}).");
            }

            foreach (var tool in withheld.Take(options.MaxResults))
            {
                text.Append("- ").Append(ToolNameAliasChatClient.AliasFor(tool.Name)).Append(": exists, not permitted here: ").AppendLine(verdicts[tool.Name].Reason);
            }

            return text.Length > 0
                ? text.ToString().TrimEnd()
                : $"No other tool matches \"{Cut(query, MaxQueryEcho)}\". Try other words for the capability, or tell the person you cannot do it.";
        }

        /// <summary>The selected tools, best match first: the retriever's own selection order (pins, exact names, scored tail by score, companions), else by score.</summary>
        private static List<AITool> Rank(ToolRetrievalResult result)
        {
            var selected = result.SelectedTools.GroupBy(t => t.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            if (result.Selections.Count > 0)
            {
                return [.. result.Selections.Select(s => selected.GetValueOrDefault(s.Name)).Where(t => t is not null).Select(t => t!).Distinct()];
            }

            return [.. selected.Values
                .OrderByDescending(t => result.RelevanceScores is { } scores && scores.TryGetValue(t.Name, out var score) ? score : 0f)
                .ThenBy(t => t.Name, StringComparer.Ordinal)];
        }

        private void Add(ChatOptions chatOptions, List<AITool> tools)
        {
            var added = compression == ToolSchemaCompressionLevel.None ? tools : ToolSchemaCompressor.CompressTools(tools, compression);
            // A new list, never an edit of the one the function-invoking client may be reading.
            chatOptions.Tools = [.. chatOptions.Tools ?? [], .. added];
            turn.Add(tools.Select(t => t.Name));
        }

        private static string FirstLine(string? description)
        {
            if (string.IsNullOrWhiteSpace(description))
            {
                return "(no description)";
            }

            return Cut(description.Trim().Split('\n', 2)[0].Trim(), MaxDescriptionLength);
        }

        /// <summary>The text cut to <paramref name="max"/> characters (with "..." when cut), never inside a surrogate pair.</summary>
        private static string Cut(string text, int max)
        {
            if (text.Length <= max)
            {
                return text;
            }

            var cut = max - 3;
            if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            {
                cut--;
            }

            return text[..cut] + "...";
        }
    }
#pragma warning restore CA1001
}
