namespace IronHive.Agent.Mode;

/// <summary>
/// What an "always approve" answer to one call covers: the things that have to be allowed for a call like it to run without
/// a question. The same value says what is offered, what is remembered and what a later call is held against, so the three
/// cannot drift apart.
/// </summary>
/// <param name="Description">What it covers, for the person deciding, as the end of "always approve ..." - for example
/// "this tool for files in /work/notes".</param>
/// <param name="Items">Every thing the call needs allowed; the call is covered when all of them are remembered. Usually one.
/// A command line made of several commands has one for each, so allowing "a &amp;&amp; b" also covers "b" alone, and "a &amp;&amp; c"
/// is still asked.</param>
public sealed record ApprovalScope(string Description, IReadOnlyList<ApprovalScopeItem> Items)
{
    /// <summary>Creates a scope of one item.</summary>
    /// <param name="key">See <see cref="ApprovalScopeItem"/>.</param>
    /// <param name="label">See <see cref="ApprovalScopeItem"/>.</param>
    /// <param name="description">See <see cref="Description"/>.</param>
    public static ApprovalScope Of(string key, string label, string description) => new(description, [new ApprovalScopeItem(key, label)]);
}

/// <summary>One thing a person can allow for the calls to come.</summary>
/// <param name="Key">Its identity, compared character for character. Put everything that limits it in here (the tool, the
/// folder, the server): two calls with the same key are covered by the same answer.</param>
/// <param name="Label">What it is, for a list of what is allowed.</param>
public sealed record ApprovalScopeItem(string Key, string Label);

/// <summary>One thing that is allowed now (<see cref="ApprovalMemory.List"/>).</summary>
/// <param name="Key">What <see cref="ApprovalMemory.Forget"/> takes.</param>
/// <param name="Label">What it is, for a person.</param>
/// <param name="At">When it was allowed.</param>
public sealed record RememberedApproval(string Key, string Label, DateTimeOffset At);

/// <summary>
/// What a person allowed for the calls to come. It lasts as long as this object does and is written nowhere: keep one for
/// each thing an answer is meant to last for - a request, a conversation, the process. Safe to use from several threads.
/// </summary>
/// <param name="time">The clock <see cref="RememberedApproval.At"/> is read from; the system's when null.</param>
public sealed class ApprovalMemory(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _sync = new();

    // In the order they were allowed.
    private readonly List<RememberedApproval> _items = [];

    /// <summary>Whether everything <paramref name="scope"/> needs is allowed. A scope with no items never is.</summary>
    public bool Covers(ApprovalScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        lock (_sync)
        {
            return scope.Items.Count > 0 && scope.Items.All(item => IndexOf(item.Key) >= 0);
        }
    }

    /// <summary>Allows everything <paramref name="scope"/> names; what is allowed already stays as it was.</summary>
    public void Remember(ApprovalScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        lock (_sync)
        {
            foreach (var item in scope.Items)
            {
                if (IndexOf(item.Key) < 0)
                {
                    _items.Add(new RememberedApproval(item.Key, item.Label, _time.GetUtcNow()));
                }
            }
        }
    }

    /// <summary>What is allowed now, oldest first.</summary>
    public IReadOnlyList<RememberedApproval> List()
    {
        lock (_sync)
        {
            return [.. _items];
        }
    }

    /// <summary>Takes one permission back; the next call that needs it is asked about. False when it was not there.</summary>
    /// <param name="key">The <see cref="RememberedApproval.Key"/>.</param>
    public bool Forget(string key)
    {
        lock (_sync)
        {
            var index = IndexOf(key);
            if (index < 0)
            {
                return false;
            }

            _items.RemoveAt(index);
            return true;
        }
    }

    /// <summary>Takes every permission back.</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _items.Clear();
        }
    }

    private int IndexOf(string key) => _items.FindIndex(i => string.Equals(i.Key, key, StringComparison.Ordinal));
}
