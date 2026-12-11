namespace IronHive.Agent.Permissions;

/// <summary>
/// Where the system ends up when it opens a path: every symbolic link (on Windows also a junction) in it followed,
/// folder by folder.
/// </summary>
internal static class LinkedPath
{
    // As many links as Linux follows before it calls the path a loop.
    private const int MostLinks = 40;

    /// <summary>
    /// The link-free spelling of <paramref name="fullPath"/>, an absolute and normalized path. A name that is not there yet
    /// is kept, and so is everything under it: that is where a write would create it. Null when the links do not end - they
    /// loop, or there are too many - or reading one fails.
    /// </summary>
    /// <param name="fullPath">The path to follow.</param>
    /// <param name="within">
    /// A folder the caller already works in. A network or device name is looked into only when it is on the same share as
    /// this folder, or names a local volume: looking into any other one would reach for a server a path merely mentions.
    /// </param>
    public static string? Follow(string fullPath, string? within = null)
    {
        // Inside a pass the same path is followed again for every entry and every rule that names a folder: the answer is
        // remembered with the links it read.
        if (t_followed is { } followedBefore)
        {
            var key = (fullPath, within);
            if (!followedBefore.TryGetValue(key, out var known))
            {
                known = FollowLinks(fullPath, within);
                followedBefore[key] = known;
            }

            return known;
        }

        return FollowLinks(fullPath, within);
    }

    private static string? FollowLinks(string fullPath, string? within)
    {
        var reached = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(reached) || !IsLookedInto(fullPath, within))
        {
            return fullPath;
        }

        var remaining = new Stack<string>();
        Push(remaining, fullPath[reached.Length..]);

        var followed = 0;
        while (remaining.TryPop(out var name))
        {
            if (name == "..")
            {
                reached = Path.GetDirectoryName(reached) ?? reached;
                continue;
            }

            var next = Path.Combine(reached, name);
            string? target;
            try
            {
                target = TargetOfLink(next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            if (target is null)
            {
                reached = next;
                continue;
            }

            if (++followed > MostLinks)
            {
                return null;
            }

            if (!OperatingSystem.IsWindows())
            {
                // The kernel takes the names of a target one at a time: ".." is the parent of where the link before it led.
                if (Path.IsPathRooted(target))
                {
                    reached = Path.GetPathRoot(target)!;
                }

                Push(remaining, target);
                continue;
            }

            var read = AsWindowsReadsIt(target);

            // A device spelling does not say which folder it is in, and the rules about a folder are about drive paths:
            // the system is asked where the link ends. A volume it has no drive path for keeps its own spelling.
            if (read.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                var spelled = DrivePathItEndsAt(next);
                if (spelled is null && !read.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                read = spelled ?? read;
            }

            // Windows takes ".." out of a target before it follows anything in it.
            var absolute = Path.GetFullPath(read, reached);
            var root = Path.GetPathRoot(absolute) ?? string.Empty;
            if (!IsLookedInto(absolute, within))
            {
                reached = absolute;
                while (remaining.TryPop(out var rest))
                {
                    reached = Path.Combine(reached, rest);
                }

                return reached;
            }

            reached = root;
            Push(remaining, absolute[root.Length..]);
        }

        // A separator at the end is part of how the path was written, not a link: a path without links comes back as it is.
        return Path.EndsInDirectorySeparator(fullPath) && !Path.EndsInDirectorySeparator(reached)
            ? reached + Path.DirectorySeparatorChar
            : reached;
    }

    [ThreadStatic]
    private static Dictionary<string, string?>? t_seen;

    [ThreadStatic]
    private static Dictionary<(string Path, string? Within), string?>? t_followed;

    [ThreadStatic]
    private static int t_namesRead;

    /// <summary>How many names this thread has asked the file system about (to tell whether a link is there).</summary>
    internal static int NamesRead => t_namesRead;

    /// <summary>
    /// Until the result is disposed, what a name on this thread links to is read once and remembered. For a synchronous
    /// pass over many files of the same folders; a link changed during the pass is not seen, as one changed between a check
    /// and a call is not.
    /// </summary>
    public static Pass RememberForOnePass()
    {
        var outermost = t_seen is null;
        t_seen ??= new Dictionary<string, string?>(StringComparer.Ordinal);
        t_followed ??= [];
        return new Pass(outermost);
    }

    internal readonly struct Pass(bool outermost) : IDisposable
    {
        public void Dispose()
        {
            if (outermost)
            {
                t_seen = null;
                t_followed = null;
            }
        }
    }

    // Null for a name that is not a link, or is not there. The attributes are asked first: they cost far less than opening
    // the name to read a target, and a search asks this of every folder of every file.
    private static string? TargetOfLink(string path)
    {
        if (t_seen is { } seen && seen.TryGetValue(path, out var remembered))
        {
            return remembered;
        }

        t_namesRead++;
        var info = new FileInfo(path);
        var attributes = info.Attributes;
        var target = (int)attributes != -1 && (attributes & FileAttributes.ReparsePoint) != 0 ? info.LinkTarget : null;
        if (t_seen is { } remember)
        {
            remember[path] = target;
        }

        return target;
    }

    private static void Push(Stack<string> remaining, string relative)
    {
        var names = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (var i = names.Length - 1; i >= 0; i--)
        {
            // On Windows a ':' in a name starts a stream name; the link is the name before it.
            var name = OperatingSystem.IsWindows() ? names[i].Split(':')[0] : names[i];
            if (name is not ("" or "."))
            {
                remaining.Push(name);
            }
        }
    }

    private static bool IsLookedInto(string path, string? within)
    {
        if (!OperatingSystem.IsWindows() || path.Length < 2 || path[0] is not ('\\' or '/') || path[1] is not ('\\' or '/' or '?'))
        {
            return true;
        }

        return path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)
            || (within is not null
                && string.Equals(Path.GetPathRoot(path), Path.GetPathRoot(within), StringComparison.OrdinalIgnoreCase));
    }

    // A link's target is read without its "\??\" prefix, which leaves a volume or another device name ("Global\C:\x",
    // "HarddiskVolume3\x") looking like a relative one. Which it may be shows in whether the device has such a name. Those
    // come back with a "\\?\" prefix.
    private static string AsWindowsReadsIt(string target)
    {
        if (target.StartsWith(@"\??\", StringComparison.Ordinal) || target.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            var rest = target[4..];
            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
            {
                return @"\\" + rest[4..];
            }

            return rest is [_, ':', ..] ? rest : @"\\?\" + rest;
        }

        if (target.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\?\GLOBALROOT" + target;
        }

        return !Path.IsPathRooted(target) && Path.Exists(@"\\?\" + target) ? @"\\?\" + target : target;
    }

    private static string? DrivePathItEndsAt(string link)
    {
        try
        {
            FileSystemInfo info = (File.GetAttributes(link) & FileAttributes.Directory) != 0
                ? new DirectoryInfo(link)
                : new FileInfo(link);
            return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName is [_, ':', ..] path ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
