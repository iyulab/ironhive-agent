using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace IronHive.Agent.Tools;

/// <summary>
/// The commands an agent left running: a server it starts and then tests against, a build it does not want to wait for. A host that
/// wants them creates one, passes it as <see cref="ShellToolOptions.Background"/> and disposes it when the run or session ends -
/// every command still running is stopped then, with the processes it started.
/// </summary>
/// <remarks>
/// With it, <c>ExecuteCommand</c> takes a <c>background</c> argument and answers at once with an id, and two more tools are offered:
/// <c>ReadCommandOutput</c> (what the command printed since the last read, and whether it still runs) and <c>StopCommand</c>. A
/// background command is judged by the same permission rules as any other: it is the same tool. It has no standard input. Output
/// not read yet is kept up to 50,000 characters, its beginning and its end.
/// </remarks>
public sealed class BackgroundCommands : IDisposable
{
    /// <summary>How many commands may run at the same time.</summary>
    public const int MaxRunning = 16;

    private const int HeadChars = 20_000;
    private const int TailChars = 30_000;
    private const int MaxEndedKept = 64;
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private int _lastNumber;
    private bool _disposed;

    /// <summary>The commands running now: the id the agent knows each by, and the command line.</summary>
    public IReadOnlyDictionary<string, string> Running =>
        _entries.Where(e => !e.Value.HasEnded).ToDictionary(e => e.Key, e => e.Value.Command, StringComparer.Ordinal);

    internal string Start(string command, ProcessStartInfo startInfo)
    {
        startInfo.RedirectStandardInput = true;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_lastNumber == 0)
            {
                // Environment.Exit disposes nothing.
                AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            }

            if (_entries.Values.Count(e => !e.HasEnded) >= MaxRunning)
            {
                throw new InvalidOperationException(
                    $"{MaxRunning} background commands are already running ({Names(Running.Keys)}). Stop one with StopCommand first.");
            }

            foreach (var old in _entries.Where(e => e.Value.HasEnded).OrderBy(e => e.Value.Number).SkipLast(MaxEndedKept - 1).ToList())
            {
                _entries.TryRemove(old.Key, out _);
                old.Value.Dispose();
            }

            var entry = new Entry(++_lastNumber, command, startInfo);
            var id = string.Create(CultureInfo.InvariantCulture, $"cmd-{entry.Number}");
            _entries[id] = entry;
            return id;
        }
    }

    /// <summary>Waits up to <paramref name="wait"/> for the command to end, then says how it stands and what it printed since the last read.</summary>
    internal async Task<string> ReadAsync(string id, TimeSpan wait, CancellationToken cancellationToken)
    {
        var entry = Find(id);
        if (wait > TimeSpan.Zero && !entry.Ended.IsCompleted)
        {
            await Task.WhenAny(entry.Ended, Task.Delay(wait, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
        }

        return entry.Report(id);
    }

    /// <summary>Stops the command and the processes it started, and returns what it had printed.</summary>
    internal async Task<string> StopAsync(string id, CancellationToken cancellationToken)
    {
        var entry = Find(id);
        if (!entry.HasEnded)
        {
            entry.Kill();
            await Task.WhenAny(entry.Ended, Task.Delay(StopWait, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
        }

        return entry.Report(id);
    }

    private Entry Find(string id) => _entries.TryGetValue((id ?? string.Empty).Trim(), out var entry)
        ? entry
        : throw new ArgumentException(_entries.IsEmpty
            ? $"No background command '{id}': none was started."
            : $"No background command '{id}'. Known: {Names(_entries.Keys)}.", nameof(id));

    private void OnProcessExit(object? sender, EventArgs e) => Dispose();

    private static string Names(IEnumerable<string> ids) => string.Join(", ", ids.OrderBy(id => id.Length).ThenBy(id => id, StringComparer.Ordinal));

    /// <summary>Stops every command still running, with the processes it started, and waits a few seconds for them to be gone. Also done when
    /// the process exits without disposing (<see cref="Environment.Exit"/>); a signal that ends the process by itself does neither, so a host that wants the
    /// commands gone then handles it.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;

        var running = _entries.Values.Where(e => !e.HasEnded).ToArray();
        foreach (var entry in running)
        {
            entry.Kill();
        }

        Task.WaitAll([.. running.Select(e => e.Ended)], StopWait);
        foreach (var entry in _entries.Values)
        {
            entry.Dispose();
        }
    }

    private sealed class Entry : IDisposable
    {
        // How long the rest of the output may take to arrive once the shell has exited: a process it left behind can hold the pipe open.
        private static readonly TimeSpan DrainWait = TimeSpan.FromSeconds(1);

        private readonly Process _process;
        private readonly long _started = Stopwatch.GetTimestamp();
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private HeadTailCapture _unread = new(HeadChars, TailChars);
        private readonly Lock _gate = new();
        private TimeSpan _ranFor;
        private int _exitCode;
        private bool _stopped;

        public Entry(int number, string command, ProcessStartInfo startInfo)
        {
            Number = number;
            Command = command;
            _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            _process.OutputDataReceived += (_, e) => Append(e.Data);
            _process.ErrorDataReceived += (_, e) => Append(e.Data);
            _process.Exited += (_, _) => _exited.TrySetResult();
            try
            {
                _process.Start();
            }
            catch
            {
                _process.Dispose();
                throw;
            }

            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            _process.StandardInput.Close();
            Ended = WatchAsync();
        }

        public int Number { get; }

        public string Command { get; }

        /// <summary>Completes, never faulted, once the shell has exited and its output has arrived.</summary>
        public Task Ended { get; }

        public bool HasEnded => Ended.IsCompleted;

        private async Task WatchAsync()
        {
            await _exited.Task;
            _ranFor = Stopwatch.GetElapsedTime(_started);
            using var drained = new CancellationTokenSource(DrainWait);
            try
            {
                await _process.WaitForExitAsync(drained.Token);
            }
            catch (OperationCanceledException)
            {
                // Something it started still holds the output; the command itself is over.
            }

            _exitCode = _process.ExitCode;
        }

        private void Append(string? line)
        {
            if (line is not null)
            {
                lock (_gate)
                {
                    _unread.AppendLine(line);
                }
            }
        }

        public void Kill()
        {
            _stopped = true;
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
            {
                // Already gone, or a process of its tree that may not be stopped: Report says whether it still runs.
            }
        }

        public string Report(string id)
        {
            // Asked before the output is taken: what arrives in between belongs to the next read.
            var ended = HasEnded;
            string output;
            lock (_gate)
            {
                output = _unread.ToString();
                _unread = new HeadTailCapture(HeadChars, TailChars);
            }

            var report = new StringBuilder();
            report.AppendLine(ended
                ? string.Create(CultureInfo.InvariantCulture, $"{id} {(_stopped ? "was stopped" : "ended")} after {_ranFor.TotalSeconds:0.0} s. Exit code: {_exitCode}")
                : string.Create(CultureInfo.InvariantCulture, $"{id} is running ({Stopwatch.GetElapsedTime(_started).TotalSeconds:0.0} s)."));
            report.Append(output.Length == 0 ? "No new output." : "New output:\n" + output);
            return report.ToString().TrimEnd();
        }

        public void Dispose() => _process.Dispose();
    }
}
