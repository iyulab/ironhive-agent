using IronHive.Agent.Mcp;
using IronHive.Agent.Tools;
using Xunit;

namespace IronHive.Agent.Tests.Tools;

/// <summary>Tests that change the process's current folder or environment run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessWideStateGroup
{
    public const string Name = "ProcessWideState";
}

/// <summary>
/// A program named without a folder is the one on PATH, never a same-named file in the working folder: the resolver,
/// what an MCP stdio plugin is started with, and the shell tool.
/// </summary>
[Collection(ProcessWideStateGroup.Name)]
public sealed class ProgramLookupTests : IDisposable
{
    private static readonly bool Windows = OperatingSystem.IsWindows();
    private readonly string _root = Directory.CreateTempSubdirectory("proglookup").FullName;
    private readonly string _startDirectory = Directory.GetCurrentDirectory();
    private readonly string? _variableBefore = Environment.GetEnvironmentVariable(ProgramResolver.NoCurrentDirectoryVariable);

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_startDirectory);
        Environment.SetEnvironmentVariable(ProgramResolver.NoCurrentDirectoryVariable, _variableBefore);
        Directory.Delete(_root, recursive: true);
    }

    private string Folder(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Program(string folder, string name)
    {
        var file = Path.Combine(folder, Windows ? name + ".cmd" : name);
        File.WriteAllText(file, Windows ? "@echo off\r\n" : "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return file;
    }

    private static bool Try(string name, string? path, out string found)
        => ProgramResolver.TryResolve(name, path, Windows ? ".COM;.EXE;.BAT;.CMD" : null, Windows, out found);

    [Fact]
    public void A_bare_name_is_the_file_on_PATH_not_the_one_in_the_current_folder()
    {
        var onPath = Folder("bin");
        var working = Folder("work");
        var real = Program(onPath, "ihprobe");
        Program(working, "ihprobe");
        Directory.SetCurrentDirectory(working);

        var found = Try("ihprobe", onPath, out var path);

        Assert.True(found);
        Assert.Equal(real, path, ignoreCase: Windows);
    }

    [Fact]
    public void An_empty_or_relative_PATH_entry_is_never_searched_even_when_it_leads_to_the_current_folder()
    {
        var onPath = Folder("bin");
        var working = Folder("work");
        Program(working, "ihprobe");
        Program(onPath, "ihother");
        Directory.SetCurrentDirectory(working);
        var separator = Windows ? ";" : ":";

        // «» and «.» and a relative folder all lead to the current folder, which holds the file; none is a folder to look in.
        var relative = Try("ihprobe", string.Join(separator, "", ".", "../work", "..\\work"), out _);
        var absolute = Try("ihother", string.Join(separator, "", ".", onPath), out var path);

        Assert.False(relative);
        Assert.True(absolute);
        Assert.StartsWith(onPath, path, Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    [Fact]
    public void A_name_with_a_folder_part_is_the_callers_own_choice()
    {
        var relative = Windows ? @".\ihprobe" : "./ihprobe";
        var full = Path.Combine(Folder("elsewhere"), "ihprobe");

        Assert.True(Try(relative, path: null, out var kept));
        Assert.Equal(relative, kept);
        Assert.True(Try(full, path: null, out var keptFull));
        Assert.Equal(full, keptFull);
    }

    [Fact]
    public void A_name_that_is_on_no_PATH_folder_fails_and_asks_for_a_full_path_even_when_the_current_folder_holds_it()
    {
        var working = Folder("work");
        Program(working, "ihprobe");
        Directory.SetCurrentDirectory(working);

        Assert.False(Try("ihprobe", Folder("empty"), out _));
        var error = Assert.Throws<FileNotFoundException>(() => ProgramResolver.Resolve("ih-no-such-program-" + Guid.NewGuid().ToString("N")));
        Assert.Contains("full path", error.Message);
        Assert.Contains("working folder is not searched", error.Message);
    }

    [Fact]
    public void On_Linux_a_file_that_cannot_be_executed_is_not_a_program()
    {
        Assert.SkipWhen(Windows, "Execute permission is a Unix notion.");
        var onPath = Folder("bin");
        var file = Path.Combine(onPath, "ihprobe");
        File.WriteAllText(file, "x");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.False(Try("ihprobe", onPath, out _));
    }

    [Fact]
    public void On_Windows_a_name_without_extension_is_tried_with_each_PATHEXT_extension()
    {
        Assert.SkipUnless(Windows, "PATHEXT is Windows only.");
        var onPath = Folder("bin");
        var real = Program(onPath, "ihprobe");

        Assert.True(Try("ihprobe", onPath, out var path));
        Assert.Equal(real, path, ignoreCase: true);
        Assert.True(Try("ihprobe.cmd", onPath, out var asWritten));
        Assert.Equal(real, asWritten, ignoreCase: true);
    }

    [Fact]
    public void A_plugin_command_named_without_a_folder_is_started_by_its_PATH_path_on_Linux()
    {
        Assert.SkipWhen(Windows, "Windows plugins go through cmd.exe, see the Windows facts.");
        var onPath = Folder("bin");
        var real = Program(onPath, "ihplugin");
        var working = Folder("work");
        Program(working, "ihplugin");
        Directory.SetCurrentDirectory(working);
        var config = new McpPluginConfig { Command = "ihplugin", Arguments = ["--stdio"], WorkingDirectory = working };

        var options = McpPluginManager.CreateStdioOptions("plugin", config, windows: false, onPath, pathExtVariable: null, systemDirectory: "");

        Assert.Equal(real, options.Command);
        Assert.Equal(["--stdio"], options.Arguments);
        Assert.Equal(working, options.WorkingDirectory);
    }

    [Fact]
    public void A_plugin_command_that_is_on_no_PATH_folder_fails_before_a_process_is_started()
    {
        var config = new McpPluginConfig { Command = "ihplugin-" + Guid.NewGuid().ToString("N") };

        var error = Assert.Throws<FileNotFoundException>(
            () => McpPluginManager.CreateStdioOptions("plugin", config, Windows, Folder("empty"), Windows ? ".COM;.EXE;.BAT;.CMD" : null, Environment.SystemDirectory));

        Assert.Contains("full path", error.Message);
    }

    [Fact]
    public void A_plugin_command_with_a_folder_part_is_kept_as_written_on_Linux()
    {
        Assert.SkipWhen(Windows, "Linux form; the Windows form is in the next facts.");
        var config = new McpPluginConfig { Command = "/opt/tools/ihplugin" };

        var options = McpPluginManager.CreateStdioOptions("plugin", config, windows: false, pathVariable: null, pathExtVariable: null, systemDirectory: "");

        Assert.Equal("/opt/tools/ihplugin", options.Command);
    }

    [Fact]
    public void On_Windows_a_plugin_is_started_through_the_system_folders_cmd_exe_and_the_shell_skips_the_current_folder()
    {
        Assert.SkipUnless(Windows, "Needs Windows path rules for the PATH folder.");
        var onPath = Folder("bin");
        Program(onPath, "ihplugin");
        var config = new McpPluginConfig
        {
            Command = "ihplugin",
            Arguments = ["-y", "some-server"],
            Environment = new Dictionary<string, string> { ["KEY"] = "value" }
        };

        var options = McpPluginManager.CreateStdioOptions("plugin", config, windows: true, onPath, ".COM;.EXE;.BAT;.CMD", @"C:\Windows\System32");

        Assert.Equal(Path.Combine(@"C:\Windows\System32", "cmd.exe"), options.Command);
        Assert.Equal(["/c", "ihplugin", "-y", "some-server"], options.Arguments);
        Assert.Equal("1", options.EnvironmentVariables![ProgramResolver.NoCurrentDirectoryVariable]);
        Assert.Equal("value", options.EnvironmentVariables["KEY"]);
    }

    [Fact]
    public void On_Windows_a_bare_cmd_exe_command_is_the_system_folders_and_any_value_of_the_variable_becomes_1()
    {
        var config = new McpPluginConfig
        {
            Command = "CMD.EXE",
            Arguments = ["/c", "tool"],
            Environment = new Dictionary<string, string> { ["nodefaultcurrentdirectoryinexepath"] = "0" }
        };

        var options = McpPluginManager.CreateStdioOptions("plugin", config, windows: true, pathVariable: null, pathExtVariable: null, @"C:\Windows\System32");

        Assert.Equal(Path.Combine(@"C:\Windows\System32", "cmd.exe"), options.Command);
        Assert.Equal(["/c", "tool"], options.Arguments);
        Assert.Equal("1", Assert.Single(options.EnvironmentVariables!).Value);
    }

    [Fact]
    public void On_Windows_a_cmd_exe_command_with_a_folder_part_is_kept_as_written()
    {
        var config = new McpPluginConfig { Command = @"D:\shells\cmd.exe", Arguments = ["/c", "tool"] };

        var options = McpPluginManager.CreateStdioOptions("plugin", config, windows: true, pathVariable: null, pathExtVariable: null, @"C:\Windows\System32");

        Assert.Equal(@"D:\shells\cmd.exe", options.Command);
        Assert.Equal(["/c", "tool"], options.Arguments);
    }

    [Fact]
    public async Task On_Windows_the_shell_tool_does_not_run_a_program_the_working_folder_holds_under_a_bare_name()
    {
        Assert.SkipUnless(Windows, "The shell on Linux does not search the current folder.");
        var working = Folder("work");
        File.WriteAllText(Path.Combine(working, "ihplanted.bat"), "@echo PLANTED-RAN\r\n");
        Environment.SetEnvironmentVariable(ProgramResolver.NoCurrentDirectoryVariable, null);
        var tools = new ToolProvider(working);

        var bare = await tools.ExecuteCommand("ihplanted", cancellationToken: TestContext.Current.CancellationToken);
        var explicitPath = await tools.ExecuteCommand(@".\ihplanted", cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain("PLANTED-RAN", bare);
        Assert.Contains("PLANTED-RAN", explicitPath);
    }

    [Fact]
    public async Task On_Windows_the_shell_tool_starts_the_system_folders_cmd_exe_not_one_in_the_current_folder()
    {
        Assert.SkipUnless(Windows, "Windows lookup rules.");
        var working = Folder("work");
        // A stand-in named cmd.exe that is not a shell: if it were started, «echo shell-ran» would not print.
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), Path.Combine(working, "cmd.exe"));
        Directory.SetCurrentDirectory(working);
        Environment.SetEnvironmentVariable(ProgramResolver.NoCurrentDirectoryVariable, null);
        var tools = new ToolProvider(working);

        var result = await tools.ExecuteCommand("echo shell-ran", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("Exit code: 0", result);
        Assert.Contains("shell-ran", result);
    }
}
