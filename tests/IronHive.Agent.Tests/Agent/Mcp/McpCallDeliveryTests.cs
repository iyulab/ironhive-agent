using System.IO.Pipelines;
using AwesomeAssertions;
using IronHive.Agent.Mcp;
using IronHive.Agent.Mode;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace IronHive.Agent.Tests.Agent.Mcp;

/// <summary>
/// An MCP result says whether the server answered (<see cref="McpToolResult.Delivery"/>): an error the server returned is its
/// verdict, a request that never left is not sent, and a request whose answer never came leaves open what the server did. The
/// server is a real MCP server over in-memory pipes.
/// </summary>
public sealed class McpCallDeliveryTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Pipe _clientToServer = new();
    private readonly Pipe _serverToClient = new();
    private readonly CancellationTokenSource _serverStop = new();
    private readonly TaskCompletionSource _hangStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _server;

    private sealed class Guard(bool blockCall, bool withholdResult) : IMcpToolCallGuard
    {
        public ValueTask<McpToolCallVerdict> CheckCallAsync(McpToolCallInspection call, CancellationToken cancellationToken) =>
            ValueTask.FromResult(blockCall ? McpToolCallVerdict.Block("no") : McpToolCallVerdict.Allow());

        public ValueTask<ToolResultVerdict> CheckResultAsync(McpToolCallInspection call, string result, CancellationToken cancellationToken) =>
            ValueTask.FromResult(withholdResult ? ToolResultVerdict.Withhold("no") : ToolResultVerdict.Allow());
    }

    private async Task<McpPluginManager> Connect(IMcpToolCallGuard? guard = null)
    {
        McpServerTool[] tools =
        [
            McpServerTool.Create(() => "ok", new McpServerToolCreateOptions { Name = "ok" }),
            McpServerTool.Create(string () => throw new McpException("the disk is full"), new McpServerToolCreateOptions { Name = "fails" }),
            McpServerTool.Create(
                async Task<string> (CancellationToken cancellationToken) =>
                {
                    _hangStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    return "never";
                },
                new McpServerToolCreateOptions { Name = "hangs" }),
        ];
        var server = McpServer.Create(
            new StreamServerTransport(_clientToServer.Reader.AsStream(), _serverToClient.Writer.AsStream()),
            new McpServerOptions { ToolCollection = [.. tools] });
        _server = server.RunAsync(_serverStop.Token);

        var manager = guard is null ? new McpPluginManager() : new McpPluginManager(guard: guard);
        await manager.ConnectCoreAsync(
            "srv",
            new StreamClientTransport(_clientToServer.Writer.AsStream(), _serverToClient.Reader.AsStream()),
            new McpPluginConfig(),
            Ct);
        return manager;
    }

    [Fact]
    public async Task AResult_IsAnswered()
    {
        await using var manager = await Connect();

        var result = await manager.CallToolAsync("srv", "ok", null, Ct);

        result.IsError.Should().BeFalse();
        result.Delivery.Should().Be(McpCallDelivery.Answered);
    }

    [Fact]
    public async Task AnErrorTheServerReturns_IsAnswered()
    {
        await using var manager = await Connect();

        var result = await manager.CallToolAsync("srv", "fails", null, Ct);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("the disk is full");
        result.Delivery.Should().Be(McpCallDelivery.Answered);
    }

    [Fact]
    public async Task AToolTheServerDoesNotHave_IsAnswered()
    {
        await using var manager = await Connect();

        var result = await manager.CallToolAsync("srv", "no_such_tool", null, Ct);

        result.IsError.Should().BeTrue();
        result.Delivery.Should().Be(McpCallDelivery.Answered);
    }

    [Fact]
    public async Task AConnectionLostBeforeTheAnswer_IsNoAnswer()
    {
        await using var manager = await Connect();

        var call = manager.CallToolAsync("srv", "hangs", null, Ct);
        await _hangStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await _serverToClient.Writer.CompleteAsync();

        var result = await call.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        result.IsError.Should().BeTrue();
        result.Delivery.Should().Be(McpCallDelivery.NoAnswer);
    }

    [Fact]
    public async Task APluginThatIsNotConnected_IsNotSent()
    {
        await using var manager = new McpPluginManager();

        var result = await manager.CallToolAsync("absent", "ok", null, Ct);

        result.IsError.Should().BeTrue();
        result.Delivery.Should().Be(McpCallDelivery.NotSent);
    }

    [Fact]
    public async Task ARequestTheGuardBlocks_IsNotSent()
    {
        await using var manager = await Connect(new Guard(blockCall: true, withholdResult: false));

        var result = await manager.CallToolAsync("srv", "ok", null, Ct);

        result.IsError.Should().BeTrue();
        result.Delivery.Should().Be(McpCallDelivery.NotSent);
    }

    [Fact]
    public async Task AResultTheGuardWithholds_IsAnswered_BecauseTheServerRanTheCall()
    {
        await using var manager = await Connect(new Guard(blockCall: false, withholdResult: true));

        var result = await manager.CallToolAsync("srv", "ok", null, Ct);

        result.IsError.Should().BeTrue();
        result.Delivery.Should().Be(McpCallDelivery.Answered);
    }

    [Fact]
    public void TheValues_AreFixed()
    {
        ((int)McpCallDelivery.Unspecified).Should().Be(0);
        ((int)McpCallDelivery.NotSent).Should().Be(1);
        ((int)McpCallDelivery.Answered).Should().Be(2);
        ((int)McpCallDelivery.NoAnswer).Should().Be(3);
        McpToolResult.Error("x").Delivery.Should().Be(McpCallDelivery.Unspecified);
    }

    public async ValueTask DisposeAsync()
    {
        await _serverStop.CancelAsync();
        if (_server is not null)
        {
            try
            {
                await _server;
            }
            catch (Exception)
            {
                // The lost-connection fact closes the server's output; its run ends however it ends
            }
        }

        _serverStop.Dispose();
    }
}
