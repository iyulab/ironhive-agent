using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using IronHive.Agent.Loop;
using Microsoft.Extensions.AI;
using TokenMeter;

namespace IronHive.Agent.Delegation;

/// <summary>
/// Turns delegates (<see cref="IDelegateRunner"/>) into tools a model can call to hand a sub-task to - each call is an
/// isolated run with its own context, tools and model, whose final answer comes back as the tool result.
/// </summary>
/// <remarks>
/// <para>This is the agent-as-tool form other agent frameworks call composition (an agent exposed as a function another
/// agent invokes). The parent conversation is not shared: the calling model passes the task, and optional context, as
/// arguments. Two delegates ship: <see cref="AgentLoopRunner"/> (a fresh agent loop per call - no Ironbees needed) and
/// <c>IronbeesAgentRunner</c> in <c>IronHive.Agent.Ironbees</c> (an Ironbees named agent).</para>
/// <para>What a delegated run cannot do on its own these tools enforce, the same for every delegate: nesting depth
/// (<see cref="DelegationOptions.MaxDepth"/>), concurrency, the parent's usage limit, and the approval scope
/// (<see cref="DelegationScope"/> names the delegate while its run is in progress). A refused delegation returns a result
/// that says so - the calling model reads it and can take another route. A run that stopped at its tool-turn limit comes
/// back marked partial. A delegated run that fails throws, naming the delegate and the cause: the tool loop reports it to
/// the model like any failing tool (with its message - the default under <c>UseToolInvocationPipeline</c>), and
/// <c>RepeatedErrorGuardMiddleware</c> ends the request when the same failure repeats - a failure the model cannot fix by
/// rewording the task (no such model, the provider down) is otherwise retried until the loop's iteration cap.
/// Cancellation propagates.</para>
/// </remarks>
public static partial class DelegationTools
{
    private static readonly AsyncLocal<int> CurrentDepth = new();

    /// <summary>Creates one delegation tool.</summary>
    public static AIFunction Create(IDelegateRunner runner, DelegationOptions? options = null)
        => Create([runner], options)[0];

    /// <summary>
    /// Creates a delegation tool per delegate. The tools share one concurrency limit, so a model that fans out across
    /// several delegates is bounded as a whole.
    /// </summary>
    public static IReadOnlyList<AIFunction> Create(IEnumerable<IDelegateRunner> runners, DelegationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(runners);

        var settings = options ?? new DelegationOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(settings.MaxDepth, 1, nameof(DelegationOptions.MaxDepth));
        ArgumentOutOfRangeException.ThrowIfLessThan(settings.MaxConcurrent, 1, nameof(DelegationOptions.MaxConcurrent));

        var gate = new SemaphoreSlim(settings.MaxConcurrent, settings.MaxConcurrent);
        return runners.Select(r => Build(r, settings, gate)).ToList();
    }

    private static AIFunction Build(IDelegateRunner runner, DelegationOptions settings, SemaphoreSlim gate)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentException.ThrowIfNullOrWhiteSpace(runner.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(runner.Description);
        var name = runner.Name;

        async Task<string> DelegateAsync(
            [Description("The sub-task for the agent, stated so it can be done without seeing this conversation.")] string task,
            [Description("Optional facts from this conversation the agent needs.")] string? context = null,
            CancellationToken cancellationToken = default)
        {
            if (CurrentDepth.Value >= settings.MaxDepth)
            {
                return $"Delegation to '{name}' refused: delegation is already {CurrentDepth.Value} level(s) deep " +
                    $"(limit {settings.MaxDepth}). Do this part yourself.";
            }

            if (settings.UsageLimiter?.CheckLimits() is { ShouldStop: true } limit)
            {
                return $"Delegation to '{name}' refused: the session usage limit is reached ({limit.Message}).";
            }

            await gate.WaitAsync(cancellationToken);
            var depth = CurrentDepth.Value;
            CurrentDepth.Value = depth + 1;
            // The delegated run's tool calls go through the session's approval path; the scope names who asked.
            using var asking = DelegationScope.Enter(name);
            try
            {
                var result = await runner.RunAsync(task, context, cancellationToken);
                Account(settings, result);
                return Format(name, result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Delegation to '{name}' failed: {ex.Message}", ex);
            }
            finally
            {
                CurrentDepth.Value = depth;
                gate.Release();
            }
        }

        return AIFunctionFactory.Create(DelegateAsync, new AIFunctionFactoryOptions
        {
            Name = runner.ToolName ?? ToToolName(name),
            Description = runner.Description,
        });
    }

    /// <summary>The input a delegated run receives: the task, and the calling model's context under it.</summary>
    internal static string BuildInput(string task, string? context)
        => string.IsNullOrWhiteSpace(context) ? task : $"{task}\n\nContext:\n{context}";

    private static string Format(string name, DelegateRunResult result)
    {
        if (!result.TurnLimitReached)
        {
            return result.Text;
        }

        var text = new StringBuilder(result.Text);
        if (text.Length > 0)
        {
            text.AppendLine().AppendLine();
        }

        text.Append(CultureInfo.InvariantCulture, $"[Agent '{name}' stopped at its tool-turn limit");
        if (result.TurnsUsed is { } turns)
        {
            text.Append(CultureInfo.InvariantCulture, $" ({turns} turns)");
        }

        text.Append(" before finishing — the answer above is partial.]");
        return text.ToString();
    }

    private static void Account(DelegationOptions settings, DelegateRunResult result)
    {
        if (result.Usage is not { } tokens)
        {
            return;
        }

        settings.UsageTracker?.Record(tokens);

        if (settings.UsageLimiter is { } limiter)
        {
            // Priced on the model the delegated run used, not the parent's.
            var pricing = !string.IsNullOrEmpty(result.Model) ? ModelCatalog.FindModel(result.Model) : null;
            var cost = tokens.CostAt(pricing) ?? 0m;
            limiter.RecordTokenUsage((int)tokens.TotalTokens, cost);
        }
    }

    private static string ToToolName(string name) => InvalidToolNameChars().Replace(name, "_");

    [GeneratedRegex("[^A-Za-z0-9_-]")]
    private static partial Regex InvalidToolNameChars();
}
