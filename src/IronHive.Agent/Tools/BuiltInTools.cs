using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IronHive.Agent.Invocation;
using IronHive.Agent.Permissions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.FileSystemGlobbing.Abstractions;

namespace IronHive.Agent.Tools;

/// <summary>
/// Built-in tools for the agent, registered via AIFunctionFactory.
/// </summary>
/// <remarks>
/// A tool that fails throws: the function-invoking client reports the failure to the model — with its message under
/// <c>UseToolInvocationPipeline</c> and in the Ironbees adapter; a plain <c>UseFunctionInvocation()</c> needs
/// <c>IncludeDetailedErrors</c> — and the library's loop guards count it as a failure — the repeated-error guard
/// ends a request that keeps failing the same way. A refusal by policy (a path outside
/// <see cref="FileToolOptions.AllowedRoots"/>) is not a failure and is returned as text.
/// </remarks>
public static class BuiltInTools
{
    /// <summary>
    /// Gets all built-in tools as AITool instances.
    /// </summary>
    /// <param name="workingDirectory">Working directory for tools.</param>
    /// <returns>List of AI tools.</returns>
    public static IList<AITool> GetAll(string? workingDirectory = null)
        => GetAll(workingDirectory, options: null);

    /// <summary>
    /// Gets all built-in tools, with the host's decisions about the file tools.
    /// </summary>
    /// <param name="workingDirectory">Working directory for tools.</param>
    /// <param name="options">Where the file tools may reach and what runs around a write; <see langword="null"/> for the defaults.</param>
    /// <returns>List of AI tools. The list is mutable so a host can append its own tools.</returns>
    public static IList<AITool> GetAll(string? workingDirectory, FileToolOptions? options)
        => GetAll(workingDirectory, options, shellOptions: null);

    /// <summary>
    /// Gets all built-in tools, with the host's decisions about the file tools and the shell tool.
    /// </summary>
    /// <param name="workingDirectory">Working directory for tools.</param>
    /// <param name="options">Where the file tools may reach and what runs around a write; <see langword="null"/> for the defaults.</param>
    /// <param name="shellOptions">What the shell tool's commands may not see; <see langword="null"/> for the defaults.</param>
    /// <returns>List of AI tools. The list is mutable so a host can append its own tools.</returns>
    public static IList<AITool> GetAll(string? workingDirectory, FileToolOptions? options, ShellToolOptions? shellOptions)
    {
        var wd = workingDirectory ?? Directory.GetCurrentDirectory();
        var tools = new ToolProvider(wd, options, shellOptions);
        var todoTool = new TodoTool(wd);

        // Each tool says whether it can change anything (ToolInvocationHints.ReadOnlyKey): the repeated-result guard counts
        // re-reads, and a command or a write run again is not one.
        var all = new List<AITool>
        {
            tools.CreateReadFileTool().WithReadOnly(true),
            AIFunctionFactory.Create(tools.WriteFile).WithReadOnly(false),
            AIFunctionFactory.Create(tools.EditFile).WithReadOnly(false),
            AIFunctionFactory.Create(tools.DeleteFile).WithReadOnly(false),
            AIFunctionFactory.Create(tools.MoveFile).WithReadOnly(false),
            AIFunctionFactory.Create(tools.ListDirectory).WithReadOnly(true),
            AIFunctionFactory.Create(tools.GlobFiles).WithReadOnly(true),
            AIFunctionFactory.Create(tools.GrepFiles).WithReadOnly(true),
            tools.CreateExecuteCommandTool().WithReadOnly(false),
            todoTool.GetAITool().WithReadOnly(false)
        };

        if (shellOptions?.Background is not null)
        {
            // Not read-only to the guards: asking again how a command stands is not a re-read.
            all.Add(AIFunctionFactory.Create(tools.ReadCommandOutput).WithReadOnly(false));
            all.Add(AIFunctionFactory.Create(tools.StopCommand).WithReadOnly(false));
        }

        return all;
    }
}

/// <summary>
/// Tool provider with working directory context.
/// </summary>
/// <remarks>
/// The working directory is where relative paths start. It is not a boundary: absolute paths and
/// <c>..</c> leave it unless <see cref="FileToolOptions.AllowedRoots"/> says where the tools may reach.
/// </remarks>
public class ToolProvider
{
    private readonly string _workingDirectory;
    private readonly IFileWriteInterceptor? _writeInterceptor;
    private readonly FileReadRules? _readRules;
    private readonly string[] _allowedRoots;
    private readonly string[] _removedEnvironmentVariables;
    private readonly string[] _keptEnvironmentVariables;
    private readonly Func<IEnumerable<string>>? _moreRemovedEnvironmentVariables;
    private readonly BackgroundCommands? _background;
    private readonly Func<bool>? _readsImages;
    private const int MaxFileSize = 1024 * 1024; // 1MB
    private const int MaxSearchedFiles = 2000; // files one GrepFiles call reads as text
    private const int MaxOpenedFiles = 5000; // files it opens, the binary and unreadable ones included
    private const int MaxOutputLength = 50000; // Characters

    // A command's output is capped at MaxOutputLength per stream, kept as its beginning plus its end: the end is where a
    // build, test run or script prints the error and the summary.
    private const int OutputHeadChars = 20000;
    private const int OutputTailChars = MaxOutputLength - OutputHeadChars;
    private const int DefaultCommandTimeout = 30000; // 30 seconds

    /// <summary>How long a stopped command may take to exit before the timeout is reported anyway.</summary>
    private static readonly TimeSpan KillWaitTimeout = TimeSpan.FromSeconds(5);

    public ToolProvider(string workingDirectory, FileToolOptions? options = null)
        : this(workingDirectory, options, shellOptions: null)
    {
    }

