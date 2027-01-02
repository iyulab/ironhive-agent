using System.Runtime.CompilerServices;
using IronHive.Agent.ErrorRecovery;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Invocation;

/// <summary>
/// Retries a model call that failed for a transient reason — the provider's gateway answered 502/504, the connection could
/// not be made or was reset, the response stream ended before it began — as long as nothing of that call has reached the
/// caller yet.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why:</b> a turn under function invocation makes many model calls. Without a retry, one gateway blip on the twentieth
/// call ends the whole turn and loses the tool work before it, where an HTTP client with retries (the convention of the
/// provider SDKs and of LiteLLM-based agents) would have carried on.
/// </para>
/// <para>
/// <b>What is retried:</b> what <see cref="ErrorRecoveryService"/> classifies as a network failure or a timeout,
/// <see cref="MaxRetries"/> times; and a provider that is busy (429, 503, 529), as often as fits <see cref="BusyPatience"/> — the same classification the agent loop already uses for a buffered call
/// (the IronProw gateway's view of transient statuses). A refusal (401/403/402, an invalid request, a context overflow) is
/// not. A streamed call is retried only when it fails <b>before its first update</b>; once an update has been passed on, a
/// retry would hand the caller a second beginning, so the failure propagates as before.
/// </para>
/// <para>
/// <b>Placement:</b> directly around the provider client, inside function invocation, so each model call of a turn is
/// retried on its own: <c>new TransientRetryChatClient(providerClient)</c> under the rest of the pipeline.
/// </para>
/// </remarks>
public sealed class TransientRetryChatClient : DelegatingChatClient
{
    private readonly IErrorRecoveryService _recovery;

    /// <summary>Creates the client.</summary>
    /// <param name="innerClient">The provider client whose calls are retried.</param>
    /// <param name="recovery">Classifies a failure; null uses an <see cref="ErrorRecoveryService"/> with default settings.</param>
    public TransientRetryChatClient(IChatClient innerClient, IErrorRecoveryService? recovery = null)
        : base(innerClient)
    {
        _recovery = recovery ?? new ErrorRecoveryService();
    }

    /// <summary>
    /// How many times a call that failed for a network reason or ran out of time is tried again. Default 1. 0 turns every retry
    /// off, that of a busy provider too.
    /// </summary>
    public int MaxRetries { get; init; } = 1;

    /// <summary>The longest wait before a retry of a network failure or a timeout; one that asks for longer is not retried. Default 30 s.</summary>
    public TimeSpan MaxDelay { get; init; } = DefaultLongestWait;

    /// <summary>
    /// How long, in all, one model call waits for a provider that answers that it is busy (429, 503, 529). Each wait is what the
    /// provider asks for, or else 1, 2, 4, … seconds; when it asks for more than is left, the failure is passed on at once.
    /// Default 30 s. A server that answers one request at a time, shared with others, may want more in an unattended run.
    /// </summary>
    public TimeSpan BusyPatience { get; init; } = DefaultLongestWait;

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var request = messages as IList<ChatMessage> ?? messages.ToList();
        var retries = new Retries(this);
        while (true)
        {
            try
            {
                return await base.GetResponseAsync(request, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (retries.Another(ex, cancellationToken, out var delay))
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = messages as IList<ChatMessage> ?? messages.ToList();
        var retries = new Retries(this);
        while (true)
        {
            var updates = base.GetStreamingResponseAsync(request, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                bool hasFirst;
                TimeSpan? retryAfter = null;
                try
                {
                    hasFirst = await updates.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (retries.Another(ex, cancellationToken, out var delay))
                {
                    hasFirst = false;
                    retryAfter = delay;
                }

                if (retryAfter is { } wait)
                {
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!hasFirst)
                {
                    yield break;
                }

                // From the first update on, the caller has seen this call: it is not retried.
                yield return updates.Current;
                while (await updates.MoveNextAsync().ConfigureAwait(false))
                {
                    yield return updates.Current;
                }
                yield break;
            }
            finally
            {
                await updates.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // What one model call has left of its retries.
    private sealed class Retries(TransientRetryChatClient client)
    {
        private int _blips;
        private int _busy;
        private TimeSpan _waited;

        // Retried: a failure the recovery service would wait out and retry. Never the caller's cancellation.
        public bool Another(Exception exception, CancellationToken cancellationToken, out TimeSpan delay)
        {
            delay = TimeSpan.Zero;
            if (cancellationToken.IsCancellationRequested || client.MaxRetries <= 0)
            {
                return false;
            }

            var analysis = client._recovery.AnalyzeException(exception);
            if (analysis.RecommendedAction is not (RecoveryAction.WaitAndRetry or RecoveryAction.Retry))
            {
                return false;
            }

            switch (analysis.Error.Category)
            {
                case ErrorCategory.RateLimit:
                    var left = client.BusyPatience - _waited;
                    if (left <= TimeSpan.Zero || analysis.Error.RetryAfter > left)
                    {
                        return false;
                    }

                    var backoff = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(_busy++, 10)));
                    delay = analysis.Error.RetryAfter ?? (backoff < left ? backoff : left);

                    // A provider that asks for no wait at all still gets a moment, and the count comes to an end.
                    delay = delay < ShortestWait ? ShortestWait : delay;
                    _waited += delay;
                    return true;

                case ErrorCategory.Network or ErrorCategory.Timeout:
                    delay = analysis.RetryDelay ?? TimeSpan.FromSeconds(1);
                    return delay <= client.MaxDelay && _blips++ < client.MaxRetries;

                default:
                    return false;
            }
        }
    }

    internal static readonly TimeSpan DefaultLongestWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShortestWait = TimeSpan.FromMilliseconds(100);
}
