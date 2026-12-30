using System.Runtime.CompilerServices;
using IronHive.Abstractions.Exceptions;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Context;

/// <summary>
/// Applies a <see cref="ContextManager"/>'s per-request reductions — tool-result compaction and observation masking
/// (<see cref="ContextManager.ReduceToolResults"/>) — to every model call, including each tool round inside one turn.
/// </summary>
/// <remarks>
/// <para>
/// The agent loops prepare history once per turn, before the first model call. The tool rounds that follow run inside
/// <see cref="FunctionInvokingChatClient"/>, which re-sends the growing message list on each round — out of the loop's
/// reach. Placed <b>inside</b> function invocation, this client sees each of those calls, so a turn made of one user
/// message and many tool rounds (reading a long document, walking a folder) is reduced on every round, not only before
/// the first. With <see cref="CompactionConfig.ObservationMaskingProtectedTokens"/> set, results older than the budget are
/// masked inside the turn. Only the request sent to the model is reduced; the history the caller keeps is unchanged.
/// </para>
/// <para>
/// With <see cref="Context.ContextManager.MakeRoomInsideTurn"/> on, a request that comes close to a known window is shortened before
/// it is sent: older tool results masked, then - if that is not enough - older conversation compacted, which may call the
/// summarizer, then - if the newest round alone is too large - its results shortened to their beginning and end. The turn's later rounds start from the shortened messages, so the prompt keeps its beginning.
/// How close is judged with the size the provider reported for the request before, not with the local count alone.
/// </para>
/// <para>
/// Two ways to give it its manager. Building the pipeline yourself: <c>.UseFunctionInvocation().UseToolRoundContext(cm)</c>.
/// Building it before the manager exists (a <c>ChatClientFactory</c> decorator shared by every client it creates):
/// <c>.UseFunctionInvocation().UseToolRoundContext()</c> — unbound, it passes requests through unchanged — and the agent loop
/// binds its own <see cref="ContextManager"/> when it is constructed (<see cref="Bind"/>, found through
/// <see cref="IChatClient.GetService"/>).
/// </para>
/// <para>
/// With <see cref="Context.ContextManager.CompactOnOverflow"/> on, this is also where an overflow is caught: a call that
/// fails with <see cref="ContextOverflowException"/> is compacted once by the manager (a summarizing compaction, the one
/// LLM call this client may cause), the window is learned from the error, and the call is retried once; a second overflow
/// propagates. A streaming call is retried only if the failure came before its first update. The compacted prefix is
/// reused for the turn's later tool rounds, which re-send the same messages plus the new ones, so one overflow compacts once.
/// </para>
/// </remarks>
public sealed class ToolRoundContextChatClient : DelegatingChatClient
{
    private ContextManager? _contextManager;

    // The messages a shortening replaced, and what replaced them. A later call whose messages start with the same instances
    // (the next tool round of the turn) sends the replacement plus its new tail instead. CrowdedAt: the size a shortening for
    // room could not get below its trigger, so that it is not tried again on every round.
    private (ChatMessage[] Original, IReadOnlyList<ChatMessage> Shortened, int? CrowdedAt)? _shortened;

    /// <summary>Creates the client unbound: requests pass through unchanged until <see cref="Bind"/>.</summary>
    public ToolRoundContextChatClient(IChatClient innerClient)
        : base(innerClient)
    { }

    /// <summary>Creates the client bound to <paramref name="contextManager"/>.</summary>
    public ToolRoundContextChatClient(IChatClient innerClient, ContextManager contextManager)
        : base(innerClient)
    {
        _contextManager = contextManager ?? throw new ArgumentNullException(nameof(contextManager));
        contextManager.AttachOverflowHandler();
    }

    /// <summary>The manager whose reductions are applied, or <c>null</c> while unbound.</summary>
    public ContextManager? ContextManager => _contextManager;

    /// <summary>
    /// Binds the manager whose reductions this client applies. The agent loops call this with their own manager when a
    /// pipeline built before it contains this client. Binding the same manager again does nothing.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Already bound to a different manager — one pipeline serves one loop's context; reusing it for a second loop would
    /// reduce that loop's requests by the first loop's settings.
    /// </exception>
    public void Bind(ContextManager contextManager)
    {
        ArgumentNullException.ThrowIfNull(contextManager);
        var previous = Interlocked.CompareExchange(ref _contextManager, contextManager, null);
        if (previous is null)
        {
            contextManager.AttachOverflowHandler();
        }
        else if (!ReferenceEquals(previous, contextManager))
        {
            throw new InvalidOperationException(
                "This chat client's ToolRoundContextChatClient is already bound to another loop's ContextManager. " +
                "Create a chat client per loop (IChatClientFactory creates one per call).");
        }
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (request, original) = await PrepareAsync(messages, options, cancellationToken);
        ChatResponse response;
        try
        {
            response = await base.GetResponseAsync(request, options, cancellationToken);
        }
        catch (ContextOverflowException overflow) when (_contextManager is { CompactOnOverflow: true })
        {
            request = await CompactAfterOverflowAsync(original, request, overflow, options, cancellationToken);
            response = await base.GetResponseAsync(request, options, cancellationToken);
        }

        Observe(request, options, response.Usage?.InputTokenCount);
        return response;
    }

