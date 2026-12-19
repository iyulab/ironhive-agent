using System.Text.RegularExpressions;

namespace IronHive.Agent.Permissions;

/// <summary>
/// The commands one shell line can run, for the rules to judge one by one: the pieces between control operators, inside a
/// subshell or a substitution, and inside a literal <c>sh -c "..."</c> (and its cmd.exe / PowerShell forms).
/// </summary>
/// <remarks>
/// The line is not parsed - cmd.exe and bash quote differently, and a quoting rule only one of them follows would hide a
/// command from the other. So a quoted operator splits too: a piece may be a fragment of an argument. That can only make a
/// rule match more pieces, which a refusal or a question may use and an allow never does (the caller takes a piece's verdict
/// only when it is stricter than the line's).
/// </remarks>
internal static partial class ShellSteps
{
    private const int MaxDepth = 4;

    /// <summary>The pieces of <paramref name="line"/> other than the line itself, trimmed, each once.</summary>
    public static IReadOnlyList<string> Of(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var steps = new List<string>();
        Collect(line, depth: 0, steps);
        var whole = line.Trim();
        return [.. steps.Where(s => s.Length > 0 && !string.Equals(s, whole, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal)];
    }

    private static void Collect(string text, int depth, List<string> steps)
    {
        foreach (var raw in Separators().Split(text))
        {
            var piece = raw.Trim();
            if (piece.Length == 0)
            {
                continue;
            }

            // The piece as written, so a rule about a prefix (sudo *, env *) still meets it, and the command behind every
            // prefix it carries, one prefix at a time.
            steps.Add(piece);
            var command = piece;
            for (var stripped = Lead().Match(command); stripped.Success; stripped = Lead().Match(command))
            {
                command = command[stripped.Length..].TrimStart();
                if (command.Length == 0)
                {
                    break;
                }

                steps.Add(command);
            }

            // A program that runs its arguments takes options of its own, some with a value (sudo -u root, timeout -s KILL 5):
            // rather than knowing each one, every tail that starts at a word is a step - a refusal or a question may meet it,
            // an allow never does.
            if (Runner().IsMatch(piece))
            {
                for (var space = piece.IndexOf(' ', StringComparison.Ordinal); space >= 0; space = piece.IndexOf(' ', space + 1))
                {
                    var tail = piece[(space + 1)..].TrimStart();
                    if (tail.Length > 0)
                    {
                        steps.Add(tail);
                    }
                }
            }

            if (depth >= MaxDepth || command.Length == 0)
            {
                continue;
            }

            // A command handed over as one string: eval "git tag v2", or a shell started to run it.
            var inner = Wrapped().Match(command) is { Success: true } wrapped ? Unquote(wrapped.Groups["body"].Value.Trim())
                : command[0] is '"' or '\'' ? Unquote(command)
                : null;
            if (!string.IsNullOrEmpty(inner) && !string.Equals(inner, command, StringComparison.Ordinal))
            {
                steps.Add(inner);
                Collect(inner, depth + 1, steps);
            }
        }
    }

    private static string Unquote(string text)
    {
        if (text.Length > 0 && text[0] is '"' or '\'')
        {
            var quote = text[0];
            text = text.Length > 1 && text[^1] == quote ? text[1..^1] : text[1..];
        }

        return text.Trim();
    }

    // Control operators of bash and cmd.exe, line breaks, and the openings and closings of subshells, groups and
    // substitutions.
    [GeneratedRegex(@"&&|\|\||;|\||&|\r\n|\r|\n|\$\(|\(|\)|`|\{|\}")]
    private static partial Regex Separators();

    // What a command can carry in front of it and still run that command: compound-statement keywords, negation, the
    // programs that run their arguments as a command (with their own options and a count or duration), and variable
    // assignments, quoted values included (FOO="a b" git tag v2). One prefix per match; the caller strips them in turn.
    [GeneratedRegex(
        @"^(?:(?:if|while|until|then|do|else|elif|!|time|exec|command|builtin|nohup|eval|call|sudo|doas|xargs|nice|ionice|timeout|stdbuf|setsid|env|start|watch|caffeinate)(?=\s)(?:\s+--?[A-Za-z][\w-]*(?:=\S*)?)*(?:\s+(?:[A-Za-z_]\w*=(?:""[^""]*""|'[^']*'|\S*)|\d+(?:\.\d+)?[smhd]?))*|[A-Za-z_][A-Za-z0-9_]*=(?:""[^""]*""|'[^']*'|\S*))\s+",
        RegexOptions.IgnoreCase)]
    private static partial Regex Lead();

    // The programs among those prefixes that run the rest of their arguments as a command, after options of their own.
    [GeneratedRegex(
        @"^(?:(?:[A-Za-z_]\w*=\S*|!|if|while|until|then|do|else|elif|time)\s+)*(?:sudo|doas|xargs|nice|ionice|timeout|stdbuf|setsid|env|nohup|exec|command|watch|caffeinate|start|call)(?=\s)",
        RegexOptions.IgnoreCase)]
    private static partial Regex Runner();

    // A shell started to run one string: sh/bash/zsh/dash/ksh -c, cmd /c (or /k, after other switches), pwsh/powershell
    // -c / -Command - at any path, quoted or not.
    [GeneratedRegex(
        @"^(?:""[^""]*[/\\]|\S*[/\\])?(?:(?:sh|bash|zsh|dash|ksh)(?:\.exe)?""?\s+(?:-[A-Za-z]+\s+)*-[A-Za-z]*c[A-Za-z]*|cmd(?:\.exe)?""?\s+(?:/[A-Za-z](?::\S*)?\s+)*/[ck]|(?:pwsh|powershell)(?:\.exe)?""?\s+(?:-[A-Za-z]+\s+)*-(?:c|command))\s+(?<body>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Wrapped();
}
