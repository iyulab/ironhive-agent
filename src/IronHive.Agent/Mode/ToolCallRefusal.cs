namespace IronHive.Agent.Mode;

/// <summary>
/// Why a tool call was not run (or, for <see cref="ToolCallRefusalKind.ResultWithheld"/>, why its result was not passed on).
/// </summary>
public enum ToolCallRefusalKind
{
    /// <summary>The permission rules said <c>Deny</c>.</summary>
    Denied,

    /// <summary>The rules said <c>Ask</c> and there was nobody to ask: no <see cref="IHumanApprovalService"/>, or one that answered <see cref="ApprovalResult.Unavailable"/>.</summary>
    ApprovalUnavailable,

    /// <summary>The rules said <c>Ask</c> and the approver said no.</summary>
    Rejected,

    /// <summary>The tool ran, and an <see cref="IToolResultGuard"/> withheld its result from the model.</summary>
    ResultWithheld,

    /// <summary>
    /// The call's arguments cannot run the tool, so it was not run: they could not be parsed from the model's response, or they
    /// leave out a parameter the tool's schema marks required. <see cref="ToolCallRefusal.Reason"/> says which.
    /// </summary>
    InvalidArguments,

    /// <summary>The same call already succeeded several times in a row, so it was not run again.</summary>
    RepeatedCall,

    /// <summary>The tool failed with the same error several times in a row, and the request was ended.</summary>
    RepeatedError,

    /// <summary>
    /// The call returned a result the model had already received on several separate visits, so the model was told to move
    /// on; the next refusal of the same call ends the request — typically a working set larger than the context budget, re-read in rotation as masking pushes it out.
    /// </summary>
    RepeatedResult,

    /// <summary>
    /// The tool ran past its time limit (<c>ToolInvocationOptions.MaxInvocationDuration</c>, or the tool's own
    /// <c>ToolInvocationHints.WithMaxDuration</c>) and was stopped; it produced no result.
    /// </summary>
    TimedOut,

    /// <summary>
    /// The rules said <c>Ask</c> and the approver deferred the call (<see cref="ApprovalResult.Deferred"/>): it has not
    /// run, it is still waiting for an answer, and its outcome arrives in a later message. Not a refusal of the call.
    /// </summary>
    AwaitingApproval,

    /// <summary>
    /// The call named a tool the request did not offer (<see cref="Invocation.UnknownToolFunction"/>). The model reads the
    /// same «not found» text a function-invoking client gives; the repeated-error guard counts it as a failure, so a model
    /// that keeps calling the missing tool is stopped like one that keeps failing an offered tool.
    /// </summary>
    UnknownTool
}

/// <summary>
/// The result a gated tool call returns instead of running. It is a tool <i>result</i>, never an
/// exception — the model reads <see cref="Message"/> and changes course — but it is not a tool
/// <i>outcome</i>: a loop reports it with <c>Success = false</c>, so an observer or a client can tell
/// "the tool was refused" from "the tool ran and said this" without matching on the text.
/// </summary>
/// <param name="Kind">Which gate refused the call (or withheld its result).</param>
/// <param name="Reason">The rule's or the approver's reason.</param>
public sealed record ToolCallRefusal(ToolCallRefusalKind Kind, string Reason)
{
    /// <summary>
    /// The text the model receives.
    /// </summary>
    public string Message => Kind switch
    {
        ToolCallRefusalKind.Denied => $"Permission denied: {Reason}",
        ToolCallRefusalKind.ApprovalUnavailable => $"Approval required but there is nobody to ask: {Reason}",
        ToolCallRefusalKind.Rejected => $"Approval rejected: {Reason}",
        ToolCallRefusalKind.ResultWithheld => $"Tool result withheld by guard: {Reason}",
        ToolCallRefusalKind.InvalidArguments => $"Tool call not run: {Reason}",
        ToolCallRefusalKind.RepeatedCall => $"Tool call not run: {Reason}",
        ToolCallRefusalKind.RepeatedError => $"Tool call stopped: {Reason}",
        ToolCallRefusalKind.RepeatedResult => $"Tool call stopped: {Reason}",
        ToolCallRefusalKind.TimedOut => $"Tool call stopped: {Reason}",
        ToolCallRefusalKind.UnknownTool => $"Error: {Reason}",
        ToolCallRefusalKind.AwaitingApproval =>
            $"Tool call not run yet: it is waiting for approval ({Reason}). Its outcome will arrive in a later message; "
            + "do not assume it ran, and do not repeat the call.",
        _ => $"Tool call refused: {Reason}"
    };

    /// <inheritdoc />
    public override string ToString() => Message;
}
