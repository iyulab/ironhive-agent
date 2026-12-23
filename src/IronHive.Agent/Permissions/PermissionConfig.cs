using System.Text.Json.Serialization;
using YamlDotNet.Serialization;

namespace IronHive.Agent.Permissions;

/// <summary>
/// Configuration for permission rules organized by permission type.
/// </summary>
public class PermissionConfig
{
    /// <summary>
    /// The directory relative paths are resolved against — the same one the file tools were given.
    /// <c>null</c> (the default) means the process's current directory, which is also the file
    /// tools' default.
    /// </summary>
    /// <remarks>
    /// Path rules judge the path a tool will actually open. <c>Read</c> and <c>Edit</c> patterns
    /// are matched against that path <b>relative to this directory</b>, after <c>.</c> and <c>..</c>
    /// are resolved, so every spelling of one file gets one answer. A path that resolves outside
    /// this directory is not covered by <c>Read</c>/<c>Edit</c> at all: it is judged by
    /// <see cref="ExternalDirectory"/>, whose patterns match the absolute path (with <c>/</c>
    /// separators).
    /// </remarks>
    public string? WorkingDirectory { get; set; }

    /// <summary>
    /// Rules for file read operations.
    /// Patterns match file paths.
    /// </summary>
    public List<PermissionRule> Read { get; set; } = [];

    /// <summary>
    /// Rules for file edit/write operations.
    /// Patterns match file paths.
    /// </summary>
    public List<PermissionRule> Edit { get; set; } = [];

    /// <summary>
    /// Rules for shell/bash command execution.
    /// Patterns match command strings.
    /// </summary>
    public List<PermissionRule> Bash { get; set; } = [];

    /// <summary>
    /// Rules for accessing directories outside the working directory.
    /// Patterns match directory paths.
    /// </summary>
    public List<PermissionRule> ExternalDirectory { get; set; } = [];

    /// <summary>
    /// Rules for MCP tool calls.
    /// Patterns match tool names (e.g., "mcp__*", "memory_indexer_*").
    /// </summary>
    public List<PermissionRule> McpTools { get; set; } = [];

    /// <summary>
    /// Rules for tools that have no dedicated category above — anything that is not a file read,
    /// a file edit, a shell command, an external directory or an MCP tool. Patterns match the
    /// tool's function name (e.g. <c>"WebSearch"</c>, <c>"my_plugin_*"</c>). A tool matched by no
    /// rule falls to <see cref="DefaultAction"/>, so with the default <c>Ask</c> an unknown tool is
    /// asked about rather than run.
    /// </summary>
    public List<PermissionRule> Tools { get; set; } = [];

    /// <summary>
    /// Tools of the host's own that only read — name patterns, matched like <see cref="Tools"/>
    /// (e.g. <c>"read_current_tab"</c>, <c>"list_saved_*"</c>). Planning mode offers and permits them next to the
    /// built-in read-only file tools; without this a host tool can never run in Planning. This declares a side-effect
    /// class only: whether a call is allowed, asked about or denied is still <see cref="Tools"/>' decision.
    /// </summary>
    public List<string> ReadOnlyTools { get; set; } = [];

    /// <summary>
    /// Whether deleting a file the <see cref="Edit"/> rules allow is still asked about. <c>true</c> (the default) keeps a
    /// confirmation in front of every delete; <c>false</c> lets the edit rules decide deletes as they decide writes.
    /// </summary>
    public bool AskBeforeDelete { get; set; } = true;

    /// <summary>
    /// Default action when no rule matches.
    /// </summary>
    public PermissionAction DefaultAction { get; set; } = PermissionAction.Ask;

    /// <summary>
    /// A second, complete set of rules that every call has to pass as well, from a source that may tighten these rules and
    /// must not loosen them (a repository's own permission file under a user's rules). <c>null</c> (the default): none.
    /// </summary>
    /// <remarks>
    /// Each set judges a call on its own - its priorities, its default action and its <see cref="AskBeforeDelete"/> - and the
    /// stricter verdict holds: <c>deny</c>, then <c>ask</c>, then <c>allow</c>. An allow in the second set therefore grants
    /// nothing, and a default action it leaves at <c>Ask</c> asks about everything its rules do not allow. Its paths are
    /// judged against this configuration's <see cref="WorkingDirectory"/>, and its <see cref="ReadOnlyTools"/> are not read.
    /// It is set in code: a permission file cannot hold it, and <see cref="PermissionConfigLoader.SaveToJson"/> does not write it.
    /// </remarks>
    [JsonIgnore]
    [YamlIgnore]
    public PermissionConfig? RestrictedBy { get; set; }

