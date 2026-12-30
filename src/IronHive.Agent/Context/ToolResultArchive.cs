using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using IndexThinking.Reduction;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Context;

/// <summary>
/// The originals of the tool results a <see cref="ContextManager"/> masked or shortened, kept so the model can read them
/// again through <see cref="CompactedResultTool"/> instead of repeating the call. Filled at reduction time — on every
/// request, so a result masked in the middle of a turn is kept before it reaches the loop's history.
/// </summary>
internal sealed class ToolResultArchive : IToolResultRetention
{
    /// <summary>Marks a shortened result with the id its original is kept under, so a later masking of it reuses the id.</summary>
    internal const string IdProperty = "ironhive.retained_result_id";

    private readonly ConcurrentDictionary<string, string> _originals = new(StringComparer.Ordinal);

    private readonly Func<string, int>? _readableLength;

    public ToolResultArchive(string toolName, int maxChars, Func<string, int>? readableLength = null)
    {
        _readableLength = readableLength;
        ToolName = toolName;
        MaxChars = maxChars;
    }

    /// <summary>The name of the tool that reads the archive — the placeholders tell the model to call it.</summary>
    public string ToolName { get; }

    /// <summary>The most characters one read returns; a longer original is read in parts.</summary>
    public int MaxChars { get; }

    /// <summary>The part of <paramref name="original"/> one read from <paramref name="offset"/> returns: at most <see cref="MaxChars"/>, less when that would crowd the window.</summary>
    public string Part(string original, int offset)
    {
        var part = original.Substring(offset, Math.Min(MaxChars, original.Length - offset));
        return _readableLength is null ? part : part[.._readableLength(part)];
    }

    public int Count => _originals.Count;

    /// <summary>
    /// Keeps <paramref name="text"/> as the original of <paramref name="result"/> and returns its id: the id an earlier
    /// shortening recorded on it, the result's call id, or else a hash of the text (the same text always gets the same id, so
    /// a placeholder stays the same from one request to the next). Under a recorded id the longer text stays — a shortened
    /// copy never replaces the original. A call id that already names another result, as from a server that starts its ids
    /// again on every response, gets the hash added.
    /// </summary>
    public string Retain(FunctionResultContent result, string text)
    {
        if (result.AdditionalProperties?.TryGetValue(IdProperty, out var recorded) == true && recorded is string recordedId)
        {
            _originals.AddOrUpdate(recordedId, text, (_, kept) => text.Length > kept.Length ? text : kept);
            return recordedId;
        }

        if (!string.IsNullOrEmpty(result.CallId)
            && string.Equals(_originals.GetOrAdd(result.CallId, text), text, StringComparison.Ordinal))
        {
            return result.CallId;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 8));
        var id = string.IsNullOrEmpty(result.CallId) ? "r-" + hash : $"{result.CallId}-{hash}";
        _originals[id] = text;
        return id;
    }

    public bool TryGet(string id, out string text) => _originals.TryGetValue(id, out text!);

    public void Clear() => _originals.Clear();

    /// <summary>
    /// <paramref name="result"/> with <paramref name="text"/> in place of what it returned; its exception, annotations and
    /// properties stay. The raw representation does not: a client that sends it as it is would send the whole result.
    /// </summary>
    internal static FunctionResultContent Shortened(FunctionResultContent result, string text, string property, object? value)
    {
        var shortened = new FunctionResultContent(result.CallId, text)
        {
            Exception = result.Exception,
            Annotations = result.Annotations,
            AdditionalProperties = result.AdditionalProperties?.Clone(),
        };
        if (value is not null)
        {
            (shortened.AdditionalProperties ??= [])[property] = value;
        }

        return shortened;
    }
}
