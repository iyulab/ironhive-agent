using System.Text.RegularExpressions;
using AwesomeAssertions;
using IronHive.Agent.Tools;

namespace IronHive.Agent.Tests.Tools;

/// <summary>
/// The size limit is on what comes back, not on the file: a few lines of a large log used to be refused.
/// </summary>
public sealed class ReadLargeFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("read-large").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Task<string> Read(int? startLine = null, int? lineCount = null) =>
        new ToolProvider(_root).ReadFile("big.log", startLine, lineCount, TestContext.Current.CancellationToken);

    private string[] WriteLog(string newline = "\n", int lines = 60_000)
    {
        var content = Enumerable.Range(1, lines).Select(i => $"line {i} of the log").ToArray();
        File.WriteAllText(Path.Combine(_root, "big.log"), string.Join(newline, content) + newline);
        return content;
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public async Task A_range_of_a_large_file_is_returned(string newline)
    {
        var lines = WriteLog(newline);

        (await Read(40_000, 3)).Should().Be(string.Join(Environment.NewLine, lines[39_999..40_002]));
        (await Read(1, 1)).Should().Be(lines[0]);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Following_the_parts_reads_every_line_once(string newline)
    {
        var lines = WriteLog(newline);
        var read = new List<string>();
        int? next = null;

        do
        {
            var part = await Read(next);
            part.Length.Should().BeLessThan(51_000);
            var more = Regex.Match(part, @"\.\.\. \(lines \d+-\d+; the file goes on - continue with startLine=(\d+)\)$");
            next = more.Success ? int.Parse(more.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
            var text = more.Success ? part[..more.Index] : part;
            read.AddRange(text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        }
        while (next is not null);

        read.Should().Equal(lines);
    }

    [Fact]
    public async Task A_line_longer_than_a_part_is_cut_and_the_next_one_is_named()
    {
        File.WriteAllText(Path.Combine(_root, "big.log"), new string('x', 2_000_000) + "\nend\n");

        (await Read()).Should().Contain("line 1 is longer than 50000 characters").And.EndWith("the next line is 2)");
        (await Read(2)).Trim().Should().Be("end");
    }

    [Fact]
    public async Task A_start_past_the_end_says_how_long_the_file_is()
    {
        WriteLog();

        (await Read(70_000)).Should().Be("(no line 70000: the file has 60000 lines)");
    }

    [Fact]
    public async Task A_large_binary_file_is_refused()
    {
        File.WriteAllBytes(Path.Combine(_root, "big.log"), new byte[2 * 1024 * 1024]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(1, 5));
    }

    [Fact]
    public async Task A_link_to_a_large_file_is_read_in_parts_too()
    {
        var target = Path.Combine(_root, "real.log");
        File.WriteAllText(target, string.Concat(Enumerable.Repeat("a line of the log\n", 100_000)));
        try
        {
            File.CreateSymbolicLink(Path.Combine(_root, "big.log"), target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("symbolic links are not available here");
        }

        (await Read()).Should().Contain("the file goes on").And.Subject.Length.Should().BeLessThan(51_000);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task A_part_that_reaches_the_end_does_not_say_the_file_goes_on(string newline)
    {
        // The last line ends exactly where a part is full.
        var last = new string('y', 50_000 - Environment.NewLine.Length);
        File.WriteAllText(Path.Combine(_root, "big.log"), new string('x', 2_000_000) + newline + last + newline);

        (await Read(2)).Should().Be(last + Environment.NewLine);
    }

    [Fact]
    public async Task A_last_line_that_is_cut_names_no_next_line()
    {
        File.WriteAllText(Path.Combine(_root, "big.log"), new string('x', 2_000_000) + "\n");

        (await Read()).Should().Contain("is cut here").And.NotContain("next line");
        (await Read(1, 1)).Should().Contain("is cut here").And.NotContain("next line");
    }
}
