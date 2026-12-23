using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace IronHive.Agent.Permissions;

/// <summary>
/// Default implementation of IPermissionEvaluator using glob pattern matching.
/// </summary>
public class PermissionEvaluator : IPermissionEvaluator
{
    private readonly PermissionConfig _config;
    private readonly ConcurrentDictionary<(string Pattern, bool ForPaths, bool IgnoreCase), Regex> _patternCache = new();

    // The configuration whose working directory every set of rules judges paths against, and the sets that restrict this one.
    private readonly PermissionConfig _place;
    private readonly PermissionEvaluator[] _restrictions = [];

    /// <summary>
    /// Creates the evaluator over <paramref name="config"/> (<see cref="PermissionConfig.CreateDefault"/> when none is given)
    /// and the configuration it is <see cref="PermissionConfig.RestrictedBy"/>, as that is set now.
    /// </summary>
    public PermissionEvaluator(PermissionConfig? config = null)
    {
        _config = config ?? PermissionConfig.CreateDefault();
        _place = _config;
        Layers = [this];
        if (_config.RestrictedBy is null)
        {
            return;
        }

        var sets = new List<PermissionConfig>();
        for (var set = _config; set is not null; set = set.RestrictedBy)
        {
            if (sets.Contains(set))
            {
                throw new ArgumentException("The configuration is restricted by itself", nameof(config));
            }

            sets.Add(set);
        }

        PermissionEvaluator[] layers = [.. sets.Select(set => new PermissionEvaluator(set, _place))];
        Layers = layers;
        _restrictions = layers[1..];
    }

    // One set of rules on its own.
    private PermissionEvaluator(PermissionConfig config, PermissionConfig place)
    {
        _config = config;
        _place = place;
        Layers = [this];
    }

    /// <inheritdoc />
    public IReadOnlyList<IPermissionEvaluator> Layers { get; }

    // A restriction can only take away: its verdict counts where it is the stricter one. Between two verdicts of one
    // strictness, the one a rule speaks in says more.
    private PermissionResult Restricted(PermissionResult verdict, Func<PermissionEvaluator, PermissionResult> judge)
    {
        foreach (var restriction in _restrictions)
        {
            var other = judge(restriction);
            var order = Strictness(other.Action).CompareTo(Strictness(verdict.Action));
            if (order > 0 || (order == 0 && verdict.MatchedRule is null && other.MatchedRule is not null))
            {
                verdict = other;
            }
        }

        return verdict;
    }

    /// <inheritdoc />
    public PermissionResult EvaluateRead(string filePath) =>
        Restricted(EvaluatePathRules(_config.Read, filePath), set => set.EvaluateRead(filePath));

    /// <inheritdoc />
    public PermissionResult EvaluateEdit(string filePath) =>
        Restricted(EvaluatePathRules(_config.Edit, filePath), set => set.EvaluateEdit(filePath));

    /// <inheritdoc />
    public PermissionResult EvaluateDelete(string filePath) =>
        Restricted(DeleteByOwnRules(filePath), set => set.EvaluateDelete(filePath));

    private PermissionResult DeleteByOwnRules(string filePath)
    {
        var edit = EvaluatePathRules(_config.Edit, filePath);
        if (edit.Action == PermissionAction.Allow && _config.AskBeforeDelete)
        {
            // The edit rules allow it; deleting still asks. The allowing rule stays as the match, so a caller can tell
            // this confirmation from a rule that asks on its own.
            return new PermissionResult
            {
                Action = PermissionAction.Ask,
                MatchedRule = edit.MatchedRule ?? new PermissionRule { Pattern = "*", Action = PermissionAction.Allow },
                OutsideWorkingDirectory = edit.OutsideWorkingDirectory,
                Reason = "File deletion (AskBeforeDelete)"
            };
        }

        return edit;
    }

    /// <inheritdoc />
    public PermissionResult EvaluateBash(string command) =>
        Restricted(BashByOwnRules(command), set => set.EvaluateBash(command));

