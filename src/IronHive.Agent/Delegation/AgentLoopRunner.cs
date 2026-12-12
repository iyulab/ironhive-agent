using IronHive.Agent.Loop;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Delegation;

/// <summary>
/// A delegate that runs each call in a fresh <see cref="IAgentLoop"/>: its own conversation (it never sees the parent's),
/// its own tools, system prompt and model - whatever the loop the factory returns was built with.
/// </summary>
/// <remarks>
/// <para>Build the loop the way the parent's is built (the same chat client pipeline, so its tool calls pass the same
/// approval path), with the tools the sub-task needs. By default give it no delegation tools: a delegate that delegates
/// again is held by <see cref="DelegationOptions.MaxDepth"/>, but most sub-tasks should not.</para>
/// <para>The loop is disposed after the call when it is disposable.</para>
/// </remarks>
/// <example>
/// <code>
/// // subPipeline: UseFunctionInvocation().UseTurnLimits() (and the same approval path as the parent's), not bound to the
/// // parent's limiter - the delegation records the run's usage.
/// var research = new AgentLoopRunner("research", "Looks a question up on the web and answers with sources.",
///     _ => Task.FromResult&lt;IAgentLoop&gt;(new AgentLoop(subPipeline, new AgentOptions
///     {
///         ModelId = "fast-model",
///         SystemPrompt = researchPrompt,
///         Tools = researchTools,
///     })))
/// {
///     Model = "fast-model",
///     MaxToolTurns = 8,
/// };
/// loopTools.Add(DelegationTools.Create(research, new DelegationOptions { UsageLimiter = limiter, UsageTracker = tracker }));
/// </code>
/// </example>
public sealed class AgentLoopRunner : IDelegateRunner
{
    private readonly Func<CancellationToken, Task<IAgentLoop>> _createLoop;

    /// <summary>Creates a delegate whose calls each run in a loop <paramref name="createLoop"/> returns.</summary>
    /// <param name="name">The delegate's name (see <see cref="IDelegateRunner.Name"/>).</param>
    /// <param name="description">What the model reads when deciding whether to delegate.</param>
    /// <param name="createLoop">Returns a new loop for each call - never one shared with another call or with the parent.</param>
    public AgentLoopRunner(string name, string description, Func<CancellationToken, Task<IAgentLoop>> createLoop)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(createLoop);
        Name = name;
        Description = description;
        _createLoop = createLoop;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public string Description { get; }

    /// <inheritdoc />
    public string? ToolName { get; init; }

    /// <summary>The model the loop runs on - what the run's usage is priced on against the parent's limit.</summary>
    public string? Model { get; init; }

    /// <summary>
    /// Rounds of tool calls the run may make; <c>null</c> leaves the loop's own cap. Needs <c>UseTurnLimits()</c> in the loop's
    /// pipeline (<see cref="TurnLimits.WithMaxIterations"/>): once the rounds are spent the next model call is offered no
    /// tools, so the model answers from what it has. A run that ends at the pipeline's own iteration limit instead
    /// (<see cref="TurnStopReason.StepLimit"/>, <see cref="TurnStopReason.WrappedUp"/>) comes back marked partial.
    /// </summary>
    public int? MaxToolTurns { get; init; }

    /// <summary>
    /// Whether the run's usage goes back to <see cref="DelegationTools"/>, which records it into
    /// <see cref="DelegationOptions.UsageLimiter"/> and <see cref="DelegationOptions.UsageTracker"/>. Default <c>true</c>, for a
    /// loop that records nothing into them. Set <c>false</c> when the loop already does - it runs on a pipeline bound to the
    /// parent's limiter (<c>UseUsageLimit(limiter)</c>), or was built with the parent's limiter or tracker - or its usage is
    /// counted twice.
    /// </summary>
    public bool ReportUsage { get; init; } = true;

    /// <inheritdoc />
    public async Task<DelegateRunResult> RunAsync(string task, string? context, CancellationToken cancellationToken = default)
    {
        var loop = await _createLoop(cancellationToken)
            ?? throw new InvalidOperationException($"The loop factory of delegate '{Name}' returned no loop.");
        try
        {
            var options = MaxToolTurns is { } turns ? new ChatOptions().WithMaxIterations(turns) : null;
            var response = await loop.RunAsync(DelegationTools.BuildInput(task, context), options, cancellationToken);
            return new DelegateRunResult
            {
                Text = response.Content,
                Usage = ReportUsage ? response.Usage : null,
                Model = Model,
                TurnLimitReached = response.StopReason is TurnStopReason.StepLimit or TurnStopReason.WrappedUp,
            };
        }
        finally
        {
            switch (loop)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync();
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
    }
}
