namespace IronHive.Agent.Permissions;

/// <summary>
/// Result of a permission evaluation.
/// </summary>
public record PermissionResult
{
    /// <summary>
    /// The action to take.
    /// </summary>
    public required PermissionAction Action { get; init; }

    /// <summary>
    /// The rule that matched (if any).
    /// </summary>
    public PermissionRule? MatchedRule { get; init; }

    /// <summary>
    /// True when the judged path resolves outside <c>PermissionConfig.WorkingDirectory</c>, so the
    /// external-directory rules (or the default action) decided rather than the Read/Edit rules.
    /// </summary>
    public bool OutsideWorkingDirectory { get; init; }

    /// <summary>
    /// The verdict is about a name Windows keeps as written, which the rules cannot speak about. It is a verdict on that very
    /// path also where no rule matched, so a directory tool and the read filter do not set it aside for such a folder.
    /// </summary>
    internal bool NameKeptAsWritten { get; init; }

    /// <summary>
    /// Reason for the decision.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Creates an Allow result.
    /// </summary>
    public static PermissionResult Allow(PermissionRule? rule = null) =>
        new() { Action = PermissionAction.Allow, MatchedRule = rule, Reason = rule?.Reason };

    /// <summary>
    /// Creates a Deny result.
    /// </summary>
    public static PermissionResult Deny(string? reason = null, PermissionRule? rule = null) =>
        new() { Action = PermissionAction.Deny, MatchedRule = rule, Reason = reason ?? rule?.Reason };

    /// <summary>
    /// Creates an Ask result.
    /// </summary>
    public static PermissionResult Ask(string? reason = null, PermissionRule? rule = null) =>
        new() { Action = PermissionAction.Ask, MatchedRule = rule, Reason = reason ?? rule?.Reason };
}

/// <summary>
/// Evaluates permissions for tool operations based on configured rules.
/// </summary>
public interface IPermissionEvaluator
{
    /// <summary>
    /// The complete sets of rules this evaluator answers from, each on its own: more than one when its configuration is
    /// restricted by another (<see cref="PermissionConfig.RestrictedBy"/>). A caller that puts several questions about one
    /// call, or looks at which rule matched, asks each set and keeps the strictest outcome - priorities of two sets do not
    /// compare. An evaluator that wraps another passes its layers on, each wrapped. The default is this evaluator alone.
    /// </summary>
    IReadOnlyList<IPermissionEvaluator> Layers => [this];

    /// <summary>
    /// Evaluates permission for a file read operation.
    /// </summary>
    /// <param name="filePath">Path to the file being read.</param>
    /// <returns>Permission result.</returns>
    PermissionResult EvaluateRead(string filePath);

    /// <summary>
    /// Evaluates permission for a file edit/write operation.
    /// </summary>
    /// <param name="filePath">Path to the file being edited.</param>
    /// <returns>Permission result.</returns>
    PermissionResult EvaluateEdit(string filePath);

    /// <summary>
    /// Evaluates permission for deleting a file: the <see cref="EvaluateEdit"/> verdict, except that a delete the edit
    /// rules allow is asked about when <see cref="PermissionConfig.AskBeforeDelete"/> is on (the default). Such an escalated
    /// result keeps the allowing rule (or an allow-all stand-in) as <see cref="PermissionResult.MatchedRule"/>.
    /// </summary>
    /// <param name="filePath">Path to the file being deleted.</param>
    /// <returns>Permission result.</returns>
    PermissionResult EvaluateDelete(string filePath);

    /// <summary>
    /// Evaluates permission for a bash/shell command.
    /// </summary>
    /// <param name="command">The command to execute.</param>
    /// <returns>Permission result.</returns>
    PermissionResult EvaluateBash(string command);

    /// <summary>
    /// Evaluates permission for accessing an external directory.
    /// </summary>
    /// <param name="directoryPath">Path to the directory.</param>
    /// <returns>Permission result.</returns>
    PermissionResult EvaluateExternalDirectory(string directoryPath);

    /// <summary>
    /// Evaluates permission for an MCP tool call.
    /// </summary>
    /// <param name="toolName">Name of the MCP tool.</param>
    /// <returns>Permission result.</returns>
    PermissionResult EvaluateMcpTool(string toolName);

    /// <summary>
    /// Evaluates permission for a tool that has no dedicated category — matched by function name
    /// against <see cref="PermissionConfig.Tools"/>; an unmatched name falls to
    /// <see cref="PermissionConfig.DefaultAction"/>.
    /// </summary>
    /// <param name="toolName">The tool's function name.</param>
    /// <returns>Permission result.</returns>
    PermissionResult EvaluateTool(string toolName);

    /// <summary>
    /// Whether <paramref name="toolName"/> only reads: one of the built-in read-only tools (read, list, glob, grep, the
    /// advisor) or a tool the host declared in <see cref="PermissionConfig.ReadOnlyTools"/> (not in the one it is
    /// <see cref="PermissionConfig.RestrictedBy"/>). Planning mode permits exactly these.
    /// </summary>
    /// <param name="toolName">The tool's function name.</param>
    /// <returns><c>true</c> when a declared pattern matches the name.</returns>
    bool IsReadOnlyTool(string toolName);

    /// <summary>
    /// Whether the rules deny every target of a permission type - every path for <c>read</c> and <c>edit</c>, inside the working
    /// directory and outside it, every command for <c>bash</c> - so that no call of that type can run. <c>true</c> only when the
    /// rules settle it; <c>false</c> when a target may be allowed or asked about, for a type that is judged by tool name, and
    /// for an evaluator that does not answer the question.
    /// </summary>
    /// <param name="permissionType"><c>read</c>, <c>edit</c> or <c>bash</c>.</param>
    bool DeniesEvery(string permissionType) => false;

    /// <summary>
    /// Evaluates permission for a generic tool operation.
    /// </summary>
    /// <param name="permissionType">Type of permission (read, edit, bash, mcp, tool, etc.).</param>
    /// <param name="target">The target to evaluate (file path, command, etc.).</param>
    /// <returns>Permission result.</returns>
    PermissionResult Evaluate(string permissionType, string target);
}
