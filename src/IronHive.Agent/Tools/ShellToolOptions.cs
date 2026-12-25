namespace IronHive.Agent.Tools;

/// <summary>
/// What a host decides about the built-in shell tool (<c>ExecuteCommand</c>): which of its own environment variables the
/// commands the model runs may not see, and whether a command may be left running in the background.
/// </summary>
public sealed record ShellToolOptions
{
    /// <summary>
    /// Environment variables removed from every command's environment. Empty — the default — means a command inherits the
    /// host process's whole environment, as a command typed in the host's own shell would.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A host that holds secrets in its environment for its own use — a provider API key, a database password — lists
    /// them here: a command such as <c>env</c> or <c>printenv</c> would otherwise print them into the tool result, where
    /// they reach the model, its transcript and the logs. Everything not listed (<c>PATH</c>, <c>HOME</c>, the variables a
    /// build or a script needs) is still inherited.
    /// </para>
    /// <para>
    /// Names are compared the way the operating system compares them: case-insensitively on Windows, exactly elsewhere.
    /// Removing a variable hides its value from the command; it does not confine the command, which can still read any
    /// file the host can.
    /// </para>
    /// <para>
    /// A variable that holds the value of a removed one under another name is removed with it: a copy made in a <c>.env</c>
    /// file (<c>BACKUP=${OPENAI_API_KEY}</c>), or a connection string with the password in it. <see cref="KeepEnvironmentVariables"/>
    /// names the ones to leave. A value under 8 characters, or one that is a folder, takes nothing with it.
    /// </para>
    /// </remarks>
    public IReadOnlyCollection<string> RemoveEnvironmentVariables { get; init; } = [];

    /// <summary>
    /// Variables a command gets although they hold the value of a removed one. A name that is itself listed to be removed is
    /// still removed.
    /// </summary>
    public IReadOnlyCollection<string> KeepEnvironmentVariables { get; init; } = [];

    /// <summary>
    /// More variables to remove, asked for before each command - for names the host learns after the tools are built, such as
    /// the variables its MCP plugins' header sources read (<see cref="Mcp.McpHeaderSources.EnvironmentVariableOf"/>). Added to
    /// <see cref="RemoveEnvironmentVariables"/>; <see langword="null"/> (default): none. It is called on the thread that starts
    /// the command, so it must be safe to call while the host adds names.
    /// </summary>
    public Func<IEnumerable<string>>? MoreEnvironmentVariablesToRemove { get; init; }

    /// <summary>
    /// Holds the commands the model leaves running; the host creates it and disposes it when the run or session ends.
    /// <see langword="null"/> (default): every command is waited for, and the tools for background commands are not offered.
    /// </summary>
    public BackgroundCommands? Background { get; init; }
}
