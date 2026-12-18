using System.Text;
using IronHive.Agent.Context;

namespace IronHive.Agent.Mcp;

/// <summary>Options for <see cref="McpServerInstructions"/>.</summary>
public sealed class McpServerInstructionsOptions
{
    /// <summary>
    /// The most characters of one server's instructions to add (default 8,000). Longer text is cut there and the section
    /// says so, so one server cannot fill the context window.
    /// </summary>
    public int MaxCharactersPerServer { get; init; } = 8_000;
}

/// <summary>
/// Adds what each connected MCP server says about itself - the <c>instructions</c> it returns when it is connected - to the
/// system instructions, one section per plugin under the plugin's name (<see cref="IMcpPluginManager.ServerInstructions"/>).
/// </summary>
/// <remarks>
/// The text is read from the plugin manager for every turn, so a plugin that connects, reconnects or is dropped changes the
/// section from the next turn on. A plugin whose <see cref="McpPluginConfig.ServerInstructions"/> is off adds nothing.
/// </remarks>
public sealed class McpServerInstructions : ISystemInstructionContributor
{
    private readonly IMcpPluginManager _manager;
    private readonly McpServerInstructionsOptions _options;

    /// <summary>Creates the contributor over <paramref name="manager"/>.</summary>
    /// <param name="manager">The plugin manager whose connected servers are read.</param>
    /// <param name="options">Size limit; defaults when <c>null</c>.</param>
    public McpServerInstructions(IMcpPluginManager manager, McpServerInstructionsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;
        _options = options ?? new McpServerInstructionsOptions();
        if (_options.MaxCharactersPerServer <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), _options.MaxCharactersPerServer, "McpServerInstructionsOptions.MaxCharactersPerServer must be positive.");
        }
    }

    /// <inheritdoc />
    public string Name => "mcp-server-instructions";

    /// <inheritdoc />
    public string? GetInstructions()
    {
        var instructions = _manager.ServerInstructions;
        if (instructions.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder("# MCP server instructions\n\n")
            .Append("Each connected MCP server below describes how to use it and its tools, in its own words.");
        foreach (var (plugin, said) in instructions.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            var body = said.Trim();
            if (body.Length == 0)
            {
                continue;
            }

            text.Append("\n\n## ").Append(plugin).Append("\n\n");
            if (body.Length > _options.MaxCharactersPerServer)
            {
                text.Append(body, 0, _options.MaxCharactersPerServer)
                    .Append("\n\n(The rest of this server's instructions was left out: ")
                    .Append(body.Length - _options.MaxCharactersPerServer)
                    .Append(" more characters.)");
            }
            else
            {
                text.Append(body);
            }
        }

        return text.ToString();
    }
}
