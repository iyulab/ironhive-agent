using AwesomeAssertions;
using IronHive.Agent.Tools;

namespace IronHive.Agent.Tests.Tools;

/// <summary>
/// A model writes a search the way it would for grep. "No matches found" for <c>error|timeout</c> in a file full of both
/// reads as a fact about the file, so the pattern is a regular expression and one that cannot be used says so.
/// </summary>
public sealed class GrepPatternTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("grep-pattern").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Task<string> Search(string pattern, string content, bool literal = false)
    {
        File.WriteAllText(Path.Combine(_root, "log.txt"), content);
        return new ToolProvider(_root).GrepFiles(pattern, "**/*.txt", ".", literal, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("error|timeout", "1: an ERROR", "2: a Timeout")]
    [InlineData(@"GV-\d+", "3: GV-17 done")]
    [InlineData("^gv-", "3: GV-17 done")]
    [InlineData("(?<=GV-)17", "3: GV-17 done")]
    public async Task A_regular_expression_finds_its_lines(string pattern, params string[] lines)
    {
        var found = await Search(pattern, "an ERROR\na Timeout\nGV-17 done\nnothing here\n");

        found.Should().StartWith($"Found {lines.Length} matches").And.ContainAll(lines);
    }

    [Theory]
    [InlineData("items[0]")]
    [InlineData("int? count")]
    [InlineData("$total + 1")]
    public async Task Code_that_happens_to_be_a_valid_expression_is_still_found_as_written(string code)
    {
        var found = await Search(code, $"x\n{code};\n");

        found.Should().Contain($"2: {code};").And.NotContain("Note:");
    }

    [Fact]
    public async Task An_invalid_expression_is_searched_for_as_text_and_the_result_says_so()
    {
        var found = await Search("a.b(", "a.b(1)\naxb\n");

        found.Should().StartWith("Found 1 matches").And.Contain("1: a.b(1)").And.Contain("not a valid regular expression");
    }

    [Fact]
    public async Task Literal_reads_no_metacharacter()
    {
        var found = await Search("a.c", "abc\na.c\n", literal: true);

        found.Should().StartWith("Found 1 matches").And.Contain("2: a.c");
    }

    [Fact]
    public async Task An_escaped_bar_is_explained()
    {
        var found = await Search(@"error\|timeout", "an error\n");

        found.Should().StartWith("No matches found").And.Contain("Write a|b");
    }

    [Fact]
    public async Task An_alternation_after_an_escaped_backslash_is_not_explained()
    {
        (await Search(@"C:\\|D:", "D: drive\n")).Should().StartWith("Found 1 matches").And.NotContain("Note:");
    }

    [Fact]
    public async Task A_line_the_pattern_takes_too_long_on_is_named_and_the_rest_is_searched()
    {
        // The lookahead keeps it on the backtracking engine, where (a+)+$ is exponential.
        var found = await Search("(?=a)(a+)+$", new string('a', 60) + "!\naaa\n");

        found.Should().StartWith("Found 1 matches").And.Contain("2: aaa").And.Contain("takes too long").And.Contain("log.txt:1");
    }

    [Fact]
    public void Slow_lines_together_use_up_the_time_of_the_search()
    {
        var pattern = LinePattern.Create("(?=a)(a+)+$", literal: false, TimeSpan.FromMilliseconds(500));

        pattern.IsMatch(new string('a', 60) + "!").Should().BeNull();

        pattern.IsOutOfTime.Should().BeTrue();
        pattern.IsMatch("aaa").Should().BeNull("it was not looked at");
    }
}