    /// <summary>
    /// Creates a default permissive configuration for development.
    /// </summary>
    public static PermissionConfig CreateDefault() => new()
    {
        Read =
        [
            new() { Pattern = "**/*", Action = PermissionAction.Allow, Priority = 0 },
            // ".env" anywhere in a file's name: .env, prod.env, prod.env.local, prod.envrc
            new() { Pattern = "**/*.env*", Action = PermissionAction.Ask, Priority = 10, Reason = "May contain secrets" },
            // A folder whose name ends in "secrets": secrets, .secrets, app-secrets, client_secrets
            new() { Pattern = "**/*secrets/**", Action = PermissionAction.Deny, Priority = 20, Reason = "Protected directory" }
        ],
        Edit =
        [
            new() { Pattern = "src/**/*", Action = PermissionAction.Allow, Priority = 0 },
            new() { Pattern = "tests/**/*", Action = PermissionAction.Allow, Priority = 0 },
            new() { Pattern = "*.json", Action = PermissionAction.Ask, Priority = 5, Reason = "Configuration file" },
            new() { Pattern = "*.yaml", Action = PermissionAction.Ask, Priority = 5, Reason = "Configuration file" },
            new() { Pattern = "*.yml", Action = PermissionAction.Ask, Priority = 5, Reason = "Configuration file" }
        ],
        Bash =
        [
            // No "program *" allows: git, dotnet, npm and cargo each start other programs from their arguments, and the
            // Edit rules let a model write the code "dotnet run" would then execute.
            new() { Pattern = "git status", Action = PermissionAction.Allow, Priority = 0 },
            new() { Pattern = "rm -rf *", Action = PermissionAction.Deny, Priority = 100, Reason = "Destructive command" },
            new() { Pattern = "sudo *", Action = PermissionAction.Deny, Priority = 100, Reason = "Elevated privileges" },
            new() { Pattern = "curl * | *sh*", Action = PermissionAction.Deny, Priority = 100, Reason = "Remote code execution" }
        ],
        McpTools =
        [
            new() { Pattern = "*_help", Action = PermissionAction.Allow, Priority = 0 },
            new() { Pattern = "*_get", Action = PermissionAction.Allow, Priority = 0 },
            new() { Pattern = "*_list", Action = PermissionAction.Allow, Priority = 0 },
        ],
        Tools = ReadOnlyToolRules(),
        DefaultAction = PermissionAction.Ask
    };

    /// <summary>
    /// Creates a restrictive configuration for untrusted environments.
    /// </summary>
    public static PermissionConfig CreateRestrictive() => new()
    {
        Read =
        [
            new() { Pattern = "src/**/*", Action = PermissionAction.Allow, Priority = 0 },
            new() { Pattern = "tests/**/*", Action = PermissionAction.Allow, Priority = 0 },
            new() { Pattern = "docs/**/*", Action = PermissionAction.Allow, Priority = 0 }
        ],
        Edit = [],
        Bash =
        [
            // Whole lines only: "git diff*" also names "git difftool -x <program>", and "git log*" an --output file.
            new() { Pattern = "git status", Action = PermissionAction.Allow, Priority = 0 }
        ],
        Tools = ReadOnlyToolRules(),
        DefaultAction = PermissionAction.Ask
    };

    // The built-in tools that only look are allowed by name (read_file never reaches these rules: the path rules judge it).
    private static List<PermissionRule> ReadOnlyToolRules() =>
        [.. BuiltInToolNames.ReadOnlyPatterns.Select(pattern =>
            new PermissionRule { Pattern = pattern, Action = PermissionAction.Allow, Priority = 0, Reason = "Read-only" }),
        .. BuiltInToolNames.AllowedNotReadOnly.Select(pattern =>
            new PermissionRule { Pattern = pattern, Action = PermissionAction.Allow, Priority = 0, Reason = "Ends only a command the model started" })];
}