    private PermissionResult BashByOwnRules(string command)
    {
        // First check for always-deny patterns (dangerous commands)
        if (ShellCommandRisk.IsAlwaysDenied(command))
        {
            return PermissionResult.Deny("Potentially dangerous command");
        }

        var line = command.Trim();
        var verdict = StricterStep(line, EvaluateRules(_config.Bash, line));
        if (verdict.Action != PermissionAction.Allow || verdict.MatchedRule is not { } rule
            || CoversWhatAShellMakesOfIt(rule.Pattern) || !CanRunMoreThanItsCommand(line))
        {
            return verdict;
        }

        // A rule that is this very line is the way to keep allowing it, also where a broader rule of the same priority
        // matched first. One below the deciding priority does not change the question.
        var asWritten = _config.Bash.FirstOrDefault(other => other.Action == PermissionAction.Allow
            && other.Priority == rule.Priority && CoversWhatAShellMakesOfIt(other.Pattern) && MatchesPattern(line, other.Pattern));
        if (asWritten is not null)
        {
            return new PermissionResult { Action = PermissionAction.Allow, MatchedRule = asWritten, Reason = asWritten.Reason };
        }

        // The rule allowed one command; this line can run more than that. It stays as the match, as for AskBeforeDelete.
        return new PermissionResult
        {
            Action = PermissionAction.Ask,
            MatchedRule = rule,
            Reason = $"The command line can run more than one command or redirect it, which the rule '{rule.Pattern}' does not cover"
        };
    }

    // A rule speaks about a command, and one line can run several: "git status && git tag v2", "sh -c 'git tag v2'". A deny
    // or ask rule that matches any of them decides the line when it is stricter than what the line as a whole got - so a deny
    // of "git tag*" refuses every step that is git tag, wherever it stands. Only matched rules count: a step no rule names
    // does not fall to the default action here (a chained line under a narrower allow already asks, below), and a step's rule
    // of lower priority than the rule that judged the whole line does not override it - the order the rules keep for a single
    // command - so an allow of the exact line at a higher priority still lets it run.
    private PermissionResult StricterStep(string line, PermissionResult verdict)
    {
        if (verdict.Action == PermissionAction.Deny)
        {
            return verdict;
        }

        // Compared with the rule that judged the whole line, not with the step that won so far: an ask of high priority on one
        // step must not lift the bar a deny on another step has to clear.
        // And only a rule that describes the whole line - the exact line, or one made only of '*' - sets that bar: a prefix
        // pattern matching a chained line ("npm publish*" on "npm publish && git tag v2") speaks about its first command only.
        var linePriority = verdict.MatchedRule is { } lineRule && CoversWhatAShellMakesOfIt(lineRule.Pattern)
            ? lineRule.Priority
            : int.MinValue;
        foreach (var step in ShellSteps.Of(line))
        {
            var stepVerdict = EvaluateRules(_config.Bash, step);
            if (stepVerdict.MatchedRule is not { } stepRule || Strictness(stepVerdict.Action) <= Strictness(verdict.Action)
                || stepRule.Priority < linePriority)
            {
                continue;
            }

            verdict = new PermissionResult
            {
                Action = stepVerdict.Action,
                MatchedRule = stepRule,
                Reason = stepVerdict.Reason ?? $"A command in the line matches the rule '{stepRule.Pattern}': {Shorten(step)}",
            };
            if (verdict.Action == PermissionAction.Deny)
            {
                break;
            }
        }

        return verdict;
    }

    private static string Shorten(string step) => step.Length <= 80 ? step : string.Concat(step.AsSpan(0, 77), "...");

    // The two rules taken at their word: one that is the exact line, and one that allows every command.
    private static bool CoversWhatAShellMakesOfIt(string pattern) =>
        !pattern.AsSpan().ContainsAny('*', '?') || pattern.AsSpan().IndexOfAnyExcept('*') < 0;

