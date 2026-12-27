using IronHive.Agent.Mode;
using IronHive.Agent.Permissions;
using IronHive.Agent.Tools;
using Microsoft.Extensions.AI;

namespace IronHive.Agent.Tests.Agent.Mode;

/// <summary>
/// «Always approve»: a call the person allowed runs without a question, everything else is asked about, and what is allowed can
/// be read and taken back.
/// </summary>
public class RememberingApprovalServiceTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "ironhive-always-scope");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A person who says «always» whenever it is offered, and a record of what each question offered.</summary>
    private sealed class Person(Func<ApprovalRequest, ApprovalResult>? answer = null) : IHumanApprovalService
    {
        public List<ApprovalScope?> Offered { get; } = [];

        public ApprovalMemory Memory { get; } = new();

        public Task<ApprovalResult> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
        {
            Offered.Add(request.AlwaysCovers);
            return Task.FromResult(answer?.Invoke(request) ?? ApprovalResult.Approve(alwaysApprove: true));
        }

        public async Task<bool> IsAskedAsync(ApprovalRequest request, Func<ApprovalRequest, ApprovalScope?>? scopeOf = null)
        {
            var before = Offered.Count;
            var service = new RememberingApprovalService(this, Memory, scopeOf ?? (r => BuiltInApprovalScopes.For(r, Root)));
            await service.RequestApprovalAsync(request, Ct);
            return Offered.Count > before;
        }
    }

    private static ApprovalRequest Call(string tool, params (string Key, object? Value)[] arguments) => new()
    {
        ToolName = tool,
        Arguments = arguments.ToDictionary(a => a.Key, a => a.Value),
        RiskAssessment = RiskAssessment.Risky(RiskLevel.Medium, "asked", "Allow this operation?"),
    };

    [Theory]
    [InlineData("ListDirectory")]
    [InlineData("list_directory")]
    [InlineData("GlobFiles")]
    [InlineData("glob_files")]
    [InlineData("GrepFiles")]
    [InlineData("grep_files")]
    public async Task ADirectoryTool_IsRememberedForTheFolder_InEverySpellingItResolvesTo(string tool)
    {
        var person = new Person();
        Assert.True(await person.IsAskedAsync(Call(tool, ("path", "a"))));

        foreach (var same in new[] { "a", "./a", "b/../a", Path.Combine(Root, "a") })
        {
            Assert.False(await person.IsAskedAsync(Call(tool, ("path", same))), same);
        }

        // A subfolder can be asked about by a rule of its own; "x/**" matches "x/" and not "x".
        foreach (var other in new[] { "b", "a/inner", "a/", "..", Path.Combine(Directory.GetCurrentDirectory(), "a") })
        {
            Assert.True(await person.IsAskedAsync(Call(tool, ("path", other))), other);
        }
    }

    [Fact]
    public async Task NoPath_IsTheWorkingDirectory_AsThePolicyReadsIt()
    {
        var person = new Person();
        await person.IsAskedAsync(Call("GrepFiles"));

        Assert.False(await person.IsAskedAsync(Call("GrepFiles", ("path", "."))));
        Assert.False(await person.IsAskedAsync(Call("GrepFiles", ("path", ""))));
        Assert.False(await person.IsAskedAsync(Call("GrepFiles", ("path", Root))));
        Assert.True(await person.IsAskedAsync(Call("GrepFiles", ("path", "a"))));
        // The text it looks for is not a path.
        Assert.False(await person.IsAskedAsync(Call("GrepFiles", ("pattern", "../.."))));
    }

    [Theory]
    [InlineData("GlobFiles", "pattern", "../**")]
    [InlineData("glob_files", "pattern", "sub/../../other/*.cs")]
    [InlineData("GrepFiles", "filePattern", "..\\**\\*.env")]
    [InlineData("grep_files", "filePattern", "../*")]
    public async Task ASearchWhoseFilePatternClimbsOut_IsAskedEveryTime(string tool, string argument, string glob)
    {
        var person = new Person();
        await person.IsAskedAsync(Call(tool, ("path", "a")));

        Assert.True(await person.IsAskedAsync(Call(tool, ("path", "a"), (argument, glob))));
        Assert.True(await person.IsAskedAsync(Call(tool, ("path", "a"), (argument, glob))));
        Assert.Null(person.Offered[^1]);
        // Two dots inside a name climb nowhere.
        Assert.False(await person.IsAskedAsync(Call(tool, ("path", "a"), (argument, "..notes/*..bak"))));
    }

    [Theory]
    [InlineData("ReadFile")]
    [InlineData("read_file")]
    [InlineData("WriteFile")]
    [InlineData("write_file")]
    [InlineData("EditFile")]
    [InlineData("edit_file")]
    [InlineData("DeleteFile")]
    [InlineData("delete_file")]
    public async Task AFileTool_IsRememberedForTheFilesOfTheFolder(string tool)
    {
        var person = new Person();
        await person.IsAskedAsync(Call(tool, ("path", "a/one.env")));

        Assert.False(await person.IsAskedAsync(Call(tool, ("path", "a/two.env"))));
        Assert.True(await person.IsAskedAsync(Call(tool, ("path", "b/one.env"))));
        Assert.True(await person.IsAskedAsync(Call(tool, ("path", "a/inner/one.env"))));
    }

    [Theory]
    [InlineData("MoveFile")]
    [InlineData("move_file")]
    public async Task AMove_IsRememberedForTheSamePairOfFolders(string tool)
    {
        var person = new Person();
        await person.IsAskedAsync(Call(tool, ("source", "a/x"), ("destination", "b/x")));

        Assert.False(await person.IsAskedAsync(Call(tool, ("source", "a/y"), ("destination", "b/z"))));
        Assert.True(await person.IsAskedAsync(Call(tool, ("source", "a/y"), ("destination", "c/y"))));
        Assert.True(await person.IsAskedAsync(Call(tool, ("source", "b/x"), ("destination", "a/x"))));
    }

    [Fact]
    public async Task TheShell_IsRememberedForTheOneCommandThatWasShown()
    {
        var person = new Person();
        await person.IsAskedAsync(Call("ExecuteCommand", ("command", "git log")));

        Assert.False(await person.IsAskedAsync(Call("ExecuteCommand", ("command", "git log"), ("timeoutMs", 5))));
        Assert.True(await person.IsAskedAsync(Call("ExecuteCommand", ("command", "git log -1"))));
        Assert.True(await person.IsAskedAsync(Call("ExecuteCommand", ("command", "git log && rm -r x"))));
        Assert.True(await person.IsAskedAsync(Call("ExecuteCommand", ("command", "git log"), ("background", true))));
        // Something else the call carries: the command alone does not say what was approved.
        Assert.True(await person.IsAskedAsync(Call("ExecuteCommand", ("command", "git log"), ("cwd", "/"))));
        Assert.Null(person.Offered[^1]);
    }

    [Theory]
    [InlineData("WriteFile")]
    [InlineData("DeleteFile")]
    [InlineData("MoveFile")]
    [InlineData("ExecuteCommand")]
    public async Task ACallThatDoesNotSayWhatItTouches_IsAskedEveryTime(string tool)
    {
        var person = new Person();

        Assert.True(await person.IsAskedAsync(Call(tool)));
        Assert.True(await person.IsAskedAsync(Call(tool)));
        Assert.Null(person.Offered[0]);
    }

    [Theory]
    [InlineData(@"a::$INDEX_ALLOCATION")]
    [InlineData(@"a\..:s")]
    [InlineData(@"a\one.txt:stream")]
    [InlineData(@"\\?\C:\a")]
    [InlineData(@"\\.\C:\a")]
    [InlineData(@"\??\C:\a")]
    [InlineData("//?/C:/a")]
    [InlineData("//./C:/a")]
    public async Task OnWindows_AStreamOrDeviceSpelling_IsAskedEveryTime(string path)
    {
        // The rules rewrite these before judging them, so the folder they are judged as is not the one the text names.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Stream names and device prefixes are Windows spellings.");
        var person = new Person();
        foreach (var tool in new[] { "GrepFiles", "ReadFile" })
        {
            Assert.True(await person.IsAskedAsync(Call(tool, ("path", path))));
            Assert.True(await person.IsAskedAsync(Call(tool, ("path", path))));
            Assert.Null(person.Offered[^1]);
        }
    }

    [Fact]
    public async Task ThePersonIsToldWhatAlwaysCovers_AndTheListNamesTheTool()
    {
        var person = new Person();
        await person.IsAskedAsync(Call("GrepFiles", ("path", "a/")));
        await person.IsAskedAsync(Call("WriteFile", ("path", "b/new.txt")));
        await person.IsAskedAsync(Call("MoveFile", ("source", "a/x"), ("destination", "b/x")));
        await person.IsAskedAsync(Call("ExecuteCommand", ("command", "git log")));
        await person.IsAskedAsync(Call("web_search", ("query", "one")));
        Assert.False(await person.IsAskedAsync(Call("web_search", ("query", "two"))));

        var (a, b) = (Path.Combine(Root, "a"), Path.Combine(Root, "b"));
        Assert.Equal(
            [
                $"this tool on the folder {a}, including what a call reaches below it",
                $"this tool for files in {b}",
                $"this tool for moves from {a} to {b}",
                "exactly this command",
                "this tool",
            ],
            person.Offered.Select(o => o!.Description));
        Assert.Equal(
            [
                $"GrepFiles on the folder {a}, including what a call reaches below it",
                $"WriteFile for files in {b}",
                $"MoveFile for moves from {a} to {b}",
                "ExecuteCommand: git log",
                "web_search",
            ],
            person.Memory.List().Select(r => r.Label));
    }

    [Fact]
    public void EveryBuiltInToolThePolicyJudgesOnAPath_IsRememberedByFolder()
    {
        // A path tool the scopes do not know would fall back to the tool-wide memory: every folder after one yes.
        var policy = new ToolCallPolicy(new PermissionConfig
        {
            DefaultAction = PermissionAction.Allow,
            WorkingDirectory = Root,
            Read = [new PermissionRule { Pattern = "secret/**", Action = PermissionAction.Deny }],
            Edit = [new PermissionRule { Pattern = "secret/**", Action = PermissionAction.Deny }],
        });
        static Dictionary<string, object?> Under(AIFunction tool, string folder) => tool.JsonSchema
            .GetProperty("properties")
            .EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)(folder + "/x"));

        var judgedOnAPath = BuiltInTools.GetAll(Root)
            .OfType<AIFunction>()
            .Where(t => policy.Evaluate(t.Name, Under(t, "secret")).Verdict == PermissionAction.Deny
                && policy.Evaluate(t.Name, Under(t, "open")).Verdict != PermissionAction.Deny)
            .ToList();

        Assert.Superset(
            new HashSet<string> { "ReadFile", "WriteFile", "EditFile", "DeleteFile", "MoveFile", "ListDirectory", "GlobFiles", "GrepFiles" },
            judgedOnAPath.Select(t => t.Name).ToHashSet());
        foreach (var tool in judgedOnAPath)
        {
            string KeyIn(string folder) => Assert.Single(BuiltInApprovalScopes.For(
                Call(tool.Name) with { Arguments = Under(tool, folder) }, Root)!.Items).Key;

            Assert.NotEqual(KeyIn("one/deep"), KeyIn("two/deep"));
        }
    }

    [Fact]
    public async Task OnlyAnAlwaysThatLeavesTheCallAsItWas_IsRemembered()
    {
        ApprovalResult[] notRemembered =
        [
            ApprovalResult.Approve(),
            ApprovalResult.Reject("no") with { AlwaysApprove = true },
            ApprovalResult.Defer("later") with { AlwaysApprove = true },
            ApprovalResult.Approve(alwaysApprove: true) with { ThisCallOnly = true },
            ApprovalResult.Approve(alwaysApprove: true) with { ModifiedArguments = new Dictionary<string, object?> { ["path"] = "a/two" } },
        ];
        foreach (var answer in notRemembered)
        {
            var person = new Person(_ => answer);
            Assert.True(await person.IsAskedAsync(Call("WriteFile", ("path", "a/one"))));
            Assert.True(await person.IsAskedAsync(Call("WriteFile", ("path", "a/one"))));
            Assert.Empty(person.Memory.List());
        }
    }

    [Fact]
    public async Task WhatIsAllowed_CanBeTakenBack()
    {
        var person = new Person();
        await person.IsAskedAsync(Call("WriteFile", ("path", "a/one")));
        await person.IsAskedAsync(Call("web_search"));
        var folder = person.Memory.List()[0];

        Assert.True(person.Memory.Forget(folder.Key));
        Assert.False(person.Memory.Forget(folder.Key));
        Assert.True(await person.IsAskedAsync(Call("WriteFile", ("path", "a/one"))));
        Assert.False(await person.IsAskedAsync(Call("web_search")));

        person.Memory.Clear();
        Assert.Empty(person.Memory.List());
        Assert.True(await person.IsAskedAsync(Call("web_search")));
    }

    [Fact]
    public async Task ACallTheRulesDeny_IsRefused_WhateverIsRemembered()
    {
        var person = new Person();
        ApprovalGate Gate(params PermissionRule[] edit) => new(
            new ToolCallPolicy(new PermissionConfig { DefaultAction = PermissionAction.Ask, WorkingDirectory = Root, Edit = [.. edit] }),
            new RememberingApprovalService(person, person.Memory, r => BuiltInApprovalScopes.For(r, Root)));
        var write = new Dictionary<string, object?> { ["path"] = "a/one", ["content"] = "x" };
        Assert.True((await Gate().DecideAsync("WriteFile", write, Ct)).ShouldProceed);
        Assert.True((await Gate().DecideAsync("WriteFile", write, Ct)).ShouldProceed);
        Assert.Single(person.Offered);

        var closed = new PermissionRule { Pattern = "a/**", Action = PermissionAction.Deny };
        Assert.Equal(ToolCallRefusalKind.Denied, (await Gate(closed).DecideAsync("WriteFile", write, Ct)).Refusal!.Kind);
    }

    [Fact]
    public async Task ARememberedYes_CoversTheCallItAnswers_SoAPolicyAroundItCannotWidenIt()
    {
        var person = new Person();
        var service = new RememberingApprovalService(person, person.Memory, r => BuiltInApprovalScopes.For(r, Root));
        await service.RequestApprovalAsync(Call("WriteFile", ("path", "a/one")), Ct);

        var remembered = await service.RequestApprovalAsync(Call("WriteFile", ("path", "a/two")), Ct);

        Assert.Single(person.Offered);
        Assert.True(remembered.Approved);
        Assert.True(remembered.ThisCallOnly);
    }

    [Theory]
    [InlineData("WriteFile")]
    [InlineData("GrepFiles")]
    public async Task AFolderBehindALink_SaysWhereItLeads_AndIsAskedAgainWhenTheLinkIsMoved(string tool)
    {
        using var tree = new Tree();
        var path = tool == "WriteFile" ? "link/x.txt" : "link";
        LinkFolder(Path.Combine(tree.Work, "link"), tree.Outside);
        var person = new Person();
        ApprovalScope? ScopeOf(ApprovalRequest request) => BuiltInApprovalScopes.For(request, tree.Work);

        await person.IsAskedAsync(Call(tool, ("path", path)), ScopeOf);
        Assert.Contains(tree.Outside, person.Offered[0]!.Description, StringComparison.Ordinal);
        Assert.False(await person.IsAskedAsync(Call(tool, ("path", path)), ScopeOf));

        Directory.Delete(Path.Combine(tree.Work, "link"));
        LinkFolder(Path.Combine(tree.Work, "link"), Path.Combine(tree.Work, "sub"));
        Assert.True(await person.IsAskedAsync(Call(tool, ("path", path)), ScopeOf));
    }

    [Fact]
    public async Task AFileThatIsALinkOutOfTheFolder_IsNotCoveredByTheFolder()
    {
        using var tree = new Tree();
        try
        {
            File.CreateSymbolicLink(Path.Combine(tree.Work, "notes.txt"), Path.Combine(tree.Outside, "secret.txt"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account cannot create symbolic links to files.");
        }

        var person = new Person();
        ApprovalScope? ScopeOf(ApprovalRequest request) => BuiltInApprovalScopes.For(request, tree.Work);
        await person.IsAskedAsync(Call("WriteFile", ("path", "plain.txt")), ScopeOf);

        Assert.False(await person.IsAskedAsync(Call("WriteFile", ("path", "other.txt")), ScopeOf));
        Assert.True(await person.IsAskedAsync(Call("WriteFile", ("path", "notes.txt")), ScopeOf));
        Assert.Contains(tree.Outside, person.Offered[^1]!.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void AMoveThroughALink_SaysWhereItLeads()
    {
        using var tree = new Tree();
        LinkFolder(Path.Combine(tree.Work, "link"), tree.Outside);

        var straight = BuiltInApprovalScopes.For(Call("MoveFile", ("source", "x"), ("destination", "sub/x")), tree.Work)!;
        var led = BuiltInApprovalScopes.For(Call("MoveFile", ("source", "x"), ("destination", "link/x")), tree.Work)!;

        Assert.DoesNotContain("through a link", straight.Description, StringComparison.Ordinal);
        Assert.Contains(tree.Outside, led.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void AWorkingDirectoryReachedThroughALink_IsStillItsOwnFolder()
    {
        using var tree = new Tree();
        var work = Path.Combine(tree.Outside, "work");
        LinkFolder(work, tree.Work);

        foreach (var call in new[] { Call("WriteFile", ("path", "x")), Call("GrepFiles"), Call("ListDirectory", ("path", "sub/")) })
        {
            Assert.DoesNotContain(tree.Work, BuiltInApprovalScopes.For(call, work)!.Description, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ALinkThatNeverEnds_IsAskedEveryTime()
    {
        using var tree = new Tree();
        var (one, two) = (Path.Combine(tree.Work, "one"), Path.Combine(tree.Work, "two"));
        LinkFolder(one, two);
        LinkFolder(two, one);

        Assert.Null(BuiltInApprovalScopes.For(Call("WriteFile", ("path", "one/x")), tree.Work));
        Assert.Null(BuiltInApprovalScopes.For(Call("ListDirectory", ("path", "one")), tree.Work));
    }

    /// <summary>A working directory with a subfolder, and a folder outside it.</summary>
    private sealed class Tree : IDisposable
    {
        // The temp directory itself may be reached through a link.
        private readonly string _base = Path.Combine(
            LinkedPath.Follow(Path.TrimEndingDirectorySeparator(Path.GetTempPath()))!, "always-link-" + Guid.NewGuid().ToString("N"));

        public Tree()
        {
            Directory.CreateDirectory(Path.Combine(Work, "sub"));
            Directory.CreateDirectory(Outside);
        }

        public string Work => Path.Combine(_base, "work");

        public string Outside => Path.Combine(_base, "outside");

        public void Dispose() => LinkedTree.Delete(_base);
    }

    // A symbolic link where the account may make one, otherwise (Windows) a junction.
    private static void LinkFolder(string link, string target)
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
            Assert.Equal(0, process.ExitCode);
        }
    }

    // The two units products built for themselves before this existed: a server, and the commands of a line.

    [Fact]
    public async Task AServer_CanBeTheUnit()
    {
        static ApprovalScope? ByServer(ApprovalRequest request) => request.ToolName.Split("__") is ["mcp", var server, _]
            ? ApprovalScope.Of($"server:{server}", $"the server {server}", $"every tool of {server}")
            : null;
        var person = new Person();
        await person.IsAskedAsync(Call("mcp__mail__read"), ByServer);

        Assert.False(await person.IsAskedAsync(Call("mcp__mail__send"), ByServer));
        Assert.True(await person.IsAskedAsync(Call("mcp__files__read"), ByServer));
        Assert.True(await person.IsAskedAsync(Call("web_search"), ByServer));
        Assert.True(await person.IsAskedAsync(Call("web_search"), ByServer));
    }

    [Fact]
    public async Task ALineOfSeveralCommands_IsCoveredOnlyWhenEachOfThemIsAllowed()
    {
        static ApprovalScope? ByCommands(ApprovalRequest request)
        {
            string[] prefixes = [.. ((string)request.Arguments!["command"]!).Split("&&", StringSplitOptions.TrimEntries).Select(c => string.Join(' ', c.Split(' ').Take(2)))];
            return prefixes.Any(p => p.StartsWith("bash", StringComparison.Ordinal))
                ? null
                : new ApprovalScope(string.Join(", ", prefixes), [.. prefixes.Select(p => new ApprovalScopeItem($"prefix:{p}", p))]);
        }

        static ApprovalRequest Line(string command) => Call("ExecuteCommand", ("command", command));
        var person = new Person();
        await person.IsAskedAsync(Line("npm install left && npm test"), ByCommands);

        Assert.Equal(["npm install", "npm test"], person.Memory.List().Select(r => r.Label));
        Assert.False(await person.IsAskedAsync(Line("npm test && npm install right"), ByCommands));
        Assert.True(await person.IsAskedAsync(Line("npm test && bash -c x"), ByCommands));
        Assert.Null(person.Offered[^1]);
        person.Memory.Forget("prefix:npm test");
        Assert.False(await person.IsAskedAsync(Line("npm install x"), ByCommands));
        Assert.True(await person.IsAskedAsync(Line("npm install x && npm test"), ByCommands));
    }

    [Fact]
    public async Task AScopeOfNothing_AllowsNothing()
    {
        static ApprovalScope? Nothing(ApprovalRequest request) => new("nothing", []);
        var person = new Person();

        Assert.True(await person.IsAskedAsync(Call("web_search"), Nothing));
        Assert.True(await person.IsAskedAsync(Call("web_search"), Nothing));
        Assert.Null(person.Offered[0]);
        Assert.False(person.Memory.Covers(new ApprovalScope("nothing", [])));
    }
}
