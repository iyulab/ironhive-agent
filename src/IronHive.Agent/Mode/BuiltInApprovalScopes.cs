using IronHive.Agent.Permissions;

namespace IronHive.Agent.Mode;

/// <summary>What "always approve" covers for the built-in tools (<see cref="RememberingApprovalService"/>).</summary>
public static class BuiltInApprovalScopes
{
    // The built-in tools the permission rules judge on a path, in both spellings the rules read as one tool. A test holds
    // this list against the tool-call policy, so a new path tool cannot fall back to the tool-wide memory unnoticed.
    private static readonly HashSet<string> DirectoryTools = new(StringComparer.Ordinal)
    {
        "ListDirectory", "list_directory", "GlobFiles", "glob_files", "GrepFiles", "grep_files",
    };

    private static readonly HashSet<string> FileTools = new(StringComparer.Ordinal)
    {
        "ReadFile", "read_file", "WriteFile", "write_file", "EditFile", "edit_file", "DeleteFile", "delete_file",
    };

    private static readonly HashSet<string> ShellTools = new(StringComparer.Ordinal) { "ExecuteCommand", "execute_command", "shell" };

    private static readonly HashSet<string> MoveTools = new(StringComparer.Ordinal) { "MoveFile", "move_file" };

    /// <summary>
    /// What "always approve" covers for a call, or <see langword="null"/> when the call has to be asked about every time.
    /// </summary>
    /// <param name="request">The call that is asked about.</param>
    /// <param name="workingDirectory">The directory the permission rules judge paths against
    /// (<see cref="Permissions.PermissionConfig.WorkingDirectory"/>).</param>
    /// <remarks>
    /// <para>
    /// A directory tool covers the folder it is pointed at, including what a call reaches below it; a call pointed at a
    /// subfolder is asked again. A file tool covers the files of the folder that holds the file, a move the pair of folders it
    /// goes between. The shell covers the one command that was shown, character for character. Any other tool is covered as
    /// a whole. Asked every time: a file or move call whose path is missing, a path written on Windows with a stream name
    /// or a device prefix, a search whose file pattern has a <c>..</c> segment, and a shell call that carries anything other
    /// than a command, a timeout and whether it is left running.
    /// </para>
    /// <para>
    /// A path is resolved the way the permission rules resolve it: <see cref="Path.GetFullPath(string)"/>, a relative path
    /// against the tools' directory. The rules judge that result as it stands, a trailing separator included (a pattern
    /// such as <c>x/**</c> matches <c>x/</c> and not <c>x</c>), except that on Windows they first strip a device prefix and
    /// stream names - such a call is not remembered. So two folders never share a key, and neither do two directory-tool
    /// paths the rules judge differently; one folder written two ways is asked about twice. A file tool's key is the
    /// containing folder on purpose, so it covers every file in it, whichever rule asks about that file. The key holds the
    /// folder itself, never "everything under it": a subfolder can be asked about by a rule of its own.
    /// </para>
    /// <para>
    /// A link on the way (a file that is one, or a folder) is followed, and the place it leads to is part of what is covered
    /// and of what the person reads: "the files of this folder" does not cover a file in it that is really somewhere else, and
    /// a link that is pointed elsewhere later is asked about again. A link that cannot be followed is asked about every time.
    /// </para>
    /// </remarks>
    public static ApprovalScope? For(ApprovalRequest request, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(workingDirectory);

        var (tool, arguments) = (request.ToolName, request.Arguments);
        if (DirectoryTools.Contains(tool))
        {
            // The rules read no path as the working directory.
            var argument = Argument(arguments, "path");
            if (ClimbsOut(tool, arguments)
                || PlaceOf(string.IsNullOrEmpty(argument) ? "." : argument, workingDirectory, static path => path) is not { } place)
            {
                return null;
            }

            // The key keeps a trailing separator, because the rules do; only the words drop it.
            return OnPath(tool, $"on the folder {place}, including what a call reaches below it", place);
        }

        if (FileTools.Contains(tool))
        {
            return FolderOf(Argument(arguments, "path"), workingDirectory) is { } folder
                ? OnPath(tool, $"for files in {folder}", folder)
                : null;
        }

        if (MoveTools.Contains(tool))
        {
            return FolderOf(Argument(arguments, "source"), workingDirectory) is { } from
                && FolderOf(Argument(arguments, "destination"), workingDirectory) is { } to
                ? OnPath(tool, $"for moves from {from} to {to}", from, to)
                : null;
        }

        return ShellTools.Contains(tool)
            ? OfCommand(tool, arguments)
            : ApprovalScope.Of($"tool:{tool}", tool, "this tool");
    }

