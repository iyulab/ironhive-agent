namespace IronHive.Agent.Mcp;

/// <summary>
/// Where an HTTP header's value comes from, asked once per request instead of fixed when the plugin connects - for a
/// credential that expires (an access token minutes old) and is refreshed by something else.
/// </summary>
/// <remarks>
/// Set it per header name on <see cref="McpPluginConfig.HeaderSources"/>. The manager asks the source before every HTTP
/// request of the plugin, so the value a request carries is the one the source holds at that moment. A source returning
/// null or an empty string fails that request (a missing credential must not turn into an unauthenticated call); the failure
/// names the header, never the value. Values are never logged. An implementation is called concurrently and should be cheap
/// (cache what it reads).
/// </remarks>
public interface IMcpHeaderValueSource
{
    /// <summary>The header's value for the request about to be sent, or null when there is none.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    ValueTask<string?> GetAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The sources that need no code, and the text form a plugin file uses for them (<c>headerSources</c>).
/// </summary>
public static class McpHeaderSources
{
    /// <summary>The prefix of an environment-variable source in a plugin file: <c>env:NAME</c>.</summary>
    public const string EnvironmentPrefix = "env:";

    /// <summary>The prefix of a file source in a plugin file: <c>file:/path/to/token</c>.</summary>
    public const string FilePrefix = "file:";

    /// <summary>The value of the environment variable <paramref name="variableName"/>, read on every request.</summary>
    public static IMcpHeaderValueSource FromEnvironment(string variableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(variableName);
        return new EnvironmentHeaderSource(variableName);
    }

    /// <summary>
    /// The text of the file at <paramref name="path"/> with surrounding white space removed, read on every request - so a sidecar
    /// that rewrites a token file, or a projected volume that swaps a link to it, keeps the plugin authenticated. The file holds
    /// the header's whole value (for <c>Authorization</c>: <c>Bearer &lt;token&gt;</c>).
    /// </summary>
    public static IMcpHeaderValueSource FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new FileHeaderSource(path);
    }

    /// <summary>
    /// <paramref name="source"/> with <paramref name="scheme"/> and a space before its value - for a file or variable that holds a
    /// token alone, such as a projected service-account token sent as <c>Bearer &lt;token&gt;</c>. A source with no value still
    /// has none.
    /// </summary>
    public static IMcpHeaderValueSource WithScheme(IMcpHeaderValueSource source, string scheme)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        return new SchemedHeaderSource(scheme, source);
    }

    /// <summary>
    /// The environment variable <paramref name="source"/> reads, with or without a scheme word - what a host keeps out of the
    /// commands a model runs (<see cref="Tools.ShellToolOptions"/>). <see langword="null"/> for a file source and for a source
    /// of the host's own, whose reads are not known here.
    /// </summary>
    public static string? EnvironmentVariableOf(IMcpHeaderValueSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source switch
        {
            EnvironmentHeaderSource environment => environment.VariableName,
            SchemedHeaderSource schemed => EnvironmentVariableOf(schemed.Source),
            _ => null,
        };
    }

    /// <summary>
    /// Reads <c>env:NAME</c> or <c>file:PATH</c>, optionally after one scheme word and a space (<c>Bearer file:PATH</c>, see
    /// <see cref="WithScheme"/>); false (with the reason) for anything else.
    /// </summary>
    public static bool TryParse(string? text, out IMcpHeaderValueSource? source, out string? error)
    {
        error = null;
        source = ParseSource(text);
        if (source is null && text?.IndexOf(' ', StringComparison.Ordinal) is > 0 and var space
            && !text.AsSpan(0, space).Contains(':') && ParseSource(text[(space + 1)..]) is { } schemed)
        {
            source = WithScheme(schemed, text[..space]);
        }

        if (source is not null)
        {
            return true;
        }

        error = $"a header source must be '{EnvironmentPrefix}NAME' or '{FilePrefix}PATH', optionally after a scheme word ('Bearer {FilePrefix}PATH').";
        return false;
    }

    private static IMcpHeaderValueSource? ParseSource(string? text)
    {
        if (text is not null && text.StartsWith(EnvironmentPrefix, StringComparison.Ordinal) && text.Length > EnvironmentPrefix.Length)
        {
            return FromEnvironment(text[EnvironmentPrefix.Length..]);
        }

        if (text is not null && text.StartsWith(FilePrefix, StringComparison.Ordinal) && text.Length > FilePrefix.Length)
        {
            return FromFile(text[FilePrefix.Length..]);
        }

        return null;
    }

    internal sealed record SchemedHeaderSource(string Scheme, IMcpHeaderValueSource Source) : IMcpHeaderValueSource
    {
        public async ValueTask<string?> GetAsync(CancellationToken cancellationToken = default)
        {
            var value = await Source.GetAsync(cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(value) ? null : $"{Scheme} {value}";
        }
    }

    // Value equality, so a reloaded plugin file that names the same source is not a changed configuration.
    internal sealed record EnvironmentHeaderSource(string VariableName) : IMcpHeaderValueSource
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Environment.GetEnvironmentVariable(VariableName));
    }

    // Read on every request, with no cache: nothing about the path tells reliably that the value behind it changed. A projected
    // volume (a Kubernetes token or secret mount) swaps a directory link, which leaves the path's own write time and length as
    // they were, and a rewrite can keep both too. These files are a few kilobytes at most, next to a network request.
    internal sealed record FileHeaderSource(string Path) : IMcpHeaderValueSource
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Shared read: the writer may still hold the file open.
                using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return ValueTask.FromResult<string?>(reader.ReadToEnd().Trim());
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return ValueTask.FromResult<string?>(null);
            }
        }
    }
}

/// <summary>Puts the current value of each configured header on every request that goes through the HTTP client.</summary>
internal sealed class McpHeaderSourceHandler(string pluginName, IReadOnlyDictionary<string, IMcpHeaderValueSource> sources, HttpMessageHandler inner)
    : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        foreach (var (name, source) in sources)
        {
            string? value;
            try
            {
                value = await source.GetAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The source's message may quote what it read; keep the type, drop the text.
                throw new InvalidOperationException(
                    $"The value source of header '{name}' for MCP plugin '{pluginName}' failed ({ex.GetType().Name}).");
            }

            if (string.IsNullOrEmpty(value))
            {
                throw new InvalidOperationException($"The value source of header '{name}' for MCP plugin '{pluginName}' returned no value.");
            }

            request.Headers.Remove(name);
            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                throw new InvalidOperationException($"Header '{name}' of MCP plugin '{pluginName}' cannot be set on a request.");
            }
        }

        return await base.SendAsync(request, cancellationToken);
    }
}
