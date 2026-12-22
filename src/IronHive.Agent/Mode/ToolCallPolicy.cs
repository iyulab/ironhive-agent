using IronHive.Agent.Permissions;

namespace IronHive.Agent.Mode;

/// <summary>
/// Judges one tool call before it runs: <c>Allow</c>, <c>Deny</c> or <c>Ask</c>. The one place the verdict comes from —
/// <see cref="ApprovalGateMiddleware"/> acts on it for every call of the tool invocation pipeline.
/// </summary>
/// <remarks>
/// The default is <see cref="ToolCallPolicy"/> over the container's <see cref="IPermissionEvaluator"/>. A host with its own
/// rules (a category table, a trust tier) registers its own implementation in its place; the gate's other duties —
/// enforcing Planning mode, asking the approver on <c>Ask</c>, refusing an <c>Ask</c> nobody can answer — stay the gate's.
/// </remarks>
public interface IToolCallPolicy
{
    /// <summary>Judges a call of <paramref name="toolName"/> with <paramref name="arguments"/>.</summary>
    /// <param name="toolName">The tool's function name.</param>
    /// <param name="arguments">The call's arguments; may be null.</param>
    /// <returns>The verdict, with its risk level, reason and approval prompt.</returns>
    RiskAssessment Evaluate(string toolName, IDictionary<string, object?>? arguments);

    /// <summary>
    /// Whether no call of <paramref name="toolName"/> can run, whatever its arguments. A host leaves such a tool out of what it
    /// offers the model; <see cref="Evaluate"/> still refuses the call. <c>true</c> only when that is certain - a policy that
    /// does not answer the question says <c>false</c>, and the tool is offered.
    /// </summary>
    /// <param name="toolName">The tool's function name.</param>
    bool RefusesEveryCall(string toolName) => false;
}

/// <summary>
/// Result of judging a tool call.
/// </summary>
public record RiskAssessment
{
    /// <summary>
    /// Whether the operation is considered risky.
    /// </summary>
    public bool IsRisky { get; init; }

    /// <summary>
    /// What the permission rules decided: <see cref="PermissionAction.Allow"/> runs the tool,
    /// <see cref="PermissionAction.Deny"/> refuses it, <see cref="PermissionAction.Ask"/> defers to a
    /// human. Explicit, so a gate never has to infer "deny" from a missing approval prompt.
    /// </summary>
    public PermissionAction Verdict { get; init; }

    /// <summary>
    /// True when the verdict is <see cref="PermissionAction.Ask"/>.
    /// </summary>
    public bool RequiresApproval => Verdict == PermissionAction.Ask;

    /// <summary>
    /// Risk level (Low, Medium, High, Critical).
    /// </summary>
    public RiskLevel Level { get; init; }

    /// <summary>
    /// Human-readable description of why this is risky.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Suggested user prompt for HITL approval.
    /// </summary>
    public string? ApprovalPrompt { get; init; }

    /// <summary>
    /// Creates a non-risky assessment.
    /// </summary>
    public static RiskAssessment Safe => new() { IsRisky = false, Level = RiskLevel.Low, Verdict = PermissionAction.Allow };

    /// <summary>
    /// Creates a risky assessment. The verdict defaults to <see cref="PermissionAction.Ask"/>; pass
    /// <see cref="PermissionAction.Deny"/> for an operation that must not run even with a human present.
    /// </summary>
    public static RiskAssessment Risky(RiskLevel level, string reason, string? approvalPrompt = null, PermissionAction verdict = PermissionAction.Ask) =>
        new() { IsRisky = true, Level = level, Reason = reason, ApprovalPrompt = approvalPrompt, Verdict = verdict };
}

/// <summary>
/// Risk levels for tool operations.
/// </summary>
public enum RiskLevel
{
    /// <summary>
    /// Low risk - safe operations.
    /// </summary>
    Low,

    /// <summary>
    /// Medium risk - may need review.
    /// </summary>
    Medium,

    /// <summary>
    /// High risk - requires explicit approval.
    /// </summary>
    High,

    /// <summary>
    /// Critical risk - destructive operations.
    /// </summary>
    Critical
}

