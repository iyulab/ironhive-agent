using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Authentication;

namespace IronHive.Agent.Mcp;

/// <summary>
/// The <c>oauth</c> block of an HTTP plugin: how a person signs in to a server that protects itself per the MCP
/// authorization specification. Every value is optional; an empty block asks for the flow with the server's own defaults.
/// </summary>
public sealed record McpOAuthConfig
{
    /// <summary>The client id the server issued for this application. Without one the client registers itself.</summary>
    public string? ClientId { get; init; }

    /// <summary>
    /// The loopback port the browser is sent back to (<c>http://localhost:&lt;port&gt;/callback</c>). Without one a port
    /// derived from the server's URL is used, the same on every run.
    /// </summary>
    public int? CallbackPort { get; init; }

    /// <summary>Scopes to ask for when the server names none.</summary>
    public IReadOnlyList<string>? Scopes { get; init; }
}

/// <summary>
/// What a host gives <see cref="McpPluginManager"/> so that a person can sign in to protected HTTP plugins.
/// </summary>
public sealed class McpSignInOptions
{
    /// <summary>
    /// The folder the tokens of each server are kept in, one file per server URL. An absolute path outside any working
    /// folder; the files are readable by the current user only where the platform lets a file say so.
    /// </summary>
    public required string TokenDirectory { get; init; }

    /// <summary>
    /// Shows the sign-in page to the person, during <see cref="McpPluginManager.SignInAsync"/> only. <c>null</c> for a
    /// manager that never asks: a server that needs a new sign-in then fails with
    /// <see cref="McpSignInRequiredException"/> and tokens already on disk keep working.
    /// </summary>
    public IMcpSignInPrompt? Prompt { get; init; }

    /// <summary>How long the person has to finish signing in. Five minutes by default.</summary>
    public TimeSpan CallbackTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The application name a server shows the person when the client registers itself.</summary>
    public string ClientName { get; init; } = "IronHive";

    /// <summary>
    /// What a run nobody watches tells its reader to do, appended to the sign-in-required message.
    /// <c>{plugin}</c> in it is replaced with the plugin's name.
    /// </summary>
    public string? SignInHint { get; init; }
}

/// <summary>Shows a sign-in page to the person at the keyboard.</summary>
public interface IMcpSignInPrompt
{
    /// <summary>
    /// Shows <paramref name="request"/> (opens a browser, prints the address). Returns once it is shown; the answer comes
    /// back to the manager on its own.
    /// </summary>
    Task ShowAsync(McpSignInRequest request, CancellationToken cancellationToken = default);
}

/// <summary>One sign-in a person is asked for.</summary>
/// <param name="Plugin">The plugin's name.</param>
/// <param name="AuthorizationUri">The page to open.</param>
public sealed record McpSignInRequest(string Plugin, Uri AuthorizationUri);

/// <summary>
/// A protected MCP server needs a person to sign in and this run has nobody to ask.
/// </summary>
public sealed class McpSignInRequiredException : InvalidOperationException
{
    /// <summary>Creates the exception for <paramref name="plugin"/>.</summary>
    public McpSignInRequiredException(string plugin, string? hint = null)
        : base($"MCP server '{plugin}' needs a person to sign in, and this run cannot show a sign-in page."
            + (string.IsNullOrWhiteSpace(hint) ? string.Empty : " " + hint.Replace("{plugin}", plugin, StringComparison.Ordinal)))
    {
        Plugin = plugin;
    }

    /// <summary>The plugin's name.</summary>
    public string Plugin { get; }
}

/// <summary>The tokens a sign-in left on disk, by server URL.</summary>
public static class McpSignInTokens
{
    /// <summary>The token file of the server at <paramref name="serverUrl"/> under <paramref name="tokenDirectory"/>.</summary>
    public static string PathFor(string tokenDirectory, string serverUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverUrl);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(new Uri(serverUrl).AbsoluteUri));
        return Path.Combine(tokenDirectory, Convert.ToHexStringLower(hash.AsSpan(0, 16)) + ".json");
    }

    /// <summary>Whether a sign-in to <paramref name="serverUrl"/> is on disk.</summary>
    public static bool Exists(string tokenDirectory, string serverUrl) => File.Exists(PathFor(tokenDirectory, serverUrl));

    /// <summary>
    /// Forgets the sign-in to <paramref name="serverUrl"/>. False when there was none. A connection that is already open
    /// keeps the tokens it holds until it is closed.
    /// </summary>
    public static bool Remove(string tokenDirectory, string serverUrl)
    {
        var path = PathFor(tokenDirectory, serverUrl);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }
}