    // What lets one line do more than the command it starts with, in cmd.exe or in bash: a separator or a pipe, a
    // redirection, a command substitution - and bash's "${" and "$[", through which a value the line builds is evaluated
    // again and can run a command with none of the others in sight. The line is not parsed - the two shells quote
    // differently, and a quoting rule only one of them follows would let a command through - so a quoted operator counts.
    private static bool CanRunMoreThanItsCommand(string line) =>
        line.AsSpan().ContainsAny(ShellControlCharacters)
        || line.Contains("$(", StringComparison.Ordinal)
        || line.Contains("${", StringComparison.Ordinal)
        || line.Contains("$[", StringComparison.Ordinal);

    private static readonly System.Buffers.SearchValues<char> ShellControlCharacters =
        System.Buffers.SearchValues.Create(";&|<>`\r\n");

    /// <inheritdoc />
    public PermissionResult EvaluateExternalDirectory(string directoryPath) =>
        Restricted(ExternalByOwnRules(directoryPath), set => set.EvaluateExternalDirectory(directoryPath));

    private PermissionResult ExternalByOwnRules(string directoryPath)
    {
        var resolved = ResolvePath(directoryPath);
        var verdict = AlongItsLinks(
            resolved,
            EvaluateExternalRules(resolved),
            EvaluateExternalRules);
        return resolved.KeptAsWritten ? HeldAsAnUnresolvedName(verdict) : verdict;
    }

    // A path rule judges the path the tool will open. The file tools resolve their argument with
    // Path.GetFullPath against the working directory, so the policy resolves it the same way first:
    // inside the working directory it becomes the relative path the Read/Edit patterns describe;
    // outside, Read/Edit do not apply at all and the ExternalDirectory rules decide.
    private PermissionResult EvaluatePathRules(List<PermissionRule> rules, string path)
    {
        // Only no text at all is "no path". Blanks are a name as far as the tool is concerned - on Windows they resolve to the
        // folder they are written in - so they are resolved and judged like any other path.
        if (string.IsNullOrEmpty(path))
        {
            return EvaluateRules(rules, string.Empty, forPaths: true);
        }

        var resolved = ResolvePath(path);
        var verdict = AlongItsLinks(
            resolved,
            JudgeResolvedPath(rules, resolved),
            led => JudgeResolvedPath(rules, led));
        return resolved.KeptAsWritten ? HeldAsAnUnresolvedName(verdict) : verdict;
    }

    // A link anywhere in a path takes the tool somewhere else, so the place the path leads to answers to the rules as well
    // as the path as written, and the stricter verdict wins: a refusal that names either one holds. The working directory
    // is followed the same way, so one that is itself reached through a link still holds its own files.
    private PermissionResult AlongItsLinks(
        ResolvedPath written, PermissionResult asWritten, Func<ResolvedPath, PermissionResult> judge)
    {
        if (written.Full is null)
        {
            return asWritten;
        }

        var root = LinkedPath.Follow(written.Root, written.Root);
        var full = LinkedPath.Follow(written.Full, written.Root);
        if (root is null || full is null)
        {
            return HeldAsAnUnfollowedLink(asWritten);
        }

        if (string.Equals(root, written.Root, StringComparison.Ordinal)
            && string.Equals(full, written.Full, StringComparison.Ordinal))
        {
            return asWritten;
        }

        var led = Place(Path.TrimEndingDirectorySeparator(root), full, written.KeptAsWritten);
        var verdict = judge(led);
        var leaves = led.IsExternal && !written.IsExternal;
        var moved = led.IsExternal != written.IsExternal
            || !string.Equals(led.RelativePath, written.RelativePath, StringComparison.Ordinal);

        // Outside the working directory one folder can have many names. Where no rule speaks about the one written, the rule
        // about the place itself decides - unless the last name is the link: deleting or moving it changes the folder it is in,
        // which that rule does not speak about.
        if (written.IsExternal && led.IsExternal && asWritten.MatchedRule is null && verdict.MatchedRule is not null
            && !EndsInALink(written.Full, written.Root, full))
        {
            return verdict;
        }

        // Between two verdicts of one strictness: the one that says the path leaves the working directory, then the one a
        // rule speaks in, then the one about the file that is really opened.
        var order = Strictness(verdict.Action).CompareTo(Strictness(asWritten.Action));
        if (order < 0 || (order == 0 && !leaves && verdict.MatchedRule is null && asWritten.MatchedRule is not null))
        {
            return asWritten;
        }

        if (!moved || verdict.Action == PermissionAction.Allow)
        {
            return verdict;
        }

        var through = $"The path goes through a link to '{led.AbsolutePath}'"
            + (leaves ? ", outside the working directory" : string.Empty);
        var reasons = new[] { through, asWritten.MatchedRule is null ? null : asWritten.Reason, verdict.MatchedRule is null ? null : verdict.Reason };
        return verdict with { Reason = string.Join("; ", reasons.Where(reason => !string.IsNullOrEmpty(reason)).Distinct()) };
    }