    private static ApprovalScope? OfCommand(string tool, IDictionary<string, object?>? arguments)
    {
        // A tool of another source under one of these names may take more than a command (a folder, an environment, the
        // command's own arguments): the command alone does not say what was approved, so such a call is asked every time.
        if (Argument(arguments, "command") is not { Length: > 0 } command
            || !arguments!.All(a => a.Value is null || a.Key is "command" or "timeoutMs" or "background"))
        {
            return null;
        }

        return IsTrue(arguments!, "background")
            ? ApprovalScope.Of($"command:{tool}\0background\0{command}", $"{tool} in the background: {command}", "exactly this command in the background")
            : ApprovalScope.Of($"command:{tool}\0{command}", $"{tool}: {command}", "exactly this command");
    }

    // NUL is in no path, so the parts cannot run into each other.
    private static ApprovalScope OnPath(string tool, string where, params Place[] places) =>
        ApprovalScope.Of($"path:{tool}\0{string.Join('\0', places.Select(p => p.Key))}", $"{tool} {where}", $"this tool {where}");

    /// <summary>A folder as the call names it, and where a link takes the call instead (null when none does).</summary>
    private readonly record struct Place(string Folder, string? LeadsTo)
    {
        public string Key => LeadsTo is null ? Folder : $"{Folder}\0\0{LeadsTo}";

        public override string ToString() => LeadsTo is null
            ? Path.TrimEndingDirectorySeparator(Folder)
            : $"{Path.TrimEndingDirectorySeparator(Folder)} (through a link to {Path.TrimEndingDirectorySeparator(LeadsTo)})";
    }

    private static bool IsTrue(IDictionary<string, object?> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value?.ToString() is { } text && !text.Equals("false", StringComparison.OrdinalIgnoreCase);

    // The glob that picks a search's files may climb out of the folder the call is pointed at ("../**"). (The text
    // GrepFiles looks for is not a path.)
    private static bool ClimbsOut(string tool, IDictionary<string, object?>? arguments)
    {
        var glob = tool switch
        {
            "GlobFiles" or "glob_files" => Argument(arguments, "pattern"),
            "GrepFiles" or "grep_files" => Argument(arguments, "filePattern"),
            _ => null,
        };
        return glob?.Split('/', '\\').Contains("..") == true;
    }

    // The argument as the tool-call policy reads it.
    private static string? Argument(IDictionary<string, object?>? arguments, string key) =>
        arguments is not null && arguments.TryGetValue(key, out var value) ? value?.ToString() : null;

    private static Place? FolderOf(string? path, string workingDirectory) =>
        string.IsNullOrEmpty(path) ? null : PlaceOf(path, workingDirectory, static full => Path.GetDirectoryName(full) ?? full);

    // The folder of a path, as written and as the system opens it. Null when either cannot be told.
    private static Place? PlaceOf(string path, string workingDirectory, Func<string, string> folderOf)
    {
        if (Resolve(path, workingDirectory) is not { } full)
        {
            return null;
        }

        // The working directory is followed the same way, as the rules do: one that is itself reached through a link still
        // holds its own files, and is not named to the person for every one of them.
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
        if (LinkedPath.Follow(root, root) is not { } realRoot || LinkedPath.Follow(full, root) is not { } real)
        {
            return null;
        }

        var inside = full.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        var straight = inside || string.Equals(full, root, StringComparison.Ordinal)
            ? Path.Combine(realRoot, full[root.Length..].TrimStart(Path.DirectorySeparatorChar))
            : full;
        var (led, expected) = (folderOf(real), folderOf(straight));
        return new Place(folderOf(full), string.Equals(
            Path.TrimEndingDirectorySeparator(led), Path.TrimEndingDirectorySeparator(expected), StringComparison.Ordinal) ? null : led);
    }

    private static string? Resolve(string path, string workingDirectory)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
            var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
            return OperatingSystem.IsWindows() && IsRewrittenByTheRules(full) ? null : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    // A device prefix, or a stream name (a colon past the drive): the rules judge what is left without it.
    private static bool IsRewrittenByTheRules(string full) =>
        full.StartsWith(@"\\?\", StringComparison.Ordinal)
        || full.StartsWith(@"\\.\", StringComparison.Ordinal)
        || full.StartsWith(@"\??\", StringComparison.Ordinal)
        || full.AsSpan(Path.GetPathRoot(full)?.Length ?? 0).Contains(':');
}
