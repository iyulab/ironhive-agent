using IronHive.Agent.Tools;

namespace IronHive.Agent.Mcp;

/// <summary>
/// What an MCP stdio plugin is started with, so that a program named without a folder is the one on <c>PATH</c>
/// and never a same-named file in the working folder.
/// </summary>
/// <remarks>
/// On Linux and macOS the bare name is replaced by its full path from <c>PATH</c>. On Windows the MCP SDK starts
/// <c>cmd.exe /c &lt;command&gt;</c> with <c>cmd.exe</c> named without a folder, so this starts the system folder's
/// <c>cmd.exe</c> itself, in the same form, and gives the child <c>NoDefaultCurrentDirectoryInExePath</c> so that the shell
/// looks the command up on <c>PATH</c> only (Windows reads only whether the variable is defined, so a value a plugin gives
/// it is replaced by <c>1</c>). A bare name that is on no <c>PATH</c> folder fails on both systems with a message that asks
/// for the full path, instead of falling back to the working folder. A withheld variable the plugin neither sets nor inherits by name is
/// in <c>Environment</c> with a <see langword="null"/> value, which removes it from what the child inherits.
/// </remarks>
internal readonly record struct McpStdioLaunch(
    string Command,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment)
{
    public static McpStdioLaunch Build(McpPluginConfig config, bool windows, string? pathVariable, string? pathExtVariable, string systemDirectory,
        IEnumerable<string>? withheld = null, IEnumerable<KeyValuePair<string, string?>>? inherited = null)
    {
        var environment = config.Environment?.ToDictionary(kvp => kvp.Key, kvp => (string?)kvp.Value)
                          ?? new Dictionary<string, string?>();
        // Environment variable names compare the way the operating system compares them.
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string[] kept = [.. config.InheritedEnvironment ?? [], .. environment.Keys];
        string[] hidden = [.. (withheld ?? []).Where(name =>
            !string.IsNullOrWhiteSpace(name) && !kept.Any(asked => string.Equals(asked, name, comparison)))];
        foreach (var name in hidden.Concat(EnvironmentCopies.Of(hidden, inherited ?? [], kept, StringComparer.FromComparison(comparison))))
        {
            environment[name] = null;
        }

        var arguments = config.Arguments?.ToList() ?? [];
        var command = config.Command ?? string.Empty;

        if (windows)
        {
            // The child's own PATH, when the plugin gives one, is what the shell will search.
            var childPath = environment.FirstOrDefault(kvp => string.Equals(kvp.Key, "PATH", StringComparison.OrdinalIgnoreCase)).Value
                            ?? pathVariable;

            foreach (var key in environment.Keys.Where(k => string.Equals(k, ProgramResolver.NoCurrentDirectoryVariable, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                environment.Remove(key);
            }

            environment[ProgramResolver.NoCurrentDirectoryVariable] = "1";

            var fileName = command[(command.LastIndexOfAny(['\\', '/']) + 1)..];
            var bare = fileName.Length == command.Length;
            if (string.Equals(fileName, "cmd.exe", StringComparison.OrdinalIgnoreCase))
            {
                // The SDK does not wrap a cmd.exe command; a bare one would be looked up from the current folder.
                return new McpStdioLaunch(bare ? Path.Combine(systemDirectory, "cmd.exe") : command, arguments, environment);
            }

            if (bare && !ProgramResolver.TryResolve(command, childPath, pathExtVariable, windows: true, out _))
            {
                throw NotOnPath(command);
            }

            arguments.Insert(0, command);
            arguments.Insert(0, "/c");
            return new McpStdioLaunch(Path.Combine(systemDirectory, "cmd.exe"), arguments, environment);
        }

        if (!ProgramResolver.TryResolve(command, pathVariable, pathExtVariable, windows: false, out var resolved))
        {
            throw NotOnPath(command);
        }

        return new McpStdioLaunch(resolved, arguments, environment);
    }

    private static FileNotFoundException NotOnPath(string command) => new(
        $"'{command}' was not found on PATH. The working folder is not searched for programs; give the program's full path in the plugin's command (on Windows a program in the working folder is written as .\\name).",
        command);
}
