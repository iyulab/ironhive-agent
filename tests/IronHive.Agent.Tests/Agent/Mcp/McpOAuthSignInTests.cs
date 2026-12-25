using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using AwesomeAssertions;
using IronHive.Agent.Mcp;
using IronHive.Agent.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace IronHive.Agent.Tests.Agent.Mcp;

/// <summary>
/// A person signing in to a protected HTTP plugin, end to end: an authorization server (metadata, registration,
/// authorization code with PKCE, refresh) and an MCP endpoint that accepts only its tokens, both in this process. The
/// "browser" is a prompt that follows the authorization page's redirect to the loopback callback.
/// </summary>
public sealed class McpOAuthSignInTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _tokens = Directory.CreateTempSubdirectory("mcp-auth").FullName;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly string _base;
    private readonly int _callbackPort;

    // The authorization server's state.
    private readonly ConcurrentDictionary<string, string> _codes = new();          // code -> PKCE challenge
    private readonly ConcurrentDictionary<string, byte> _accessTokens = new();
    private readonly ConcurrentDictionary<string, byte> _refreshTokens = new();
    private readonly ConcurrentBag<string> _redirectUris = [];
    private readonly ConcurrentBag<string> _clientIds = [];
    private int _registrations;
    private int _authorizations;
    private int _refreshes;
    private int _refusedRefreshes;
    private volatile int _refreshDelayMs;
    private volatile string? _denyWith;

    public McpOAuthSignInTests()
    {
        _base = $"http://localhost:{FreePort()}";
        _callbackPort = FreeCallbackPort();
        _listener.Prefixes.Add(_base + "/");
        _listener.Start();
        _loop = Task.Run(ServeAsync);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Close();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // the listener was closed under the loop
        }

        _stop.Dispose();
        Directory.Delete(_tokens, recursive: true);
    }

    private string Url => _base + "/mcp";

    private McpPluginConfig Entry(McpOAuthConfig? oauth = null) => new()
    {
        Transport = McpTransportType.Http,
        Url = Url,
        OAuth = oauth ?? new McpOAuthConfig { CallbackPort = _callbackPort },
        AutoReconnect = false,
    };

    private McpPluginManager Manager(IMcpSignInPrompt? prompt, string? hint = null) => new()
    {
        SignIn = new McpSignInOptions
        {
            TokenDirectory = _tokens,
            Prompt = prompt,
            SignInHint = hint,
            CallbackTimeout = TimeSpan.FromSeconds(30),
        },
    };

    [Fact]
    public async Task APersonSignsInOnce_TheToolRuns_AndALaterRunDoesNotAsk()
    {
        var browser = new Browser();
        await using (var first = Manager(browser))
        {
            await first.SignInAsync("hub", Entry(), Ct);

            var result = await first.CallToolAsync("hub", "ping", new Dictionary<string, object?>(), Ct);
            result.IsError.Should().BeFalse();
            (await first.GetToolsAsync("hub", Ct)).Should().ContainSingle();
        }

        browser.Shown.Should().ContainSingle().Which.Plugin.Should().Be("hub");
        _authorizations.Should().Be(1);
        _redirectUris.Should().OnlyContain(uri => uri == $"http://localhost:{_callbackPort}/callback");

        // A second process: nobody to ask, and nothing to ask for.
        await using var second = Manager(prompt: null);
        await second.ConnectAsync("hub", Entry(), Ct);
        (await second.GetToolsAsync("hub", Ct)).Should().ContainSingle();
        _authorizations.Should().Be(1, "the tokens on disk were used");
        _registrations.Should().Be(1, "the registered client came back with the tokens");
    }

    [Fact]
    public async Task APersonWhoTakesTheirTime_StillSignsIn()
    {
        // Longer than a server is given for the opening handshake, and than the client's probe of a new server waits.
        var browser = new Browser { Delay = TimeSpan.FromSeconds(6) };
        await using var manager = Manager(browser);
        manager.HandshakeTimeout = TimeSpan.FromSeconds(2);

        await manager.SignInAsync("hub", Entry(), Ct);

        browser.Shown.Should().ContainSingle("one page, however long the person took");
        _authorizations.Should().Be(1);
        _registrations.Should().Be(1);
        (await manager.GetToolsAsync("hub", Ct)).Should().ContainSingle();
    }

    [Fact]
    public async Task AnExpiredAccessToken_IsRenewedWithoutAsking()
    {
        await using (var first = Manager(new Browser()))
        {
            await first.SignInAsync("hub", Entry(), Ct);
        }

        _accessTokens.Clear(); // the server no longer honours the access token; the refresh token stands

        await using var second = Manager(prompt: null);
        await second.ConnectAsync("hub", Entry(), Ct);

        (await second.GetToolsAsync("hub", Ct)).Should().ContainSingle();
        _refreshes.Should().BeGreaterThan(0);
        _authorizations.Should().Be(1);
        _registrations.Should().Be(1, "the client the tokens were issued to came back from the file");
    }

    [Fact]
    public async Task ARunNobodyWatches_FailsThatPluginWithTheHint_AndOpensNoPage()
    {
        await using var manager = Manager(prompt: null, hint: "Run `host mcp login {plugin}`.");
        var reported = new List<string?>();
        manager.PluginConnectionFailed += (_, e) => reported.Add(e.ErrorMessage);

        var act = () => manager.ConnectAsync("hub", Entry(), Ct);

        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        Flatten(thrown).OfType<McpSignInRequiredException>().Should().ContainSingle()
            .Which.Message.Should().Contain("'hub'").And.EndWith("Run `host mcp login hub`.");
        _authorizations.Should().Be(0);
        _registrations.Should().Be(0, "a run that cannot sign in leaves nothing at the authorization server");
        manager.ConnectedPlugins.Should().BeEmpty();
        reported.Should().ContainSingle().Which.Should().EndWith("Run `host mcp login hub`.", "a host prints this line as it is");
    }

    [Fact]
    public async Task AnEntryWithNoBlockAndNoHeaders_SignsInWhenTheServerAsks()
    {
        var browser = new Browser();
        await using var manager = Manager(browser);

        await manager.SignInAsync("hub", Entry() with { OAuth = null }, Ct);

        browser.Shown.Should().ContainSingle();
        manager.ConnectedPlugins.Should().Contain("hub");
    }

    [Fact]
    public async Task AFixedClientId_IsUsedAndNothingIsRegistered()
    {
        await using var manager = Manager(new Browser());

        await manager.SignInAsync("hub", Entry(new McpOAuthConfig { ClientId = "fixed-client", CallbackPort = _callbackPort }), Ct);

        _registrations.Should().Be(0);
        _clientIds.Should().OnlyContain(id => id == "fixed-client");
    }

    [Fact]
    public async Task ARefusedSignIn_NamesTheServersCode_AndKeepsNoToken()
    {
        _denyWith = "access_denied";
        await using var manager = Manager(new Browser());

        var act = () => manager.SignInAsync("hub", Entry(), Ct);

        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        Flatten(thrown).Select(e => e.Message).Should().Contain(m => m.Contains("(access_denied)"))
            .And.NotContain(m => m.Contains("free text"), "a description is text from outside");
        McpSignInTokens.Exists(_tokens, Url).Should().BeFalse();
    }

    [Fact]
    public async Task TheTokenFile_IsTheUsersAlone_AndSigningOutRemovesIt()
    {
        await using (var manager = Manager(new Browser()))
        {
            await manager.SignInAsync("hub", Entry(), Ct);
        }

        var path = McpSignInTokens.PathFor(_tokens, Url);
        File.Exists(path).Should().BeTrue();
        Directory.GetFiles(_tokens).Should().ContainSingle("no temporary file is left beside it");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        McpSignInTokens.Remove(_tokens, Url).Should().BeTrue();
        McpSignInTokens.Remove(_tokens, Url).Should().BeFalse();

        await using var after = Manager(prompt: null);
        var act = () => after.ConnectAsync("hub", Entry(), Ct);
        Flatten((await act.Should().ThrowAsync<Exception>()).Which).OfType<McpSignInRequiredException>().Should().ContainSingle();
    }

    [Fact]
    public void AnEntryThatSuppliesItsOwnHeaders_HasNoSignIn()
    {
        var signIn = new McpSignInOptions { TokenDirectory = _tokens };
        var withHeader = new McpPluginConfig
        {
            Transport = McpTransportType.Http,
            Url = Url,
            Headers = new Dictionary<string, string> { ["X-Key"] = "k" },
        };

        McpPluginManager.CreateOAuthOptions("hub", withHeader, signIn, gate: null).Should().BeNull();
        McpPluginManager.CreateOAuthOptions("hub", Entry() with { OAuth = null }, signIn: null, gate: null).Should().BeNull();
        McpPluginManager.CreateOAuthOptions("hub", Entry() with { OAuth = null }, signIn, gate: null).Should().NotBeNull();
    }

    [Fact]
    public void ABlockOnAHostWithoutSignIn_IsRefusedByName()
    {
        var act = () => McpPluginManager.CreateOAuthOptions("hub", Entry(), signIn: null, gate: null);

        act.Should().Throw<ArgumentException>().WithMessage("*'hub'*'oauth'*");
    }

    [Fact]
    public void ARelativeTokenDirectory_IsRefused()
    {
        var act = () => McpPluginManager.CreateOAuthOptions("hub", Entry(), new McpSignInOptions { TokenDirectory = "tokens" }, gate: null);

        act.Should().Throw<ArgumentException>().WithMessage("*absolute*");
    }

    [Fact]
    public void TheDefaultCallbackPort_IsTheSameForAUrlOnEveryRun_AndBelowThePortsOutgoingConnectionsUse()
    {
        var port = McpLoopbackSignIn.DefaultPort("https://hub.example/mcp");

        port.Should().Be(McpLoopbackSignIn.DefaultPort("https://hub.example/mcp")).And.BeInRange(20000, 31999);
        McpLoopbackSignIn.DefaultPort("https://other.example/mcp").Should().NotBe(port);
    }

    [Fact]
    public async Task OnlyASignInSomeoneAskedFor_ShowsThePage()
    {
        var browser = new Browser();
        await using var manager = Manager(browser, hint: "Run `host mcp login hub`.");

        // A plain connection has someone to show the page to, and still does not show it.
        var first = () => manager.ConnectAsync("hub", Entry() with { AutoReconnect = true }, Ct);
        var thrown = (await first.Should().ThrowAsync<Exception>()).Which;
        Flatten(thrown).OfType<McpSignInRequiredException>().Should().ContainSingle();
        manager.PendingPlugins.Should().ContainKey("hub");

        // Nor does a retry of it.
        (await manager.ReconnectAsync("hub", Ct)).Should().BeFalse();
        _authorizations.Should().Be(0);
        _registrations.Should().Be(0);
        browser.Shown.Should().BeEmpty();

        // The sign-in the person asked for does, once.
        await manager.SignInAsync("hub", Entry() with { AutoReconnect = true }, Ct);
        browser.Shown.Should().ContainSingle();
        manager.ConnectedPlugins.Should().Contain("hub");
        manager.PendingPlugins.Should().NotContainKey("hub");
    }

    [Fact]
    public async Task TwoSessionsOfOneHome_BothKeepWorking_WhenTheServerRotatesTheRefreshToken()
    {
        // The authorization server here issues a new refresh token at every renewal and forgets the one it was given.
        await using var first = Manager(new Browser());
        await first.SignInAsync("hub", Entry(), Ct);
        await using var second = Manager(prompt: null);
        await second.ConnectAsync("hub", Entry(), Ct);
        var none = new Dictionary<string, object?>();

        _accessTokens.Clear();
        (await first.CallToolAsync("hub", "ping", none, Ct)).IsError.Should().BeFalse("the first session renews");
        _accessTokens.Clear();
        (await second.CallToolAsync("hub", "ping", none, Ct)).IsError.Should().BeFalse("the second session renews with what the first one wrote");
        _accessTokens.Clear();
        (await first.CallToolAsync("hub", "ping", none, Ct)).IsError.Should().BeFalse("and the first one again");

        _refreshes.Should().Be(3);
        _authorizations.Should().Be(1, "nobody was asked again");
    }

    [Fact]
    public async Task TwoSessionsOfOneHome_RenewingAtOnce_BothKeepWorking()
    {
        await using var first = Manager(new Browser());
        await first.SignInAsync("hub", Entry(), Ct);
        await using var second = Manager(prompt: null);
        await second.ConnectAsync("hub", Entry(), Ct);
        var none = new Dictionary<string, object?>();

        _refreshDelayMs = 400; // long enough that both renewals are in flight with the same refresh token
        _accessTokens.Clear();
        var calls = await Task.WhenAll(
            first.CallToolAsync("hub", "ping", none, Ct),
            second.CallToolAsync("hub", "ping", none, Ct));
        _refreshDelayMs = 0;

        _refusedRefreshes.Should().BeGreaterThan(0, "the two renewals met with one refresh token");
        calls.Should().OnlyContain(c => !c.IsError, "the session that lost the renewal uses what the other one wrote");
        _authorizations.Should().Be(1, "nobody was asked again");
    }

    [Fact]
    public async Task ARetryConnects_OnceSomeoneSignedInElsewhere()
    {
        await using var manager = Manager(prompt: null);
        var first = () => manager.ConnectAsync("hub", Entry() with { AutoReconnect = true }, Ct);
        await first.Should().ThrowAsync<Exception>();
        (await manager.ReconnectAsync("hub", Ct)).Should().BeFalse();

        // Another process sharing the token folder.
        await using (var other = Manager(new Browser()))
        {
            await other.SignInAsync("hub", Entry(), Ct);
        }

        (await manager.ReconnectAsync("hub", Ct)).Should().BeTrue();
        _authorizations.Should().Be(1);
    }

    [Fact]
    public async Task OnceConnected_ATokenThatStopsWorking_DoesNotOpenAPageMidSession()
    {
        var browser = new Browser();
        await using var manager = Manager(browser);
        await manager.SignInAsync("hub", Entry(), Ct);
        (await manager.CallToolAsync("hub", "ping", new Dictionary<string, object?>(), Ct)).IsError.Should().BeFalse();

        // The server forgets the session's tokens: neither the access token nor the refresh token stands.
        _accessTokens.Clear();
        _refreshTokens.Clear();

        var failed = await manager.CallToolAsync("hub", "ping", new Dictionary<string, object?>(), Ct);

        failed.IsError.Should().BeTrue();
        failed.Content.Should().Contain("needs a person to sign in", "the model is told why, and nobody is interrupted");
        browser.Shown.Should().ContainSingle("the page was shown for the sign-in, and never again");
        _authorizations.Should().Be(1);
        _registrations.Should().Be(1);
    }

    [Fact]
    public async Task ASignInOnAManagerWithNobodyToAsk_IsRefusedAtOnce()
    {
        await using var manager = Manager(prompt: null);

        var act = () => manager.SignInAsync("hub", Entry(), Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*Prompt*");
        manager.PendingPlugins.Should().BeEmpty();
        _authorizations.Should().Be(0);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"access_token":"a"}""")]
    public async Task ATokenFileNothingCanBeRenewedFrom_IsNoSignIn(string content)
    {
        Directory.CreateDirectory(_tokens);
        await File.WriteAllTextAsync(McpSignInTokens.PathFor(_tokens, Url), content, Ct);
        await using var manager = Manager(prompt: null);

        var act = () => manager.ConnectAsync("hub", Entry(), Ct);

        Flatten((await act.Should().ThrowAsync<Exception>()).Which).OfType<McpSignInRequiredException>().Should().ContainSingle();
        _registrations.Should().Be(0);
    }

    [Fact]
    public async Task ASignInAddressWithoutAState_IsNotOpened()
    {
        var browser = new Browser();
        var flow = new McpLoopbackSignIn("hub", _callbackPort, new McpSignInOptions { TokenDirectory = _tokens, Prompt = browser }, Open());
        var context = new ModelContextProtocol.Authentication.AuthorizationCallbackContext
        {
            AuthorizationUri = new Uri("https://auth.example/authorize?response_type=code"),
            RedirectUri = flow.RedirectUri,
        };

        var act = () => flow.HandleAsync(context, Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*without a 'state'*");
        browser.Shown.Should().BeEmpty();
    }

    [Fact]
    public async Task AClosedGate_NeverOpensAPage()
    {
        var browser = new Browser();
        var options = new McpSignInOptions { TokenDirectory = _tokens, Prompt = browser };
        var closed = new McpSignInGate();
        closed.Open();
        closed.Close();

        foreach (var gate in new[] { null, new McpSignInGate(), closed })
        {
            var flow = new McpLoopbackSignIn("hub", _callbackPort, options, gate);
            var act = () => flow.HandleAsync(Page(flow, "abc"), Ct);

            await act.Should().ThrowAsync<McpSignInRequiredException>();
        }

        browser.Shown.Should().BeEmpty();
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("ms-settings:privacy")]
    [InlineData("javascript:alert(1)")]
    public async Task ASignInAddressThatIsNotAWebPage_IsNeverShown(string address)
    {
        var browser = new Browser();
        var flow = new McpLoopbackSignIn("hub", _callbackPort, new McpSignInOptions { TokenDirectory = _tokens, Prompt = browser }, Open());
        var context = new ModelContextProtocol.Authentication.AuthorizationCallbackContext
        {
            AuthorizationUri = new Uri(address),
            RedirectUri = flow.RedirectUri,
        };

        var act = () => flow.HandleAsync(context, Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*not a web page*");
        browser.Shown.Should().BeEmpty();
    }

    [Fact]
    public async Task ConnectionsThatAreNotTheAnswer_NeitherHoldUpNorEndTheSignIn()
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flow = new McpLoopbackSignIn(
            "hub",
            _callbackPort,
            new McpSignInOptions { TokenDirectory = _tokens, Prompt = new Waiting(shown), CallbackTimeout = TimeSpan.FromSeconds(30) },
            Open());
        var waiting = flow.HandleAsync(Page(flow, "abc"), Ct);
        await shown.Task.WaitAsync(Ct);
        var callback = $"http://127.0.0.1:{_callbackPort}";

        // A connection that says nothing stays open through everything below.
        using var silent = new System.Net.Sockets.TcpClient();
        await silent.ConnectAsync(IPAddress.Loopback, _callbackPort, Ct);

        // One that is reset before it sends a request.
        using (var reset = new System.Net.Sockets.TcpClient())
        {
            await reset.ConnectAsync(IPAddress.Loopback, _callbackPort, Ct);
            reset.LingerState = new System.Net.Sockets.LingerOption(true, 0);
        }

        // Well inside the time one connection is given: the silent one above must not be what everyone waits for.
        using var soon = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        soon.CancelAfter(TimeSpan.FromSeconds(5));
        using var http = new HttpClient();

        // Answers to some other sign-in: an error and a code, each with a state that is not ours.
        using (var refusal = await http.GetAsync($"{callback}/callback?error=access_denied&state=other", soon.Token))
        {
            refusal.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var foreign = await http.GetAsync($"{callback}/callback?code=someone-elses&state=other", soon.Token))
        {
            foreign.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var noState = await http.GetAsync($"{callback}/callback?code=someone-elses", soon.Token))
        {
            noState.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // What a browser asks for beside the page.
        using (var icon = await http.GetAsync($"{callback}/favicon.ico", soon.Token))
        {
            icon.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        waiting.IsCompleted.Should().BeFalse("none of those was the answer");

        using (var answer = await http.GetAsync($"{callback}/callback?code=the-code&state=abc&iss=https%3A%2F%2Fauth.example", soon.Token))
        {
            answer.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var result = await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        result!.Code.Should().Be("the-code");
        result.State.Should().Be("abc");
        result.Iss.Should().Be("https://auth.example");
    }

    [Fact]
    public async Task APortSomeoneElseHolds_IsNamedWithTheWayOut()
    {
        var held = new System.Net.Sockets.TcpListener(IPAddress.Loopback, _callbackPort);
        held.Start();
        try
        {
            var browser = new Browser();
            var flow = new McpLoopbackSignIn("hub", _callbackPort, new McpSignInOptions { TokenDirectory = _tokens, Prompt = browser }, Open());

            var act = () => flow.HandleAsync(Page(flow, "abc"), Ct);

            (await act.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage($"*'hub'*{_callbackPort}*in use*callbackPort*");
            browser.Shown.Should().BeEmpty("nobody is sent to a page whose answer cannot be received");
        }
        finally
        {
            held.Stop();
        }
    }

    [Fact]
    public async Task ATokenFileWrite_RemovesWhatAWriteThatNeverEndedLeft()
    {
        Directory.CreateDirectory(_tokens);
        var path = Path.Combine(_tokens, "hub.json");
        string abandoned = path + ".1.tmp", underWay = path + ".2.tmp", anothers = Path.Combine(_tokens, "other.json.3.tmp");
        foreach (var file in new[] { abandoned, underWay, anothers })
        {
            await File.WriteAllTextAsync(file, "{}", TestContext.Current.CancellationToken);
        }

        File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(anothers, DateTime.UtcNow.AddHours(-1));

        await new McpFileTokenCache(path).StoreTokensAsync(
            new ModelContextProtocol.Authentication.TokenContainer { AccessToken = "a", TokenType = "Bearer", ObtainedAt = DateTimeOffset.UtcNow }, TestContext.Current.CancellationToken);

        Directory.GetFiles(_tokens).Should().BeEquivalentTo([path, underWay, anothers]);
    }

    [Fact]
    public async Task ATokenFileThatIsNotOurs_IsNoSignIn_AndTwoCachesOfOneFileKeepItWhole()
    {
        var path = McpSignInTokens.PathFor(_tokens, Url);
        var cache = new McpFileTokenCache(path);

        foreach (var content in new[] { "not json", "[1]", "{}", """{"access_token":""}""", """{"access_token":7}""" })
        {
            await File.WriteAllTextAsync(path, content, Ct);
            (await cache.GetTokensAsync(Ct)).Should().BeNull($"'{content}' is not a sign-in");
        }

        await File.WriteAllTextAsync(path, """{"access_token":"a","expires_in":"soon"}""", Ct);
        var loose = await cache.GetTokensAsync(Ct);
        loose!.AccessToken.Should().Be("a");
        loose.ExpiresIn.Should().BeNull();

        // Two transports of one server in one process: each has its own cache of the same file.
        var other = new McpFileTokenCache(path);
        var readsThatFoundNothing = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            var mine = worker % 2 == 0 ? cache : other;
            for (var i = 0; i < 40; i++)
            {
                await mine.StoreTokensAsync(
                    new ModelContextProtocol.Authentication.TokenContainer
                    {
                        AccessToken = $"token-{worker}-{i}",
                        TokenType = "Bearer",
                        RefreshToken = new string('r', 2000),
                        ObtainedAt = DateTimeOffset.UtcNow,
                    },
                    Ct);
                if (await mine.GetTokensAsync(Ct) is null)
                {
                    Interlocked.Increment(ref readsThatFoundNothing);
                }
            }
        }, Ct)));

        readsThatFoundNothing.Should().Be(0, "a read never sees a half-written or missing file");
        (await cache.GetTokensAsync(Ct))!.AccessToken.Should().StartWith("token-");
        Directory.GetFiles(_tokens).Should().ContainSingle("no temporary file is left beside it");
    }

    [Fact]
    public void ARegisteredSignIn_ReachesTheManagerTheContainerBuilds()
    {
        var signIn = new McpSignInOptions { TokenDirectory = _tokens };

        using var with = new ServiceCollection().AddIronHiveAgent().AddSingleton(signIn).BuildServiceProvider();
        using var without = new ServiceCollection().AddIronHiveAgent().BuildServiceProvider();

        with.GetRequiredService<IMcpPluginManager>().Should().BeOfType<McpPluginManager>().Which.SignIn.Should().BeSameAs(signIn);
        without.GetRequiredService<IMcpPluginManager>().Should().BeOfType<McpPluginManager>().Which.SignIn.Should().BeNull();
    }

    [Fact]
    public void AnAuthorizationHeaderBesideTheBlock_IsRefusedInCodeToo()
    {
        var signIn = new McpSignInOptions { TokenDirectory = _tokens };
        var fixedHeader = Entry() with { Headers = new Dictionary<string, string> { ["authorization"] = "Bearer x" } };
        var sourced = Entry() with { HeaderSources = new Dictionary<string, IMcpHeaderValueSource> { ["Authorization"] = McpHeaderSources.FromEnvironment("T") } };

        foreach (var entry in new[] { fixedHeader, sourced })
        {
            var act = () => McpPluginManager.CreateOAuthOptions("hub", entry, signIn, gate: null);

            act.Should().Throw<ArgumentException>().WithMessage("*'hub'*both an 'Authorization' header and 'oauth'*");
        }
    }

    [Fact]
    public void TheConfigurationReader_ReadsAndRefusesTheBlockLikeTheJsonOne()
    {
        static McpPluginsConfig Bind(params (string Key, string Value)[] values) =>
            McpPluginsConfigLoader.BindFromConfiguration(new ConfigurationBuilder()
                .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>("mcpServers:hub:" + v.Key, v.Value)))
                .Build());

        var read = Bind(
            ("url", "https://h.example/mcp"),
            ("oauth:clientId", "abc"),
            ("oauth:callbackPort", "8123"),
            ("oauth:scopes:0", "mcp"),
            ("oauth:scopes:1", "offline_access"),
            ("oauth:authServerMetadataUrl", "https://x"));

        var oauth = read.Plugins["hub"].OAuth;
        oauth!.ClientId.Should().Be("abc");
        oauth.CallbackPort.Should().Be(8123);
        oauth.Scopes.Should().Equal("mcp", "offline_access");
        read.Issues.Should().ContainSingle().Which.Message.Should().Contain("oauth.authServerMetadataUrl");

        var refused = new (string Because, (string, string)[] Entry)[]
        {
            ("'oauth' must be an object", [("url", "https://h.example/mcp"), ("oauth", "yes")]),
            ("oauth.callbackPort", [("url", "https://h.example/mcp"), ("oauth:callbackPort", "0")]),
            ("oauth.callbackPort", [("url", "https://h.example/mcp"), ("oauth:callbackPort", "eight")]),
            ("oauth.scopes", [("url", "https://h.example/mcp"), ("oauth:scopes", "mcp")]),
            ("both an 'Authorization' header and 'oauth'",
                [("url", "https://h.example/mcp"), ("oauth:clientId", "abc"), ("headers:Authorization", "Bearer x")]),
        };
        foreach (var (because, entry) in refused)
        {
            var config = Bind(entry);

            config.Plugins.Should().NotContainKey("hub", because);
            config.Issues.Should().ContainSingle(i => i.Kind == McpConfigIssueKind.Refused).Which.Message.Should().Contain(because);
        }
    }

    [Fact]
    public void TheLoader_ReadsTheBlock_InBothSpellingsOfTheDocument()
    {
        var config = McpPluginsConfigLoader.Parse("""
            { "mcpServers": { "hub": { "type": "http", "url": "https://hub.example/mcp",
                "oauth": { "clientId": "abc", "callbackPort": 8123, "scopes": ["mcp", "offline_access"], "authServerMetadataUrl": "https://x" } } } }
            """);

        var oauth = config.Plugins["hub"].OAuth;
        oauth.Should().NotBeNull();
        oauth!.ClientId.Should().Be("abc");
        oauth.CallbackPort.Should().Be(8123);
        oauth.Scopes.Should().Equal("mcp", "offline_access");
        config.Issues.Should().ContainSingle().Which.Message.Should().Contain("oauth.authServerMetadataUrl");
    }

    [Theory]
    [InlineData("""{ "url": "https://h.example/mcp", "oauth": "yes" }""", "'oauth' must be an object")]
    [InlineData("""{ "url": "https://h.example/mcp", "oauth": { "callbackPort": 0 } }""", "oauth.callbackPort")]
    [InlineData("""{ "url": "https://h.example/mcp", "oauth": { "callbackPort": "8123" } }""", "oauth.callbackPort")]
    [InlineData("""{ "url": "https://h.example/mcp", "oauth": { "clientId": "" } }""", "oauth.clientId")]
    [InlineData("""{ "url": "https://h.example/mcp", "oauth": { "scopes": "mcp" } }""", "oauth.scopes")]
    [InlineData("""{ "url": "https://h.example/mcp", "oauth": {}, "headers": { "authorization": "Bearer x" } }""", "both an 'Authorization' header and 'oauth'")]
    [InlineData("""{ "url": "https://h.example/mcp", "oauth": {}, "headerSources": { "Authorization": "env:T" } }""", "both an 'Authorization' header and 'oauth'")]
    public void TheLoader_RefusesABlockItCannotUse(string entry, string because)
    {
        var config = McpPluginsConfigLoader.Parse($$"""{ "mcpServers": { "hub": {{entry}} } }""");

        config.Plugins.Should().NotContainKey("hub");
        config.Issues.Should().ContainSingle(i => i.Kind == McpConfigIssueKind.Refused).Which.Message.Should().Contain(because);
    }

    [Fact]
    public void TheLoader_IgnoresTheBlockOnAStdioEntry_AndKeepsOtherHeadersBesideIt()
    {
        var config = McpPluginsConfigLoader.Parse("""
            { "mcpServers": {
                "local": { "command": "npx", "oauth": { "clientId": "abc" } },
                "hub": { "url": "https://h.example/mcp", "oauth": {}, "headers": { "X-Tenant": "t" } } } }
            """);

        config.Plugins["local"].OAuth.Should().BeNull();
        config.Issues.Should().ContainSingle().Which.Message.Should().Contain("'oauth' was ignored: the type is stdio");
        config.Plugins["hub"].OAuth.Should().NotBeNull();
        config.Plugins["hub"].Headers.Should().ContainKey("X-Tenant");
    }

    private static IEnumerable<Exception> Flatten(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.SelectMany(Flatten))
                {
                    yield return inner;
                }
            }
        }
    }

    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    // Below the ranges systems hand to outgoing connections (Linux from 32768, Windows from 49152): a port up there comes back
    // as the source port of one of this test's own requests, and the listener then finds it taken.
    private static int FreeCallbackPort()
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var port = Random.Shared.Next(20000, 32000);
            var v4 = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
            var v6 = new System.Net.Sockets.TcpListener(IPAddress.IPv6Loopback, port);
            try
            {
                v4.Start();
                try
                {
                    v6.Start();
                }
                catch (System.Net.Sockets.SocketException ex) when (ex.SocketErrorCode
                    is System.Net.Sockets.SocketError.AddressFamilyNotSupported or System.Net.Sockets.SocketError.AddressNotAvailable)
                {
                    // No IPv6 loopback on this machine: the listener under test does without it too.
                }

                return port;
            }
            catch (System.Net.Sockets.SocketException)
            {
                // Taken; try another.
            }
            finally
            {
                v4.Stop();
                v6.Stop();
            }
        }

        throw new InvalidOperationException("No free loopback port for the sign-in callback.");
    }

    /// <summary>The person's browser: opens the page, and follows the server's redirect back to the loopback callback.</summary>
    private sealed class Browser : IMcpSignInPrompt
    {
        public ConcurrentQueue<McpSignInRequest> Shown { get; } = new();

        public TimeSpan Delay { get; init; }

        public Task ShowAsync(McpSignInRequest request, CancellationToken cancellationToken = default)
        {
            Shown.Enqueue(request);
            _ = Task.Run(async () =>
            {
                await Task.Delay(Delay, cancellationToken);
                using var handler = new HttpClientHandler { AllowAutoRedirect = false };
                using var http = new HttpClient(handler);
                using var page = await http.GetAsync(request.AuthorizationUri, cancellationToken);
                if (page.Headers.Location is { } back)
                {
                    using var done = await http.GetAsync(back, cancellationToken);
                }
            }, cancellationToken);
            return Task.CompletedTask;
        }
    }

    private static McpSignInGate Open()
    {
        var gate = new McpSignInGate();
        gate.Open();
        return gate;
    }

    private static ModelContextProtocol.Authentication.AuthorizationCallbackContext Page(McpLoopbackSignIn flow, string state) => new()
    {
        AuthorizationUri = new Uri($"https://auth.example/authorize?response_type=code&state={state}"),
        RedirectUri = flow.RedirectUri,
    };

    /// <summary>A prompt whose person has not come back yet.</summary>
    private sealed class Waiting(TaskCompletionSource shown) : IMcpSignInPrompt
    {
        public Task ShowAsync(McpSignInRequest request, CancellationToken cancellationToken = default)
        {
            shown.TrySetResult();
            return Task.CompletedTask;
        }
    }

    // ── The servers ──

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) when (_stop.IsCancellationRequested || !_listener.IsListening)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        try
        {
            var path = request.Url!.AbsolutePath;
            if (path.StartsWith("/.well-known/oauth-protected-resource", StringComparison.Ordinal))
            {
                await JsonAsync(response, $$"""{"resource":"{{Url}}","authorization_servers":["{{_base}}"],"scopes_supported":["mcp"]}""");
            }
            else if (path.StartsWith("/.well-known/oauth-authorization-server", StringComparison.Ordinal)
                || path.StartsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
            {
                await JsonAsync(response, $$"""
                    {"issuer":"{{_base}}","authorization_endpoint":"{{_base}}/authorize","token_endpoint":"{{_base}}/token",
                     "registration_endpoint":"{{_base}}/register","response_types_supported":["code"],
                     "grant_types_supported":["authorization_code","refresh_token"],"code_challenge_methods_supported":["S256"],
                     "token_endpoint_auth_methods_supported":["none"],"scopes_supported":["mcp"]}
                    """);
            }
            else if (path == "/register" && request.HttpMethod == "POST")
            {
                Interlocked.Increment(ref _registrations);
                using var body = JsonDocument.Parse(await ReadAsync(request));
                var redirects = body.RootElement.GetProperty("redirect_uris").GetRawText();
                response.StatusCode = 201;
                await JsonAsync(response, $$"""{"client_id":"registered-client","redirect_uris":{{redirects}},"token_endpoint_auth_method":"none"}""");
            }
            else if (path == "/authorize")
            {
                var query = HttpUtility.ParseQueryString(request.Url.Query);
                Interlocked.Increment(ref _authorizations);
                _redirectUris.Add(query["redirect_uri"]!);
                _clientIds.Add(query["client_id"]!);
                var state = Uri.EscapeDataString(query["state"] ?? string.Empty);
                string back;
                if (_denyWith is { } error)
                {
                    back = $"{query["redirect_uri"]}?error={error}&error_description=free+text+from+outside&state={state}";
                }
                else
                {
                    var code = Guid.NewGuid().ToString("N");
                    _codes[code] = query["code_challenge"]!;
                    back = $"{query["redirect_uri"]}?code={code}&state={state}";
                }

                response.StatusCode = 302;
                response.RedirectLocation = back;
            }
            else if (path == "/token" && request.HttpMethod == "POST")
            {
                var form = HttpUtility.ParseQueryString(await ReadAsync(request));
                if (form["grant_type"] == "authorization_code")
                {
                    var verifier = form["code_verifier"] ?? string.Empty;
                    var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
                        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                    if (!_codes.TryRemove(form["code"] ?? string.Empty, out var expected) || expected != challenge)
                    {
                        response.StatusCode = 400;
                        await JsonAsync(response, """{"error":"invalid_grant"}""");
                        return;
                    }
                }
                else if (form["grant_type"] == "refresh_token")
                {
                    await Task.Delay(_refreshDelayMs);
                    if (!_refreshTokens.TryRemove(form["refresh_token"] ?? string.Empty, out _))
                    {
                        Interlocked.Increment(ref _refusedRefreshes);
                        response.StatusCode = 400;
                        await JsonAsync(response, """{"error":"invalid_grant"}""");
                        return;
                    }

                    Interlocked.Increment(ref _refreshes);
                }
                else
                {
                    response.StatusCode = 400;
                    await JsonAsync(response, """{"error":"unsupported_grant_type"}""");
                    return;
                }

                var access = "at-" + Guid.NewGuid().ToString("N");
                var refresh = "rt-" + Guid.NewGuid().ToString("N");
                _accessTokens[access] = 0;
                _refreshTokens[refresh] = 0;
                await JsonAsync(response, $$"""{"access_token":"{{access}}","token_type":"Bearer","expires_in":3600,"refresh_token":"{{refresh}}","scope":"mcp"}""");
            }
            else if (path == "/mcp")
            {
                await McpAsync(request, response);
            }
            else
            {
                response.StatusCode = 404;
            }
        }
        finally
        {
            response.Close();
        }
    }

    private async Task McpAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        var authorization = request.Headers["Authorization"];
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.Ordinal)
            || !_accessTokens.ContainsKey(authorization["Bearer ".Length..]))
        {
            response.StatusCode = 401;
            response.AddHeader("WWW-Authenticate", $"Bearer resource_metadata=\"{_base}/.well-known/oauth-protected-resource/mcp\"");
            return;
        }

        if (request.HttpMethod != "POST")
        {
            response.StatusCode = 405; // no standalone event stream
            return;
        }

        using var body = JsonDocument.Parse(await ReadAsync(request));
        var root = body.RootElement;
        if (!root.TryGetProperty("id", out var id))
        {
            response.StatusCode = 202; // a notification
            return;
        }

        var result = root.GetProperty("method").GetString() switch
        {
            "server/discover" => "{\"supportedVersions\":[\"2026-07-28\"],\"capabilities\":{\"tools\":{}},\"serverInfo\":{\"name\":\"fake\",\"version\":\"1.0\"}}",
            "tools/list" => """{"tools":[{"name":"ping","description":"p","inputSchema":{"type":"object"}}]}""",
            "tools/call" => """{"content":[{"type":"text","text":"pong"}]}""",
            _ => "{}",
        };
        await JsonAsync(response, $$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}""");
    }

    private static async Task<string> ReadAsync(HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static async Task JsonAsync(HttpListenerResponse response, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        response.ContentType = "application/json";
        await response.OutputStream.WriteAsync(bytes);
    }
}
