namespace IronHive.Agent.Delegation;

/// <summary>
/// Runs one delegated sub-task in its own context - its own conversation, tools and model - and hands back the final
/// answer. <see cref="DelegationTools"/> turns a runner into a tool a model can call, and keeps the limits a delegated run
/// cannot keep on its own (nesting depth, concurrency, the parent's usage limit, the approval scope).
/// </summary>
/// <remarks>
/// Two runners ship: <see cref="AgentLoopRunner"/>, a fresh <see cref="Loop.IAgentLoop"/> per call, and
/// <c>IronbeesAgentRunner</c> in <c>IronHive.Agent.Ironbees</c>, an Ironbees named agent.
/// </remarks>
public interface IDelegateRunner
{
    /// <summary>
    /// The delegate's name: what a refusal and a partial answer call it, and what the approval path reports as
    /// <see cref="Mode.ApprovalRequest.DelegatedBy"/>.
    /// </summary>
    string Name { get; }

    /// <summary>What the model reads when deciding whether to delegate - write it well, because it is how the model chooses.</summary>
    string Description { get; }

    /// <summary>
    /// The tool name the model sees, or <c>null</c> for <see cref="Name"/> with characters a function name cannot carry
    /// replaced by <c>_</c>.
    /// </summary>
    string? ToolName { get; }

    /// <summary>
    /// Runs <paramref name="task"/> (with the optional <paramref name="context"/> the calling model passed) to its final
    /// answer. A run that fails throws; cancellation propagates.
    /// </summary>
    Task<DelegateRunResult> RunAsync(string task, string? context, CancellationToken cancellationToken = default);
}

/// <summary>What one delegated run produced.</summary>
public sealed record DelegateRunResult
{
    /// <summary>The run's final answer.</summary>
    public required string Text { get; init; }

    /// <summary>The tokens the run used, or <c>null</c> when the runner could not tell.</summary>
    public Loop.TokenUsage? Usage { get; init; }

    /// <summary>The model the run used - what its usage is priced on against the parent's limit. <c>null</c> prices it at zero.</summary>
    public string? Model { get; init; }

    /// <summary>The run stopped at its tool-turn limit before finishing: the answer is partial.</summary>
    public bool TurnLimitReached { get; init; }

    /// <summary>How many tool turns the run used, when the runner knows.</summary>
    public int? TurnsUsed { get; init; }
}
