using System.Diagnostics;
using System.Text.RegularExpressions;

namespace IronHive.Agent.Tools;

/// <summary>What a content search looks for in a line: a regular expression, the same characters as plain text, or both.</summary>
internal sealed partial class LinePattern
{
    private static readonly TimeSpan LineTimeout = TimeSpan.FromSeconds(1);

    // For the lines of one search together: thousands of lines that each stay under their own limit still add up.
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(10);

    private readonly string _text;
    private readonly Regex? _regex;
    private readonly TimeSpan _searchTimeout;
    private readonly Stopwatch _matching = new();

    private LinePattern(string text, Regex? regex, string note, TimeSpan searchTimeout)
    {
        _searchTimeout = searchTimeout;
        _text = text;
        _regex = regex;
        Note = note;
    }

    /// <summary>What the caller has to know about how the pattern was read; empty when it was read as written.</summary>
    public string Note { get; }

    /// <summary>Whether matching has used up the time one search may take.</summary>
    public bool IsOutOfTime => _matching.Elapsed >= _searchTimeout;

    public static LinePattern Create(string pattern, bool literal, TimeSpan? searchTimeout = null)
    {
        var limit = searchTimeout ?? SearchTimeout;

        // Without a metacharacter the plain search finds the same lines.
        if (literal || Regex.Escape(pattern) == pattern)
        {
            return new LinePattern(pattern, null, string.Empty, limit);
        }

        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        try
        {
            Regex regex;
            try
            {
                // Its time grows with the line, whatever the pattern is.
                regex = new Regex(pattern, Options | RegexOptions.NonBacktracking, LineTimeout);
            }
            catch (NotSupportedException)
            {
                // Lookarounds, backreferences and the like need the backtracking engine; the time limit is what bounds it.
                regex = new Regex(pattern, Options, LineTimeout);
            }

            var note = EscapedBar().IsMatch(pattern)
                ? "\nNote: \\| is the character | itself in this syntax. Write a|b to search for either."
                : string.Empty;
            return new LinePattern(pattern, regex, note, limit);
        }
        catch (ArgumentException ex)
        {
            return new LinePattern(pattern, null,
                $"\nNote: the pattern is not a valid regular expression, so it was searched for as plain text ({ex.Message})", limit);
        }
    }

    /// <summary>Whether the line matches; <see langword="null"/> when that took too long to find out.</summary>
    public bool? IsMatch(string line)
    {
        if (line.Contains(_text, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_regex is null)
        {
            return false;
        }

        if (IsOutOfTime)
        {
            return null;
        }

        _matching.Start();
        try
        {
            return _regex.IsMatch(line);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        finally
        {
            _matching.Stop();
        }
    }

    // A backslash before the bar that is not itself escaped.
    [GeneratedRegex(@"(?<!\\)(?:\\\\)*\\\|")]
    private static partial Regex EscapedBar();
}