    /// <summary>
    /// Creates the tools for a working directory, with the host's decisions about the file tools and the shell tool.
    /// </summary>
    /// <param name="workingDirectory">Where relative paths and commands start.</param>
    /// <param name="options">Where the file tools may reach and what runs around a write; <see langword="null"/> for the defaults.</param>
    /// <param name="shellOptions">What the shell tool's commands may not see; <see langword="null"/> for the defaults.</param>
    public ToolProvider(string workingDirectory, FileToolOptions? options, ShellToolOptions? shellOptions)
    {
        _removedEnvironmentVariables = [.. (shellOptions?.RemoveEnvironmentVariables ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))];
        _keptEnvironmentVariables = [.. shellOptions?.KeepEnvironmentVariables ?? []];
        _moreRemovedEnvironmentVariables = shellOptions?.MoreEnvironmentVariablesToRemove;
        _background = shellOptions?.Background;
        _readsImages = options?.ReadsImages;
        _writeInterceptor = options?.WriteInterceptor;
        _readRules = options?.ReadRules;
        _allowedRoots = [.. (options?.AllowedRoots ?? [])
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.IsPathRooted(root) ? root : Path.Combine(workingDirectory, root))))];
        _workingDirectory = workingDirectory;
    }

    /// <summary>
    /// Reads the content of a file.
    /// </summary>
    /// <param name="path">Relative or absolute path to the file to read.</param>
    /// <param name="startLine">Optional 1-based line number to start reading from.</param>
    /// <param name="lineCount">Optional number of lines to read. If not specified, reads entire file.</param>
    /// <param name="cancellationToken">Stops the operation; bound from the tool invocation, not exposed to the model.</param>
    /// <remarks>
    /// A text file over 1 MB is read in parts: the lines asked for, or the first ones, up to 50,000 characters. A result that
    /// stops before the end of what was asked says at which line to go on. A file that is not text is refused; the tool
    /// <see cref="BuiltInTools.GetAll(string?, FileToolOptions?)"/> offers returns an image as one where
    /// <see cref="FileToolOptions.ReadsImages"/> allows it.
    /// </remarks>
    [Description(ReadFileDescription)]
    public async Task<string> ReadFile(
        [Description("Path to the file to read (relative to working directory or absolute)")] string path,
        [Description("Line number to start reading from (1-based, optional)")] int? startLine = null,
        [Description("Number of lines to read (optional, reads all if not specified)")] int? lineCount = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolvePath(path, out var fullPath, out var refusal))
        {
            return refusal;
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"File not found: {path}", path);
        }

        if (await ImageFile.KindOfAsync(fullPath, cancellationToken) is { } imageType)
        {
            throw new InvalidOperationException(
                $"'{path}' is an image ({imageType}, {LengthOf(fullPath) / 1024}KB), and the model in use is not shown images as tool results.");
        }

        if (LengthOf(fullPath) > MaxFileSize)
        {
            return await ReadPartOfLargeFileAsync(fullPath, path, Math.Max(1, startLine ?? 1), lineCount, cancellationToken);
        }

        await using (var stream = OpenToRead(fullPath))
        {
            if (await LooksBinaryAsync(stream, cancellationToken))
            {
                throw NotText(stream, path);
            }
        }

        if (startLine.HasValue || lineCount.HasValue)
        {
            var lines = await File.ReadAllLinesAsync(fullPath, cancellationToken);
            var start = Math.Max(0, (startLine ?? 1) - 1);
            var count = lineCount ?? (lines.Length - start);
            var selectedLines = lines.Skip(start).Take(count);
            return string.Join(Environment.NewLine, selectedLines);
        }

        return await File.ReadAllTextAsync(fullPath, cancellationToken);
    }

    private const string ReadFileDescription =
        "Read the content of a file. Returns the file content as text. A file over 1 MB comes in parts; the result says which line to go on from.";

    // The same tool, for a host that may show images to the model.
    internal AIFunction CreateReadFileTool() => _readsImages is null
        ? AIFunctionFactory.Create(ReadFile)
        : AIFunctionFactory.Create(ReadFileOrImage, new AIFunctionFactoryOptions
        {
            Name = nameof(ReadFile),
            MarshalResult = static (result, _, _) => new ValueTask<object?>(
                result is string text ? JsonSerializer.SerializeToElement(text, AIJsonUtilities.DefaultOptions) : result),
        });

    [Description(ReadFileDescription + " An image (PNG, JPEG, GIF, WebP) is shown to you.")]
    private async Task<object> ReadFileOrImage(
        [Description("Path to the file to read (relative to working directory or absolute)")] string path,
        [Description("Line number to start reading from (1-based, optional)")] int? startLine = null,
        [Description("Number of lines to read (optional, reads all if not specified)")] int? lineCount = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolvePath(path, out var fullPath, out _)
            || !File.Exists(fullPath)
            || _readsImages?.Invoke() != true
            || await ImageFile.KindOfAsync(fullPath, cancellationToken) is not { } mediaType)
        {
            return await ReadFile(path, startLine, lineCount, cancellationToken);
        }

        var length = LengthOf(fullPath);
        if (length > ImageFile.MaxBytes)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"'{path}' is an image of {length / 1024}KB; the largest that can be shown is {ImageFile.MaxBytes / 1024}KB. Make a smaller copy and read that."));
        }

        var data = await File.ReadAllBytesAsync(fullPath, cancellationToken);
        return new List<AIContent>
        {
            new TextContent(string.Create(CultureInfo.InvariantCulture, $"{path} ({mediaType}, {data.Length} bytes):")),
            new DataContent(data, mediaType),
        };
    }

    private static FileStream OpenToRead(string fullPath) => new(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
        bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static InvalidOperationException NotText(FileStream stream, string path) =>
        new($"Not a text file ({stream.Length / 1024}KB): {path}");

    // Asked of the opened file: FileInfo answers for the link itself when the path is one.
    private static long LengthOf(string fullPath)
    {
        using var handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return RandomAccess.GetLength(handle);
    }

    // Never holds the file, nor one line of it: a line can be as long as the file.
    private static async Task<string> ReadPartOfLargeFileAsync(
        string fullPath, string path, int startLine, int? lineCount, CancellationToken cancellationToken)
    {
        await using var stream = OpenToRead(fullPath);
        if (await LooksBinaryAsync(stream, cancellationToken))
        {
            throw NotText(stream, path);
        }

        if (lineCount <= 0)
        {
            return string.Empty;
        }

        stream.Position = 0;
        using var reader = new StreamReader(stream);
        var text = new StringBuilder();
        var buffer = new char[16 * 1024];
        var lastLine = lineCount is { } count ? startLine + (long)count - 1 : long.MaxValue;
        var line = 1L;
        var afterCarriageReturn = false;
        var lineHasText = false;
        var cut = false; // the current line, or the one before it when full, filled the part alone
        var full = false; // the part is complete; whether to say "go on" depends on there being one more character
        int read;

        string CutNote() => $"{Environment.NewLine}... (line {startLine} is longer than {MaxOutputLength} characters and is cut here";

        while ((read = await reader.ReadAsync(buffer, cancellationToken)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                if (c == '\n' && afterCarriageReturn)
                {
                    afterCarriageReturn = false;
                    continue;
                }

                if (full)
                {
                    return text.Append(cut
                        ? string.Create(CultureInfo.InvariantCulture, $"{CutNote()}; the next line is {line})")
                        : string.Create(CultureInfo.InvariantCulture,
                            $"... (lines {startLine}-{line - 1}; the file goes on - continue with startLine={line})")).ToString();
                }

                afterCarriageReturn = c == '\r';
                if (c is '\n' or '\r')
                {
                    if (line == lastLine)
                    {
                        return cut ? text.Append(CutNote()).Append(')').ToString() : text.ToString();
                    }

                    if (line >= startLine && !cut)
                    {
                        text.Append(Environment.NewLine);
                    }

                    line++;
                    lineHasText = false;
                    full = text.Length >= MaxOutputLength;
                    continue;
                }

                lineHasText = true;
                if (line < startLine || cut)
                {
                    continue;
                }

                if (text.Length >= MaxOutputLength)
                {
                    // Whole lines, so that the next part starts where this one ends - unless this line alone fills the part.
                    if (line == startLine)
                    {
                        cut = true;
                        continue;
                    }

                    var lineStart = text.ToString().LastIndexOf(Environment.NewLine, StringComparison.Ordinal);
                    text.Length = lineStart + Environment.NewLine.Length;
                    return text.Append(CultureInfo.InvariantCulture,
                        $"... (lines {startLine}-{line - 1}; the file goes on - continue with startLine={line})").ToString();
                }

                text.Append(c);
            }
        }

        if (cut)
        {
            return text.Append(CutNote()).Append("; it is the last line)").ToString();
        }

        var lines = lineHasText ? line : line - 1;
        return startLine > lines ? $"(no line {startLine}: the file has {lines} lines)" : text.ToString();
    }

    /// <summary>
    /// Writes content to a file.
    /// </summary>
    /// <param name="path">Relative or absolute path to the file to write.</param>
    /// <param name="content">Content to write to the file.</param>
    /// <param name="append">If true, appends to existing file instead of overwriting.</param>
    /// <param name="cancellationToken">Stops the operation; bound from the tool invocation, not exposed to the model.</param>
    /// <remarks>
    /// An existing file keeps its encoding (UTF-8 with or without a byte-order mark, UTF-16) and its line endings: content
    /// written with <c>\n</c> into a file that uses <c>\r\n</c> is written with <c>\r\n</c>, as <see cref="EditFile"/>
    /// does — otherwise a rewrite (or an append) changes every line ending, and an append to a UTF-16 file would add
    /// UTF-8 bytes to it. Content that itself carries <c>\r\n</c> is written as given. A new file is UTF-8 without a mark.
    /// </remarks>
    [Description("Write content to a file. Creates the file if it doesn't exist, or overwrites if it does.")]
    public async Task<string> WriteFile(
        [Description("Path to the file to write (relative to working directory or absolute)")] string path,
        [Description("Content to write to the file")] string content,
        [Description("If true, append to existing file instead of overwriting")] bool append = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolvePath(path, out var fullPath, out var refusal))
        {
            return refusal;
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var (encoding, newline) = await ExistingFileFormatAsync(fullPath, cancellationToken);
        var text = newline == "\r\n" && !content.Contains("\r\n", StringComparison.Ordinal)
            ? content.Replace("\n", "\r\n", StringComparison.Ordinal)
            : content;

        // Appending through the file's encoding writes no second byte-order mark: the writer emits one only at offset 0.
        Func<Task> write = append
            ? () => File.AppendAllTextAsync(fullPath, text, encoding, cancellationToken)
            : () => File.WriteAllTextAsync(fullPath, text, encoding, cancellationToken);

        string? note = null;
        if (_writeInterceptor is null)
        {
            await write();
        }
        else
        {
            note = await _writeInterceptor.InterceptAsync(fullPath, write, cancellationToken);
        }

        return append
            ? $"Successfully appended to file: {path}{note}"
            : $"Successfully wrote to file: {path}{note}";
    }

    /// <summary>
    /// Replaces exact text in an existing file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The alternative is <see cref="WriteFile"/> with the whole content: a one-line change to a 1,400-line file then costs
    /// the model the whole file in output tokens (measured: minutes and ~18k tokens), and a model that mis-copies any other
    /// line, or runs out of output, damages the file.
    /// </para>
    /// <para>
    /// <paramref name="oldText"/> must occur exactly once unless <paramref name="replaceAll"/> — an edit of the wrong
    /// occurrence is the failure this contract exists to stop. Line endings in <paramref name="oldText"/> and
    /// <paramref name="newText"/> are taken as the file's own, so a model that sends <c>\n</c> can edit a CRLF file and
    /// the file keeps CRLF. A write: <see cref="FileToolOptions.WriteInterceptor"/> wraps it, and the default tool-call
    /// policy judges it as an edit (<c>edit_file</c>) of a file it also has to be allowed to read.
    /// </para>
    /// </remarks>
    /// <param name="path">Relative or absolute path to the file to edit.</param>
    /// <param name="oldText">The exact text to replace.</param>
    /// <param name="newText">The text to put in its place.</param>
    /// <param name="replaceAll">Replace every occurrence instead of requiring exactly one.</param>
    /// <param name="cancellationToken">Stops the operation; bound from the tool invocation, not exposed to the model.</param>
    [Description("Replace exact text in an existing file. Prefer this over WriteFile for changing part of a file. oldText " +
                 "must match the file exactly (whitespace included) and occur exactly once - include enough surrounding " +
                 "lines to make it unique - unless replaceAll is true.")]
    public async Task<string> EditFile(
        [Description("Path to the file to edit (relative to working directory or absolute)")] string path,
        [Description("The exact text to replace, copied from the file")] string oldText,
        [Description("The text to put in its place")] string newText,
        [Description("If true, replace every occurrence instead of requiring exactly one")] bool replaceAll = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolvePath(path, out var fullPath, out var refusal))
        {
            return refusal;
        }

        if (!File.Exists(fullPath))
        {
            throw Directory.Exists(fullPath)
                ? new InvalidOperationException($"'{path}' is a directory. EditFile edits files only.")
                : new FileNotFoundException($"File not found: {path}. EditFile changes an existing file; use WriteFile to create one.", path);
        }

        if (string.IsNullOrEmpty(oldText))
        {
            throw new ArgumentException("oldText is empty. Give the exact text to replace, or use WriteFile to write the whole file.", nameof(oldText));
        }

        if (new FileInfo(fullPath).Length > MaxFileSize)
        {
            throw new InvalidOperationException($"File too large ({new FileInfo(fullPath).Length / 1024}KB). Maximum size is {MaxFileSize / 1024}KB.");
        }

        // Keep the file's encoding and byte-order mark: only the replaced text may change.
        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
        var (encoding, preamble) = DetectEncoding(bytes);
        var content = encoding.GetString(bytes, preamble, bytes.Length - preamble);
        var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var find = ToNewline(oldText, newline);
        var replacement = ToNewline(newText ?? string.Empty, newline);

        var matches = CountOccurrences(content, find);
        if (matches == 0)
        {
            var loose = CountOccurrences(Collapse(content), Collapse(find));
            throw new InvalidOperationException(loose > 0
                ? $"oldText was not found in {path} exactly, but text that differs only in whitespace or indentation was. Read the file and copy the text exactly."
                : $"oldText was not found in {path}. Read the file and copy the text exactly.");
        }

        if (matches > 1 && !replaceAll)
        {
            throw new InvalidOperationException($"oldText occurs {matches} times in {path}. Include more surrounding lines to make it unique, or set replaceAll to replace every occurrence.");
        }

        var edited = content.Replace(find, replacement, StringComparison.Ordinal);
        Func<Task> write = () => File.WriteAllTextAsync(fullPath, edited, encoding, cancellationToken);

        string? note = null;
        if (_writeInterceptor is null)
        {
            await write();
        }
        else
        {
            note = await _writeInterceptor.InterceptAsync(fullPath, write, cancellationToken);
        }

        return matches == 1
            ? $"Successfully edited {path} (1 replacement){note}"
            : $"Successfully edited {path} ({matches} replacements){note}";

        static string ToNewline(string text, string newline) =>
            text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal);

        static string Collapse(string text) =>
            System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
    }

    /// <summary>
    /// The encoding and line ending of an existing file, read from its first bytes; UTF-8 without a mark and no
    /// preference (<c>null</c>) for a file that does not exist or has no line break yet.
    /// </summary>
    private static async Task<(Encoding Encoding, string? Newline)> ExistingFileFormatAsync(string fullPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(fullPath))
        {
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), null);
        }

        const int Probe = 64 * 1024;
        var buffer = new byte[Probe];
        int read;
        await using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true))
        {
            read = await stream.ReadAtLeastAsync(buffer, Probe, throwOnEndOfStream: false, cancellationToken);
        }

        var (encoding, preamble) = DetectEncoding(buffer[..read]);
        var head = encoding.GetString(buffer, preamble, read - preamble);
        var newline = head.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : head.Contains('\n') ? "\n" : null;
        return (encoding, newline);
    }

    // UTF-8 with or without a byte-order mark, or UTF-16 by its mark. Writing back with the returned encoding emits the
    // same preamble the file had (none for UTF-8 without one).
    private static (Encoding Encoding, int Preamble) DetectEncoding(byte[] bytes) => bytes switch
    {
        [0xEF, 0xBB, 0xBF, ..] => (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 3),
        [0xFF, 0xFE, ..] => (new UnicodeEncoding(bigEndian: false, byteOrderMark: true), 2),
        [0xFE, 0xFF, ..] => (new UnicodeEncoding(bigEndian: true, byteOrderMark: true), 2),
        _ => (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 0),
    };

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// Deletes a file.
    /// </summary>
    /// <remarks>
    /// Not a write: <see cref="FileToolOptions.WriteInterceptor"/> wraps writes and does not run here. The default
    /// tool-call policy judges it as a delete (<c>delete_file</c>).
    /// </remarks>
    /// <param name="path">Relative or absolute path to the file to delete.</param>
    [Description("Delete one file, the one the request identifies. Does not delete directories. If the request does not say " +
                 "which file is meant - the name is not at the given path, or several files could match - delete nothing: " +
                 "tell the user which files match and ask which one to delete.")]
    public string DeleteFile(
        [Description("Path to the file to delete (relative to working directory or absolute)")] string path)
    {
        if (!TryResolvePath(path, out var fullPath, out var refusal))
        {
            return refusal;
        }

        if (Directory.Exists(fullPath))
        {
            throw new InvalidOperationException($"'{path}' is a directory. DeleteFile deletes files only.");
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"File not found: {path}", path);
        }

        File.Delete(fullPath);
        return $"Successfully deleted file: {path}";
    }

    /// <summary>
    /// Moves or renames a file.
    /// </summary>
    /// <remarks>
    /// Not a write: <see cref="FileToolOptions.WriteInterceptor"/> does not run here. The default tool-call policy judges
    /// the source as a delete and as a read, and the destination as an edit (<c>move_file</c>), and takes the strictest
    /// verdict.
    /// </remarks>
    /// <param name="source">Relative or absolute path of the file to move.</param>
    /// <param name="destination">Relative or absolute path the file moves to, including its file name.</param>
    /// <param name="overwrite">Replace a file already at <paramref name="destination"/>.</param>
    [Description("Move or rename one file, the one the request identifies. Refuses to replace an existing file unless " +
                 "overwrite is true. If the request does not say which file is meant, move nothing and ask.")]
    public string MoveFile(
        [Description("Path of the file to move (relative to working directory or absolute)")] string source,
        [Description("New path of the file, including its file name (relative to working directory or absolute)")] string destination,
        [Description("If true, replace a file already at the destination")] bool overwrite = false)
    {
        if (!TryResolvePath(source, out var sourcePath, out var refusal)
            || !TryResolvePath(destination, out var destinationPath, out refusal))
        {
            return refusal;
        }

        if (!File.Exists(sourcePath))
        {
            throw Directory.Exists(sourcePath)
                ? new InvalidOperationException($"'{source}' is a directory. MoveFile moves files only.")
                : new FileNotFoundException($"File not found: {source}", source);
        }

        if (Directory.Exists(destinationPath))
        {
            throw new InvalidOperationException($"'{destination}' is a directory. Give the destination path including the file name.");
        }

        if (File.Exists(destinationPath) && !overwrite)
        {
            throw new InvalidOperationException($"'{destination}' already exists. Pass overwrite=true to replace it.");
        }

        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.Move(sourcePath, destinationPath, overwrite);
        return $"Successfully moved file: {source} -> {destination}";
    }

    /// <summary>
    /// Lists the contents of a directory.
    /// </summary>
    /// <param name="path">Relative or absolute path to the directory.</param>
    /// <param name="recursive">If true, lists contents recursively.</param>
    [Description("List the contents of a directory, showing files and subdirectories.")]
    public string ListDirectory(
        [Description("Path to the directory (relative to working directory or absolute)")] string? path = null,
        [Description("If true, list contents recursively")] bool recursive = false)
    {
        if (!TryResolveDirectory(path ?? ".", out var fullPath, out var refusal))
        {
            return refusal;
        }

        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Directory not found: {path ?? "."}");
        }

        var sb = new StringBuilder();
        var (dirs, files, links) = EnumerateVisible(fullPath, recursive);

        foreach (var dir in dirs.Take(500))
        {
            var relativePath = Path.GetRelativePath(fullPath, dir);
            var note = links.Contains(dir) ? $" (directory link, not listed here - list '{AsPathArgument(dir)}' to see inside)" : string.Empty;
            sb.AppendLine(CultureInfo.InvariantCulture, $"[DIR]  {relativePath}/{note}");
        }

        foreach (var file in files.Take(500))
        {
            var relativePath = Path.GetRelativePath(fullPath, file);
            var size = new FileInfo(file).Length;
            sb.AppendLine(CultureInfo.InvariantCulture, $"[FILE] {relativePath} ({FormatSize(size)})");
        }

        if (dirs.Count > 500 || files.Count > 500)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"... (truncated, total: {dirs.Count} dirs, {files.Count} files)");
        }

        // A link past the rows shown would otherwise be neither listed nor entered, and nothing would say so
        var unshown = dirs.Skip(500).Where(links.Contains).Select(AsPathArgument).ToList();
        if (unshown.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Note: directory links not shown above were not entered either: {FewOf(unshown)}.");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Searches for files matching a glob pattern.
    /// </summary>
    /// <param name="pattern">Glob pattern to match (e.g., "**/*.cs", "src/**/*.json").</param>
    /// <param name="path">Base directory for the search.</param>
    [Description("Search for files matching a glob pattern.")]
    public string GlobFiles(
        [Description("Glob pattern to match (e.g., '**/*.cs', 'src/**/*.json')")] string pattern,
        [Description("Base directory for the search (optional, defaults to working directory)")] string? path = null)
    {
        if (!TryResolveDirectory(path ?? ".", out var basePath, out var refusal))
        {
            return refusal;
        }

        if (!Directory.Exists(basePath))
        {
            throw new DirectoryNotFoundException($"Directory not found: {path ?? "."}");
        }

        var matcher = new Matcher();
        matcher.AddInclude(pattern);

        var skippedLinks = new List<string>();
        var result = matcher.Execute(new LinkSkippingDirectoryInfo(new DirectoryInfo(basePath), skippedLinks));
        var linkNote = SkippedLinksNote(basePath, skippedLinks);

        // A pattern such as "../**" climbs out of the base directory; what it finds is held to the boundary too.
        var files = VisibleMatches(basePath, result);

        if (files.Count == 0)
        {
            return $"No files found matching pattern: {pattern}{linkNote}";
        }

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Found {files.Count} files matching '{pattern}':");

        foreach (var file in files.Take(100))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {file.Path}");
        }

        if (files.Count > 100)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  ... (truncated, total: {files.Count} files)");
        }

        return sb.Append(linkNote).ToString();
    }

    /// <summary>
    /// Searches for text patterns in files.
    /// </summary>
    /// <param name="pattern">Regular expression to search each line for, ignoring case.</param>
    /// <param name="filePattern">Glob pattern for files to search in.</param>
    /// <param name="path">Base directory for the search.</param>
    /// <param name="literal">Search for the pattern as plain text only.</param>
    /// <param name="cancellationToken">Stops the operation; bound from the tool invocation, not exposed to the model.</param>
    /// <remarks>
    /// A line that holds the pattern as plain text is a match too, so <c>items[0]</c> finds <c>items[0]</c>. A pattern that is no
    /// valid regular expression is searched for as plain text, and the result says so.
    /// </remarks>
    [Description("Search file contents line by line with a regular expression, ignoring case (e.g. 'error|timeout', '^import '). " +
                 "Lines that contain the pattern as plain text match too.")]
    public async Task<string> GrepFiles(
        [Description("Regular expression (.NET syntax) to search for")] string pattern,
        [Description("Glob pattern for files to search in (e.g., '**/*.cs')")] string filePattern,
        [Description("Base directory for the search (optional)")] string? path = null,
        [Description("If true, search for the pattern as plain text only, not as a regular expression")] bool literal = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveDirectory(path ?? ".", out var basePath, out var refusal))
        {
            return refusal;
        }

        if (!Directory.Exists(basePath))
        {
            throw new DirectoryNotFoundException($"Directory not found: {path ?? "."}");
        }

        var matcher = new Matcher();
        matcher.AddInclude(filePattern);

        var skippedLinks = new List<string>();
        var result = matcher.Execute(new LinkSkippingDirectoryInfo(new DirectoryInfo(basePath), skippedLinks));
        var linkNote = SkippedLinksNote(basePath, skippedLinks);

        var files = VisibleMatches(basePath, result);

        if (files.Count == 0)
        {
            return $"No files found matching pattern: {filePattern}{linkNote}";
        }

        var search = LinePattern.Create(pattern, literal);

        // Decided before anything is read: even "this file has a match" would be content of a file that is not to be read
        var (searchable, withheld, linkedOut) = SplitByContent(basePath, files);
        var unreadable = new List<string>();
        var binary = new List<string>();
        var filesRead = 0;
        var notLookedAt = 0;
        var tooSlow = new List<string>();
        string Notes() =>
            search.Note + TooSlowNote(tooSlow) + LimitNote(filesRead, notLookedAt) + NotSearchedNote(withheld) + LinkedOutNote(linkedOut) + BinaryNote(binary)
            + UnreadableNote(unreadable) + linkNote;

        var sb = new StringBuilder();
        var matchCount = 0;
        var fileCount = 0;

        for (var index = 0; index < searchable.Count; index++)
        {
            // Each earlier file was opened, whether it turned out to be text, binary or unreadable
            if (filesRead == MaxSearchedFiles || index == MaxOpenedFiles)
            {
                notLookedAt = searchable.Count - index;
                break;
            }

            var file = searchable[index];
            cancellationToken.ThrowIfCancellationRequested();
            var fullFilePath = Path.Combine(basePath, file.Path);

            try
            {
                // Opened once, letting a process that is still writing the file go on: a running log is searched too
                await using var stream = new FileStream(fullFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                    bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (await LooksBinaryAsync(stream, cancellationToken))
                {
                    binary.Add(AsFileArgument(fullFilePath));
                    continue;
                }

                stream.Position = 0;
                using var reader = new StreamReader(stream);
                filesRead++;
                var fileHasMatch = false;
                var lineNumber = 0;

                // Line by line: a search reads many files, and none of them has to fit in memory at once
                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                {
                    lineNumber++;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (search.IsMatch(line) is not { } matches)
                    {
                        if (search.IsOutOfTime)
                        {
                            // What was found so far is still an answer, but not a whole one.
                            sb.Append(CultureInfo.InvariantCulture,
                                $"\n... (stopped in {file.Path}, line {lineNumber}: the pattern takes too long to match; {searchable.Count - index} files were not searched to the end. Use a simpler pattern or literal=true)");
                            return $"Found {matchCount} matches in {fileCount} files before the search was stopped:\n{sb}{Notes()}";
                        }

                        tooSlow.Add($"{file.Path}:{lineNumber}");
                        continue;
                    }

                    if (matches)
                    {
                        if (!fileHasMatch)
                        {
                            sb.AppendLine(CultureInfo.InvariantCulture, $"\n{file.Path}:");
                            fileHasMatch = true;
                            fileCount++;
                        }

                        sb.AppendLine(CultureInfo.InvariantCulture, $"  {lineNumber}: {TruncateLine(line, 200)}");
                        matchCount++;

                        if (matchCount >= 100)
                        {
                            sb.AppendLine("\n... (truncated at 100 matches)");
                            return sb.Append(Notes()).ToString();
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The rest is still searched; the result says which files it could not look into
                unreadable.Add(AsFileArgument(fullFilePath));
            }
        }

        var notes = Notes();
        if (matchCount == 0)
        {
            return $"No matches found for '{pattern}' in files matching '{filePattern}'{notes}";
        }

        sb.Insert(0, $"Found {matchCount} matches in {fileCount} files:\n");
        return sb.Append(notes).ToString();
    }

    /// <summary>
    /// Executes a shell command.
    /// </summary>
    /// <param name="command">The command to execute.</param>
    /// <param name="timeoutMs">Timeout in milliseconds.</param>
    /// <param name="cancellationToken">Stops the operation; bound from the tool invocation, not exposed to the model.</param>
    [Description("Execute a shell command and return its output. Use with caution.")]
    public async Task<string> ExecuteCommand(
        [Description("The command to execute")] string command,
        [Description("Timeout in milliseconds (default: 30000)")] int timeoutMs = DefaultCommandTimeout,
        CancellationToken cancellationToken = default)
    {
        // Before the command starts: refused later, it would go on running with nobody waiting for it.
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutMs, Timeout.Infinite);

        using var process = new Process { StartInfo = StartInfoFor(command) };
        var outputCapture = new HeadTailCapture(OutputHeadChars, OutputTailChars);
        var errorCapture = new HeadTailCapture(OutputHeadChars, OutputTailChars);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                outputCapture.AppendLine(e.Data);
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                errorCapture.AppendLine(e.Data);
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeoutMs);

        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);

            // Kill only requests termination; the process (and the working directory it holds open on Windows) is still
            // there when it returns. Wait for it, bounded, so the caller's next step — the next command in that
            // directory, or deleting it — does not race a dying process.
            using (var exited = new CancellationTokenSource(KillWaitTimeout))
            {
                try
                {
                    await process.WaitForExitAsync(exited.Token);
                }
                catch (OperationCanceledException) when (exited.IsCancellationRequested)
                {
                    // Did not exit in time; report the timeout anyway.
                }
            }

            // A cancelled turn stops the command with it rather than leaving it running until the timeout.
            cancellationToken.ThrowIfCancellationRequested();

            // What the command printed before it was stopped is often why it hung (a prompt, a retry loop).
            var partial = new StringBuilder();
            partial.AppendLine(CultureInfo.InvariantCulture, $"Command timed out after {timeoutMs}ms{(_background is null ? "" : " and was stopped. One meant to keep running - a server, a watcher - is started with background=true")}");
            AppendStream(partial, "Output so far:", outputCapture.ToString());
            AppendStream(partial, "Stderr so far:", errorCapture.ToString());
            throw new TimeoutException(partial.ToString().TrimEnd());
        }

        var result = new StringBuilder();
        result.AppendLine(CultureInfo.InvariantCulture, $"Exit code: {process.ExitCode}");
        AppendStream(result, "Output:", outputCapture.ToString());
        AppendStream(result, "Stderr:", errorCapture.ToString());

        return result.ToString();
    }

    internal const string ReadCommandOutputName = nameof(ReadCommandOutput);
    internal const string StopCommandName = nameof(StopCommand);

    // The same tool, for a host that keeps background commands.
    internal AIFunction CreateExecuteCommandTool() => _background is null
        ? AIFunctionFactory.Create(ExecuteCommand)
        : AIFunctionFactory.Create(ExecuteOrStartCommand, new AIFunctionFactoryOptions { Name = nameof(ExecuteCommand) });

    [Description("Execute a shell command and return its output. Use with caution. A command that does not end by itself (a server, a watcher), or one you do not want to wait for, is started with background=true: the answer comes at once with an id for ReadCommandOutput and StopCommand. Background commands are stopped when the session ends.")]
    private async Task<string> ExecuteOrStartCommand(
        [Description("The command to execute")] string command,
        [Description("Timeout in milliseconds (default: 30000); not used with background=true")] int timeoutMs = DefaultCommandTimeout,
        [Description("Leave the command running and answer at once (default: false). Do not add & or start to the command")] bool background = false,
        CancellationToken cancellationToken = default)
    {
        if (!background)
        {
            return await ExecuteCommand(command, timeoutMs, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var id = _background!.Start(command, StartInfoFor(command));

        // A command that cannot run (a wrong name, a port in use) says so within moments: tell it with the id.
        return $"Started in the background as {id}.\n" + await _background.ReadAsync(id, StartedWait, cancellationToken);
    }

    /// <summary>How a background command stands and what it printed since the last read.</summary>
    /// <param name="id">The id <c>ExecuteCommand</c> answered with.</param>
    /// <param name="waitMs">How long to wait for the command to end first, at most two minutes.</param>
    /// <param name="cancellationToken">Stops the wait, not the command; bound from the tool invocation, not exposed to the model.</param>
    /// <exception cref="InvalidOperationException">The tools were created without <see cref="ShellToolOptions.Background"/>.</exception>
    [Description("Read what a background command printed since the last read, and whether it is still running.")]
    public Task<string> ReadCommandOutput(
        [Description("The id ExecuteCommand answered with, e.g. cmd-1")] string id,
        [Description("Milliseconds to wait for the command to end before answering (default: 1000, at most 120000)")] int waitMs = 1000,
        CancellationToken cancellationToken = default)
        => Background.ReadAsync(id, TimeSpan.FromMilliseconds(Math.Clamp(waitMs, 0, 120_000)), cancellationToken);

    /// <summary>Stops a background command and the processes it started; returns what it printed since the last read.</summary>
    /// <param name="id">The id <c>ExecuteCommand</c> answered with.</param>
    /// <param name="cancellationToken">Stops the wait for the command to be gone; bound from the tool invocation, not exposed to the model.</param>
    /// <exception cref="InvalidOperationException">The tools were created without <see cref="ShellToolOptions.Background"/>.</exception>
    [Description("Stop a background command.")]
    public Task<string> StopCommand(
        [Description("The id ExecuteCommand answered with, e.g. cmd-1")] string id,
        CancellationToken cancellationToken = default)
        => Background.StopAsync(id, cancellationToken);

    private static readonly TimeSpan StartedWait = TimeSpan.FromMilliseconds(500);

    private BackgroundCommands Background => _background
        ?? throw new InvalidOperationException("Background commands are off: ShellToolOptions.Background is not set.");

    private ProcessStartInfo StartInfoFor(string command)
    {
        var isWindows = OperatingSystem.IsWindows();
        var processInfo = new ProcessStartInfo
        {
            // The system folder's shell, not whichever cmd.exe the current folder holds.
            FileName = isWindows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/bash",
            WorkingDirectory = _workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (isWindows)
        {
            // cmd.exe reads the rest of its command line itself, quotes included.
            processInfo.Arguments = $"/c {command}";
        }
        else
        {
            // One argument, handed over as it is: putting it in a quoted string would close the quotes at a \" of the command's own.
            processInfo.ArgumentList.Add("-c");
            processInfo.ArgumentList.Add(command);
        }

        // The child starts from a copy of this process's environment; what the host keeps for itself is taken out of it.
        string[] removed = [.. _removedEnvironmentVariables,
            .. (_moreRemovedEnvironmentVariables?.Invoke() ?? []).Where(name => !string.IsNullOrWhiteSpace(name))];
        var names = isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var name in removed.Concat(EnvironmentCopies.Of(removed, processInfo.Environment, _keptEnvironmentVariables, names)))
        {
            processInfo.Environment.Remove(name);
        }

        // On Windows the shell looks a program named without a folder up in the current folder first, so a file
        // the working folder holds under the name of git or any other program would run in its place. The shell and
        // everything it starts look on PATH only; a program in the working folder is started as .\name.
        if (isWindows)
        {
            processInfo.Environment[ProgramResolver.NoCurrentDirectoryVariable] = "1";
        }

        return processInfo;
    }

    // The one place a path from the model becomes a path on disk - and so the one place the boundary is
    // checked, on the path the tool will actually open rather than on the text the model wrote.
    private bool TryResolvePath(string path, out string fullPath, out string refusal)
    {
        fullPath = Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(_workingDirectory, path));

        if (IsWithinAllowedRoots(fullPath))
        {
            refusal = string.Empty;
            return true;
        }

        refusal = $"Error: '{path}' is outside the directories this tool may access ({string.Join(", ", _allowedRoots)}). " +
                  "This is a policy boundary, not a transient failure: another spelling of the same path will be refused too.";
        return false;
    }

    // A directory the host's read filter hides is not listed or searched, and the model is told so rather than shown an empty
    // folder: an empty answer would be a claim about the disk that is not true.
    private bool TryResolveDirectory(string path, out string fullPath, out string refusal)
    {
        if (!TryResolvePath(path, out fullPath, out refusal))
        {
            return false;
        }

        if (IsHidden(fullPath, isDirectory: true))
        {
            refusal = $"Error: '{path}' is not available to this tool. " +
                      "This is a policy boundary, not a transient failure: another spelling of the same path will be refused too.";
            return false;
        }

        return true;
    }

    private bool IsHidden(string fullPath, bool isDirectory)
    {
        if (_readRules is null)
        {
            return false;
        }

        var asked = isDirectory ? Path.TrimEndingDirectorySeparator(fullPath) + Path.DirectorySeparatorChar : fullPath;
        return !_readRules.IsVisible(asked);
    }

    // The files a pattern matched under basePath that the model may see: inside the boundary, not hidden themselves, and not
    // under a hidden directory. The directories asked about are the ones between the file and the base (or, for a pattern that
    // climbs out, up to the base's own ancestors - the base itself was judged when it was resolved).
    private List<FilePatternMatch> VisibleMatches(string basePath, PatternMatchingResult result)
    {
        using var pass = LinkedPath.RememberForOnePass();
        if (_readRules is null)
        {
            return [.. result.Files.Where(file => IsWithinAllowedRoots(Path.GetFullPath(Path.Combine(basePath, file.Path))))];
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var verdictByDirectory = new Dictionary<string, bool>(comparer);
        var trimmedBase = Path.TrimEndingDirectorySeparator(basePath);

        bool DirectoryHidden(string directory)
        {
            if (!verdictByDirectory.TryGetValue(directory, out var hidden))
            {
                hidden = IsHidden(directory, isDirectory: true);
                verdictByDirectory[directory] = hidden;
            }

            return hidden;
        }

        bool UnderHiddenDirectory(string fullFile)
        {
            var directory = Path.GetDirectoryName(fullFile);
            while (!string.IsNullOrEmpty(directory))
            {
                var trimmed = Path.TrimEndingDirectorySeparator(directory);
                if (trimmed.Equals(trimmedBase, comparison) || EndWithSeparator(trimmedBase).StartsWith(EndWithSeparator(trimmed), comparison))
                {
                    return false;
                }

                if (DirectoryHidden(trimmed))
                {
                    return true;
                }

                directory = Path.GetDirectoryName(trimmed);
            }

            return false;
        }

        return [.. result.Files.Where(file =>
        {
            var full = Path.GetFullPath(Path.Combine(basePath, file.Path));
            return IsWithinAllowedRoots(full) && !IsHidden(full, isDirectory: false) && !UnderHiddenDirectory(full);
        })];
    }

    // The entries of a directory the model may see: with a read filter set, a hidden directory is neither listed nor entered and
    // a hidden file is left out. A recursive walk lists a link to a directory (a symbolic link or a junction - not every reparse
    // point is one: a cloud placeholder folder is a plain directory) and does not enter it: a link back up the tree makes the walk
    // endless, and the framework's own recursive enumeration follows it until it runs out of memory. The links left out are
    // returned so the listing can say so.
    private (List<string> Dirs, List<string> Files, HashSet<string> Links) EnumerateVisible(string root, bool recursive)
    {
        // Every entry is judged against the read rules, and outside the working directory against each external-directory
        // rule: the links on the way are read once for the whole walk, as for a search.
        using var pass = LinkedPath.RememberForOnePass();
        var dirs = new List<string>();
        var files = new List<string>();
        var links = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        // First in, first out: the order of the framework's own recursive enumeration (a folder's entries before its subfolders').
        var pending = new Queue<string>();
        pending.Enqueue(root);

        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            string[] subdirectories, entries;
            try
            {
                subdirectories = Directory.GetDirectories(current);
                entries = Directory.GetFiles(current);
            }
            catch (DirectoryNotFoundException) when (!string.Equals(current, root, StringComparison.Ordinal))
            {
                // Removed while the walk ran (a build, a checkout): the rest of the tree is still listed
                continue;
            }

            foreach (var dir in subdirectories)
            {
                if (IsHidden(dir, isDirectory: true))
                {
                    continue;
                }

                dirs.Add(dir);

                if (!recursive)
                {
                    continue;
                }

                if (LinkSkippingDirectoryInfo.IsDirectoryLink(new DirectoryInfo(dir)))
                {
                    links.Add(dir);
                }
                else
                {
                    pending.Enqueue(dir);
                }
            }

            files.AddRange(entries.Where(file => !IsHidden(file, isDirectory: false)));
        }

        return (dirs, files, links);
    }

    // A filesystem root ("C:\\", "/") keeps its separator when trimmed, so adding one blindly would double it.
    private static string EndWithSeparator(string directory) =>
        directory.EndsWith(Path.DirectorySeparatorChar) ? directory : directory + Path.DirectorySeparatorChar;

    // Whether a link the walk met may be named to the model: inside the boundary and not in (or under) a directory the filter
    // hides. The walk of a glob looks at everything below the base; only what the model may see is told about.
    private bool IsLinkVisible(string basePath, string link)
    {
        if (!IsWithinAllowedRoots(link))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var trimmedBase = Path.TrimEndingDirectorySeparator(basePath);
        var directory = link;
        while (!string.IsNullOrEmpty(directory))
        {
            var trimmed = Path.TrimEndingDirectorySeparator(directory);
            if (trimmed.Equals(trimmedBase, comparison) || EndWithSeparator(trimmedBase).StartsWith(EndWithSeparator(trimmed), comparison))
            {
                return true;
            }

            if (IsHidden(trimmed, isDirectory: true))
            {
                return false;
            }

            directory = Path.GetDirectoryName(trimmed);
        }

        return true;
    }

    // What a glob or a search leaves unsaid: directory links below the base folder were not entered.
    private string SkippedLinksNote(string basePath, List<string> skippedLinks)
    {
        var names = skippedLinks
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Where(link => IsLinkVisible(basePath, link))
            .Select(AsPathArgument)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        return names.Count == 0
            ? string.Empty
            : $"\nNote: directory links were not entered: {FewOf(names)}. Pass a link as the base directory to look inside it.";
    }

    // The matched files a search may read; those whose content the read rules keep from it; and, where there are no rules
    // to decide, those a link takes out of the searched folder - the search was judged by that folder, not by them. Rules
    // are asked about a linked file both as it was matched and as where it leads.
    private (List<FilePatternMatch> Searchable, List<string> Withheld, List<string> LinkedOut) SplitByContent(
        string basePath, List<FilePatternMatch> files)
    {
        var searchable = new List<FilePatternMatch>(files.Count);
        var withheld = new List<string>();
        var linkedOut = new List<string>();
        using var pass = LinkedPath.RememberForOnePass();

        foreach (var file in files)
        {
            var full = Path.GetFullPath(Path.Combine(basePath, file.Path));
            var opened = Opened(basePath, full);
            if (_readRules is null)
            {
                if (opened is not { Out: false })
                {
                    linkedOut.Add(AsFileArgument(full));
                    continue;
                }
            }
            else if (!_readRules.MayReturnContent(basePath, full)
                || opened is not var (place, _)
                || (place != full && !_readRules.MayReturnContent(basePath, place)))
            {
                withheld.Add(AsFileArgument(full));
                continue;
            }

            searchable.Add(file);
        }

        withheld.Sort(StringComparer.Ordinal);
        linkedOut.Sort(StringComparer.Ordinal);
        return (searchable, withheld, linkedOut);
    }

    private static string LinkedOutNote(List<string> linkedOut) =>
        linkedOut.Count == 0
            ? string.Empty
            : $"\nNote: not searched, because a link leads out of the folder searched: {FewOf(linkedOut)}. Read such a file with ReadFile.";

    private static string LimitNote(int filesRead, int notLookedAt)
    {
        if (notLookedAt == 0)
        {
            return string.Empty;
        }

        var limit = filesRead == MaxSearchedFiles ? $"reading {MaxSearchedFiles}" : $"opening {MaxOpenedFiles}";
        return string.Create(CultureInfo.InvariantCulture, $"\nNote: stopped after {limit} files; {notLookedAt} more matched file(s) were not looked at. Narrow filePattern or path to search the rest.");
    }

    // A zero byte near the start marks a binary file, as grep and ripgrep read it. UTF-16 and UTF-32 text is full of zero
    // bytes and says what it is with a byte order mark.
    private static async Task<bool> LooksBinaryAsync(Stream stream, CancellationToken cancellationToken)
    {
        var head = new byte[8000];
        var read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken);
        ReadOnlySpan<byte> start = head.AsSpan(0, read);

        var utf16 = start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) || start.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]);
        var utf32 = start.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]);
        return !utf16 && !utf32 && start.Contains((byte)0);
    }

    private static string TooSlowNote(List<string> lines) => lines.Count == 0
        ? string.Empty
        : $"\nNote: the pattern takes too long to match on {lines.Count} line(s), so whether they match is not known: {string.Join(", ", lines)}. Use a simpler pattern or literal=true.";

    private static string BinaryNote(List<string> binary) =>
        binary.Count == 0 ? string.Empty : $"\nNote: not searched, binary: {FewOf(binary)}.";

    private static string UnreadableNote(List<string> unreadable) =>
        unreadable.Count == 0 ? string.Empty : $"\nNote: could not be read: {FewOf(unreadable)}.";

    // Said whether or not anything matched: "no matches" is not a claim about a file the search did not read.
    private static string NotSearchedNote(List<string> withheld) =>
        withheld.Count == 0
            ? string.Empty
            : $"\nNote: not searched, because reading needs its own approval: {FewOf(withheld)}. Read such a file with ReadFile, which asks for it.";

    // A directory as the model would pass it back: a path argument is resolved against the working directory, not against the
    // folder a search started in
    private string AsPathArgument(string directory) => AsFileArgument(directory) + "/";

    private string AsFileArgument(string path) =>
        Path.GetRelativePath(_workingDirectory, path).Replace(Path.DirectorySeparatorChar, '/');

    private static string FewOf(List<string> names) =>
        string.Join(", ", names.Take(5)) + (names.Count > 5 ? $", ... ({names.Count} in all)" : string.Empty);

    // The path as written has to be under a root, and so does the place it leads to once every link in it is followed - the
    // roots followed the same way, so a root that is itself reached through a link still holds its own files. Links that
    // cannot be followed lead nowhere a boundary can vouch for.
    private bool IsWithinAllowedRoots(string fullPath)
    {
        if (_allowedRoots.Length == 0)
        {
            return true;
        }

        return _allowedRoots.Where(root => IsAtOrUnder(root, fullPath)).Any(written =>
            LinkedPath.Follow(fullPath, written) is { } real
            && _allowedRoots.Any(root => IsAtOrUnder(LinkedPath.Follow(root, root) ?? root, real)));
    }

    private static bool IsAtOrUnder(string directory, string fullPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var candidate = Path.TrimEndingDirectorySeparator(fullPath);
        var root = Path.TrimEndingDirectorySeparator(directory);

        return candidate.Equals(root, comparison) || candidate.StartsWith(EndWithSeparator(root), comparison);
    }

    // What opening a matched file really opens: the path itself when no link below the searched folder takes part, else the
    // place the link leads to - spelled under the searched folder where it stays under it. Null when it cannot be followed.
    // For a pattern that climbs out by its own "..", the folder that counts is the one both are under.
    private static (string Place, bool Out)? Opened(string basePath, string fullPath)
    {
        var anchor = basePath;
        while (!IsAtOrUnder(anchor, fullPath) && Path.GetDirectoryName(anchor) is { } parent)
        {
            anchor = parent;
        }

        if (LinkedPath.Follow(anchor, basePath) is not { } realAnchor || LinkedPath.Follow(fullPath, basePath) is not { } real)
        {
            return null;
        }

        var asNamed = Path.GetFullPath(Path.Combine(realAnchor, Path.GetRelativePath(anchor, fullPath)));
        if (string.Equals(real, asNamed, StringComparison.Ordinal))
        {
            return (fullPath, false);
        }

        return IsAtOrUnder(realAnchor, real)
            ? (Path.Combine(anchor, Path.GetRelativePath(realAnchor, real)), false)
            : (real, true);
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes}B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1}KB",
        _ => $"{bytes / (1024.0 * 1024.0):F1}MB"
    };

    private static string TruncateLine(string line, int maxLength)
    {
        if (line.Length <= maxLength)
        {
            return line;
        }
        return line[..maxLength] + "...";
    }

    private static void AppendStream(StringBuilder result, string label, string captured)
    {
        if (!string.IsNullOrWhiteSpace(captured))
        {
            result.AppendLine(label);
            result.AppendLine(captured);
        }
    }
}
