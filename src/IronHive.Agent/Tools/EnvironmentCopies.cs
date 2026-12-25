namespace IronHive.Agent.Tools;

/// <summary>
/// Variables that carry the value of a hidden one under another name, such as <c>BACKUP=${OPENAI_API_KEY}</c> in a
/// <c>.env</c> file the host loaded: hiding a value by its name alone leaves the copy in the child's environment.
/// </summary>
internal static class EnvironmentCopies
{
    // A shorter value ("true", "1", "admin") is equal to others by chance, and a short one appears inside others by chance.
    private const int MinEqualLength = 8;
    private const int MinContainedLength = 16;

    /// <summary>The names in <paramref name="environment"/> that hold the value of one of <paramref name="hidden"/>, apart from <paramref name="kept"/>.</summary>
    public static List<string> Of(
        IReadOnlyCollection<string> hidden, IEnumerable<KeyValuePair<string, string?>> environment, IEnumerable<string> kept, StringComparer names)
    {
        var all = environment.ToList();
        var hiddenNames = new HashSet<string>(hidden, names);
        var values = all
            .Where(variable => hiddenNames.Contains(variable.Key))
            .Select(variable => variable.Value?.Trim() ?? string.Empty)
            // A folder is no secret, and PATH holds many: hiding HOME must not take PATH with it.
            .Where(value => value.Length >= MinEqualLength && !Path.IsPathRooted(value))
            .ToHashSet(StringComparer.Ordinal);
        if (values.Count == 0)
        {
            return [];
        }

        var keptNames = new HashSet<string>(kept, names);
        return [.. all
            .Where(variable => !hiddenNames.Contains(variable.Key) && !keptNames.Contains(variable.Key) && variable.Value is { } text
                && values.Any(value => value.Length >= MinContainedLength ? text.Contains(value, StringComparison.Ordinal) : text.Trim() == value))
            .Select(variable => variable.Key)];
    }
}
