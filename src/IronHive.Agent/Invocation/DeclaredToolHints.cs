namespace IronHive.Agent.Invocation;

/// <summary>
/// What an MCP server says about one of its tools: the four behaviour annotations of the protocol, as the server wrote them.
/// Read them with <see cref="ToolInvocationHints.GetDeclaredHints"/>; an approver receives them as
/// <see cref="Mode.ApprovalRequest.DeclaredHints"/>.
/// </summary>
/// <remarks>
/// A value the server did not write is <c>null</c>, not the protocol's default for it: "the server did not say" and "the
/// server says so" are different answers to the person deciding. They are the server's own words and nothing verified them -
/// a reason to ask about a call, never a reason not to.
/// </remarks>
public sealed record DeclaredToolHints
{
    /// <summary>Whether the tool only reads (<c>readOnlyHint</c>).</summary>
    public bool? ReadOnly { get; init; }

    /// <summary>Whether the tool may delete or overwrite, rather than only add (<c>destructiveHint</c>).</summary>
    public bool? Destructive { get; init; }

    /// <summary>Whether calling the tool again with the same arguments changes nothing more (<c>idempotentHint</c>).</summary>
    public bool? Idempotent { get; init; }

    /// <summary>Whether the tool reaches things outside the server's own domain, such as the web (<c>openWorldHint</c>).</summary>
    public bool? OpenWorld { get; init; }
}