/// <summary>
/// The default <see cref="IToolCallPolicy"/>: judges file, shell and MCP tools on their arguments and every other tool by
/// name, all through an <see cref="IPermissionEvaluator"/> (so through one <see cref="PermissionConfig"/>).
/// </summary>
/// <remarks>
/// File reads and writes answer to the <c>Read</c>/<c>Edit</c> path rules, deletes to <see cref="IPermissionEvaluator.EvaluateDelete"/>
/// (the <c>Edit</c> rules, asked about when <see cref="PermissionConfig.AskBeforeDelete"/>); an in-place edit and the source
/// of a move answer to the <c>Read</c> rules too. Shell commands go to
/// <see cref="IPermissionEvaluator.EvaluateBash"/>, MCP tools to <c>McpTools</c> (a name the <c>isMcpTool</c> predicate claims — wire
/// it to <see cref="Mcp.IMcpPluginManager.IsMcpTool"/>, since MCP tools keep their servers' names — or an <c>mcp__*</c> name), and any
/// other tool to <c>Tools</c>,
/// falling to <see cref="PermissionConfig.DefaultAction"/>.
/// </remarks>
public sealed class ToolCallPolicy : IToolCallPolicy
{
    private readonly IPermissionEvaluator _evaluator;
    private readonly Func<string, bool>? _isMcpTool;
    private Func<string, bool>? _isTrustedReadOnly;

    /// <summary>Creates the policy over <see cref="PermissionConfig.CreateDefault"/>.</summary>
    public ToolCallPolicy() : this(new PermissionEvaluator())
    {
    }

    /// <summary>Creates the policy over <paramref name="permissionConfig"/>.</summary>
    public ToolCallPolicy(PermissionConfig permissionConfig) : this(new PermissionEvaluator(permissionConfig))
    {
    }

    /// <summary>Creates the policy over <paramref name="evaluator"/>.</summary>
    public ToolCallPolicy(IPermissionEvaluator evaluator)
    {
        _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
    }

    /// <summary>
    /// Creates the policy over <paramref name="permissionConfig"/>; <paramref name="isMcpTool"/> says which tool names are MCP
    /// tools, judged by the <c>McpTools</c> rules (usually <see cref="Mcp.IMcpPluginManager.IsMcpTool"/>).
    /// </summary>
    public ToolCallPolicy(PermissionConfig permissionConfig, Func<string, bool> isMcpTool) : this(new PermissionEvaluator(permissionConfig), isMcpTool)
    {
    }

    /// <summary>
    /// Creates the policy over <paramref name="evaluator"/>; <paramref name="isMcpTool"/> says which tool names are MCP tools,
    /// judged by the <c>McpTools</c> rules (usually <see cref="Mcp.IMcpPluginManager.IsMcpTool"/>).
    /// </summary>
    public ToolCallPolicy(IPermissionEvaluator evaluator, Func<string, bool> isMcpTool) : this(evaluator)
    {
        _isMcpTool = isMcpTool ?? throw new ArgumentNullException(nameof(isMcpTool));
    }

    /// <summary>
    /// As the overload with <paramref name="isMcpTool"/>, and <paramref name="isTrustedReadOnly"/> says which MCP tools a trusted
    /// server declared read-only (usually <see cref="Mcp.IMcpPluginManager.IsTrustedReadOnly"/>): such a tool is allowed when no
    /// <c>McpTools</c> rule speaks about it and the default action would only ask. A rule - allow, ask or deny - wins, and so does
    /// a default action of <c>Deny</c>; a tool not declared read-only, or from a server not trusted for it, is judged as before.
    /// </summary>
    public ToolCallPolicy(IPermissionEvaluator evaluator, Func<string, bool> isMcpTool, Func<string, bool> isTrustedReadOnly)
        : this(evaluator, isMcpTool)
    {
        _isTrustedReadOnly = isTrustedReadOnly ?? throw new ArgumentNullException(nameof(isTrustedReadOnly));
    }