/// <summary>The tokens of one server in one file that only the current user reads.</summary>
internal sealed class McpFileTokenCache(string path) : ITokenCache
{
    // A write takes milliseconds: a temporary file this old belongs to a process that ended in the middle of one.
    private static readonly TimeSpan Abandoned = TimeSpan.FromMinutes(10);

    // They hold tokens like the file itself.
    private static void RemoveAbandoned(string path)
    {
        try
        {
            foreach (var file in new DirectoryInfo(Path.GetDirectoryName(path)!).EnumerateFiles(Path.GetFileName(path) + ".*.tmp"))
            {
                if (DateTime.UtcNow - file.LastWriteTimeUtc > Abandoned)
                {
                    file.Delete();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next write tries again.
        }
    }

    // One lock per file in this process, whichever transport holds the cache. Small files, read and written whole.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lock> Gates = new(StringComparer.Ordinal);

    private readonly Lock _gate = Gates.GetOrAdd(Path.GetFullPath(path), _ => new Lock());

    /// <summary>Whether the file holds a sign-in that can be used or renewed without a person: a token and the client it was issued to.</summary>
    public static bool HoldsSignIn(string path, bool clientIsConfigured)
    {
        var cache = new McpFileTokenCache(path);
        lock (cache._gate)
        {
            return cache.Read() is { } tokens && (clientIsConfigured || tokens.ClientId is { Length: > 0 });
        }
    }

    /// <summary>What tells one sign-in in the file from the next: empty when the file holds none.</summary>
    public static string Stamp(string path)
    {
        var cache = new McpFileTokenCache(path);
        lock (cache._gate)
        {
            return cache.Read() is { } tokens ? tokens.RefreshToken ?? tokens.AccessToken : string.Empty;
        }
    }

    public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(Read());
        }
    }

    private TokenContainer? Read()
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            // Shared for writing and deleting: a writer in another process replaces the file under a reader.
            byte[] bytes;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bytes = new byte[file.Length];
                file.ReadExactly(bytes);
            }

            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "access_token") is not { Length: > 0 } accessToken)
            {
                return null;
            }

            return new TokenContainer
            {
                AccessToken = accessToken,
                TokenType = Text(root, "token_type") ?? "Bearer",
                RefreshToken = Text(root, "refresh_token"),
                ExpiresIn = root.TryGetProperty("expires_in", out var expires) && expires.ValueKind == JsonValueKind.Number
                    && expires.TryGetInt32(out var seconds) ? seconds : null,
                Scope = Text(root, "scope"),
                ObtainedAt = Text(root, "obtained_at") is { } at
                    && DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var obtained)
                        ? obtained
                        : DateTimeOffset.MinValue,
                ClientId = Text(root, "client_id"),
                ClientSecret = Text(root, "client_secret"),
                TokenEndpointAuthMethod = Text(root, "token_endpoint_auth_method"),
                AuthorizationServer = Text(root, "authorization_server"),
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A file that is not ours to read, or that went away under us, is no sign-in: the person signs in again.
            return null;
        }
    }

    public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        cancellationToken.ThrowIfCancellationRequested();

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("access_token", tokens.AccessToken);
            writer.WriteString("token_type", tokens.TokenType);
            Write(writer, "refresh_token", tokens.RefreshToken);
            if (tokens.ExpiresIn is { } expires)
            {
                writer.WriteNumber("expires_in", expires);
            }

            Write(writer, "scope", tokens.Scope);
            writer.WriteString("obtained_at", tokens.ObtainedAt.ToString("O", CultureInfo.InvariantCulture));
            Write(writer, "client_id", tokens.ClientId);
            Write(writer, "client_secret", tokens.ClientSecret);
            Write(writer, "token_endpoint_auth_method", tokens.TokenEndpointAuthMethod);
            Write(writer, "authorization_server", tokens.AuthorizationServer);
            writer.WriteEndObject();
        }

        lock (_gate)
        {
            var directory = Path.GetDirectoryName(path)!;
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(directory);
            }
            else
            {
                // The folder is the user's alone, also when it was there before with a wider mode.
                const UnixFileMode Mine = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                Directory.CreateDirectory(directory, Mine);
                if (File.GetUnixFileMode(directory) != Mine)
                {
                    File.SetUnixFileMode(directory, Mine);
                }
            }

            // Written beside the file and moved over it: a reader never sees half a token, and the file is the user's
            // alone from its first byte.
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            try
            {
                using (var file = new FileStream(temporary, options))
                {
                    buffer.Position = 0;
                    buffer.CopyTo(file);
                }

                MoveOver(temporary, path);
            }
            finally
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The write's own outcome stands.
                }

                RemoveAbandoned(path);
            }
        }

        return ValueTask.CompletedTask;
    }

    // Another process may hold the file open for a moment (a reader on Windows): a few tries, then the failure is real.
    private static void MoveOver(string temporary, string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(20 * attempt);
            }
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void Write(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }
}

