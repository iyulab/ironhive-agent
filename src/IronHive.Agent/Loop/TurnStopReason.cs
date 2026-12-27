using Microsoft.Extensions.AI;

namespace IronHive.Agent.Loop;

/// <summary>
/// Why a turn ended, when it ended without an error. A turn that fails — an exception from the model or a tool, a usage
/// limit, cancellation, or <see cref="AgentOptions.MaxTurnDuration"/> passing — throws instead.
/// </summary>
public enum TurnStopReason
{
    /// <summary>The model finished its answer.</summary>
    Completed = 0,

    /// <summary>
    /// The model stopped at its output-token limit; the answer is cut off, or the tool call it was writing is — a model that
    /// keeps running into the limit inside a call is ended by the repeated-error guard with this reason.
    /// </summary>
    OutputLimit = 1,

    /// <summary>The provider's content filter stopped the answer.</summary>
    ContentFilter = 2,

    /// <summary>
    /// A tool step ended the request (<c>FunctionInvocationContext.Terminate</c> — for example the repeated-error guard);
    /// the turn ends on that tool's result without a final answer.
    /// </summary>
    ToolTerminated = 3,

    /// <summary>
    /// The model called tools the host runs itself (declaration-only tools); supply their results and call
    /// <c>ContinueAsync</c>.
    /// </summary>
    AwaitingHostTools = 4,

    /// <summary>
    /// The model was still calling tools when the function-invoking client's iteration limit was reached; the calls of
    /// the last round were not run.
    /// </summary>
    StepLimit = 5,

    /// <summary>
    /// The turn reached the iteration cap and <see cref="AgentOptions.WrapUpAtStepLimit"/>'s closing request finished it
    /// (<see cref="StepLimitWrapUp"/>): the answer or the final tool call came from that request.
    /// </summary>
    WrappedUp = 6,
}

internal static class TurnStopReasons
{
    /// <summary>The cap of the function-invocation middleware in <paramref name="client"/>'s chain, if it has one.</summary>
    public static int? MaximumIterationsOf(IChatClient client) =>
        client.GetService<FunctionInvokingChatClient>()?.MaximumIterationsPerRequest;

    /// <summary>
    /// The cap that applies to one turn: the smaller of the process-wide cap of <paramref name="client"/>'s function invocation
    /// and the turn's own (<see cref="TurnLimits.WithMaxIterations"/> on <paramref name="options"/>) — the turn's value counts only
    /// when the pipeline has a <see cref="TurnLimitChatClient"/> to enforce it, so a stop reason never claims a cap nobody applied.
    /// </summary>
    public static int? MaximumIterationsOf(IChatClient client, ChatOptions? options)
    {
        var process = MaximumIterationsOf(client);
        if (TurnLimits.MaxIterationsOf(options) is not { } turn || client.GetService<TurnLimitChatClient>() is null)
        {
            return process;
        }

        return process is { } ceiling ? Math.Min(ceiling, turn) : turn;
    }

    /// <summary>
    /// The turn's own cap on tool rounds (<see cref="TurnLimits.WithMaxIterations"/> on <paramref name="options"/>), when the
    /// pipeline has a <see cref="TurnLimitChatClient"/> to enforce it.
    /// </summary>
    public static int? TurnIterationsOf(IChatClient client, ChatOptions? options) =>
        TurnLimits.MaxIterationsOf(options) is { } turn && client.GetService<TurnLimitChatClient>() is not null ? turn : null;

    /// <summary>The tool rounds in <paramref name="messages"/>: assistant messages that call a tool.</summary>
    public static int ToolRounds(IEnumerable<ChatMessage> messages) =>
        messages.Count(m => m.Role == ChatRole.Assistant && m.Contents.OfType<FunctionCallContent>().Any());

    /// <summary>Classifies a turn from the messages it added to the history and the model's last finish reason.</summary>
    /// <param name="messages">The messages the turn added.</param>
    /// <param name="finishReason">The model's last finish reason.</param>
    /// <param name="tools">The tools the turn offered.</param>
    /// <param name="maximumIterations">
    /// The function-invocation middleware's cap on model calls with tools in one request, when there is one
    /// (<see cref="FunctionInvokingChatClient.MaximumIterationsPerRequest"/>). At the cap the middleware invokes the last
    /// round's calls and makes one more request <b>without tools</b>, so the turn ends on text with no call left
    /// unanswered — and reads as completed unless the rounds are counted against the cap.
    /// </param>
    /// <param name="turnIterations">
    /// The turn's own cap (<see cref="TurnIterationsOf"/>), counted with <paramref name="priorToolRounds"/>: the rounds
    /// earlier requests of the same turn ran (a turn that took a steer message runs more than one request).
    /// </param>
    /// <param name="priorToolRounds">Tool rounds of the turn before <paramref name="messages"/>.</param>
    public static TurnStopReason Classify(
        IEnumerable<ChatMessage> messages, ChatFinishReason? finishReason, IList<AITool>? tools, int? maximumIterations = null,
        int? turnIterations = null, int priorToolRounds = 0)
    {
        var turnMessages = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var last = turnMessages.Count > 0 ? turnMessages[^1] : null;
        if (last is not null && last.Role == ChatRole.Tool)
        {
            // The response that made the round's calls stopped at the output limit: the calls failed because the last one was
            // cut off, and a larger limit is what helps.
            return finishReason == ChatFinishReason.Length ? TurnStopReason.OutputLimit : TurnStopReason.ToolTerminated;
        }

        var answered = turnMessages.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.CallId).ToHashSet(StringComparer.Ordinal);
        var pending = turnMessages.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).Where(c => !answered.Contains(c.CallId)).ToList();
        if (pending.Count > 0)
        {
            var hostRun = (tools ?? [])
                .Where(t => t is AIFunctionDeclaration and not AIFunction)
                .Select(t => t.Name)
                .ToHashSet(StringComparer.Ordinal);
            return pending.All(c => hostRun.Contains(c.Name)) ? TurnStopReason.AwaitingHostTools : TurnStopReason.StepLimit;
        }

        var rounds = ToolRounds(turnMessages);
        if (tools is { Count: > 0 }
            && ((maximumIterations is { } cap && rounds >= cap)
                || (turnIterations is { } turnCap && rounds + priorToolRounds >= turnCap)))
        {
            return TurnStopReason.StepLimit;
        }

        if (finishReason == ChatFinishReason.Length)
        {
            return TurnStopReason.OutputLimit;
        }

        return finishReason == ChatFinishReason.ContentFilter ? TurnStopReason.ContentFilter : TurnStopReason.Completed;
    }
}
