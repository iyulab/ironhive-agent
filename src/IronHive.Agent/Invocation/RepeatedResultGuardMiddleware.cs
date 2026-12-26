using System.Text.Json;
using IronHive.Agent.Mode;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IronHive.Agent.Invocation;

/// <summary>
/// Stops a model that keeps coming back for content it already has. When a call returns the same result as the
/// same tool with identical arguments (or the same target, for a tool that declares target arguments —
/// <see cref="ToolInvocationHints"/>) returned on <see cref="ToolInvocationOptions.MaxRepeatedResults"/> − 1 earlier
/// visits — each visit separated from the last by other calls — the model receives a <see cref="ToolCallRefusal"/>
/// (<see cref="ToolCallRefusalKind.RepeatedResult"/>) in its place. The <see cref="ToolInvocationOptions.MaxRefusedRepeats"/>-th
/// refusal of the same call, or the same number of such refusals in a row whatever the calls, ends the request (<see cref="FunctionInvocationContext.Terminate"/>) and says why.
/// </summary>
/// <remarks>
/// <para>
/// The typical cause is a working set larger than the context budget: with observation masking on
/// (<c>CompactionConfig.ObservationMaskingProtectedTokens</c>), each new read pushes an older one out, the placeholder
/// tells the model to call again, and the model rotates through the same reads until the step limit — or stops reading
/// and writes from memory. Masking only rewrites the request sent to the model, so this guard cannot ask whether a
/// result was masked; it counts the observable symptom instead, which also covers a model that simply forgot.
/// </para>
/// <para>
/// Consecutive identical calls are one visit — <see cref="RepeatedCallGuardMiddleware"/> handles those. A re-read whose
/// result changed (the file was edited in between) starts the count again, even when a later edit restores the earlier
/// content; a failure or a refusal does not count. A tool declared not
/// read-only (<see cref="ToolInvocationHints.IsReadOnly"/> is <c>false</c> — a command, a write) is not guarded: running
/// it again after other calls is not a re-read, and the same output (a check that still fails after an edit) is
/// information. The history is read from <see cref="FunctionInvocationContext.Messages"/>, so one instance serves every
/// conversation.
/// </para>
/// </remarks>
public sealed partial class RepeatedResultGuardMiddleware : IToolInvocationMiddleware
{
    private readonly ToolInvocationOptions _options;
    private readonly ILogger _logger;

    /// <summary>Creates the guard.</summary>
    /// <param name="options">Its threshold; defaults when null.</param>
    /// <param name="logger">Receives a line when a request is ended; optional.</param>
    public RepeatedResultGuardMiddleware(ToolInvocationOptions? options = null, ILogger<RepeatedResultGuardMiddleware>? logger = null)
    {
        _options = options ?? new ToolInvocationOptions();
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public async ValueTask<object?> InvokeAsync(FunctionInvocationContext context, ToolInvocationNext next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var max = ToolInvocationHints.IsReadOnly(context.Function) == false ? 0 : _options.MaxRepeatedResults;
        var name = context.Function.Name;
        var keyOf = ToolCallHistory.KeyFor(context.Function, out _);
        var arguments = context.CallContent?.Arguments ?? context.Arguments;
        var key = keyOf(name, arguments);
        var completed = max > 0
            ? ToolCallHistory.Completed(context.Messages, context.CallContent?.CallId)
            : [];

        // Nothing to compare against, or the call continues a run of the same call (one visit): just run it.
        if (completed.Count == 0
            || (keyOf(completed[^1].Call.Name, completed[^1].Call.Arguments) == key && !IsRefusedReRead(completed[^1].Result))
            || !completed.Any(c => keyOf(c.Call.Name, c.Call.Arguments) == key))
        {
            return await next(context, cancellationToken).ConfigureAwait(false);
        }

        var result = await next(context, cancellationToken).ConfigureAwait(false);
        if (result is ToolCallRefusal || ToolResultFailure.Of(result, _options) is not null)
        {
            return result;
        }

        var text = ToolCallHistory.ResultText(result);
        var visits = 1; // this one
        var refused = 0;
        var visitCounted = false;
        for (var i = completed.Count - 1; i >= 0; i--)
        {
            var (call, earlier) = completed[i];
            if (keyOf(call.Name, call.Arguments) != key)
            {
                visitCounted = false; // the visit before this one is another
                continue;
            }

            if (!IsSuccess(earlier))
            {
                refused += IsRefusedReRead(earlier) ? 1 : 0;
                continue;
            }

            if (!string.Equals(ToolCallHistory.ResultText(earlier.Result), text, StringComparison.Ordinal))
            {
                // The same question answered differently: the content changed, and what came before is not a re-read of what
                // is there now. Another question about the same target (target arguments) answers differently by itself.
                if (ToolCallHistory.Key(call.Name, call.Arguments) == ToolCallHistory.Key(name, arguments))
                {
                    break;
                }

                continue;
            }

            if (!visitCounted)
            {
                visits++;
                visitCounted = true;
            }
        }

        if (visits < max)
        {
            return result;
        }

        // A model that rotates through several reads is told once, not once per read: refusals right before this one count
        // whichever call they were for.
        var inARow = 0;
        while (inARow < completed.Count && IsRefusedReRead(completed[completed.Count - 1 - inARow].Result))
        {
            inARow++;
        }

        if (_options.MaxRefusedRepeats <= 0 || Math.Max(refused, inARow) + 1 < _options.MaxRefusedRepeats)
        {
            LogRefused(_logger, name, visits);
            return new ToolCallRefusal(
                ToolCallRefusalKind.RepeatedResult,
                $"'{name}' already returned this same result {visits - 1} times in this request and nothing changed it since. " +
                "Do not make this call again: work from what it returned, or, if that is no longer in the conversation, ask " +
                "for the part you need with other arguments. Then take the next step of the task.");
        }

        visits += refused;
        context.Terminate = true;
        LogEnded(_logger, name, visits);
        return new ToolCallRefusal(
            ToolCallRefusalKind.RepeatedResult,
            $"'{name}' returned this same result {visits} times in this request, each time after other calls. If earlier " +
            "results were masked, what this task needs at once does not fit the context budget (raise " +
            "ObservationMaskingProtectedTokens, or split the task); the request was stopped here rather than continue " +
            "without it.");
    }

    private static bool IsRefusedReRead(FunctionResultContent earlier) =>
        earlier.Result is ToolCallRefusal { Kind: ToolCallRefusalKind.RepeatedResult };

    private bool IsSuccess(FunctionResultContent earlier) =>
        earlier.Exception is null
        && earlier.Result is not ToolCallRefusal
        && ToolResultFailure.Of(earlier.Result, _options) is null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool {Tool} returned the same result on {Count} separate visits; the model was told to move on")]
    private static partial void LogRefused(ILogger logger, string tool, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool {Tool} returned the same result on {Count} separate visits; ending the request")]
    private static partial void LogEnded(ILogger logger, string tool, int count);
}
