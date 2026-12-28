using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using IronHive.DeepResearch.Abstractions;
using IronHive.DeepResearch.Extensions;
using IronHive.DeepResearch.Options;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IronHive.DeepResearch.Tests.Extensions;

/// <summary>
/// The page reader as the registration builds it, against a server on this machine: which addresses it opens, and whether
/// the options reach the client that sends the requests.
/// </summary>
public sealed class ResearchHttpClientTests
{
    [Fact]
    public async Task APageOnAPrivateAddress_IsNotRequested_ByDefault()
    {
        await using var site = new LoopbackSite();
        await using var provider = Build(_ => { });

        var page = await provider.GetRequiredService<IContentExtractor>()
            .ExtractAsync(site.Address, cancellationToken: TestContext.Current.CancellationToken);

        page.Success.Should().BeFalse();
        page.ErrorMessage.Should().Contain("PublicAddressesOnly", "the reader of the failure must learn what refused it");
        site.Connections.Should().Be(0, "refusing after the connection would already have reached the service");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThroughWebFlux_TheOptionDecidesToo(bool publicOnly)
    {
        await using var site = new LoopbackSite();
        await using var provider = Build(o =>
        {
            o.UseWebFluxPackage = true;
            o.PublicAddressesOnly = publicOnly;
        });

        var page = await provider.GetRequiredService<IContentExtractor>()
            .ExtractAsync(site.Address, cancellationToken: TestContext.Current.CancellationToken);

        page.Success.Should().Be(!publicOnly, page.ErrorMessage);
        (site.Connections > 0).Should().Be(!publicOnly);
    }

    [Fact]
    public async Task ARefusedAddress_IsNotTriedAgain()
    {
        await using var site = new LoopbackSite();
        await using var provider = Build(o => o.MaxRetries = 3);

        var started = TimeProvider.System.GetTimestamp();
        await provider.GetRequiredService<IContentExtractor>()
            .ExtractAsync(site.Address, cancellationToken: TestContext.Current.CancellationToken);

        // The first wait between two attempts is a second or so, and three attempts would take several.
        TimeProvider.System.GetElapsedTime(started).Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task WithTheOptionOff_ThePageIsRead()
    {
        await using var site = new LoopbackSite();
        await using var provider = Build(o => o.PublicAddressesOnly = false);

        var page = await provider.GetRequiredService<IContentExtractor>()
            .ExtractAsync(site.Address, cancellationToken: TestContext.Current.CancellationToken);

        page.Success.Should().BeTrue(page.ErrorMessage);
        page.Content.Should().Contain("Inside text");
    }

    [Theory]
    [InlineData(1, true, 2)]
    [InlineData(0, false, 1)]
    public async Task MaxRetries_ReachesTheClientThatReadsPages(int maxRetries, bool read, int requests)
    {
        await using var site = new LoopbackSite(failFirst: 1);
        await using var provider = Build(o =>
        {
            o.PublicAddressesOnly = false;
            o.MaxRetries = maxRetries;
        });

        var page = await provider.GetRequiredService<IContentExtractor>()
            .ExtractAsync(site.Address, cancellationToken: TestContext.Current.CancellationToken);

        page.Success.Should().Be(read);
        site.Requests.Should().Be(requests);
    }

    [Fact]
    public async Task TheCallersCancellation_IsNotReportedAsATimeout()
    {
        await using var site = new LoopbackSite();
        await using var provider = Build(o => o.PublicAddressesOnly = false);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => provider.GetRequiredService<IContentExtractor>().ExtractAsync(site.Address, cancellationToken: cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static ServiceProvider Build(Action<DeepResearchOptions> configure) =>
        new ServiceCollection().AddLogging().AddContentExtractor(configure).BuildServiceProvider();

    /// <summary>A one-page site that counts what reaches it. It answers 503 to the first <c>failFirst</c> requests.</summary>
    private sealed class LoopbackSite : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _connections;
        private int _requests;

        public LoopbackSite(int failFirst = 0)
        {
            _listener.Start();
            Address = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/page";
            _loop = ServeAsync(failFirst);
        }

        public string Address { get; }

        public int Connections => Volatile.Read(ref _connections);

        public int Requests => Volatile.Read(ref _requests);

        private async Task ServeAsync(int failFirst)
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _connections);
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 })
                    {
                    }

                    var ok = Interlocked.Increment(ref _requests) > failFirst;
                    var body = "<html><head><title>T</title></head><body><p>Inside text of the page.</p></body></html>";
                    var status = ok ? "200 OK" : "503 Service Unavailable";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status}\r\nContent-Type: text/html\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), _stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // The test is over.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _loop;
            _listener.Dispose();
            _stop.Dispose();
        }
    }
}
