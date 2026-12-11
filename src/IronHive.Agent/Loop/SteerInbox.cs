using Microsoft.Extensions.AI;

namespace IronHive.Agent.Loop;

/// <summary>
/// Messages a running turn accepted through <see cref="AgentLoop.Steer"/> and has not applied yet. Open from the start of a
/// turn until the turn would end with nothing waiting: accepting a message and ending the turn are one decision under one
/// lock, so a message accepted while the last answer streams still gets its round.
/// </summary>
internal sealed class SteerInbox
{
    /// <summary>Marks a steer message in the history, so turn-scoped readers do not take it for the start of a turn.</summary>
    internal const string MessageMarker = "ironhive.steer";

    /// <summary>
    /// The inbox of the turn whose model request is running on this flow. Tools run inside that request (in the
    /// function-invoking client), so the tool pipeline finds the turn without anything added to the request itself.
    /// </summary>
    private static readonly AsyncLocal<SteerInbox?> Ambient = new();

    private readonly object _gate = new();
    private readonly List<ChatMessage> _pending = [];
    private bool _open;
    private volatile bool _hasPending;

    /// <summary>
    /// True when the request that ran last was ended by this inbox (<see cref="EndRoundIfSteered"/>) rather than by a tool or
    /// a guard: only then is another pass the turn's to take.
    /// </summary>
    private volatile bool _endedRound;

    /// <summary>A turn starts: messages are accepted from now on.</summary>
    public void Open()
    {
        lock (_gate)
        {
            _open = true;
            _pending.Clear();
            _hasPending = false;
        }
    }

    /// <summary>Accepts <paramref name="message"/> for the running turn; false when no turn is running.</summary>
    public bool TryAdd(ChatMessage message)
    {
        lock (_gate)
        {
            if (!_open)
            {
                return false;
            }

            _pending.Add(Mark(message));
            _hasPending = true;
            return true;
        }
    }

    /// <summary>
    /// The turn would end here. With nothing waiting the inbox closes and the result is empty; otherwise the waiting
    /// messages are handed over (the turn runs another round with them) and the inbox stays open.
    /// </summary>
    public IReadOnlyList<ChatMessage> CloseOrTake()
    {
        lock (_gate)
        {
            if (_pending.Count == 0)
            {
                _open = false;
                return [];
            }

            return Drain();
        }
    }

    /// <summary>The turn ended without finishing (an exception, a cancellation): closes and hands over what was not applied.</summary>
    public IReadOnlyList<ChatMessage> Close()
    {
        lock (_gate)
        {
            _open = false;
            return Drain();
        }
    }

    /// <summary>Starts <paramref name="request"/> with this inbox as the running turn's, for the tools it runs.</summary>
    public Task<T> Around<T>(Func<Task<T>> request)
    {
        _endedRound = false;
        var prior = Ambient.Value;
        Ambient.Value = this;
        try
        {
            return request();
        }
        finally
        {
            Ambient.Value = prior;
        }
    }

    /// <summary><paramref name="stream"/>, each step of it run with this inbox as the running turn's.</summary>
    public async IAsyncEnumerable<T> Around<T>(
        IAsyncEnumerable<T> stream, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        _endedRound = false;
        await using var steps = stream.GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            bool more;
            var prior = Ambient.Value;
            Ambient.Value = this;
            try
            {
                more = await steps.MoveNextAsync().ConfigureAwait(false);
            }
            finally
            {
                Ambient.Value = prior;
            }

            if (!more)
            {
                yield break;
            }

            yield return steps.Current;
        }
    }

    /// <summary>
    /// A tool call starts: returns the inbox of the turn whose request runs it, and hides that inbox from everything the
    /// call runs (the change stays inside the calling async method), so a pipeline nested in the tool — a delegated agent,
    /// another loop — never ends its rounds for the outer turn's message.
    /// </summary>
    internal static SteerInbox? EnterToolCall()
    {
        var inbox = Ambient.Value;
        Ambient.Value = null;
        return inbox;
    }

    /// <summary>
    /// Ends the tool round after its last call when a steer message waits for <paramref name="inbox"/>'s turn
    /// (<see cref="FunctionInvocationContext.Terminate"/>). Only the last call: the function-invoking client does not run
    /// the calls after a terminating one, and a call left without a result is a request the provider rejects.
    /// </summary>
    internal static void EndRoundIfSteered(SteerInbox? inbox, FunctionInvocationContext context)
    {
        if (inbox is { _hasPending: true }
            && !context.Terminate
            && context.FunctionCallIndex == context.FunctionCount - 1)
        {
            context.Terminate = true;
            inbox._endedRound = true;
        }
    }

    /// <summary>
    /// Whether the turn may run another pass for steer messages after a request that produced <paramref name="produced"/>
    /// and ended with <paramref name="stopReason"/>: not when calls are left without a result (they are the host's to
    /// answer, or the request ran out of rounds), not when the turn's rounds are spent, and not when a tool or a guard —
    /// not this inbox — ended the request.
    /// </summary>
    public bool MayContinueAfter(IEnumerable<ChatMessage> produced, TurnStopReason stopReason)
    {
        var messages = produced as IReadOnlyList<ChatMessage> ?? [.. produced];
        var answered = messages.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.CallId).ToHashSet(StringComparer.Ordinal);
        if (messages.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).Any(c => !answered.Contains(c.CallId)))
        {
            return false;
        }

        return stopReason switch
        {
            TurnStopReason.ToolTerminated => _endedRound,
            TurnStopReason.StepLimit or TurnStopReason.WrappedUp or TurnStopReason.AwaitingHostTools => false,
            _ => true,
        };
    }

    /// <summary>True for a message a turn took through <see cref="AgentLoop.Steer"/>.</summary>
    internal static bool IsSteer(ChatMessage message)
        => message.AdditionalProperties?.ContainsKey(MessageMarker) == true;

    private List<ChatMessage> Drain()
    {
        var taken = new List<ChatMessage>(_pending);
        _pending.Clear();
        _hasPending = false;
        return taken;
    }

    private static ChatMessage Mark(ChatMessage message)
    {
        var copy = message.Clone();
        copy.AdditionalProperties = copy.AdditionalProperties?.Clone() ?? [];
        copy.AdditionalProperties[MessageMarker] = true;
        return copy;
    }
}