    private void Observe(IReadOnlyList<ChatMessage> sent, ChatOptions? options, long? inputTokens)
    {
        if (_contextManager is { MakeRoomInsideTurn: true } manager && inputTokens is > 0 and var reported)
        {
            manager.ObserveInputTokens(sent, manager.CountFixedTokens(options), reported);
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (request, original) = await PrepareAsync(messages, options, cancellationToken);
        var updates = base.GetStreamingResponseAsync(request, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            bool any;
            try
            {
                any = await updates.MoveNextAsync();
            }
            catch (ContextOverflowException overflow) when (_contextManager is { CompactOnOverflow: true })
            {
                // Nothing has been yielded yet, so the call can still be made again as if it were the first.
                await updates.DisposeAsync();
                request = await CompactAfterOverflowAsync(original, request, overflow, options, cancellationToken);
                updates = base.GetStreamingResponseAsync(request, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
                any = await updates.MoveNextAsync();
            }

            if (!any)
            {
                yield break;
            }

            long? inputTokens = null;
            do
            {
                foreach (var usage in updates.Current.Contents.OfType<UsageContent>())
                {
                    inputTokens = Math.Max(inputTokens ?? 0, usage.Details.InputTokenCount ?? 0);
                }

                yield return updates.Current;
            }
            while (await updates.MoveNextAsync());

            Observe(request, options, inputTokens);
        }
        finally
        {
            await updates.DisposeAsync();
        }
    }

    private async ValueTask<(IReadOnlyList<ChatMessage> Request, IReadOnlyList<ChatMessage> Original)> PrepareAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
    {
        var original = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        if (_contextManager is not { } manager)
        {
            return (original, original);
        }

        var list = original;
        int? crowdedAt = null;
        if (_shortened is { } previous && StartsWith(original, previous.Original))
        {
            list = [.. previous.Shortened, .. original.Skip(previous.Original.Length)];
            crowdedAt = previous.CrowdedAt;
        }

        list = manager.ReduceToolResults(list);
        if (manager.MakeRoomInsideTurn
            && await manager.MakeRoomAsync(list, manager.CountFixedTokens(options), crowdedAt, cancellationToken) is { } room)
        {
            _shortened = ([.. original], room.Messages, room.CrowdedAt);
            list = room.Messages;
        }

        return (list, original);
    }

    private async Task<IReadOnlyList<ChatMessage>> CompactAfterOverflowAsync(
        IReadOnlyList<ChatMessage> original, IEnumerable<ChatMessage> sent, ContextOverflowException overflow,
        ChatOptions? options, CancellationToken cancellationToken)
    {
        var compacted = await _contextManager!.CompactAfterOverflowAsync(
            sent as IReadOnlyList<ChatMessage> ?? [.. sent], overflow, cancellationToken, _contextManager.CountFixedTokens(options));
        _shortened = ([.. original], compacted, null);
        return compacted;
    }

    private static bool StartsWith(IReadOnlyList<ChatMessage> messages, ChatMessage[] prefix)
    {
        if (messages.Count < prefix.Length)
        {
            return false;
        }

        for (var i = 0; i < prefix.Length; i++)
        {
            if (!ReferenceEquals(messages[i], prefix[i]))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// <see cref="ChatClientBuilder"/> registration for <see cref="ToolRoundContextChatClient"/>.
/// </summary>
public static class ToolRoundContextChatClientBuilderExtensions
{
    /// <summary>
    /// Reduces every model call's tool results with <paramref name="contextManager"/> — call it <b>after</b>
    /// <c>UseFunctionInvocation()</c> so it sits inside function invocation and sees each tool round of a turn.
    /// Pass the same <see cref="ContextManager"/> the agent loop uses.
    /// </summary>
    public static ChatClientBuilder UseToolRoundContext(this ChatClientBuilder builder, ContextManager contextManager)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(contextManager);
        return builder.Use(inner => new ToolRoundContextChatClient(inner, contextManager));
    }

    /// <summary>
    /// Adds an unbound <see cref="ToolRoundContextChatClient"/> — for a pipeline built before the loop's manager exists
    /// (a chat client factory's decorator). The agent loop constructed over the resulting client binds its own
    /// <see cref="ContextManager"/>. Call it <b>after</b> <c>UseFunctionInvocation()</c>.
    /// </summary>
    public static ChatClientBuilder UseToolRoundContext(this ChatClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use(inner => new ToolRoundContextChatClient(inner));
    }
}
