using Ironbees.Core;
using IronHive.Agent.Loop;

namespace IronHive.Agent.Delegation;

/// <summary>
/// A delegate that runs an Ironbees named agent: its tools, system prompt and default model come from its definition
/// (<c>agents/{name}/agent.yaml</c>), and <see cref="DelegatedAgent"/> overrides the model call for this delegation.
/// Pass it to <see cref="DelegationTools.Create(IDelegateRunner, DelegationOptions?)"/>.
/// </summary>
public sealed class IronbeesAgentRunner : IDelegateRunner
{
    private readonly IAgentOrchestrator _orchestrator;
    private readonly DelegatedAgent _agent;

    /// <summary>Creates the delegate; the agent must be loaded and must have a description.</summary>
    /// <exception cref="InvalidOperationException">No agent of that name is loaded, or it has no description.</exception>
    public IronbeesAgentRunner(IAgentOrchestrator orchestrator, DelegatedAgent agent)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentException.ThrowIfNullOrWhiteSpace(agent.AgentName);

        var definition = orchestrator.GetAgent(agent.AgentName)
            ?? throw new InvalidOperationException(
                $"No Ironbees agent named '{agent.AgentName}' is loaded. Add agents/{agent.AgentName}/agent.yaml, " +
                "or remove it from the delegation list.");

        var description = agent.Description ?? definition.Description;
        if (string.IsNullOrWhiteSpace(description))
        {
            throw new InvalidOperationException(
                $"Agent '{agent.AgentName}' has no description, and the model decides whether to delegate from it. " +
                "Give the agent a description in agent.yaml or set DelegatedAgent.Description.");
        }

        _orchestrator = orchestrator;
        _agent = agent;
        Description = description;
    }

    /// <inheritdoc />
    public string Name => _agent.AgentName;

    /// <inheritdoc />
    public string Description { get; }

    /// <inheritdoc />
    public string? ToolName => _agent.ToolName;

    /// <inheritdoc />
    public async Task<DelegateRunResult> RunAsync(string task, string? context, CancellationToken cancellationToken = default)
    {
        var result = await _orchestrator.ProcessStructuredAsync(
            string.IsNullOrWhiteSpace(context) ? task : $"{task}\n\nContext:\n{context}",
            new ProcessOptions
            {
                AgentName = _agent.AgentName,
                ModelOverride = _agent.Model,
                ThinkingEffort = _agent.ThinkingEffort,
                MaxTokens = _agent.MaxTokens,
                MaxToolTurns = _agent.MaxToolTurns,
            },
            cancellationToken);

        return new DelegateRunResult
        {
            Text = result.Text,
            Usage = TokenUsage.From(result.Usage),
            Model = _agent.Model,
            TurnLimitReached = result.TurnLimitReached == true,
            TurnsUsed = result.TurnsUsed,
        };
    }
}
