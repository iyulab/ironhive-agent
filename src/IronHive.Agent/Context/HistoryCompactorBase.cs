using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Context;

/// <summary>
/// Base class for history compactors providing common functionality.
/// </summary>
/// <remarks>
/// A tool call and its result move together: an assistant message that calls tools and the tool messages that answer
/// it form one group (<see cref="GroupMessages"/>), and the protected recent region is cut on group boundaries
/// (<see cref="SplitRecent"/>). Every result also passes <see cref="RemoveUnpairedToolContent"/>, so no compactor
/// returns a tool result without its call, or a call without its result, before the end of the history. A short reply and the
/// question it answers are one group too: «No.» says nothing once the question is gone.
/// </remarks>
public abstract partial class HistoryCompactorBase : IHistoryCompactor
{
    /// <summary>How a summary message starts; the next compaction reads it as earlier context and folds it in.</summary>
    protected const string SummaryPrefix = "[Previous conversation summary]: ";

    // How much of one tool call's arguments and of one result the summarizer reads
    private const int RenderedArgumentsChars = 300;
    private const int RenderedResultChars = 600;

    // What stays of messages left out without a summary: how much of one message's text
    private const int NotedTextChars = 300;

    // A reply up to this long stays with the question it answers, when the message that asks is no longer than the second limit
    // and asks near its end
    private const int ShortReplyChars = 300;
    private const int QuestionMessageChars = 2_000;
    private const int QuestionEndChars = 200;

    /// <summary>How a summary is asked to carry what the assistant asked and the user answered.</summary>
    private protected const string AnswersInstruction =
        "Write one line per question the assistant asked and the user answered, in the order they came: the question in a few words, "
        + "then the answer in a few words, keeping every yes, no, number and name (for example: \"fever? no\"). Then the other things "
        + "that were reported, done or agreed on, each once and in a few words. Leave out greetings.";

    private readonly IContextTokenCounter _tokenCounter;
    private readonly IChatClient? _summarizer;

    /// <summary>What the summarizer is told to preserve, in place of the built-in instructions (<see cref="CompactionConfig.SummaryInstructions"/>).</summary>
    public string? SummaryInstructions { get; init; }

    /// <summary>
    /// The token counter for measuring message sizes.
    /// </summary>
    protected IContextTokenCounter TokenCounter => _tokenCounter;

    /// <summary>
    /// Optional chat client for LLM-based summarization.
    /// </summary>
    protected IChatClient? Summarizer => _summarizer;

    protected HistoryCompactorBase(IContextTokenCounter tokenCounter, IChatClient? summarizer = null)
    {
        _tokenCounter = tokenCounter ?? throw new ArgumentNullException(nameof(tokenCounter));
        _summarizer = summarizer;
    }