/// <summary>Whether a connection may ask a person to sign in right now. Open only while a sign-in the person asked for runs.</summary>
internal sealed class McpSignInGate
{
    private volatile bool _open;

    public bool IsOpen => _open;

    public void Open() => _open = true;

    public void Close() => _open = false;
}

/// <summary>
/// Sends the person to the sign-in page and waits on the loopback address for the browser to come back.
/// </summary>
internal sealed class McpLoopbackSignIn(string plugin, int port, McpSignInOptions options, McpSignInGate? gate)
{
    private const string CallbackPath = "/callback";

    // One connection has this long to send its request and take its answer; the person has CallbackTimeout.
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The address the authorization server sends the browser back to.</summary>
    public Uri RedirectUri { get; } = new($"http://localhost:{port.ToString(CultureInfo.InvariantCulture)}{CallbackPath}");

    /// <summary>
    /// The port used for a server when its entry names none: stable per URL, and below the ranges systems hand to outgoing
    /// connections (a port up there is, now and then, the source port of some connection the moment the person signs in).
    /// </summary>
    public static int DefaultPort(string serverUrl)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(new Uri(serverUrl).AbsoluteUri));
        return 20000 + (int)(BitConverter.ToUInt32(hash, 0) % 12000);
    }

    public async Task<AuthorizationResult?> HandleAsync(AuthorizationCallbackContext context, CancellationToken cancellationToken)
    {
        // Asked for by a person, now: a retry, a reload, or a token that stopped working mid-session never opens a page.
        if (gate is not { IsOpen: true } || options.Prompt is not { } prompt)
        {
            throw new McpSignInRequiredException(plugin, options.SignInHint);
        }

        // A host opens this address with the person's browser: only a web page is handed on, whatever the server's metadata says.
        if (context.AuthorizationUri is not { IsAbsoluteUri: true } page
            || (page.Scheme != Uri.UriSchemeHttps && page.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException($"MCP server '{plugin}' gave a sign-in address that is not a web page; it was not opened.");
        }

        // The answer to this request carries this state; anything else that reaches the port is not the answer.
        if (ParseQuery(page.Query).GetValueOrDefault("state") is not { Length: > 0 } expectedState)
        {
            throw new InvalidOperationException(
                $"MCP server '{plugin}' gave a sign-in address without a 'state'; its answer could not be told from anyone else's, so it was not opened.");
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(options.CallbackTimeout);

        // Listening before the page is shown: the browser may come back at once.
        var answer = new TaskCompletionSource<AuthorizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listeners = Listen();
        var accepting = listeners.Select(listener => AcceptLoopAsync(listener, expectedState, answer, bounded.Token)).ToArray();
        try
        {
            await prompt.ShowAsync(new McpSignInRequest(plugin, page), bounded.Token);
            return await answer.Task.WaitAsync(bounded.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Nobody finished signing in to MCP server '{plugin}' within {options.CallbackTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s.");
        }
        finally
        {
            await bounded.CancelAsync();
            foreach (var listener in listeners)
            {
                listener.Stop();
            }

            await Task.WhenAll(accepting);
        }
    }

    private List<TcpListener> Listen()
    {
        var listeners = new List<TcpListener>(2);
        try
        {
            // Nobody else binds the port beside this listener and takes the answer.
            var v4 = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            v4.Start();
            listeners.Add(v4);

            // "localhost" may be the IPv6 loopback in the person's browser. A machine without IPv6 has no second listener;
            // a port someone else holds there is a port in use.
            if (Socket.OSSupportsIPv6)
            {
                try
                {
                    var v6 = new TcpListener(IPAddress.IPv6Loopback, port) { ExclusiveAddressUse = true };
                    v6.Start();
                    listeners.Add(v6);
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressFamilyNotSupported or SocketError.AddressNotAvailable)
                {
                }
            }

            return listeners;
        }
        catch (SocketException ex)
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }

            throw new InvalidOperationException(
                $"The sign-in to MCP server '{plugin}' needs loopback port {port.ToString(CultureInfo.InvariantCulture)}, which is in use; "
                + "set 'callbackPort' in the entry's 'oauth' block to a free one the server accepts.", ex);
        }
    }

    // Every connection is served on its own: one that sends nothing, or breaks, does not hold up the browser's.
    private async Task AcceptLoopAsync(
        TcpListener listener, string expectedState, TaskCompletionSource<AuthorizationResult> answer, CancellationToken cancellationToken)
    {
        var serving = new List<Task>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var connection = await listener.AcceptTcpClientAsync(cancellationToken);
                serving.Add(ServeAsync(connection, expectedState, answer, cancellationToken));
                serving.RemoveAll(task => task.IsCompleted);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The wait is over, or the listener was stopped under the accept.
        }

        await Task.WhenAll(serving);
    }

    private async Task ServeAsync(
        TcpClient connection, string expectedState, TaskCompletionSource<AuthorizationResult> answer, CancellationToken cancellationToken)
    {
        using var owned = connection;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ConnectionTimeout);
        try
        {
            var stream = connection.GetStream();
            var requestLine = await ReadRequestLineAsync(stream, limit.Token);
            var parts = requestLine?.Split(' ');
            if (parts is not { Length: >= 2 } || parts[0] != "GET"
                || !Uri.TryCreate(new Uri("http://localhost"), parts[1], out var target)
                || !string.Equals(target.AbsolutePath, CallbackPath, StringComparison.Ordinal))
            {
                await RespondAsync(stream, "404 Not Found", "Not found.", limit.Token);
                return;
            }

            var query = ParseQuery(target.Query);
            if (!string.Equals(query.GetValueOrDefault("state"), expectedState, StringComparison.Ordinal))
            {
                // Not the answer to this sign-in (another page, another process): it neither completes nor ends the wait.
                await RespondAsync(stream, "400 Bad Request", "This is not the answer to the sign-in in progress.", limit.Token);
                return;
            }

            if (query.TryGetValue("error", out var error))
            {
                // The page first: once the wait has its answer it ends, and a page still being written would be cut off.
                // The answer stands whether or not the browser takes the page.
                try
                {
                    await RespondAsync(stream, "200 OK", "Sign-in did not complete. You can close this tab.", limit.Token);
                }
                finally
                {
                    // The server's own code only: a description is free text from outside.
                    answer.TrySetException(new InvalidOperationException(
                        $"The sign-in to MCP server '{plugin}' was refused by the authorization server ({Code(error)})."));
                }

                return;
            }

            if (!query.TryGetValue("code", out var code) || code.Length == 0)
            {
                await RespondAsync(stream, "400 Bad Request", "The sign-in answer carried no code.", limit.Token);
                return;
            }

            try
            {
                await RespondAsync(stream, "200 OK", "Signed in. You can close this tab.", limit.Token);
            }
            finally
            {
                answer.TrySetResult(new AuthorizationResult
                {
                    Code = code,
                    State = query.GetValueOrDefault("state"),
                    Iss = query.GetValueOrDefault("iss"),
                });
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException
            or InvalidOperationException)
        {
            // This connection only: a probe, a reset, a browser's idle socket, one that was gone before it was read.
        }
    }

    private static string Code(string error)
    {
        var kept = new string([.. error.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').Take(64)]);
        return kept.Length > 0 ? kept : "error";
    }

    private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        // The request line and headers of a browser's GET; the body, if any, is not read.
        var buffer = new byte[8192];
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (count == 0)
            {
                break;
            }

            read += count;
            if (buffer.AsSpan(0, read).IndexOf("\r\n\r\n"u8) >= 0)
            {
                break;
            }
        }

        var text = Encoding.ASCII.GetString(buffer, 0, read);
        var end = text.IndexOf("\r\n", StringComparison.Ordinal);
        return end > 0 ? text[..end] : null;
    }

    private static async Task RespondAsync(NetworkStream stream, string status, string message, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes($"<!doctype html><html><head><meta charset=\"utf-8\"><title>IronHive</title></head><body><p>{message}</p></body></html>");
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n"
            + "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            var name = Uri.UnescapeDataString((separator < 0 ? pair : pair[..separator]).Replace('+', ' '));
            var value = separator < 0 ? string.Empty : Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
            values.TryAdd(name, value);
        }

        return values;
    }
}
