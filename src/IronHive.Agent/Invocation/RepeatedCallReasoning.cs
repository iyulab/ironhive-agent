using Microsoft.Extensions.AI;

namespace IronHive.Agent.Invocation;

/// <summary>
/// Raises the reasoning level of the one request that follows a loop guard's refusal
/// (<see cref="ToolInvocationOptions.ReasoningWhenRepeating"/>). Sits beneath the function-invoking client, so it sees each
/// request of the tool loop; the level comes from the conversation, not from state, and goes back with the next request.
/// </summary>
internal sealed class RepeatedCallReasoning(IChatClient inner, ToolInvocationOptions settings) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sent = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        return base.GetResponseAsync(sent, Raise(sent, options), cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sent = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        return base.GetStreamingResponseAsync(sent, Raise(sent, options), cancellationToken);
    }

    private ChatOptions? Raise(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        // Only a level the caller set can be lower: without one the model reasons at its own default, which is not known here.
        if (settings.ReasoningWhenRepeating is not { } level
            || options?.Reasoning?.Effort is not { } current || current >= level
            || !JustRefusedForRepeating(messages))
        {
            return options;
        }

        var raised = options.Clone();
        raised.Reasoning = options.Reasoning.Clone();
        raised.Reasoning.Effort = level;
        return raised;
    }

    /// <summary>
    /// Whether the results the model is about to read, those of its latest round, hold a repetition refusal. A refusal that
    /// ended an earlier request is not one of them.
    /// </summary>
    private static bool JustRefusedForRepeating(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = messages.Count - 1; i >= 0 && messages[i].Role != ChatRole.Assistant && !ToolCallHistory.StartsRequest(messages[i]); i--)
        {
            if (messages[i].Contents.OfType<FunctionResultContent>().Any(r => r.Result is Mode.ToolCallRefusal
                {
                    Kind: Mode.ToolCallRefusalKind.RepeatedCall or Mode.ToolCallRefusalKind.RepeatedResult,
                }))
            {
                return true;
            }
        }

        return false;
    }
}
