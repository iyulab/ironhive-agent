using AwesomeAssertions;
using IronHive.Agent.Mode;
using IronHive.Agent.Permissions;
using IronHive.Agent.Tools;

namespace IronHive.Agent.Tests.Tools;

/// <summary>
/// A link inside the working folder that leads out of it, put to the two boundaries a host has: the tool-call policy
/// (the verdict before a call runs) and <see cref="FileToolOptions.AllowedRoots"/> (the tools' own refusal).
/// </summary>
public sealed class LinkedPathBoundaryTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), $"link-boundary-{Guid.NewGuid():N}");
    private readonly string _work;
    private readonly string _outside;
    private readonly string _secret;

    public LinkedPathBoundaryTests()
    {
        _work = Path.Combine(_base, "work");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(Path.Combine(_work, "src"));
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_work, "src", "inside.txt"), "inside needle");
        _secret = Path.Combine(_outside, "secret.txt");
        File.WriteAllText(_secret, "TOP-SECRET needle");
    }

    public void Dispose()
    {
        if (Directory.Exists(_base))
        {
            // Links go first, so removing the tree never follows one.
            RemoveLinks(new DirectoryInfo(_base));
            Directory.Delete(_base, recursive: true);
        }
    }

    private static void RemoveLinks(DirectoryInfo directory)
    {
        foreach (var entry in directory.GetFileSystemInfos())
        {
            if (entry.LinkTarget is not null)
            {
                entry.Delete();
            }
            else if (entry is DirectoryInfo child)
            {
                RemoveLinks(child);
            }
        }
    }

    private static void LinkDirectory(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "This account cannot create symbolic links.");
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                ArgumentList = { "/c", "mklink", "/J", link, target },
                RedirectStandardOutput = true,
            })!;
            process.WaitForExit();
            process.ExitCode.Should().Be(0);
        }
    }

    private ToolCallPolicy Policy() => new(new PermissionConfig
    {
        WorkingDirectory = _work,
        Read = [new PermissionRule { Pattern = "**", Action = PermissionAction.Allow }],
        Edit = [new PermissionRule { Pattern = "**", Action = PermissionAction.Allow }],
        AskBeforeDelete = false,
        DefaultAction = PermissionAction.Deny,
    });

    [Theory]
    [InlineData("t/secret.txt", "src/taken.txt")]
    [InlineData("src/inside.txt", "t/taken.txt")]
    public void ThePolicy_RefusesAMoveWhoseEitherEndGoesThroughTheLink(string source, string destination)
    {
        LinkDirectory(Path.Combine(_work, "t"), _outside);

        var verdict = Policy().Evaluate("move_file", new Dictionary<string, object?>
        {
            ["source"] = source,
            ["destination"] = destination,
        });

        verdict.Verdict.Should().Be(PermissionAction.Deny);
    }

    [Theory]
    [InlineData("read_file")]
    [InlineData("write_file")]
    [InlineData("edit_file")]
    [InlineData("delete_file")]
    [InlineData("grep_files")]
    public void ThePolicy_RefusesAFileToolPointedThroughTheLink(string tool)
    {
        LinkDirectory(Path.Combine(_work, "t"), _outside);
        var path = tool == "grep_files" ? "t" : "t/secret.txt";

        var verdict = Policy().Evaluate(tool, new Dictionary<string, object?> { ["path"] = path });

        verdict.Verdict.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public async Task TheRoots_RefuseAPathThatGoesThroughALinkOutOfThem()
    {
        LinkDirectory(Path.Combine(_work, "t"), _outside);
        var confined = new ToolProvider(_work, new FileToolOptions { AllowedRoots = ["."] });
        var token = TestContext.Current.CancellationToken;

        var read = await confined.ReadFile("t/secret.txt", cancellationToken: token);
        var written = await confined.WriteFile("t/made.txt", "x", cancellationToken: token);
        var searched = await confined.GrepFiles("needle", "*.txt", "t", token);

        read.Should().Contain("outside the directories").And.NotContain("TOP-SECRET");
        written.Should().Contain("outside the directories");
        File.Exists(Path.Combine(_outside, "made.txt")).Should().BeFalse();
        searched.Should().Contain("outside the directories").And.NotContain("TOP-SECRET");
        confined.ListDirectory("t").Should().Contain("outside the directories").And.NotContain("secret.txt");
        confined.MoveFile("src/inside.txt", "t/taken.txt").Should().Contain("outside the directories");
        confined.DeleteFile("t/secret.txt").Should().Contain("outside the directories");
        File.Exists(_secret).Should().BeTrue();
    }

    [Fact]
    public async Task TheRoots_ASearchDoesNotReadAFileLinkThatLeadsOut()
    {
        var link = Path.Combine(_work, "src", "linked.txt");
        try
        {
            File.CreateSymbolicLink(link, _secret);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account cannot create symbolic links to files.");
        }

        var confined = new ToolProvider(_work, new FileToolOptions { AllowedRoots = ["."] });

        var found = await confined.GrepFiles("needle", "**/*.txt", ".", TestContext.Current.CancellationToken);

        found.Should().Contain("inside.txt").And.NotContain("TOP-SECRET");
        confined.GlobFiles("**/*.txt").Should().NotContain("linked.txt");
    }

    [Fact]
    public async Task ASearchWithoutReadRules_DoesNotReadAFileALinkTakesOutOfTheSearchedFolder()
    {
        try
        {
            File.CreateSymbolicLink(Path.Combine(_work, "src", "linked.txt"), _secret);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account cannot create symbolic links to files.");
        }

        var found = await new ToolProvider(_work).GrepFiles("needle", "**/*.txt", ".", TestContext.Current.CancellationToken);

        found.Should().Contain("inside.txt").And.NotContain("TOP-SECRET")
            .And.Contain("a link leads out of the folder searched: src/linked.txt");
    }

    [Fact]
    public async Task ASearchWithRulesOfTheHostsOwn_AsksAboutTheFileALinkLeadsTo()
    {
        File.WriteAllText(Path.Combine(_outside, "keys.env"), "needle TOP-SECRET");
        try
        {
            File.CreateSymbolicLink(Path.Combine(_work, "src", "notes.txt"), Path.Combine(_outside, "keys.env"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account cannot create symbolic links to files.");
        }

        var rules = new FileReadRules
        {
            IsVisible = _ => true,
            MayReturnContent = (_, file) => !file.EndsWith(".env", StringComparison.Ordinal),
        };

        var found = await new ToolProvider(_work, new FileToolOptions { ReadRules = rules })
            .GrepFiles("needle", "**/*.txt", ".", TestContext.Current.CancellationToken);

        found.Should().Contain("inside.txt").And.NotContain("TOP-SECRET").And.Contain("src/notes.txt");
    }

    [Fact]
    public async Task ASearchUnderThePermissionRules_StillReadsALinkedFileTheyAllow()
    {
        File.WriteAllText(Path.Combine(_outside, "shared.txt"), "needle SHARED");
        try
        {
            File.CreateSymbolicLink(Path.Combine(_work, "src", "shared.txt"), Path.Combine(_outside, "shared.txt"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account cannot create symbolic links to files.");
        }

        var outside = OperatingSystem.IsWindows() ? _outside.Replace('\\', '/') : _outside;
        var evaluator = new PermissionEvaluator(new PermissionConfig
        {
            WorkingDirectory = _work,
            Read = [new() { Pattern = "**", Action = PermissionAction.Allow }],
            ExternalDirectory = [new() { Pattern = outside + "/**", Action = PermissionAction.Allow }],
            DefaultAction = PermissionAction.Deny,
        });

        var found = await new ToolProvider(_work, new FileToolOptions { ReadRules = evaluator.ToReadRules() })
            .GrepFiles("needle", "**/*.txt", ".", TestContext.Current.CancellationToken);

        found.Should().Contain("needle SHARED");
    }

    [Fact]
    public async Task ASearchWhosePatternClimbsFromALinkedFolder_ReadsTheFilesItNames()
    {
        Directory.CreateDirectory(Path.Combine(_work, "a", "b"));
        File.WriteAllText(Path.Combine(_work, "top.txt"), "needle at the top");
        LinkDirectory(Path.Combine(_work, "linkdir"), Path.Combine(_work, "a", "b"));

        var found = await new ToolProvider(_work).GrepFiles("needle", "../*.txt", "linkdir", TestContext.Current.CancellationToken);

        found.Should().Contain("needle at the top").And.NotContain("a link leads out");
    }

    [Fact]
    public async Task TheRoots_ARootThatIsADriveRoot_OrALinkToOne_HoldsItsFiles()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Drive roots are a Windows spelling.");
        var drive = Path.GetPathRoot(_work)!;
        var alias = Path.Combine(_base, "drive");
        LinkDirectory(alias, drive);
        var file = Path.Combine(_work, "src", "inside.txt");
        var token = TestContext.Current.CancellationToken;

        try
        {
            var whole = new ToolProvider(_work, new FileToolOptions { AllowedRoots = [drive] });
            var linked = new ToolProvider(_work, new FileToolOptions { AllowedRoots = [alias] });

            (await whole.ReadFile(file, cancellationToken: token)).Should().Contain("inside needle");
            (await linked.ReadFile(Path.Combine(alias, file[drive.Length..]), cancellationToken: token))
                .Should().Contain("inside needle");
        }
        finally
        {
            // Not recursive: this removes the link and nothing behind it.
            Directory.Delete(alias);
        }
    }

    [Fact]
    public async Task TheRoots_ALinkThatStaysInside_AndARootThatIsALink_KeepWorking()
    {
        LinkDirectory(Path.Combine(_work, "code"), Path.Combine(_work, "src"));
        var alias = Path.Combine(_base, "alias");
        LinkDirectory(alias, _work);
        var token = TestContext.Current.CancellationToken;

        var confined = new ToolProvider(_work, new FileToolOptions { AllowedRoots = ["."] });
        var aliased = new ToolProvider(alias, new FileToolOptions { AllowedRoots = ["."] });

        (await confined.ReadFile("code/inside.txt", cancellationToken: token)).Should().Contain("inside needle");
        (await aliased.ReadFile("src/inside.txt", cancellationToken: token)).Should().Contain("inside needle");
    }
}