    private static bool EndsInALink(string path, string within, string followed)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        return Path.GetDirectoryName(trimmed) is not { } folder
            || LinkedPath.Follow(folder, within) is not { } realFolder
            || !string.Equals(
                Path.Combine(realFolder, Path.GetFileName(trimmed)),
                Path.TrimEndingDirectorySeparator(followed),
                StringComparison.Ordinal);
    }

    // An external-directory rule names a folder by its absolute path, which may itself go through a link (macOS keeps /tmp
    // and /var that way): the rule speaks about the folder it names by that name and by the one it really has. Null when
    // the two are the same.
    private static string? WhereThePatternLeads(PermissionRule rule)
    {
        var wildcard = rule.Pattern.AsSpan().IndexOfAny('*', '?');
        var end = wildcard < 0 ? rule.Pattern.Length : rule.Pattern.LastIndexOf('/', wildcard);
        if (end <= 0)
        {
            return null;
        }

        var named = rule.Pattern[..end];
        if (!Path.IsPathFullyQualified(named) || named.Contains(' '))
        {
            return null;
        }

        var full = Path.GetFullPath(named);
        if (LinkedPath.Follow(full) is not { } real || string.Equals(real, full, StringComparison.Ordinal))
        {
            return null;
        }

        // A '*' or '?' in a real name would be read as a wildcard, and allow the folders next to it.
        return rule.Action == PermissionAction.Allow && real.AsSpan().ContainsAny('*', '?')
            ? null
            : InRuleSpelling(real).TrimEnd('/') + rule.Pattern[end..];
    }

    // Where such a path leads is not known, so it counts as outside: a verdict "no rule speaks about this folder" would
    // let the directory tools through.
    private PermissionResult HeldAsAnUnfollowedLink(PermissionResult verdict)
    {
        var unfollowed = _config.DefaultAction == PermissionAction.Allow ? PermissionAction.Ask : _config.DefaultAction;
        return Strictness(unfollowed) <= Strictness(verdict.Action)
            ? verdict with { OutsideWorkingDirectory = true }
            : new PermissionResult
            {
                Action = unfollowed,
                OutsideWorkingDirectory = true,
                Reason = "The links in this path cannot be followed, so the rules cannot allow it"
            };
    }

    private PermissionResult EvaluateExternalRules(ResolvedPath resolved) =>
        EvaluateRules(_config.ExternalDirectory, resolved.AbsolutePath, forPaths: true, WhereThePatternLeads);

    private PermissionResult JudgeResolvedPath(List<PermissionRule> rules, ResolvedPath resolved)
    {
        if (!resolved.IsExternal)
        {
            return EvaluateRules(rules, resolved.RelativePath, forPaths: true);
        }

        var external = EvaluateExternalRules(resolved);
        if (external.MatchedRule is not null)
        {
            return external with { OutsideWorkingDirectory = true };
        }

        // A name that cannot be turned into a drive path may be another name of a file a rule speaks about, so a default
        // of Allow does not stretch to it.
        var unmapped = _config.DefaultAction == PermissionAction.Allow && IsUnmappedName(resolved.AbsolutePath);
        return new PermissionResult
        {
            Action = unmapped ? PermissionAction.Ask : _config.DefaultAction,
            OutsideWorkingDirectory = true,
            Reason = unmapped
                ? "A network or device name of a path cannot be matched against the rules for local files"
                : "Path is outside the working directory and no external-directory rule covers it"
        };
    }

    // A name Windows keeps as written is another file than the one its ordinary spelling opens. The rules for that spelling
    // still bind it - a deny keeps holding - and it gets no more than a name the rules cannot speak about.
    private PermissionResult HeldAsAnUnresolvedName(PermissionResult verdict)
    {
        var unresolved = _config.DefaultAction == PermissionAction.Allow ? PermissionAction.Ask : _config.DefaultAction;
        return Strictness(unresolved) <= Strictness(verdict.Action)
            ? verdict with { NameKeptAsWritten = true }
            : new PermissionResult
            {
                Action = unresolved,
                OutsideWorkingDirectory = verdict.OutsideWorkingDirectory,
                NameKeptAsWritten = true,
                Reason = "Windows keeps this name as written, so the rules for its ordinary spelling cannot allow it"
            };
    }

    // Full and Root are the path and the working directory in the system's own spelling, for following their links;
    // RelativePath and AbsolutePath are in the spelling the rules are written in.
    private readonly record struct ResolvedPath(
        string RelativePath, string AbsolutePath, bool IsExternal, bool KeptAsWritten, string Root, string? Full);

    // A share, a volume or another device, as opposed to a drive path; the path is given with '/' separators.
    private static bool IsUnmappedName(string absolutePath) =>
        OperatingSystem.IsWindows()
        && (absolutePath.StartsWith("//", StringComparison.Ordinal) || absolutePath.StartsWith("/??/", StringComparison.Ordinal));

    private ResolvedPath ResolvePath(string path)
    {
        var root = Path.TrimEndingDirectorySeparator(
            AsOpened(_place.WorkingDirectory ?? Directory.GetCurrentDirectory()));

        string full;
        bool keptAsWritten;
        try
        {
            full = AsOpened(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
            // The file tools join a relative path to the working directory as it is given, a device prefix included. "." is
            // how a directory tool's missing path is put to the rules, and the tool then uses the working directory itself.
            keptAsWritten = path != "." && IsKeptAsWritten(Path.IsPathRooted(path)
                ? path
                : Path.Combine(_place.WorkingDirectory ?? Directory.GetCurrentDirectory(), path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A path the runtime cannot resolve is not a path inside the working directory.
            var text = NormalizePath(path);
            return new ResolvedPath(text, text, IsExternal: true, KeptAsWritten: false, root, Full: null);
        }

        return Place(root, full, keptAsWritten);
    }

    private static ResolvedPath Place(string root, string full, bool keptAsWritten)
    {
        var relative = Path.GetRelativePath(root, full);
        var isExternal = relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative);

        return new ResolvedPath(InRuleSpelling(relative), InRuleSpelling(full), isExternal, keptAsWritten, root, full);
    }

    // Two spellings make Windows keep a name that ordinary normalization would change. Behind "\\?\" and "\??\" names are
    // taken as written, so "src." there is a folder of its own beside "src". And a stream suffix hides the end of a name:
    // "src.::$INDEX_ALLOCATION\x" writes into "src.", while the name left after the suffix is removed would be trimmed to
    // "src". True when the path has either. ("\\.\" paths are normalized by the first GetFullPath, as the tools do.)
    private static bool IsKeptAsWritten(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var full = Path.GetFullPath(path);
        var plain = WithoutDevicePrefix(full);
        if (!ReferenceEquals(plain, full) && IsChangedByNormalizing(plain))
        {
            return true;
        }

        var normalized = Path.GetFullPath(plain);
        var named = WithoutStreamNames(normalized);
        return !ReferenceEquals(named, normalized) && IsChangedByNormalizing(named);
    }

    // Whether ordinary normalization gives the path other names. Writing a short name out ("PROGRA~1") does not: it is
    // the same folder.
    private static bool IsChangedByNormalizing(string path)
    {
        var normalized = Path.GetFullPath(path);
        if (string.Equals(normalized, path, StringComparison.Ordinal))
        {
            return false;
        }

        var given = path.Split('\\');
        var read = normalized.Split('\\');
        return given.Length != read.Length
            || given.Zip(read).Any(name => name.First != name.Second && !IsShortName(name.First));
    }

    private static bool IsShortName(string name) => name.Contains('~', StringComparison.Ordinal) && name[^1] is not ('.' or ' ');

    // Path rules separate names with '/'. Only Windows opens a backslash as a separator; elsewhere it is a character of a
    // name, so "sub\x" is one file next to the folder "sub" and a rule about that folder does not speak about it.
    private static string InRuleSpelling(string path) => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    // The file a name opens, in one spelling. On Windows one file has many: normalization comes first, because
    // "\\.\.\C:\x" and "\\.\Z:\..\C:\x" only show their drive once normalized; then the device prefix goes, and what it
    // kept from being normalized is normalized; then NTFS stream names ("dir::$INDEX_ALLOCATION\x" opens dir\x).
    private static string AsOpened(string path)
    {
        var full = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows())
        {
            return full;
        }

        var plain = Path.GetFullPath(WithoutDevicePrefix(full));
        var named = WithoutStreamNames(plain);
        return ReferenceEquals(named, plain) ? plain : Path.GetFullPath(named);
    }

    // "\\?\C:\x", "\\.\C:\x" and "\??\C:\x" open the same file as "C:\x" ("\\?\UNC\server\share" as "\\server\share").
    // Judged as written they are on another root, so no Read or Edit rule would speak about a file inside the working
    // directory.
    private static string WithoutDevicePrefix(string path)
    {
        if (path.Length < 4)
        {
            return path;
        }

        var spelled = path.Replace('/', '\\');
        if (!spelled.StartsWith(@"\\?\", StringComparison.Ordinal) && !spelled.StartsWith(@"\\.\", StringComparison.Ordinal)
            && !spelled.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return path;
        }

        var rest = spelled[4..];
        if (rest.Length >= 3 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && rest[2] == '\\')
        {
            return rest;
        }

        // Any other device (a volume, a pipe) has no drive spelling and stays what it is: outside the working directory
        return rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + rest[4..] : path;
    }

    // In the names below the root a ':' starts a stream name. The file or folder it belongs to is what the rules speak
    // about.
    private static string WithoutStreamNames(string path)
    {
        var root = Path.GetPathRoot(path) ?? string.Empty;
        if (path.AsSpan(root.Length).IndexOf(':') < 0)
        {
            return path;
        }

        var names = path[root.Length..].Split('\\')
            .Select(name => name.IndexOf(':', StringComparison.Ordinal) is var colon and >= 0 ? name[..colon] : name);
        return root + string.Join('\\', names);
    }

    /// <inheritdoc />
    public PermissionResult EvaluateMcpTool(string toolName) =>
        Restricted(EvaluateRules(_config.McpTools, toolName), set => set.EvaluateMcpTool(toolName));

    /// <inheritdoc />
    public PermissionResult EvaluateTool(string toolName) =>
        Restricted(ToolByOwnRules(toolName), set => set.EvaluateTool(toolName));

    private PermissionResult ToolByOwnRules(string toolName)
    {
        var result = EvaluateRules(_config.Tools, toolName);

        // A permission file writes its own Tools rules and cannot know the built-in tools that touch no path and only return
        // or carry text (propose_for_approval, advisor, retrieve_tool_result): with no rule about them the default action
        // decided, and an Ask default made the approval-proposal tool wait for its own approval. So such a tool that no rule
        // speaks about is allowed when the default would only ask - a rule (allow, ask or deny) wins, and so does a default of
        // Deny, as for a trusted read-only MCP tool. The tools that look at files are not lifted: their path rules decide.
        if (result.MatchedRule is null
            && result.Action == PermissionAction.Ask
            && BuiltInToolNames.PathFreeReadOnlyPatterns.Concat(BuiltInToolNames.AllowedNotReadOnly).Any(pattern => MatchesPattern(toolName, pattern)))
        {
            return new PermissionResult
            {
                Action = PermissionAction.Allow,
                Reason = "Built-in tool that needs no approval"
            };
        }

        return result;
    }

    /// <inheritdoc />
    public bool IsReadOnlyTool(string toolName) =>
        !string.IsNullOrWhiteSpace(toolName)
        && (BuiltInToolNames.ReadOnlyPatterns.Any(pattern => MatchesPattern(toolName, pattern))
            || _config.ReadOnlyTools.Any(pattern => MatchesPattern(toolName, pattern)));

    /// <inheritdoc />
    public PermissionResult Evaluate(string permissionType, string target)
    {
        return permissionType.ToLowerInvariant() switch
        {
            "read" => EvaluateRead(target),
            "edit" or "write" => EvaluateEdit(target),
            "bash" or "shell" => EvaluateBash(target),
            "external_directory" or "directory" => EvaluateExternalDirectory(target),
            "mcp" or "mcp_tool" => EvaluateMcpTool(target),
            "tool" or "function" => EvaluateTool(target),
            _ => Restricted(
                new PermissionResult { Action = _config.DefaultAction, Reason = "Unknown permission type" },
                set => set.Evaluate(permissionType, target))
        };
    }

    /// <inheritdoc />
    public bool DeniesEvery(string permissionType) =>
        OwnRulesDenyEvery(permissionType) || _restrictions.Any(set => set.DeniesEvery(permissionType));

    private bool OwnRulesDenyEvery(string permissionType) => permissionType.ToLowerInvariant() switch
    {
        "read" => DeniesEveryPath(_config.Read),
        "edit" or "write" => DeniesEveryPath(_config.Edit),
        "bash" or "shell" => DeniesEveryTarget(_config.Bash, pattern => pattern.AsSpan().IndexOfAnyExcept('*') < 0),
        _ => false,
    };

    // A path outside the working directory answers to the external-directory rules instead.
    private bool DeniesEveryPath(List<PermissionRule> rules) =>
        DeniesEveryTarget(rules, IsEveryPath) && DeniesEveryTarget(_config.ExternalDirectory, IsEveryPath);

    private static bool IsEveryPath(string pattern) => pattern is "**" or "**/*" or "**/**";

    // Settled by a deny of everything that no other rule outranks (at equal priority the deny goes first), or by a default of
    // Deny where no rule allows or asks. Anything else may let some target through, and is not looked into further.
    private bool DeniesEveryTarget(List<PermissionRule> rules, Func<string, bool> isEverything)
    {
        var denied = rules.Where(r => r.Action == PermissionAction.Deny && isEverything(r.Pattern)).Select(r => (int?)r.Priority).Max();
        return denied is { } priority
            ? rules.All(r => r.Action == PermissionAction.Deny || r.Priority <= priority)
            : _config.DefaultAction == PermissionAction.Deny && rules.All(r => r.Action == PermissionAction.Deny);
    }

    private PermissionResult EvaluateRules(
        List<PermissionRule> rules, string target, bool forPaths = false,
        Func<PermissionRule, string?>? otherPatternOf = null)
    {
        // Handle empty/null targets. A name made of blanks is still a name the rules can match.
        if (string.IsNullOrEmpty(target))
        {
            return new PermissionResult
            {
                Action = _config.DefaultAction,
                Reason = "Empty or null target, using default"
            };
        }

        if (rules.Count == 0)
        {
            return new PermissionResult
            {
                Action = _config.DefaultAction,
                Reason = "No rules configured, using default"
            };
        }

        // Find all matching rules, highest priority first. Among rules of one priority the stricter action goes first - the
        // built-in rules are listed before the ones a host adds, so list order must not let an allow override an added deny.
        // Rules that agree keep their list order.
        var matchingRules = rules
            .Where(r => MatchesPattern(target, r.Pattern, forPaths, IgnoresCase(r, forPaths))
                || (otherPatternOf?.Invoke(r) is { } other && MatchesPattern(target, other, forPaths, IgnoresCase(r, forPaths))))
            .OrderByDescending(r => r.Priority)
            .ThenByDescending(r => Strictness(r.Action))
            .ToList();

        if (matchingRules.Count == 0)
        {
            return new PermissionResult
            {
                Action = _config.DefaultAction,
                Reason = "No matching rule found, using default"
            };
        }

        // Use the highest priority matching rule
        var rule = matchingRules[0];
        return new PermissionResult
        {
            Action = rule.Action,
            MatchedRule = rule,
            Reason = rule.Reason
        };
    }

    private static int Strictness(PermissionAction action) => action switch
    {
        PermissionAction.Deny => 2,
        PermissionAction.Ask => 1,
        _ => 0,
    };

    private bool MatchesPattern(string input, string pattern, bool forPaths = false, bool ignoreCase = true)
    {
        var regex = GetOrCreatePatternRegex(pattern, forPaths, ignoreCase);
        return regex.IsMatch(input);
    }

    // Windows and macOS open "SRC" and "src" as one name; elsewhere they are two, and an allow for one is not an allow for
    // the other. A rule that asks or refuses ignores case everywhere, which can only be the stricter reading.
    private static bool IgnoresCase(PermissionRule rule, bool forPaths) =>
        !forPaths || rule.Action != PermissionAction.Allow || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    private Regex GetOrCreatePatternRegex(string pattern, bool forPaths, bool ignoreCase)
    {
        // The evaluator is asked from the tools' own bodies now (a read filter), possibly from several calls at once.
        // "." crosses line breaks, so a rule still speaks about a command of several lines or a name that holds one.
        return _patternCache.GetOrAdd((pattern, forPaths, ignoreCase), static key => new Regex(
            GlobToRegex(key.Pattern, key.ForPaths),
            (key.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.Compiled | RegexOptions.Singleline));
    }

    /// <summary>
    /// Converts a glob pattern to a regex pattern.
    /// Supports: *, **, ?
    /// </summary>
    /// <param name="pattern">The glob.</param>
    /// <param name="forPaths">
    /// In a path pattern "*" and "?" stay inside one name and "**/" stands for whole folders. A command line and a tool name
    /// are not paths: there every wildcard is any text, so a deny keeps reaching across "/" and "\".
    /// </param>
    private static string GlobToRegex(string pattern, bool forPaths)
    {
        var result = new System.Text.StringBuilder("^");

        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            switch (c)
            {
                case '*':
                    // Check for **
                    if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                    {
                        i++; // Skip next *

                        if (i + 1 < pattern.Length && (pattern[i + 1] == '/' || pattern[i + 1] == '\\'))
                        {
                            i++;
                            // In a path, "**/" before a name is any number of whole folders, none included: what follows
                            // starts a name. A pattern that ends in "**/" covers everything under what precedes it.
                            result.Append(forPaths && i + 1 < pattern.Length ? "(?:.*/)?" : ".*");
                        }
                        else
                        {
                            // ** matches anything including path separators
                            result.Append(".*");
                        }
                    }
                    else
                    {
                        // in a path, * matches anything except the separator (a path arrives with its separators as '/')
                        result.Append(forPaths ? "[^/]*" : ".*");
                    }
                    break;

                case '?':
                    // in a path, ? matches any single character except a separator
                    result.Append(forPaths ? "[^/]" : ".");
                    break;

                case '\\' when forPaths:
                    // Path patterns separate names with '/'. A lone '\' matches no path, on any system: it must not turn a
                    // rule about "sub\**" into one about names that merely look as if they were in "sub".
                    result.Append("(?!)");
                    break;

                case '.':
                case '+':
                case '^':
                case '$':
                case '(':
                case ')':
                case '[':
                case ']':
                case '{':
                case '}':
                case '|':
                case '\\':
                    // Escape regex special characters
                    result.Append('\\');
                    result.Append(c);
                    break;

                default:
                    result.Append(c);
                    break;
            }
        }

        // \z, not $: $ also matches before a final line break.
        result.Append(@"\z");
        return result.ToString();
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return InRuleSpelling(path).TrimStart('/');
    }
}
