using AwesomeAssertions;
using IronHive.Agent.Permissions;
using Xunit;

namespace IronHive.Agent.Tests.Permissions;

/// <summary>
/// A path rule judges the file a name leads to, not only the name as it is written.
/// </summary>
/// <remarks>
/// The file tools open a path as the system does: a symbolic link (on Windows also a junction) anywhere in
/// it takes the call somewhere else. Both the written path and the place it leads to answer to the rules,
/// and the stricter verdict wins.
/// </remarks>
public sealed class LinkedPathTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "perm-link-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly string _outside;

    public LinkedPathTests()
    {
        _root = Path.Combine(_base, "work");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        Directory.CreateDirectory(Path.Combine(_root, "private"));
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(_root, "private", "a.txt"), "private");
        File.WriteAllText(Path.Combine(_root, "src", "a.cs"), "code");
    }

    public void Dispose() => LinkedTree.Delete(_base);

    private PermissionEvaluator Evaluator(
        PermissionAction defaultAction = PermissionAction.Deny,
        string? workingDirectory = null,
        params PermissionRule[] external) => new(new PermissionConfig
        {
            WorkingDirectory = workingDirectory ?? _root,
            Read = [Allow("**"), Deny("private/**")],
            Edit = [Allow("**"), Deny("private/**")],
            ExternalDirectory = [.. external],
            DefaultAction = defaultAction,
        });

    private static PermissionRule Allow(string pattern) => new() { Pattern = pattern, Action = PermissionAction.Allow };

    private static PermissionRule Deny(string pattern) =>
        new() { Pattern = pattern, Action = PermissionAction.Deny, Priority = 10 };

    private static string Slashed(string path) => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    // A folder link: a symbolic link where the account may make one, otherwise (Windows) a junction.
    private static void LinkDirectory(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "This account cannot create symbolic links.");
            MakeJunction(link, target);
        }
    }

    private static void MakeJunction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            ArgumentList = { "/c", "mklink", "/J", link, Path.GetFullPath(target, Path.GetDirectoryName(link)!) },
            RedirectStandardOutput = true,
        })!;
        process.WaitForExit();
        process.ExitCode.Should().Be(0);
    }

    private static void LinkFile(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account cannot create symbolic links to files.");
        }
    }

    [Fact]
    public void AFolderLinkThatLeavesTheWorkingDirectory_IsJudgedAsOutsideIt()
    {
        LinkDirectory(Path.Combine(_root, "t"), _outside);
        var evaluator = Evaluator();

        foreach (var verdict in new[]
        {
            evaluator.EvaluateRead("t/secret.txt"),
            evaluator.EvaluateEdit("t/made.txt"),
            evaluator.EvaluateDelete("t/secret.txt"),
            evaluator.EvaluateRead("t"),
            evaluator.EvaluateRead(Path.Combine(_root, "t", "secret.txt")),
        })
        {
            verdict.Action.Should().Be(PermissionAction.Deny);
            verdict.OutsideWorkingDirectory.Should().BeTrue();
        }
    }

    [Fact]
    public void AFileLinkThatLeavesTheWorkingDirectory_IsJudgedAsOutsideIt()
    {
        LinkFile(Path.Combine(_root, "src", "s.txt"), Path.Combine(_outside, "secret.txt"));

        Evaluator().EvaluateRead("src/s.txt").Action.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void ALinkToAFileThatIsNotThereYet_IsJudgedWhereTheWriteWouldLand()
    {
        LinkFile(Path.Combine(_root, "src", "new.txt"), Path.Combine(_outside, "made.txt"));

        Evaluator().EvaluateEdit("src/new.txt").Action.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void ALinkIntoAFolderARuleRefuses_IsRefused()
    {
        LinkDirectory(Path.Combine(_root, "open"), Path.Combine(_root, "private"));
        var evaluator = Evaluator();

        evaluator.EvaluateRead("open/a.txt").Action.Should().Be(PermissionAction.Deny);
        evaluator.EvaluateEdit("open/b.txt").Action.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void ARefusalThatNamesTheLink_StillHolds()
    {
        // "private" is itself a link to a folder the rules allow.
        Directory.Delete(Path.Combine(_root, "private"), recursive: true);
        LinkDirectory(Path.Combine(_root, "private"), Path.Combine(_root, "src"));

        Evaluator().EvaluateRead("private/a.cs").Action.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void ALinkThatStaysInsideAndLeadsToAnAllowedPlace_KeepsWorking()
    {
        LinkDirectory(Path.Combine(_root, "code"), Path.Combine(_root, "src"));
        var evaluator = Evaluator();

        evaluator.EvaluateRead("code/a.cs").Action.Should().Be(PermissionAction.Allow);
        evaluator.EvaluateEdit("code/new.cs").Action.Should().Be(PermissionAction.Allow);
    }

    [Fact]
    public void AChainOfLinks_IsFollowedToItsEnd()
    {
        LinkDirectory(Path.Combine(_root, "second"), _outside);
        LinkDirectory(Path.Combine(_root, "first"), Path.Combine(_root, "second"));

        Evaluator().EvaluateRead("first/secret.txt").Action.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void AnExternalDirectoryRuleForTheRealPlace_CoversTheLink()
    {
        LinkDirectory(Path.Combine(_root, "t"), _outside);
        var evaluator = Evaluator(external: Allow(Slashed(_outside) + "/**"));

        var verdict = evaluator.EvaluateRead("t/secret.txt");

        verdict.Action.Should().Be(PermissionAction.Allow);
        verdict.OutsideWorkingDirectory.Should().BeTrue();
    }

    [Theory]
    [InlineData(PermissionAction.Allow, PermissionAction.Deny)]
    [InlineData(PermissionAction.Deny, PermissionAction.Allow)]
    public void AnExternalDirectoryRuleThatNamesALink_SpeaksAboutTheFolderByItsOwnNameToo(
        PermissionAction action, PermissionAction defaultAction)
    {
        var alias = Path.Combine(_base, "alias");
        LinkDirectory(alias, _outside);
        var evaluator = Evaluator(defaultAction, external: new PermissionRule { Pattern = Slashed(alias) + "/**", Action = action });

        evaluator.EvaluateRead(Path.Combine(alias, "secret.txt")).Action.Should().Be(action);
        evaluator.EvaluateRead(Path.Combine(_outside, "secret.txt")).Action.Should().Be(action);
        evaluator.EvaluateExternalDirectory(Path.Combine(_outside, "deep")).Action.Should().Be(action);
    }

    [Fact]
    public void AnotherNameOfAnExternalFolder_AnswersToTheRuleForTheFolder_AndToARefusalOfThatName()
    {
        var other = Path.Combine(_base, "other");
        LinkDirectory(other, _outside);
        var allowed = Allow(Slashed(_outside) + "/**");
        var file = Path.Combine(other, "secret.txt");

        Evaluator(external: allowed).EvaluateRead(file).Action.Should().Be(PermissionAction.Allow);
        Evaluator(external: [allowed, Deny(Slashed(other) + "/**")]).EvaluateRead(file).Action.Should().Be(PermissionAction.Deny);
        // The other way round: a rule that matches only the name as written does not open the place it leads to.
        Evaluator(external: Allow(Slashed(_base) + "/oth*/**")).EvaluateRead(file).Action.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void ALinkInAnExternalFolderNoRuleNames_IsNotItselfOpenedByTheRuleForItsTarget()
    {
        var elsewhere = Path.Combine(_base, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        LinkDirectory(Path.Combine(elsewhere, "l"), _outside);
        var evaluator = Evaluator(external: Allow(Slashed(_outside) + "/**"));

        evaluator.EvaluateEdit(Path.Combine(elsewhere, "l", "made.txt")).Action.Should().Be(PermissionAction.Allow);
        evaluator.EvaluateDelete(Path.Combine(elsewhere, "l")).Action.Should().Be(PermissionAction.Deny);
        evaluator.EvaluateEdit(Path.Combine(elsewhere, "l") + Path.DirectorySeparatorChar).Action.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void AnAllowedLinkToAFolderWithAWildcardInItsName_DoesNotAllowTheFoldersNextToIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows names cannot hold a wildcard.");
        Directory.CreateDirectory(Path.Combine(_base, "a?"));
        Directory.CreateDirectory(Path.Combine(_base, "ab"));
        LinkDirectory(Path.Combine(_base, "data"), Path.Combine(_base, "a?"));

        Evaluator(external: Allow(_base + "/data/**")).EvaluateRead(Path.Combine(_base, "ab", "x")).Action
            .Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void UnderADefaultOfAsk_TheQuestionSaysThatTheLinkLeavesTheWorkingDirectory()
    {
        LinkDirectory(Path.Combine(_root, "t"), _outside);

        var verdict = Evaluator(PermissionAction.Ask).EvaluateRead("t/secret.txt");

        verdict.Action.Should().Be(PermissionAction.Ask);
        verdict.Reason.Should().Contain("link").And.Contain("/outside/secret.txt");
    }

    [Fact]
    public void AWorkingDirectoryThatIsItselfALink_JudgesItsFilesAsInside()
    {
        var alias = Path.Combine(_base, "alias");
        LinkDirectory(alias, _root);
        var evaluator = Evaluator(workingDirectory: alias);

        evaluator.EvaluateRead("src/a.cs").Action.Should().Be(PermissionAction.Allow);
        evaluator.EvaluateRead("private/a.txt").Action.Should().Be(PermissionAction.Deny);
        evaluator.EvaluateRead(Path.Combine(alias, "src", "a.cs")).Action.Should().Be(PermissionAction.Allow);
    }

    [Theory]
    [InlineData(PermissionAction.Ask)]
    [InlineData(PermissionAction.Deny)]
    public void ASeparatorAtTheEndOfAPathWithoutLinks_ChangesNothing(PermissionAction defaultAction)
    {
        var evaluator = new PermissionEvaluator(new PermissionConfig
        {
            WorkingDirectory = _root,
            DefaultAction = defaultAction,
        });
        var folder = Path.Combine(_root, "src");

        evaluator.EvaluateRead("src/").Should().Be(evaluator.EvaluateRead("src"));
        evaluator.EvaluateRead(folder + Path.DirectorySeparatorChar).Should().Be(evaluator.EvaluateRead(folder));
        evaluator.EvaluateExternalDirectory(_outside + Path.DirectorySeparatorChar)
            .Should().Be(evaluator.EvaluateExternalDirectory(_outside));
    }

    [Fact]
    public void AJunctionThatLeavesTheWorkingDirectory_IsJudgedAsOutsideIt()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions are a Windows link.");
        MakeJunction(Path.Combine(_root, "j"), _outside);

        var verdict = Evaluator().EvaluateRead("j/secret.txt");

        verdict.Action.Should().Be(PermissionAction.Deny);
        verdict.OutsideWorkingDirectory.Should().BeTrue();
    }

    [Fact]
    public void ALinkToANetworkName_IsHeldAsTheNameWrittenDirectly()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Network names are a Windows spelling.");
        const string Share = @"\\server.invalid\share";
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "net"), Share);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account cannot create symbolic links.");
        }

        var evaluator = Evaluator(PermissionAction.Allow);

        var direct = evaluator.EvaluateRead(Share + @"\a.txt");
        var linked = evaluator.EvaluateRead("net/a.txt");

        direct.Action.Should().Be(PermissionAction.Ask);
        linked.Action.Should().Be(direct.Action);
        linked.OutsideWorkingDirectory.Should().BeTrue();
    }

    [Fact]
    public void LinksThatPointAtEachOther_AreNotAllowed()
    {
        var one = Path.Combine(_root, "one");
        var two = Path.Combine(_root, "two");
        try
        {
            Directory.CreateSymbolicLink(one, two);
            Directory.CreateSymbolicLink(two, one);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account cannot create symbolic links.");
        }

        Evaluator(PermissionAction.Allow).EvaluateRead("one/a.txt").Action.Should().NotBe(PermissionAction.Allow);
        // Under a default of Deny the verdict has to say "outside" as well, or the directory tools take it for no verdict.
        Evaluator().EvaluateRead("one").OutsideWorkingDirectory.Should().BeTrue();
    }

    [Fact]
    public void DotDotAfterALinkInATarget_IsReadAsTheSystemReadsIt()
    {
        // work/sub/d -> outside/deep; work/e -> sub/d/..
        // Linux follows d first, so "e" is outside. Windows takes ".." out of the target first, so "e" is work/sub.
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        Directory.CreateDirectory(Path.Combine(_outside, "deep"));
        LinkDirectory(Path.Combine(_root, "sub", "d"), Path.Combine(_outside, "deep"));
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "e"), Path.Combine("sub", "d", ".."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account cannot create symbolic links.");
        }

        var verdict = Evaluator().EvaluateRead("e/secret.txt");

        verdict.Action.Should().Be(OperatingSystem.IsWindows() ? PermissionAction.Allow : PermissionAction.Deny);
    }

    [Fact]
    public void AJunctionToAVolumeName_IsJudgedWhereItLeads()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Volume names are a Windows spelling.");
        var drive = Path.GetPathRoot(_outside)!;
        using var mountvol = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "mountvol.exe"),
            ArgumentList = { drive, "/L" },
            RedirectStandardOutput = true,
        })!;
        var volume = mountvol.StandardOutput.ReadToEnd().Trim();
        mountvol.WaitForExit();
        Assert.SkipUnless(volume.StartsWith(@"\\?\Volume{", StringComparison.Ordinal), "The temporary folder is not on a volume.");

        using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            ArgumentList = { "/c", "mklink", "/J", Path.Combine(_root, "v"), volume + _outside[drive.Length..] },
            RedirectStandardOutput = true,
        })!;
        junction.WaitForExit();
        junction.ExitCode.Should().Be(0);

        var verdict = Evaluator().EvaluateRead("v/secret.txt");

        verdict.Action.Should().Be(PermissionAction.Deny);
        verdict.OutsideWorkingDirectory.Should().BeTrue();
    }

    [Theory]
    [InlineData("global")]
    [InlineData("device")]
    public void AJunctionToAnotherDeviceName_IsNotReadAsAFolderNextToIt(string spelling)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Device names are a Windows spelling.");
        MakeJunction(Path.Combine(_root, "n"), ByDeviceName(spelling, _outside));
        Assert.SkipUnless(File.Exists(Path.Combine(_root, "n", "secret.txt")), "The drive has no such device name.");

        var verdict = Evaluator().EvaluateRead("n/secret.txt");

        verdict.Action.Should().Be(PermissionAction.Deny);
        verdict.OutsideWorkingDirectory.Should().BeTrue();
    }

    [Theory]
    [InlineData("global")]
    [InlineData("device")]
    public void AJunctionByADeviceNameBackIntoTheFolder_IsHeldToTheRulesOfThatFolder(string spelling)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Device names are a Windows spelling.");
        MakeJunction(Path.Combine(_root, "n"), ByDeviceName(spelling, Path.Combine(_root, "private")));
        Assert.SkipUnless(File.Exists(Path.Combine(_root, "n", "a.txt")), "The drive has no such device name.");

        // Even where everything outside the folder is allowed, the refusal of a folder inside it has to be asked.
        Evaluator(external: Allow("**")).EvaluateRead("n/a.txt").Action.Should().Be(PermissionAction.Deny);
    }

    private static string ByDeviceName(string spelling, string path)
    {
        if (spelling == "global")
        {
            return @"\\?\Global\" + path;
        }

        var drive = Path.GetPathRoot(path)!.TrimEnd('\\');
        var buffer = new char[512];
        QueryDosDevice(drive, buffer, buffer.Length).Should().NotBe(0u);
        var name = new string(buffer, 0, Array.IndexOf(buffer, '\0'));
        return @"\\?\" + name.Replace(@"\Device\", string.Empty, StringComparison.Ordinal) + path[drive.Length..];
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint QueryDosDevice(string deviceName, [System.Runtime.InteropServices.Out] char[] targetPath, int max);

    [Fact]
    public void ALinkIntoAFolderNamedLikeANetworkPrefix_StaysARelativeLink()
    {
        Directory.CreateDirectory(Path.Combine(_root, "unc", "fixtures"));
        File.WriteAllText(Path.Combine(_root, "unc", "fixtures", "a.txt"), "x");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "link"), Path.Combine("unc", "fixtures"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account cannot create symbolic links.");
        }

        Evaluator().EvaluateRead("link/a.txt").Action.Should().Be(PermissionAction.Allow);
    }

    [Fact]
    public void AWorkingDirectoryOnAShare_HasItsLinksFollowedToo()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Shares are a Windows spelling.");
        var share = @"\\localhost\" + _root[0] + "$" + _root[2..];
        Assert.SkipUnless(Directory.Exists(share), "The administrative share of this drive is not reachable.");
        LinkDirectory(Path.Combine(_root, "t"), _outside);

        Evaluator(workingDirectory: share).EvaluateRead("t/secret.txt").Action.Should().Be(PermissionAction.Deny);
    }

    [Fact]
    public void ASearchThatWasAskedAbout_DoesNotCoverAFileALinkTakesElsewhere()
    {
        var searched = Path.Combine(_base, "logs");
        var elsewhere = Path.Combine(_outside, "secret.txt");
        Directory.CreateDirectory(searched);
        File.WriteAllText(Path.Combine(searched, "plain.log"), "x");
        LinkFile(Path.Combine(searched, "linked.log"), elsewhere);
        var rules = Evaluator(PermissionAction.Ask).ToReadRules();

        rules.MayReturnContent(searched, Path.Combine(searched, "plain.log")).Should().BeTrue();
        rules.MayReturnContent(searched, Path.Combine(searched, "linked.log")).Should().BeFalse();
    }
}