    /// <inheritdoc />
    public abstract Task<CompactionResult> CompactAsync(
        IReadOnlyList<ChatMessage> history,
        int targetTokens,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a no-op compaction result when history is already within target.
    /// </summary>
    protected static CompactionResult CreateNoOpResult(IReadOnlyList<ChatMessage> history, int tokens)
    {
        return new CompactionResult
        {
            CompactedHistory = history,
            OriginalTokens = tokens,
            CompactedTokens = tokens,
            MessagesCompacted = 0
        };
    }

    /// <summary>
    /// Creates a compaction result.
    /// </summary>
    protected CompactionResult CreateResult(
        IReadOnlyList<ChatMessage> original,
        IReadOnlyList<ChatMessage> compacted,
        int originalTokens,
        int messagesCompacted)
    {
        compacted = RemoveUnpairedToolContent(compacted);
        return new CompactionResult
        {
            CompactedHistory = compacted,
            OriginalTokens = originalTokens,
            CompactedTokens = TokenCounter.CountTokens(compacted),
            MessagesCompacted = messagesCompacted
        };
    }

    /// <summary>
    /// Summarizes messages using LLM.
    /// </summary>
    /// <param name="messages">Messages to summarize.</param>
    /// <param name="targetTokens">Target token count for the summary.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A list containing a single summary message.</returns>
    protected async Task<List<ChatMessage>> SummarizeWithLlmAsync(
        IReadOnlyList<ChatMessage> messages,
        int targetTokens,
        CancellationToken cancellationToken)
    {
        if (Summarizer is null)
        {
            throw new InvalidOperationException("Summarizer is not available.");
        }

        var conversationText = RenderForSummary(messages);

        var instructions = string.IsNullOrWhiteSpace(SummaryInstructions)
            ? $"""
            Preserve key information: decisions made, tasks completed, important context, and the exact file paths, ids
            and error codes from the tool calls and results.
            {AnswersInstruction}
            """
            : SummaryInstructions;

        var summarizationPrompt = $"""
            Summarize the following conversation history concisely, as one summary that replaces any earlier summary in it.
            {instructions}
            Keep the summary under {targetTokens} tokens.

            Conversation:
            {conversationText}

            Summary:
            """;

        var response = await Summarizer.GetResponseAsync(summarizationPrompt, cancellationToken: cancellationToken);
        var summary = WithinTwice(response.Text ?? string.Empty, targetTokens);

        return [new ChatMessage(ChatRole.System, $"{SummaryPrefix}{summary}")];
    }

    /// <summary>
    /// A summary as the model wrote it, or its first lines when it is longer than twice the <paramref name="tokens"/> it was asked to
    /// stay under. Models count loosely, and one that falls into repeating itself writes more than the conversation it replaces.
    /// </summary>
    private protected string WithinTwice(string summary, int tokens)
    {
        var limit = tokens * 2;
        if (TokenCounter.CountTokens(summary) <= limit)
        {
            return summary;
        }

        var kept = new StringBuilder();
        foreach (var line in summary.Split('\n'))
        {
            // A single line may be the one that does not end
            var fits = line;
            while (fits.Length > 0 && TokenCounter.CountTokens(fits) > limit)
            {
                fits = fits[..(fits.Length / 2)];
            }

            limit -= TokenCounter.CountTokens(fits) + 1;
            if (limit < 0)
            {
                break;
            }

            kept.Append(fits).Append('\n');
            if (fits.Length < line.Length)
            {
                break;
            }
        }

        return kept.ToString().TrimEnd();
    }

    /// <summary>
    /// True for a message an earlier compaction produced in place of history - a summary or an «earlier messages omitted»
    /// marker. It belongs with the conversation it stands for, not with the system prompt: the next compaction folds it into
    /// its own summary, so a twice-compacted history carries one summary, not one per compaction.
    /// </summary>
    protected static bool IsEarlierCompaction(ChatMessage message) =>
        message.Role == ChatRole.System && message.Text is { } text
        && (text.StartsWith(SummaryPrefix, StringComparison.Ordinal)
            || text.StartsWith("[Earlier conversation omitted", StringComparison.Ordinal)
            || OmittedMarker().IsMatch(text));

    [GeneratedRegex(@"^\[(\d+) earlier messages omitted\](\n|$)", RegexOptions.CultureInvariant)]
    private static partial Regex OmittedMarker();

    /// <summary>
    /// Splits the history into the system messages kept as they are and the conversation a compactor may reduce. An
    /// earlier compaction's output (<see cref="IsEarlierCompaction"/>) opens the conversation.
    /// </summary>
    protected static (List<ChatMessage> System, List<ChatMessage> Conversation) SplitSystemMessages(IReadOnlyList<ChatMessage> history)
    {
        var system = new List<ChatMessage>();
        var conversation = new List<ChatMessage>();
        foreach (var message in history)
        {
            if (message.Role == ChatRole.System && !IsEarlierCompaction(message))
            {
                system.Add(message);
            }
            else
            {
                conversation.Add(message);
            }
        }

        return (system, conversation);
    }

    /// <summary>
    /// The conversation as the summarizer reads it: each message's text, each tool call with its arguments and each tool
    /// result (both cut to a few hundred characters), and an earlier summary as such. Before, the summarizer read only
    /// <see cref="ChatMessage.Text"/>, so the file paths, error codes and outputs of tool rounds never reached a summary.
    /// </summary>
    protected static string RenderForSummary(IEnumerable<ChatMessage> messages)
    {
        var text = new StringBuilder();
        foreach (var message in messages)
        {
            if (IsEarlierCompaction(message))
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"[Earlier summary]: {message.Text![(message.Text.StartsWith(SummaryPrefix, StringComparison.Ordinal) ? SummaryPrefix.Length : 0)..]}");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(message.Text))
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"[{message.Role}]: {message.Text}");
            }

            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case FunctionCallContent call:
                        text.AppendLine(CultureInfo.InvariantCulture, $"[{message.Role} calls {call.Name}]: {Cut(Json(call.Arguments), RenderedArgumentsChars)}");
                        break;
                    case FunctionResultContent result:
                        text.AppendLine(CultureInfo.InvariantCulture, $"[tool result]: {HeadAndTail(ToolResultText.Of(result.Result), RenderedResultChars)}");
                        break;
                }
            }
        }

        return text.ToString();
    }

    private static readonly JsonSerializerOptions OneLineJson = new(AIJsonUtilities.DefaultOptions) { WriteIndented = false };

    private static string Json(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return "{}";
        }

        try
        {
            return JsonSerializer.Serialize(arguments, OneLineJson);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or JsonException)
        {
            return string.Join(", ", arguments.Select(kv => $"{kv.Key}={kv.Value}"));
        }
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : string.Concat(text.AsSpan(0, max), " …");

    // A tool result's end is where a build, a test run or a log puts its outcome (the final error, the totals): the summarizer
    // is shown its start and its end. Showing only the start, a summary wrote «no error codes occurred» about a log whose last
    // line named the exception.
    private static string HeadAndTail(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var head = max * 3 / 5;
        var tail = max - head;
        return string.Concat(text.AsSpan(0, head),
            string.Create(CultureInfo.InvariantCulture, $" … [{text.Length - max:N0} chars] … "), text.AsSpan(text.Length - tail));
    }

    /// <summary>
    /// What stands for messages that are left out without a summary: how many, and - newest first in line for
    /// <paramref name="tokens"/> - a line for each text and each tool call. Tool results are not in it. Without those lines a model
    /// that works through a list no longer knows what it has done, and starts over.
    /// </summary>
    protected ChatMessage LeaveOut(IReadOnlyList<ChatMessage> messages, int tokens)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var count = 0;
        var notes = new List<string>();
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System && message.Text is { } earlier && OmittedMarker().Match(earlier) is { Success: true } marker)
            {
                count += int.Parse(marker.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
                notes.AddRange(earlier.Split('\n').Where(line => line.StartsWith("- ", StringComparison.Ordinal)));
                continue;
            }

            count++;
            if (message.Role != ChatRole.Tool && !string.IsNullOrWhiteSpace(message.Text))
            {
                notes.Add($"- {message.Role}: {OneLine(message.Text, NotedTextChars)}");
            }

            notes.AddRange(message.Contents.OfType<FunctionCallContent>()
                .Select(call => $"- called {call.Name} {OneLine(Json(call.Arguments), RenderedArgumentsChars)}"));
        }

        const string Heading = "\nWhat was said and called in them, in order. It happened: what was noted from a result stands. The results themselves are no longer shown; call a tool again only for one that is still needed.";
        var left = Math.Min(tokens, SummaryRoomTokens) - TokenCounter.CountTokens(Heading) - SummaryMarkerTokens;
        var first = notes.Count;
        while (first > 0 && (left -= TokenCounter.CountTokens(notes[first - 1]) + 1) >= 0)
        {
            first--;
        }

        var text = $"[{count.ToString(CultureInfo.InvariantCulture)} earlier messages omitted]";
        return new ChatMessage(ChatRole.System, first == notes.Count ? text : $"{text}{Heading}\n{string.Join('\n', notes.Skip(first))}");
    }

    private const int SummaryMarkerTokens = 15;

    /// <summary>What messages kept whole leave of <paramref name="targetTokens"/> for the note on those left out.</summary>
    private protected static int NoteRoom(int targetTokens) => Math.Min(targetTokens / 4, SummaryRoomTokens);

    private static string OneLine(string text, int max) => Cut(LineBreaks().Replace(text.Trim(), " "), max);

    [GeneratedRegex(@"\s*[\r\n]+\s*", RegexOptions.CultureInvariant)]
    private static partial Regex LineBreaks();

    /// <summary>
    /// Truncates messages from the beginning to fit within target tokens.
    /// </summary>
    /// <param name="messages">Messages to truncate.</param>
    /// <param name="targetTokens">Target token count.</param>
    /// <returns>Truncated message list.</returns>
    protected List<ChatMessage> TruncateFromBeginning(List<ChatMessage> messages, int targetTokens)
    {
        if (targetTokens <= 0)
        {
            return [LeaveOut(messages, SummaryLeastTokens)];
        }

        var result = new List<ChatMessage>();
        var currentTokens = 0;

        // Keep whole groups (a tool call with its results) from the end until we hit the target, less room for the note on the others
        var budget = TokenCounter.CountTokens(messages) <= targetTokens ? targetTokens : targetTokens - NoteRoom(targetTokens);
        var groups = GroupMessages(messages);
        for (var g = groups.Count - 1; g >= 0; g--)
        {
            var groupTokens = TokenCounter.CountTokens(groups[g]);
            if (currentTokens + groupTokens > budget)
            {
                break;
            }

            result.InsertRange(0, groups[g]);
            currentTokens += groupTokens;
        }

        // Add marker if we truncated
        if (result.Count < messages.Count)
        {
            result.Insert(0, LeaveOut([.. messages.Take(messages.Count - result.Count)], targetTokens - currentTokens));
        }

        return result;
    }

    /// <summary>
    /// Splits messages into the units compaction moves: an assistant message that calls tools together with the tool
    /// messages that answer those calls, an assistant message that ends by asking something together with the short
    /// reply to it (<see cref="IsAnsweredQuestion"/>), or a single message. A unit is kept, summarized or dropped whole.
    /// </summary>
    protected static List<List<ChatMessage>> GroupMessages(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var groups = new List<List<ChatMessage>>();
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            var group = new List<ChatMessage> { message };
            var callIds = CallIds(message);
            if (message.Role == ChatRole.Assistant && callIds.Count > 0)
            {
                while (i + 1 < messages.Count
                       && messages[i + 1].Role == ChatRole.Tool
                       && messages[i + 1].Contents.OfType<FunctionResultContent>().Any(r => callIds.Contains(r.CallId)))
                {
                    group.Add(messages[++i]);
                }
            }
            else if (i + 1 < messages.Count && IsAnswer(message, messages[i + 1]))
            {
                group.Add(messages[++i]);
            }

            groups.Add(group);
        }

        return groups;
    }

    /// <summary>
    /// Splits the conversation into the prunable older part and the protected recent part: whole groups from the newest
    /// back while they fit <paramref name="protectTokens"/>. The newest group is always protected — it holds the request
    /// being answered.
    /// </summary>
    protected (List<ChatMessage> Prunable, List<ChatMessage> Protected) SplitRecent(
        IReadOnlyList<ChatMessage> conversation, int protectTokens)
    {
        var groups = GroupMessages(conversation);
        var protectedStart = groups.Count;
        var used = 0;
        for (var g = groups.Count - 1; g >= 0; g--)
        {
            var tokens = TokenCounter.CountTokens(groups[g]);
            if (g < groups.Count - 1 && used + tokens > protectTokens)
            {
                break;
            }

            used += tokens;
            protectedStart = g;
        }

        return ([.. groups.Take(protectedStart).SelectMany(x => x)], [.. groups.Skip(protectedStart).SelectMany(x => x)]);
    }

    /// <summary>
    /// Removes tool results whose call is not in <paramref name="messages"/>, and tool calls whose result is not — except
    /// calls in the last message, which may still be waiting for their results. A message left empty is dropped. Returns
    /// <paramref name="messages"/> itself when nothing is unpaired.
    /// </summary>
    protected static IReadOnlyList<ChatMessage> RemoveUnpairedToolContent(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var calls = new HashSet<string>(StringComparer.Ordinal);
        var results = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                if (content is FunctionCallContent call && call.CallId is not null)
                {
                    calls.Add(call.CallId);
                }
                else if (content is FunctionResultContent result && result.CallId is not null)
                {
                    results.Add(result.CallId);
                }
            }
        }

        bool Unpaired(AIContent content, bool isLast) => content switch
        {
            FunctionResultContent result => result.CallId is not null && !calls.Contains(result.CallId),
            FunctionCallContent call => !isLast && call.CallId is not null && !results.Contains(call.CallId),
            _ => false,
        };

        List<ChatMessage>? cleaned = null;
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            var isLast = i == messages.Count - 1;
            if (!message.Contents.Any(c => Unpaired(c, isLast)))
            {
                cleaned?.Add(message);
                continue;
            }

            cleaned ??= [.. messages.Take(i)];
            var kept = message.Contents.Where(c => !Unpaired(c, isLast)).ToList();
            if (kept.Count > 0)
            {
                cleaned.Add(new ChatMessage(message.Role, kept) { AuthorName = message.AuthorName, MessageId = message.MessageId });
            }
        }

        return cleaned ?? messages;
    }

    /// <summary>Smallest budget a summary of the left-out messages is given.</summary>
    protected const int SummaryFloorTokens = 100;

    /// <summary>The most kept messages give up for the summary of the others: a quarter of the target, up to this (see <see cref="SummaryRoom"/>).</summary>
    private protected const int SummaryRoomTokens = 2_000;

    /// <summary>
    /// What kept messages leave of <paramref name="targetTokens"/> for the summary of the others: a quarter of the target, or a
    /// quarter of the <paramref name="olderTokens"/> being compacted when that is more, up to half the target. On a small window a
    /// quarter of the target is a few lines, and what was asked and answered did not fit in them. Without a summarizer there is only
    /// a note to make room for, and the messages say more than it does.
    /// </summary>
    private protected int SummaryRoom(int targetTokens, int olderTokens) =>
        Math.Clamp(Summarizer is null ? targetTokens / 4 : Math.Max(targetTokens / 4, Math.Min(targetTokens / 2, olderTokens / 4)),
            SummaryFloorTokens, SummaryRoomTokens);

    /// <summary>
    /// What a summary or note gets even when the newest messages leave nothing of the target: a twentieth of the window, up to 500.
    /// </summary>
    private protected int SummaryLeastTokens => Math.Clamp(TokenCounter.MaxContextTokens / 20, SummaryFloorTokens, 500);

    /// <summary>
    /// Whether <paramref name="group"/> is a single user message — small, and the one thing in a history that cannot be
    /// fetched again, so compactors keep it verbatim rather than summarize it.
    /// </summary>
    protected static bool IsUserMessageGroup(IReadOnlyList<ChatMessage> group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return group.Count == 1 && group[0].Role == ChatRole.User;
    }

    /// <summary>Whether <paramref name="group"/> is a question of the assistant's with the user's short reply to it.</summary>
    protected static bool IsAnsweredQuestion(IReadOnlyList<ChatMessage> group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return group.Count == 2 && IsAnswer(group[0], group[1]);
    }

    /// <summary>
    /// Whether <paramref name="reply"/> is a short text from the user that follows <paramref name="message"/>, a text of the
    /// assistant's that ends by asking something. After any other message a short text is a request of its own.
    /// </summary>
    internal static bool IsAnswer(ChatMessage message, ChatMessage reply) =>
        message.Role == ChatRole.Assistant && reply.Role == ChatRole.User && !ContextManager.IsInjected(reply)
        && message.Contents.All(c => c is TextContent or TextReasoningContent) && reply.Contents.All(c => c is TextContent)
        && message.Text.Length is > 0 and <= QuestionMessageChars && reply.Text.Length is > 0 and <= ShortReplyChars
        && message.Text.AsSpan(Math.Max(0, message.Text.Length - QuestionEndChars)).IndexOfAny('?', '？', '؟') >= 0;

    /// <summary>
    /// Stops keeping the oldest kept groups that match <paramref name="eligible"/>, one at a time, until the kept groups
    /// fit <paramref name="budget"/> — so a compaction reaches its target instead of firing again on the next turn.
    /// </summary>
    protected void DemoteOldestUntilWithin(
        IReadOnlyList<List<ChatMessage>> groups, bool[] keep, int budget, Func<List<ChatMessage>, bool> eligible)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(keep);
        ArgumentNullException.ThrowIfNull(eligible);

        var kept = KeptTokens(groups, keep);
        for (var g = 0; g < groups.Count && kept > budget; g++)
        {
            if (keep[g] && eligible(groups[g]))
            {
                keep[g] = false;
                kept -= TokenCounter.CountTokens(groups[g]);
            }
        }
    }

    /// <summary>Total tokens of the groups <paramref name="keep"/> marks.</summary>
    protected int KeptTokens(IReadOnlyList<List<ChatMessage>> groups, bool[] keep)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(keep);
        return groups.Where((_, g) => keep[g]).Sum(g => TokenCounter.CountTokens(g));
    }

    private static HashSet<string> CallIds(ChatMessage message) =>
        [.. message.Contents.OfType<FunctionCallContent>().Select(c => c.CallId).OfType<string>()];
}
