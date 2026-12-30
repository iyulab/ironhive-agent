using System.Globalization;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Context;

/// <summary>
/// Shortens the results of a request's newest tool round until together they take no more than a number of tokens. Masking and
/// compaction leave that round whole, so one round of several calls could fill the window by itself.
/// </summary>
/// <remarks>
/// The room is shared: a result smaller than an equal share stays whole and leaves the rest of its share to the larger ones, which
/// all come down to the same size. A shortened result keeps its beginning and its end. A result that carries an image or other
/// data is not text and stays.
/// </remarks>
internal static class NewestRoundFitter
{
    // Below this a beginning and an end say nothing beside the note between them.
    private const int LeastResultTokens = 80;

    // On a result shortened without an archive: how many characters are gone, less the note that stands for them. A second
    // shortening cuts that note away with what is around it and has to name them all.
    private const string LeftOutProperty = "ironhive.left_out_characters";

    /// <summary>The results of the round the request ends with, in order; empty when it has none.</summary>
    internal static List<FunctionResultContent> NewestResults(IReadOnlyList<ChatMessage> messages)
    {
        var (start, end) = NewestRound(messages);
        return [.. messages.Skip(start).Take(end - start).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Where(IsText)];
    }

    /// <summary>
    /// <paramref name="messages"/> with the newest round's results brought down to <paramref name="budgetTokens"/>, or
    /// <paramref name="messages"/> itself when they already fit. The originals go to <paramref name="archive"/> when there is one.
    /// </summary>
    internal static IReadOnlyList<ChatMessage> Fit(
        IReadOnlyList<ChatMessage> messages, int budgetTokens, Func<string, int> count, ToolResultArchive? archive)
    {
        var (start, end) = NewestRound(messages);
        var sizes = new Dictionary<FunctionResultContent, int>(ReferenceEqualityComparer.Instance);
        foreach (var result in NewestResults(messages))
        {
            sizes[result] = count(ToolResultText.Of(result.Result));
        }

        if (sizes.Values.Sum() <= budgetTokens)
        {
            return messages;
        }

        var share = Math.Max(LeastResultTokens, EqualShare(sizes.Values, budgetTokens));
        if (!sizes.Values.Any(size => size > share))
        {
            return messages;
        }

        var fitted = messages.ToList();
        for (var i = start; i < end; i++)
        {
            if (!messages[i].Contents.OfType<FunctionResultContent>().Any(r => sizes.TryGetValue(r, out var size) && size > share))
            {
                continue;
            }

            var message = messages[i].Clone();
            message.Contents =
            [
                .. messages[i].Contents.Select(content => content is FunctionResultContent result && sizes.TryGetValue(result, out var size) && size > share
                    ? Shorten(result, share, count, archive)
                    : content),
            ];
            fitted[i] = message;
        }

        return fitted;
    }

    private static bool IsText(FunctionResultContent result) => result.Result switch
    {
        TextContent => true,
        AIContent => false,
        IEnumerable<AIContent> contents => contents.All(c => c is TextContent),
        _ => true,
    };

    private static (int Start, int End) NewestRound(IReadOnlyList<ChatMessage> messages)
    {
        var end = messages.Count;
        while (end > 0 && messages[end - 1].Role != ChatRole.Tool)
        {
            end--;
        }

        var start = end;
        while (start > 0 && messages[start - 1].Role == ChatRole.Tool)
        {
            start--;
        }

        return (start, end);
    }

    /// <summary>The size that, given to every result at most, makes them add up to the budget.</summary>
    internal static int EqualShare(IEnumerable<int> sizes, int budget)
    {
        var left = Math.Max(0, budget);
        var ordered = sizes.Order().ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var share = left / (ordered.Count - i);
            if (ordered[i] > share)
            {
                return share;
            }

            left -= ordered[i];
        }

        return int.MaxValue;
    }

    private static FunctionResultContent Shorten(FunctionResultContent result, int tokens, Func<string, int> count, ToolResultArchive? archive)
    {
        var sent = ToolResultText.Of(result.Result);
        var text = sent;
        string? id = null;
        var before = result.AdditionalProperties?.TryGetValue(LeftOutProperty, out var gone) == true && gone is int characters ? characters : 0;
        if (archive is not null)
        {
            // An earlier shortening may have kept the whole of it: cut that, so the positions named are the ones the tool reads by.
            id = archive.Retain(result, sent);
            text = archive.TryGet(id, out var kept) ? kept : sent;
        }

        var keep = (int)Math.Min(sent.Length, (double)text.Length * tokens / Math.Max(1, count(text)));
        var (cut, leftOut) = Cut(text, keep, before, id, archive);
        for (var i = 0; i < 12 && keep > 0 && (count(cut) > tokens || cut.Length > sent.Length); i++)
        {
            keep = Math.Min((int)(keep * 0.95 * Math.Min(1, (double)tokens / Math.Max(1, count(cut)))), keep - 1);
            (cut, leftOut) = Cut(text, keep, before, id, archive);
        }

        return id is null
            ? ToolResultArchive.Shortened(result, cut, LeftOutProperty, leftOut)
            : ToolResultArchive.Shortened(result, cut, ToolResultArchive.IdProperty, id);
    }

    private static (string Text, int LeftOut) Cut(string text, int keep, int before, string? id, ToolResultArchive? archive)
    {
        keep = Math.Clamp(keep, 0, text.Length);
        var head = keep * 2 / 3;
        var tail = text.Length - (keep - head);

        // At a line break when one is near, and never inside a surrogate pair.
        var lineEnd = head > 0 ? text.LastIndexOf('\n', head - 1, head) : -1;
        if (lineEnd >= head * 3 / 4)
        {
            head = lineEnd;
        }

        var lineStart = tail < text.Length ? text.IndexOf('\n', tail) : -1;
        if (lineStart >= 0 && lineStart + 1 - tail <= (text.Length - tail) / 4)
        {
            tail = lineStart + 1;
        }

        if (head > 0 && char.IsHighSurrogate(text[head - 1]))
        {
            head--;
        }

        if (tail < text.Length && char.IsLowSurrogate(text[tail]))
        {
            tail++;
        }

        var note = id is null || archive is null
            ? string.Create(CultureInfo.InvariantCulture,
                $"\n[{before + tail - head:N0} characters left out here to fit the context window. Ask for a smaller part to read them.]\n")
            : string.Create(CultureInfo.InvariantCulture,
                $"\n[Characters {head:N0}–{tail:N0} of {text.Length:N0} left out here to fit the context window. Call {archive.ToolName} with id \"{id}\" and offset {head} to read them.]\n");
        return (string.Concat(text.AsSpan(0, head), note, text.AsSpan(tail)), before + tail - head - note.Length);
    }
}
