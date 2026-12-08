namespace IronHive.Agent.Tests;

/// <summary>Removes a temporary folder that holds links, without following one.</summary>
internal static class LinkedTree
{
    public static void Delete(string directory)
    {
        if (Directory.Exists(directory))
        {
            // Links go first: the recursive delete can fail on a junction ("The parameter is incorrect").
            RemoveLinks(new DirectoryInfo(directory));
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void RemoveLinks(DirectoryInfo directory)
    {
        foreach (var entry in directory.GetFileSystemInfos())
        {
            if (entry.LinkTarget is null)
            {
                if (entry is DirectoryInfo child)
                {
                    RemoveLinks(child);
                }
            }
            else if (OperatingSystem.IsWindows())
            {
                entry.Delete();
            }
            else
            {
                // A link to a folder is a file here, and deleting it as a folder fails once what it points to is gone.
                File.Delete(entry.FullName);
            }
        }
    }
}