    // One set of rules of an evaluator that answers from several.
    private ToolCallPolicy(IPermissionEvaluator layer, ToolCallPolicy whole) : this(layer)
    {
        _isMcpTool = whole._isMcpTool;
        _isTrustedReadOnly = whole._isTrustedReadOnly;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Where the rules are restricted by a second set (<see cref="PermissionConfig.RestrictedBy"/>), each set judges the call
    /// from beginning to end and the strictest answer is given; when more than one asks, the question says every reason.
    /// </remarks>
    public RiskAssessment Evaluate(string toolName, IDictionary<string, object?>? arguments)
    {
        ArgumentNullException.ThrowIfNull(toolName);

        if (_evaluator.Layers is not { Count: > 1 } layers)
        {
            return EvaluateByOneSet(toolName, arguments);
        }

        RiskAssessment[] verdicts = [.. layers.Select(layer => new ToolCallPolicy(layer, this).EvaluateByOneSet(toolName, arguments))];
        return SayingEveryReason(verdicts.Aggregate(Stricter), verdicts);
    }

    private RiskAssessment EvaluateByOneSet(string toolName, IDictionary<string, object?>? arguments)
    {
        // A rule in the tools section that names a file tool or the shell and denies it ends the question: the path rules (or the
        // Bash rules) below only decide where a tool the host allows may go.
        if (BuiltInToolNames.HasOwnCategory(toolName) && DeniedByName(toolName) is { } denied)
        {
            return denied;
        }

        return BuiltInToolNames.Normalize(toolName) switch
        {
            "read_file" => AssessRead(arguments),
            "write_file" => AssessWrite(arguments),
            "edit_file" => AssessInPlaceEdit(arguments),
            "delete_file" => AssessDelete(arguments),
            "move_file" => AssessMove(arguments),
            "glob_files" or "grep_files" or "list_directory" => AssessDirectoryRead(toolName, arguments),
            "shell" or "execute_command" => AssessShell(arguments),
            _ when toolName.StartsWith("mcp__", StringComparison.Ordinal) || _isMcpTool?.Invoke(toolName) == true
                => AssessMcpTool(toolName),
            _ => AssessTool(toolName)
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// A tool judged by name is refused when its name is. A file tool or the shell is refused when a <c>Tools</c> rule denies it by
    /// name, or when the rules of the category it needs deny every path or command
    /// (<see cref="IPermissionEvaluator.DeniesEvery"/>); one allowed or asked-about path keeps it. The directory tools are
    /// decided by name only.
    /// </remarks>
    public bool RefusesEveryCall(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);

        return _evaluator.Layers is { Count: > 1 } layers
            ? layers.Any(layer => new ToolCallPolicy(layer, this).OneSetRefusesEveryCall(toolName))
            : OneSetRefusesEveryCall(toolName);
    }

    private bool OneSetRefusesEveryCall(string toolName)
    {
        if (BuiltInToolNames.HasOwnCategory(toolName) && DeniedByName(toolName) is not null)
        {
            return true;
        }

        return BuiltInToolNames.Normalize(toolName) switch
        {
            "read_file" => _evaluator.DeniesEvery("read"),
            "write_file" or "delete_file" => _evaluator.DeniesEvery("edit"),
            "edit_file" or "move_file" => _evaluator.DeniesEvery("edit") || _evaluator.DeniesEvery("read"),
            "shell" or "execute_command" => _evaluator.DeniesEvery("bash"),
            // Judged by name, so one answer stands for every call (a directory tool's folder can only make it stricter)
            "glob_files" or "grep_files" or "list_directory" => AssessTool(toolName).Verdict == PermissionAction.Deny,
            _ => EvaluateByOneSet(toolName, null).Verdict == PermissionAction.Deny,
        };
    }

    // Only a rule counts - a default action of Deny is not a statement about this tool, and the path rules keep deciding for it.
    // The rule may be written in either spelling the built-in names have shipped under, whichever the call arrives in, so the
    // spellings are read as one question: the matched rule with the highest priority in any spelling decides, as it would if the
    // tool had one name, and two rules of equal priority that disagree fail closed (a deny).
    private RiskAssessment? DeniedByName(string toolName)
    {
        PermissionResult? decisive = null;
        foreach (var spelling in BuiltInToolNames.Spellings(toolName))
        {
            var result = _evaluator.EvaluateTool(spelling);
            if (result.MatchedRule is null)
            {
                continue;
            }

            if (decisive is null
                || result.MatchedRule.Priority > decisive.MatchedRule!.Priority
                || (result.MatchedRule.Priority == decisive.MatchedRule.Priority && result.Action == PermissionAction.Deny))
            {
                decisive = result;
            }
        }

        return decisive is { Action: PermissionAction.Deny } ? ToRiskAssessment(decisive, $"Tool: {toolName}") : null;
    }

    private RiskAssessment AssessMcpTool(string toolName)
    {
        var result = _evaluator.EvaluateMcpTool(toolName);
        // No rule spoke and the default would ask: a read-only tool of a server the host trusts for that claim needs no approval.
        if (result.MatchedRule is null && result.Action == PermissionAction.Ask && _isTrustedReadOnly?.Invoke(toolName) == true)
        {
            return RiskAssessment.Safe;
        }

        return ToRiskAssessment(result, $"MCP tool: {toolName}");
    }

    // A tool with no dedicated category is judged by name against PermissionConfig.Tools. Anything
    // unmatched there falls to the config's default action — so "ask about tools I don't know" is
    // what the default Ask actually means, instead of every unlisted tool being silently safe.
    private RiskAssessment AssessTool(string toolName) =>
        ToRiskAssessment(_evaluator.EvaluateTool(toolName), $"Tool: {toolName}");

    private RiskAssessment AssessRead(IDictionary<string, object?>? arguments)
    {
        var path = GetStringArgument(arguments, "path");
        if (string.IsNullOrEmpty(path))
        {
            return RiskAssessment.Safe;
        }

        return ToRiskAssessment(_evaluator.EvaluateRead(path), $"Read file: {TruncatePath(path)}");
    }

    // The directory tools read too: a Read rule that closes a directory has to close it for a search
    // inside it, not only for ReadFile. They keep answering to their tool-name rule as before, and
    // the directory they are pointed at additionally answers to the Read rules - but only where a
    // Read rule actually speaks about that directory (or it lies outside the working directory):
    // Read patterns are written for files, and "no file pattern matches this directory name" is not
    // a verdict on the directory.
    private RiskAssessment AssessDirectoryRead(string toolName, IDictionary<string, object?>? arguments)
    {
        var byName = AssessTool(toolName);
        if (byName.Verdict == PermissionAction.Deny)
        {
            return byName;
        }

        var path = GetStringArgument(arguments, "path");
        var byPath = _evaluator.EvaluateRead(string.IsNullOrEmpty(path) ? "." : path);
        if (byPath.Action == PermissionAction.Allow
            || (byPath.MatchedRule is null && !byPath.OutsideWorkingDirectory && !byPath.NameKeptAsWritten))
        {
            return byName;
        }

        var assessment = ToRiskAssessment(byPath, $"Search directory: {TruncatePath(path ?? ".")}");
        // When both the tool and the folder are asked about, one question is put and it has to say both: the approval
        // also covers what the search reads under that folder.
        return byName.IsRisky && assessment.Verdict != PermissionAction.Deny ? SayingEveryReason(byName, assessment, byName) : assessment;
    }

    private RiskAssessment AssessWrite(IDictionary<string, object?>? arguments)
    {
        var path = GetStringArgument(arguments, "path");
        if (string.IsNullOrEmpty(path))
        {
            return RiskAssessment.Risky(RiskLevel.Medium, "Write operation with unknown path");
        }

        return ToRiskAssessment(_evaluator.EvaluateEdit(path), $"Write file: {TruncatePath(path)}");
    }

    private RiskAssessment AssessDelete(IDictionary<string, object?>? arguments)
    {
        var path = GetStringArgument(arguments, "path");
        if (string.IsNullOrEmpty(path))
        {
            return RiskAssessment.Risky(RiskLevel.High, "Delete operation with unknown path");
        }

        var result = _evaluator.EvaluateDelete(path);

        // Asked only because AskBeforeDelete escalated an edit the rules allow: a confirmation, not a red flag.
        if (result.Action == PermissionAction.Ask && result.MatchedRule?.Action == PermissionAction.Allow)
        {
            return RiskAssessment.Risky(RiskLevel.Medium, $"File deletion: {TruncatePath(path)}", "Allow deleting this file?");
        }

        return ToRiskAssessment(result, $"Delete file: {TruncatePath(path)}", RiskLevel.High);
    }

    // An edit changes the file's own content, and its answer ("the text occurs 3 times", "not found") tells what that content
    // is: the file answers to the Read rules as well as to the Edit rules, and the stricter verdict wins.
    private RiskAssessment AssessInPlaceEdit(IDictionary<string, object?>? arguments)
    {
        var written = AssessWrite(arguments);
        var read = AssessRead(arguments);
        return SayingEveryReason(Stricter(written, read), read, written);
    }

    // A move deletes its source and writes its destination, and it takes the source's content to a path the rules may read
    // freely: each answers to its own rules, and the stricter verdict wins.
    private RiskAssessment AssessMove(IDictionary<string, object?>? arguments)
    {
        var source = GetStringArgument(arguments, "source");
        var destination = GetStringArgument(arguments, "destination");
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(destination))
        {
            return RiskAssessment.Risky(RiskLevel.High, "Move operation with unknown path");
        }

        var from = new Dictionary<string, object?> { ["path"] = source };
        var written = AssessWrite(new Dictionary<string, object?> { ["path"] = destination });
        var removed = AssessDelete(from);
        var read = AssessRead(from);
        return SayingEveryReason(Stricter(Stricter(removed, written), read), read, written, removed);
    }

    // One question is put for the call, the one of the higher risk. Where other verdicts ask too, the person has to see
    // their reasons: "this file may contain secrets" must not give way to "delete this file?".
    private static RiskAssessment SayingEveryReason(RiskAssessment put, params ReadOnlySpan<RiskAssessment> verdicts)
    {
        if (put.Verdict != PermissionAction.Ask)
        {
            return put;
        }

        var reasons = new List<string>();
        foreach (var verdict in verdicts)
        {
            if (verdict.Verdict == PermissionAction.Ask && !string.IsNullOrEmpty(verdict.Reason) && !reasons.Contains(verdict.Reason))
            {
                reasons.Add(verdict.Reason);
            }
        }

        return reasons.Count == 0 ? put : put with { Reason = string.Join("; ", reasons) };
    }

    private static RiskAssessment Stricter(RiskAssessment a, RiskAssessment b)
    {
        static int Weight(RiskAssessment r) => r.Verdict switch
        {
            PermissionAction.Deny => 2,
            _ when r.IsRisky => 1,
            _ => 0,
        };

        var (wa, wb) = (Weight(a), Weight(b));
        return wa != wb ? (wa > wb ? a : b) : (a.Level >= b.Level ? a : b);
    }

    private RiskAssessment AssessShell(IDictionary<string, object?>? arguments)
    {
        var command = GetStringArgument(arguments, "command");
        if (string.IsNullOrEmpty(command))
        {
            // Nothing to evaluate and nothing that could run: refuse outright rather than ask.
            return RiskAssessment.Risky(RiskLevel.High, "Shell command with no command specified", verdict: PermissionAction.Deny);
        }

        var result = _evaluator.EvaluateBash(command);
        return result.Action switch
        {
            PermissionAction.Allow => RiskAssessment.Safe,
            PermissionAction.Deny => RiskAssessment.Risky(
                RiskLevel.Critical,
                result.Reason ?? $"Denied command: {TruncateCommand(command)}",
                null,
                PermissionAction.Deny),
            PermissionAction.Ask => RiskAssessment.Risky(
                ShellCommandRisk.Classify(command),
                result.Reason ?? $"Shell command: {TruncateCommand(command)}",
                "Allow executing this command?"),
            _ => RiskAssessment.Safe
        };
    }

    private static RiskAssessment ToRiskAssessment(PermissionResult result, string context, RiskLevel? overrideLevel = null) =>
        result.Action switch
        {
            PermissionAction.Allow => RiskAssessment.Safe,
            PermissionAction.Deny => RiskAssessment.Risky(
                overrideLevel ?? RiskLevel.Critical,
                result.Reason ?? $"Denied: {context}",
                null,
                PermissionAction.Deny),
            PermissionAction.Ask => RiskAssessment.Risky(
                overrideLevel ?? RiskLevel.Medium,
                result.Reason ?? context,
                "Allow this operation?"),
            _ => RiskAssessment.Safe
        };

    private static string? GetStringArgument(IDictionary<string, object?>? arguments, string key) =>
        arguments is not null && arguments.TryGetValue(key, out var value) ? value?.ToString() : null;

    private static string TruncatePath(string path)
    {
        const int maxLength = 60;
        return path.Length > maxLength ? "..." + path[^(maxLength - 3)..] : path;
    }

    private static string TruncateCommand(string command)
    {
        const int maxLength = 50;
        return command.Length > maxLength ? command[..maxLength] + "..." : command;
    }
}
