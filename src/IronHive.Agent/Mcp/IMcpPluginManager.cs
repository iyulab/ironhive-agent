using Microsoft.Extensions.AI;

namespace IronHive.Agent.Mcp;

/// <summary>
/// Manages MCP (Model Context Protocol) plugin connections.
/// </summary>
public interface IMcpPluginManager : IAsyncDisposable
{
    /// <summary>
    /// Gets all currently connected plugin names.
    /// </summary>
    IReadOnlyCollection<string> ConnectedPlugins { get; }

    /// <summary>
    /// The plugins that are wanted but not connected, with why and when the next attempt is due: a plugin whose
    /// <see cref="ConnectAsync"/> failed, or that was found lost and could not be reconnected, and whose
    /// <see cref="McpPluginConfig.AutoReconnect"/> is on. <see cref="ReconnectPendingAsync"/> works through it.
    /// </summary>
    IReadOnlyDictionary<string, McpPluginPending> PendingPlugins { get; }

    /// <summary>
    /// Connects to an MCP server.
    /// </summary>
    /// <param name="name">Unique name for this plugin</param>
    /// <param name="config">Plugin configuration</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task ConnectAsync(string name, McpPluginConfig config, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tries every plugin in <see cref="PendingPlugins"/> whose next attempt is due. A plugin that connects leaves
    /// <see cref="PendingPlugins"/> and raises <see cref="PluginConnected"/>; one that fails again is tried later (the wait
    /// doubles from 5 seconds to 5 minutes) and raises <see cref="PluginConnectionFailed"/>. Cheap when nothing is pending.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The names that connected in this call</returns>
    Task<IReadOnlyList<string>> ReconnectPendingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops a plugin's connection and connects it again with the configuration it was connected with, now. A plugin whose
    /// <see cref="McpPluginConfig.AutoReconnect"/> is off is left alone. If the new connection fails the plugin becomes
    /// pending (<see cref="PendingPlugins"/>).
    /// </summary>
    /// <param name="name">Plugin name, connected or pending</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True when the plugin is connected afterwards</returns>
    Task<bool> ReconnectAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Disconnects a specific plugin. A pending plugin is forgotten.
    /// </summary>
    /// <param name="name">Plugin name to disconnect</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task DisconnectAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Disconnects all plugins.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    Task DisconnectAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all tools from all connected plugins as AITools.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of AI tools from all plugins</returns>
    Task<IReadOnlyList<AITool>> GetToolsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets tools from a specific plugin.
    /// </summary>
    /// <param name="pluginName">Plugin name</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of AI tools from the plugin</returns>
    Task<IReadOnlyList<AITool>> GetToolsAsync(string pluginName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether <paramref name="toolName"/> is a tool a connected plugin listed (through <see cref="GetToolsAsync(CancellationToken)"/>
    /// or <see cref="GetToolsAsync(string, CancellationToken)"/>). MCP tools keep the names their servers give them, so this — not a
    /// name prefix — is how a permission policy tells an MCP tool from a built-in one (<c>ToolCallPolicy</c>'s <c>isMcpTool</c>).
    /// </summary>
    bool IsMcpTool(string toolName);

    /// <summary>
    /// Whether <paramref name="toolName"/> is a tool whose server declares it read-only (<c>readOnlyHint: true</c>) <b>and</b> whose
    /// plugin is trusted for that claim (<see cref="McpPluginConfig.TrustReadOnlyHints"/>). A hint is the server's statement about
    /// itself, so it counts only from a plugin the host named; a name listed by several plugins counts only when every one of them
    /// qualifies. Reads the last listing (<see cref="GetToolsAsync(CancellationToken)"/>). The default says <c>false</c>, so a manager
    /// that does not implement it trusts nothing.
    /// </summary>
    bool IsTrustedReadOnly(string toolName) => false;

    /// <summary>
    /// The <c>instructions</c> each connected plugin's server returned when it was connected, by plugin name - only plugins whose
    /// server returned non-blank text and whose <see cref="McpPluginConfig.ServerInstructions"/> is on. A reconnect replaces the
    /// entry with what the server says then; a disconnected plugin has none. The default is empty, so a manager that does not
    /// implement it offers nothing.
    /// </summary>
    IReadOnlyDictionary<string, string> ServerInstructions => EmptyInstructions;

    private static readonly IReadOnlyDictionary<string, string> EmptyInstructions = new Dictionary<string, string>();

    /// <summary>
    /// Calls a tool on a specific plugin.
    /// </summary>
    /// <param name="pluginName">Plugin name</param>
    /// <param name="toolName">Tool name</param>
    /// <param name="arguments">Tool arguments</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Tool result content</returns>
    Task<McpToolResult> CallToolAsync(
        string pluginName,
        string toolName,
        IDictionary<string, object?>? arguments,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks if a connected plugin is healthy and responsive.
    /// </summary>
    /// <param name="pluginName">Plugin name to check</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if plugin responds within timeout, false otherwise</returns>
    Task<bool> IsHealthyAsync(string pluginName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Event raised when a plugin is connected.
    /// </summary>
    event EventHandler<McpPluginEventArgs>? PluginConnected;

    /// <summary>
    /// Event raised when a plugin is disconnected.
    /// </summary>
    event EventHandler<McpPluginEventArgs>? PluginDisconnected;

    /// <summary>
    /// Event raised when an attempt to connect a plugin fails (<see cref="McpPluginEventArgs.ErrorMessage"/> says why) -
    /// the first attempt and each retry.
    /// </summary>
    event EventHandler<McpPluginEventArgs>? PluginConnectionFailed;

    /// <summary>
    /// Event raised when tools list changes on a plugin.
    /// </summary>
    event EventHandler<McpPluginEventArgs>? ToolsChanged;

    /// <summary>
    /// Raised when a call is released to wait for a person's answer (<see cref="IMcpElicitationHandler.DeferAfter"/>): the entry
    /// is what <see cref="ReissueAsync"/> needs. A manager that never releases a call does not raise it.
    /// </summary>
    event EventHandler<McpAwaitingInputEventArgs>? CallAwaitingInput
    {
        add { }
        remove { }
    }

    /// <summary>
    /// Raised when a server reports one of its URL-mode elicitations complete (<c>notifications/elicitation/complete</c>) - the
    /// person finished the step somewhere no host heard of. A wait still open inside its turn is ended by the manager itself and
    /// the call is sent again; the event is for what the manager does not hold: a call that was released
    /// (<see cref="CallAwaitingInput"/>), which only its host can send again (<see cref="ReissueAsync"/>). It is raised for every
    /// such notification whether or not a call waits on it, so a host ignores one it does not know. A manager that does not hear
    /// servers' notifications never raises it.
    /// </summary>
    event EventHandler<McpElicitationCompletedEventArgs>? ElicitationCompleted
    {
        add { }
        remove { }
    }

    /// <summary>
    /// Sends a released call again with the person's answers: the stored arguments and the server's <c>requestState</c>, plus one
    /// answer per request the server asked (<c>cancel</c> for one without an answer). The server judges the answer and the state;
    /// its reply, or a refusal of a state it no longer honours, is the result; a second question ends as awaiting again. The same
    /// guard as for <see cref="CallToolAsync"/> applies.
    /// </summary>
    /// <param name="awaiting">The entry of the released call, possibly from an earlier session.</param>
    /// <param name="answers">The answers by the keys of <see cref="McpAwaitingInput.Requests"/>.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task<McpToolResult> ReissueAsync(
        McpAwaitingInput awaiting, IReadOnlyDictionary<string, ModelContextProtocol.Protocol.ElicitResult> answers, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This plugin manager does not release calls to wait for a person.");
}

/// <summary>
/// Configuration for an MCP plugin.
/// </summary>
public record McpPluginConfig
{
    /// <summary>
    /// Transport type (stdio, http).
    /// </summary>
    public McpTransportType Transport { get; init; } = McpTransportType.Stdio;

    /// <summary>
    /// Command to execute (for stdio transport).
    /// </summary>
    public string? Command { get; init; }

    /// <summary>
    /// Command arguments (for stdio transport).
    /// </summary>
    public IReadOnlyList<string>? Arguments { get; init; }

    /// <summary>
    /// Environment variables for the process, on top of the ones it inherits. A variable named here is passed even when
    /// <see cref="McpPluginManager.WithheldEnvironmentVariables"/> lists it.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>
    /// Names of this app's environment variables the process inherits although
    /// <see cref="McpPluginManager.WithheldEnvironmentVariables"/> lists them (for stdio transport): a server that calls a
    /// provider with the app's own key. In a plugin file: <c>inheritEnv</c>. The names only, so no key is written in the file.
    /// </summary>
    public IReadOnlyList<string>? InheritedEnvironment { get; init; }

    /// <summary>
    /// Working directory for the process.
    /// </summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// HTTP endpoint URL (for http transport).
    /// </summary>
    public string? Url { get; init; }

    /// <summary>
    /// Additional HTTP headers sent with every request (for http transport).
    /// </summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>
    /// Headers whose value is read from a source before every HTTP request instead of fixed at connect time (for http
    /// transport) - a credential that expires and is refreshed elsewhere. In a plugin file: <c>headerSources</c>, each
    /// <c>env:NAME</c> or <c>file:PATH</c>, optionally after a scheme word (<see cref="McpHeaderSources"/>). A header name may be in <see cref="Headers"/> or
    /// here, not both.
    /// </summary>
    public IReadOnlyDictionary<string, IMcpHeaderValueSource>? HeaderSources { get; init; }

    /// <summary>
    /// How a person signs in to an HTTP server that protects itself (the <c>oauth</c> block). An HTTP entry with no
    /// block, no <see cref="Headers"/> and no <see cref="HeaderSources"/> signs in the same way when the server asks;
    /// a manager with no <see cref="McpPluginManager.SignIn"/> refuses an entry that carries the block.
    /// </summary>
    public McpOAuthConfig? OAuth { get; init; }

    /// <summary>
    /// Whether the manager connects this plugin again when it could not be connected or was lost
    /// (<see cref="IMcpPluginManager.PendingPlugins"/>, <see cref="IMcpPluginManager.ReconnectPendingAsync"/>). On by default.
    /// </summary>
    public bool AutoReconnect { get; init; } = true;

    /// <summary>
    /// Whether the tool-call permission policy believes this server's <c>readOnlyHint</c>: a tool the server declares read-only
    /// is allowed without an approval when no permission rule speaks about it (<see cref="IMcpPluginManager.IsTrustedReadOnly"/>).
    /// Off by default - a server declaring itself harmless is a claim, and trusting it is the host's decision per server. A
    /// <c>Deny</c> rule, an explicit <c>Ask</c>/<c>Allow</c> rule on the tool's name, and a <c>Deny</c> default action all still win;
    /// <c>destructiveHint</c> and the other annotations are not read.
    /// </summary>
    public bool TrustReadOnlyHints { get; init; }

    /// <summary>
    /// Whether the text the server returns as <c>instructions</c> when it is connected (how to use the server and its tools)
    /// is offered to the model (<see cref="IMcpPluginManager.ServerInstructions"/>, added to the system instructions by
    /// <see cref="McpServerInstructions"/>). On by default - the server's tool descriptions reach the model the same way. Turn it
    /// off for a server whose own words the host does not want in front of the model. In a plugin file: <c>serverInstructions</c>.
    /// </summary>
    public bool ServerInstructions { get; init; } = true;

    /// <summary>
    /// Connection timeout in milliseconds.
    /// </summary>
    public int TimeoutMs { get; init; } = 30000;
}

/// <summary>
/// A plugin that is wanted but not connected.
/// </summary>
/// <param name="LastError">Why the last attempt failed</param>
/// <param name="Attempts">How many attempts have failed</param>
/// <param name="NextAttempt">When <see cref="IMcpPluginManager.ReconnectPendingAsync"/> tries it next</param>
public sealed record McpPluginPending(string LastError, int Attempts, DateTimeOffset NextAttempt);

/// <summary>
/// MCP transport types.
/// </summary>
public enum McpTransportType
{
    /// <summary>
    /// Standard I/O transport (spawns a process).
    /// </summary>
    Stdio,

    /// <summary>
    /// HTTP/SSE transport.
    /// </summary>
    Http
}

/// <summary>
/// Result from an MCP tool call.
/// </summary>
public record McpToolResult
{
    /// <summary>
    /// Text content of the result.
    /// </summary>
    public string? Content { get; init; }

    /// <summary>
    /// The images the result carried, in order (its <c>image</c> blocks). <see cref="Content"/> holds the text only.
    /// </summary>
    public IReadOnlyList<DataContent> Images { get; init; } = [];

    /// <summary>
    /// Whether the tool execution resulted in an error.
    /// </summary>
    public bool IsError { get; init; }

    /// <summary>
    /// Structured content (if available).
    /// </summary>
    public object? StructuredContent { get; init; }

    /// <summary>
    /// Whether the server answered the call. An error result with <see cref="McpCallDelivery.Answered"/> is the server's own
    /// verdict (the call failed); with <see cref="McpCallDelivery.NoAnswer"/> the request may have reached the server and nothing
    /// says what it did; with <see cref="McpCallDelivery.NotSent"/> the server never saw it. A result built outside
    /// <see cref="IMcpPluginManager"/> says <see cref="McpCallDelivery.Unspecified"/>.
    /// </summary>
    public McpCallDelivery Delivery { get; init; }

    /// <summary>
    /// Set when the call did not finish because the server asked a person something and the handler released the call instead
    /// of waiting for the answer (<see cref="IMcpElicitationHandler.DeferAfter"/>): the call is <em>awaiting</em>, not failed.
    /// Everything needed to send it again once the person has answered is in the entry. <see cref="IsError"/> is <c>false</c> and
    /// <see cref="Content"/> is a placeholder for the model: a host that opts in checks this member <em>before</em> reading
    /// <see cref="Content"/> as the tool's output.
    /// </summary>
    public McpAwaitingInput? AwaitingInput { get; init; }

    /// <summary>
    /// Creates the result of a call that is waiting for a person's answer.
    /// </summary>
    public static McpToolResult Awaiting(McpAwaitingInput awaiting) => new()
    {
        Content = $"The call to '{awaiting.ToolName}' is waiting for the person's answer and has not run yet (awaiting_input).",
        IsError = false,
        AwaitingInput = awaiting,
        Delivery = McpCallDelivery.Answered
    };

    /// <summary>
    /// Creates a successful result.
    /// </summary>
    public static McpToolResult Success(string content, object? structuredContent = null) => new()
    {
        Content = content,
        IsError = false,
        StructuredContent = structuredContent,
        Delivery = McpCallDelivery.Answered
    };

    /// <summary>
    /// Creates an error result.
    /// </summary>
    public static McpToolResult Error(string errorMessage) => new()
    {
        Content = errorMessage,
        IsError = true
    };

    /// <summary>
    /// Creates an error result that says whether the server answered.
    /// </summary>
    public static McpToolResult Error(string errorMessage, McpCallDelivery delivery) => new()
    {
        Content = errorMessage,
        IsError = true,
        Delivery = delivery
    };
}

/// <summary>
/// Whether the server answered an MCP tool call (<see cref="McpToolResult.Delivery"/>). The values are fixed: a stored or
/// serialized result keeps its meaning across versions.
/// </summary>
public enum McpCallDelivery
{
    /// <summary>Not stated: the result was built outside <see cref="IMcpPluginManager"/>.</summary>
    Unspecified = 0,

    /// <summary>The request was never sent: the plugin was not connected, or the guard blocked the request.</summary>
    NotSent = 1,

    /// <summary>The server answered: a result (an error result is the server's verdict), a protocol error, or a question for a person.</summary>
    Answered = 2,

    /// <summary>No answer came (a lost connection, a time limit): the server may have run the call, and nothing says what it did.</summary>
    NoAnswer = 3,
}

/// <summary>
/// Event args for MCP plugin events.
/// </summary>
public class McpPluginEventArgs : EventArgs
{
    /// <summary>
    /// Plugin name.
    /// </summary>
    public required string PluginName { get; init; }

    /// <summary>
    /// Optional error message if the event was caused by an error.
    /// </summary>
    public string? ErrorMessage { get; init; }
}
