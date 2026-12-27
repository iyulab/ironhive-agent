namespace IronHive.Agent.Mode;

/// <summary>
/// An approver that remembers "always approve": a call the person already allowed runs without a question, and every other one
/// goes to the approver it wraps.
/// </summary>
/// <remarks>
/// The gate asks an approver only for an <c>Ask</c> verdict, so a call the rules deny is refused whatever is remembered.
/// The wrapped approver finds in <see cref="ApprovalRequest.AlwaysCovers"/> what "always" would cover, or null when the call
/// cannot be remembered and "always" should not be offered. A yes is remembered when it is
/// <see cref="ApprovalResult.AlwaysApprove"/>, not <see cref="ApprovalResult.ThisCallOnly"/>, and leaves the arguments as they
/// were: a person who edited them did not approve the call that was asked about. The yes given from memory is for that call
/// only (<see cref="ApprovalResult.ThisCallOnly"/>). An answer that arrives after a deferral
/// (<see cref="ApprovalResult.Deferred"/>) does not pass here; the approver that receives it can call
/// <see cref="ApprovalMemory.Remember"/>.
/// </remarks>
public sealed class RememberingApprovalService : IHumanApprovalService
{
    private readonly IHumanApprovalService _inner;
    private readonly ApprovalMemory _memory;
    private readonly Func<ApprovalRequest, ApprovalScope?> _scopeOf;

    /// <summary>Wraps an approver.</summary>
    /// <param name="inner">Asked about every call that is not covered.</param>
    /// <param name="memory">What is allowed. Its lifetime is how long an "always" lasts.</param>
    /// <param name="scopeOf">What "always" covers for a call, or null when the call has to be asked about every time.
    /// <see cref="BuiltInApprovalScopes.For"/> knows the built-in tools; write your own for other units, such as an MCP
    /// server or the commands of a line.</param>
    public RememberingApprovalService(
        IHumanApprovalService inner,
        ApprovalMemory memory,
        Func<ApprovalRequest, ApprovalScope?> scopeOf)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _scopeOf = scopeOf ?? throw new ArgumentNullException(nameof(scopeOf));
    }

    /// <inheritdoc />
    public async Task<ApprovalResult> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var scope = _scopeOf(request) is { Items.Count: > 0 } found ? found : null;
        if (scope is not null && _memory.Covers(scope))
        {
            // What is remembered is held against each call anew: a policy around this one must not carry the yes further.
            return ApprovalResult.ApproveThisCallOnly();
        }

        var result = await _inner.RequestApprovalAsync(request with { AlwaysCovers = scope }, cancellationToken);
        if (scope is not null && result is { Approved: true, AlwaysApprove: true, ThisCallOnly: false, ModifiedArguments: null })
        {
            _memory.Remember(scope);
        }

        return result;
    }
}
