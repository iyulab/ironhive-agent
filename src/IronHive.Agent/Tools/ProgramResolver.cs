namespace IronHive.Agent.Tools;

/// <summary>
/// Finds a program named without a folder the way a shell does: on <c>PATH</c> only.
/// </summary>
/// <remarks>
/// The operating system's own lookup for a bare name also reads the current folder - on Linux and macOS .NET's
/// <c>Process.Start</c> does, and on Windows <c>CreateProcess</c> and <c>cmd.exe</c> do unless
/// <c>NoDefaultCurrentDirectoryInExePath</c> is set. For an agent the current or working folder is what it edits and
/// what content can arrive in, so a file named <c>git</c> there must not run in place of the real one. A name with a
/// folder part (<c>./tool</c>, <c>C:\tools\tool.exe</c>) is the caller's own choice and is returned unchanged.
/// An empty or relative <c>PATH</c> entry (which means the current folder) is never searched.
/// </remarks>
public static class ProgramResolver
{
    /// <summary>Names the child's environment variable that makes Windows lookups skip the current folder.</summary>
    public const string NoCurrentDirectoryVariable = "NoDefaultCurrentDirectoryInExePath";

    /// <summary>
    /// Returns the full path of <paramref name="program"/>, or the name unchanged when it already names a folder.
    /// </summary>
    /// <param name="program">A program name, with or without a folder part.</param>
    /// <exception cref="FileNotFoundException">A bare name that is on no <c>PATH</c> folder.</exception>
    public static string Resolve(string program)
    {
        if (TryResolve(program, out var path))
        {
            return path;
        }

        throw new FileNotFoundException(
            $"'{program}' was not found on PATH. The working folder is not searched for programs; give the program's full path.",
            program);
    }

    /// <summary>
    /// Looks for <paramref name="program"/> as <see cref="Resolve(string)"/> does, without throwing.
    /// </summary>
    public static bool TryResolve(string program, out string path)
        => TryResolve(
            program,
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATHEXT"),
            OperatingSystem.IsWindows(),
            out path);

    internal static bool TryResolve(string program, string? pathVariable, string? pathExtVariable, bool windows, out string path)
    {
        path = program;
        if (string.IsNullOrWhiteSpace(program))
        {
            return false;
        }

        if (HasFolderPart(program, windows))
        {
            return true;
        }

        var extensions = windows ? Extensions(program, pathExtVariable) : [string.Empty];
        foreach (var raw in (pathVariable ?? string.Empty).Split(windows ? ';' : ':'))
        {
            var folder = raw.Trim().Trim('"');
            if (folder.Length == 0 || !IsRooted(folder, windows))
            {
                continue;
            }

            foreach (var extension in extensions)
            {
                var candidate = windows
                    ? folder.TrimEnd('\\', '/') + "\\" + program + extension
                    : folder.TrimEnd('/') + "/" + program + extension;
                if (IsProgramFile(candidate, windows))
                {
                    path = candidate;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasFolderPart(string program, bool windows)
        => program.Contains('/') || (windows && (program.Contains('\\') || program.Contains(':')));

    private static bool IsRooted(string folder, bool windows)
        => windows
            ? folder.Length >= 3 && char.IsAsciiLetter(folder[0]) && folder[1] == ':' && (folder[2] == '\\' || folder[2] == '/')
              || folder.StartsWith(@"\\", StringComparison.Ordinal)
            : folder[0] == '/';

    private static string[] Extensions(string program, string? pathExtVariable)
    {
        var list = new List<string>();
        var extensions = (string.IsNullOrWhiteSpace(pathExtVariable) ? ".COM;.EXE;.BAT;.CMD" : pathExtVariable)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // A name that already ends in a program extension is tried as written first.
        if (extensions.Any(e => program.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(string.Empty);
        }

        list.AddRange(extensions);
        return [.. list];
    }

    private static bool IsProgramFile(string candidate, bool windows)
    {
        try
        {
            if (!File.Exists(candidate))
            {
                return false;
            }

            if (windows || OperatingSystem.IsWindows())
            {
                return true;
            }

            return (File.GetUnixFileMode(candidate) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
