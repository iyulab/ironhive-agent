using IronHive.Agent.Mcp;
using IronHive.Agent.Tests.Tools;
using Xunit;

namespace IronHive.Agent.Tests.Mcp;

/// <summary>
/// The environment a stdio server is really started with, read from a program that writes its own to a file: what the app
/// withholds is absent, the rest is inherited, and what the plugin's own entry sets is passed.
/// </summary>
[Collection(ProcessWideStateGroup.Name)]
public sealed class McpWithheldEnvironmentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mcpenv").FullName;
    private readonly string _secret = "IH_SECRET_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
    private readonly string _plain = "IH_PLAIN_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public McpWithheldEnvironmentTests()
    {
        Environment.SetEnvironmentVariable(_secret, "from-the-app");
        Environment.SetEnvironmentVariable(_plain, "plain");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_secret, null);
        Environment.SetEnvironmentVariable(_plain, null);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task By_default_a_server_inherits_every_variable()
    {
        var seen = await EnvironmentOfServer(withheld: null);

        Assert.Contains($"{_secret}=from-the-app", seen);
        Assert.Contains($"{_plain}=plain", seen);
    }

    [Fact]
    public async Task A_withheld_variable_is_absent_and_the_rest_is_inherited()
    {
        var seen = await EnvironmentOfServer(() => [_secret, "IH_NOT_SET_ANYWHERE", " "]);

        Assert.DoesNotContain(seen, line => line.StartsWith(_secret, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(seen, line => line.StartsWith("IH_NOT_SET_ANYWHERE", StringComparison.Ordinal));
        Assert.Contains($"{_plain}=plain", seen);
    }

    [Fact]
    public async Task A_copy_of_a_withheld_value_is_withheld_with_it()
    {
        Environment.SetEnvironmentVariable(_plain, "from-the-app");

        var seen = await EnvironmentOfServer(() => [_secret]);

        Assert.DoesNotContain(seen, line => line.Contains("from-the-app", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_withheld_variable_the_plugin_sets_itself_is_passed_with_that_value()
    {
        var seen = await EnvironmentOfServer(() => [_secret], new Dictionary<string, string> { [_secret] = "from-the-entry" });

        Assert.Contains($"{_secret}=from-the-entry", seen);
    }

    [Fact]
    public async Task A_withheld_variable_the_plugin_asks_for_by_name_is_inherited()
    {
        var seen = await EnvironmentOfServer(() => [_secret, _plain], inherited: [_secret]);

        Assert.Contains($"{_secret}=from-the-app", seen);
        Assert.DoesNotContain($"{_plain}=plain", seen);
    }

    [Theory]
    [InlineData("plugins.yaml", "plugins:\n  p:\n    command: server\n    inheritEnv: [API_KEY, TOKEN]\n")]
    [InlineData("plugins.json", """{"mcpServers":{"p":{"command":"server","inheritEnv":["API_KEY","TOKEN"]}}}""")]
    public void A_plugin_file_names_the_variables_a_server_inherits(string file, string text)
    {
        var path = Path.Combine(_root, file);
        File.WriteAllText(path, text);

        var config = McpPluginsConfigLoader.LoadFromFile(path);

        Assert.Empty(config.Issues);
        Assert.Equal(["API_KEY", "TOKEN"], config.Plugins["p"].InheritedEnvironment!);
        Assert.False(McpPluginHotReloader.ConfigEquals(config.Plugins["p"], config.Plugins["p"] with { InheritedEnvironment = ["API_KEY"] }));
    }

    [Theory]
    [InlineData("plugins.yaml", "plugins:\n  p:\n    command: server\n    inheritEnv: API_KEY\n")]
    [InlineData("plugins.json", """{"mcpServers":{"p":{"command":"server","inheritEnv":"API_KEY"}}}""")]
    public void A_text_in_place_of_the_list_is_refused(string file, string text)
    {
        var path = Path.Combine(_root, file);
        File.WriteAllText(path, text);

        var config = McpPluginsConfigLoader.LoadFromFile(path);

        Assert.Empty(config.Plugins);
        Assert.Equal(McpConfigIssueKind.Refused, Assert.Single(config.Issues).Kind);
    }

    [Fact]
    public async Task The_names_are_asked_for_at_each_start()
    {
        string[] names = [];
        await using var manager = new McpPluginManager { WithheldEnvironmentVariables = () => names };

        var before = await EnvironmentOfServer(manager);
        names = [_secret];
        var after = await EnvironmentOfServer(manager);

        Assert.Contains($"{_secret}=from-the-app", before);
        Assert.DoesNotContain($"{_secret}=from-the-app", after);
    }

    [Fact]
    public void On_Windows_a_name_matches_whatever_its_case_and_elsewhere_exactly()
    {
        var config = new McpPluginConfig
        {
            Command = "/opt/tools/server",
            Environment = new Dictionary<string, string> { ["api_key"] = "entry" },
        };

        var windows = McpPluginManager.CreateStdioOptions("p", config, windows: true, null, null, @"C:\Windows\System32", ["API_KEY"]);
        var unix = McpPluginManager.CreateStdioOptions("p", config, windows: false, null, null, "/", ["API_KEY"]);

        Assert.False(windows.EnvironmentVariables!.ContainsKey("API_KEY"));
        Assert.Equal("entry", windows.EnvironmentVariables["api_key"]);
        Assert.Null(unix.EnvironmentVariables!["API_KEY"]);
        Assert.Equal("entry", unix.EnvironmentVariables["api_key"]);
    }

    private async Task<string[]> EnvironmentOfServer(Func<IEnumerable<string>>? withheld, Dictionary<string, string>? own = null, string[]? inherited = null)
    {
        await using var manager = new McpPluginManager { WithheldEnvironmentVariables = withheld };
        return await EnvironmentOfServer(manager, own, inherited);
    }

    private async Task<string[]> EnvironmentOfServer(
        McpPluginManager manager, Dictionary<string, string>? own = null, string[]? inherited = null)
    {
        var file = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".txt");
        var windows = OperatingSystem.IsWindows();
        var script = Path.Combine(_root, windows ? "print-env.cmd" : "print-env.sh");
        await File.WriteAllTextAsync(script, windows ? $"@set > \"{file}\"\r\n" : $"env > '{file}'\n", TestContext.Current.CancellationToken);
        var config = new McpPluginConfig
        {
            Command = windows ? "cmd.exe" : "/bin/sh",
            // The program writes its environment and ends, so the handshake fails: only the file matters.
            Arguments = windows ? ["/c", script] : [script],
            Environment = own,
            InheritedEnvironment = inherited,
            AutoReconnect = false,
        };

        await Assert.ThrowsAnyAsync<Exception>(() => manager.ConnectAsync("env", config, TestContext.Current.CancellationToken));
        return await File.ReadAllLinesAsync(file, TestContext.Current.CancellationToken);
    }
}
