using IronHive.Agent.Invocation;

namespace IronHive.Agent.Mode;

/// <summary>
/// Service for requesting human approval for risky operations.
/// </summary>
/// <remarks>
/// Consulted by <see cref="ApprovalGateMiddleware"/> — a step of the tool invocation pipeline that a
/// function-invoking client (<c>UseToolInvocationPipeline()</c>) and the Ironbees adapter run every call through —
/// whenever the <see cref="IToolCallPolicy"/> returns an <c>Ask</c> verdict for a call. An
/// <c>IAgentLoop</c> itself never invokes tools, so registering an implementation is not enough on its
/// own: the pipeline must carry the gate (<c>services.AddIronHiveAgentApprovalGate()</c>). The gate asks every
/// time and keeps no list of its own; wrap the implementation in <see cref="RememberingApprovalService"/> to have an
/// <see cref="ApprovalResult.AlwaysApprove"/> answer remembered.
/// </remarks>
public interface IHumanApprovalService
{
    /// <summary>
    /// Requests approval for a risky operation.
    /// </summary>
    /// <param name="request">The approval request</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The approval result</returns>
    Task<ApprovalResult> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Request for human approval.
/// </summary>
public record ApprovalRequest
{
    /// <summary>
    /// The tool name that requires approval.
    /// </summary>
    public required string ToolName { get; init; }

    /// <summary>
    /// Tool arguments (may be redacted for security).
    /// </summary>
    public IDictionary<string, object?>? Arguments { get; init; }

    /// <summary>
    /// Risk assessment for the operation.
    /// </summary>
    public required RiskAssessment RiskAssessment { get; init; }

    /// <summary>
    /// Human-readable description of what will happen.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// The id of the tool call this request is about (the model's call id), when the caller knows it — lets an approver
    /// on a wire pair the request with the call's start/end events. Null when the gate is used outside a pipeline.
    /// </summary>
    public string? CallId { get; init; }

    /// <summary>
    /// The delegated agent that asked for the call (<see cref="Delegation.DelegationScope.AgentName"/> when the request was
    /// made) — null for a call of the session's own agent. A delegated run calls its tools through the session's approval
    /// path; this is how the person approving it can tell who asked.
    /// </summary>
    public string? DelegatedBy { get; init; }

    /// <summary>
    /// What the <b>model</b> proposed for this call - the alternatives it weighed, its recommendation, or the question it would
    /// ask - when a <see cref="IApprovalProposalSource"/> supplied one; null otherwise (the request is then exactly what it was
    /// before this property existed). Unlike <see cref="ToolName"/>, <see cref="Arguments"/> and <see cref="RiskAssessment"/>,
    /// nothing verified it: show it apart from them, as plain text, and never let it stand in for the approval
    /// (<see cref="ModelAuthoredProposal"/>).
    /// </summary>
    public ModelAuthoredProposal? ModelProposal { get; init; }

    /// <summary>
    /// What the tool's MCP server says the tool does (read-only, destructive, idempotent, reaches outside) - null for a tool
    /// that is not an MCP server's or whose server says nothing. For the person to read: it changes no verdict, and nothing
    /// verified it.
    /// </summary>
    public DeclaredToolHints? DeclaredHints { get; init; }

    /// <summary>
    /// What an <see cref="ApprovalResult.AlwaysApprove"/> answer to this request would cover, for the person to read. Set by
    /// <see cref="RememberingApprovalService"/>; null when nothing remembers such an answer or this call has to be asked
    /// about every time, and then "always" should not be offered.
    /// </summary>
    public ApprovalScope? AlwaysCovers { get; init; }
}

/// <summary>
/// Result of a human approval request.
/// </summary>
public record ApprovalResult
{
    /// <summary>
    /// Whether the operation was approved.
    /// </summary>
    public bool Approved { get; init; }

    /// <summary>
    /// Whether the user wants to always approve this type of operation: what <see cref="ApprovalRequest.AlwaysCovers"/> named.
    /// Something has to remember it (<see cref="RememberingApprovalService"/>); the gate does not.
    /// </summary>
    public bool AlwaysApprove { get; init; }

    /// <summary>
    /// The approval covers this one call and nothing else: an approver that judges one act at a time (a classifier or judge
    /// model answering for a person) sets it so that a policy wrapped around the approval service does not widen the yes to
    /// the calls that follow - the next one is put to the approver again. Default <see langword="false"/>: what the approval
    /// covers is the approver's own policy, exactly as before this property existed. It has no meaning on a result that is
    /// not <see cref="Approved"/>; when set together with <see cref="AlwaysApprove"/> the stricter reading holds, this call only.
    /// </summary>
    public bool ThisCallOnly { get; init; }

    /// <summary>
    /// Optional modified arguments (if user edited them).
    /// </summary>
    public IDictionary<string, object?>? ModifiedArguments { get; init; }

    /// <summary>
    /// Optional rejection reason.
    /// </summary>
    public string? RejectionReason { get; init; }

    /// <summary>
    /// The approver has not answered yet and will not hold the call: the call does not run now, the model is told it is
    /// waiting for approval (<see cref="ToolCallRefusalKind.AwaitingApproval"/>), and the approver delivers the outcome
    /// later on its own. <see cref="Approved"/> is false. <see cref="RejectionReason"/> carries the note the model reads.
    /// </summary>
    public bool Deferred { get; init; }

    /// <summary>
    /// The approver had nobody to ask - no terminal, no connected client - so nobody decided: the call does not run and the
    /// refusal is <see cref="ToolCallRefusalKind.ApprovalUnavailable"/>, not <see cref="ToolCallRefusalKind.Rejected"/>.
    /// <see cref="Approved"/> is false. <see cref="RejectionReason"/> says why nobody could be asked.
    /// </summary>
    public bool Unavailable { get; init; }

    /// <summary>
    /// Creates an approved result.
    /// </summary>
    public static ApprovalResult Approve(bool alwaysApprove = false) => new()
    {
        Approved = true,
        AlwaysApprove = alwaysApprove
    };

    /// <summary>
    /// Creates an approved result that covers this call only (<see cref="ThisCallOnly"/>).
    /// </summary>
    public static ApprovalResult ApproveThisCallOnly() => new()
    {
        Approved = true,
        ThisCallOnly = true
    };

    /// <summary>
    /// Creates a rejected result.
    /// </summary>
    public static ApprovalResult Reject(string? reason = null) => new()
    {
        Approved = false,
        RejectionReason = reason
    };

    /// <summary>
    /// Creates a result for a request nobody could be asked about (<see cref="Unavailable"/>).
    /// </summary>
    /// <param name="reason">Why nobody could be asked.</param>
    public static ApprovalResult NobodyToAsk(string? reason = null) => new()
    {
        Approved = false,
        Unavailable = true,
        RejectionReason = reason
    };

    /// <summary>
    /// Creates a deferred result (<see cref="Deferred"/>): the call does not run now and its outcome comes later.
    /// </summary>
    /// <param name="note">What the model reads about the wait (for example which request it is waiting on).</param>
    public static ApprovalResult Defer(string? note = null) => new()
    {
        Approved = false,
        Deferred = true,
        RejectionReason = note
    };
}
