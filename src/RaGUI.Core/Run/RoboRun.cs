using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RaGUI.Core.Native;
using RaGUI.Core.Robocopy;

namespace RaGUI.Core.Run;

public enum RunState { Starting, Running, Paused, Finished }

public sealed class RunRequest
{
    public RoboCommand Command { get; init; } = new();
    /// <summary>Dry run: robocopy /L, nothing is copied or deleted.</summary>
    public bool ListOnly { get; init; }
    /// <summary>Where the UTF-16 log goes. Kept afterwards as the user-facing log.</summary>
    public string LogPath { get; init; } = Path.Combine(Path.GetTempPath(), $"ragui-{Guid.NewGuid():N}.log");
    /// <summary>Bytes expected to be copied (from the preview); 0 if unknown.</summary>
    public long ExpectedBytes { get; init; }
    public long ExpectedFiles { get; init; }
}

public sealed class ErrorInfo
{
    public DateTime Time { get; init; }
    public int Code { get; init; }
    public string Path { get; init; } = "";
    public string RobocopyText { get; init; } = "";
    public string Message { get; set; } = "";
}

/// <summary>A consistent view of a run, cheap to take every ~150 ms from the UI.</summary>
public sealed class RunSnapshot
{
    public RunState State { get; init; }
    public TimeSpan Elapsed { get; init; }
    public long BytesDone { get; init; }
    public long BytesExpected { get; init; }
    public long FilesDone { get; init; }
    public long FilesExpected { get; init; }
    public int ErrorCount { get; init; }
    /// <summary>Bytes per second over roughly the last second and a half: what the speed readout and graph show.</summary>
    public double BytesPerSecond { get; init; }
    /// <summary>Bytes per second over the last ~15 s: steadier, used for the time estimate.</summary>
    public double AverageBytesPerSecond { get; init; }
    public TimeSpan? Eta { get; init; }
    public string CurrentFile { get; init; } = "";
    public double Fraction => BytesExpected > 0 ? Math.Min(1.0, (double)BytesDone / BytesExpected)
        : FilesExpected > 0 ? Math.Min(1.0, (double)FilesDone / FilesExpected) : 0;
}

/// <summary>
/// One robocopy process. Progress in bytes comes from the process's own I/O counters, which keep counting with /MT
/// and inside huge files; finished files and errors come from tailing the Unicode log.
/// </summary>
public sealed class RoboRun : IDisposable
{
    private readonly RunRequest _req;
    private readonly Process _process;
    private readonly LogTailer _tailer;
    private readonly Stopwatch _clock = new();
    private readonly object _lock = new();
    private readonly List<ErrorInfo> _errors = new();
    private readonly Queue<(double t, long bytes)> _samples = new();
    private double _avgSpeed;
    private (double t, long bytes)? _last;
    private readonly TaskCompletionSource<ExitCode> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _monitor;
    private RunState _state = RunState.Starting;
    private long _bytes, _bytesFromLog, _files;
    private string _current = "";
    private double _speed;
    private bool _cancelled;
    private ErrorInfo? _lastError;

    /// <summary>Raised on a background thread for every parsed log line.</summary>
    public event Action<LogEntry>? EntryParsed;

    public RunRequest Request => _req;
    public string LogPath => _req.LogPath;
    public IReadOnlyList<string> Arguments { get; }
    public Task<ExitCode> Completion => _done.Task;

    private RoboRun(RunRequest req)
    {
        _req = req;
        _tailer = new LogTailer(req.LogPath);
        Arguments = BuildRunArgs(req);
        Directory.CreateDirectory(Path.GetDirectoryName(req.LogPath)!);
        if (File.Exists(req.LogPath)) File.Delete(req.LogPath);

        var psi = new ProcessStartInfo(CommandBuilder.RobocopyPath, CommandLine.Join(Arguments))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Environment.SystemDirectory,
            // Robocopy writes everything to the log, except errors it hits before the log is open (bad parameters,
            // an unreachable log path): those only go to the console, so keep its last lines for the result card.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = ConsoleEncoding,
            StandardErrorEncoding = ConsoleEncoding,
        };
        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => KeepConsoleLine(e.Data);
        _process.ErrorDataReceived += (_, e) => KeepConsoleLine(e.Data);
        _monitor = new Thread(MonitorLoop) { IsBackground = true, Name = "RaGUI run monitor" };
    }

    /// <summary>The full argument list as run: user options plus RaGUI's engine switches.</summary>
    public static List<string> BuildRunArgs(RunRequest req)
    {
        var args = CommandBuilder.BuildArgs(req.Command);
        if (req.ListOnly) args.Add("/L");
        args.Add("/BYTES");
        args.Add("/FP");
        args.Add("/NP");
        args.Add("/NJH");
        if (!req.ListOnly) args.Add("/NDL");
        args.Add("/UNILOG:" + req.LogPath);
        return args;
    }

    public static RoboRun Start(RunRequest req, Action<LogEntry>? onEntry = null)
    {
        var run = new RoboRun(req);
        if (onEntry is not null) run.EntryParsed += onEntry;
        run.StartInternal();
        return run;
    }

    private void StartInternal()
    {
        if (!_process.Start()) throw new InvalidOperationException("robocopy did not start.");
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        try { JobObject.Shared.Assign(_process.Handle); } catch (Exception) { /* best effort */ }
        _clock.Start();
        lock (_lock) _state = RunState.Running;
        _monitor.Start();
    }

    public RunSnapshot Snapshot()
    {
        lock (_lock)
        {
            var remaining = _req.ExpectedBytes - _bytes;
            double etaSpeed = _avgSpeed > 1 ? _avgSpeed : _speed;
            TimeSpan? eta = etaSpeed > 1 && _req.ExpectedBytes > 0 && remaining > 0 && _state == RunState.Running
                ? TimeSpan.FromSeconds(remaining / etaSpeed)
                : null;
            return new RunSnapshot
            {
                State = _state,
                Elapsed = _clock.Elapsed,
                BytesDone = _bytes,
                BytesExpected = _req.ExpectedBytes,
                FilesDone = _files,
                FilesExpected = _req.ExpectedFiles,
                ErrorCount = _errors.Count,
                BytesPerSecond = _speed,
                AverageBytesPerSecond = _avgSpeed,
                Eta = eta,
                CurrentFile = _current,
            };
        }
    }

    private static readonly System.Text.Encoding ConsoleEncoding = GetConsoleEncoding();
    private static System.Text.Encoding GetConsoleEncoding()
    {
        try { return System.Text.Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
        catch (Exception) { return System.Text.Encoding.Default; }
    }

    private readonly Queue<string> _console = new();

    private void KeepConsoleLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_console)
        {
            _console.Enqueue(line!.TrimEnd());
            if (_console.Count > 40) _console.Dequeue();
        }
    }

    /// <summary>The last lines robocopy wrote to its console (normally none: everything goes to the log).</summary>
    public IReadOnlyList<string> ConsoleLines
    {
        get { lock (_console) return _console.ToList(); }
    }

    public IReadOnlyList<ErrorInfo> Errors
    {
        get { lock (_lock) return _errors.ToList(); }
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (_state != RunState.Running) return;
            if (NativeMethods.NtSuspendProcess(_process.Handle) == 0)
            {
                _state = RunState.Paused;
                _clock.Stop();
                _samples.Clear();
                _speed = 0;
                _avgSpeed = 0;
                _last = null;
            }
        }
    }

    public void Resume()
    {
        lock (_lock)
        {
            if (_state != RunState.Paused) return;
            if (NativeMethods.NtResumeProcess(_process.Handle) == 0)
            {
                _state = RunState.Running;
                _clock.Start();
            }
        }
    }

    public void Cancel()
    {
        lock (_lock)
        {
            if (_state == RunState.Finished) return;
            _cancelled = true;
        }
        try
        {
            if (!_process.HasExited)
            {
                // A suspended process can still be killed.
                _process.Kill();
            }
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    private void MonitorLoop()
    {
        var handle = _process.Handle;
        while (true)
        {
            bool exited = _process.WaitForExit(150);
            Sample(handle);
            try { _tailer.Poll(OnLine, final: exited); }
            catch (IOException) { }
            if (exited) break;
        }

        _process.WaitForExit(); // lets the console readers drain
        var exitCode = _process.ExitCode;
        bool cancelled;
        lock (_lock)
        {
            cancelled = _cancelled;
            _state = RunState.Finished;
            _clock.Stop();
            _speed = 0;
            if (!cancelled && !_req.ListOnly && exitCode < 8 && _req.ExpectedBytes > 0)
                _bytes = Math.Max(_bytes, Math.Min(_req.ExpectedBytes, Math.Max(_bytes, _bytesFromLog)));
            foreach (var e in _errors) if (e.Message.Length == 0) e.Message = Win32Message(e.Code);
        }
        _done.TrySetResult(new ExitCode(exitCode, cancelled));
    }

    private void Sample(IntPtr handle)
    {
        if (_req.ListOnly) return;
        if (!NativeMethods.GetProcessIoCounters(handle, out var io)) return;
        long logBytes = 0;
        try { logBytes = new FileInfo(_req.LogPath).Length; } catch (IOException) { }
        long written = (long)io.WriteTransferCount - logBytes;
        lock (_lock)
        {
            if (_state == RunState.Paused) return;
            long bytes = Math.Max(_bytes, written);                       // never goes backwards
            if (_req.ExpectedBytes > 0) bytes = Math.Min(bytes, _req.ExpectedBytes);
            _bytes = bytes;

            double t = _clock.Elapsed.TotalSeconds;
            _samples.Enqueue((t, bytes));
            while (_samples.Count > 2 && t - _samples.Peek().t > 15.0) _samples.Dequeue();
            // Readout: exponential smoothing with a ~1.2 s time constant. A sliding window would add a sawtooth
            // each time a burst of writes enters and leaves it; this follows the copy just as fast without that.
            if (_speed <= 0)
            {
                // Seed with the first half second of real data instead of easing up from zero.
                var first0 = _samples.Peek();
                if (t - first0.t >= 0.5 && bytes > first0.bytes) _speed = (bytes - first0.bytes) / (t - first0.t);
            }
            else if (_last is { } prev && t - prev.t >= 0.05)
            {
                double dt = t - prev.t;
                double inst = (bytes - prev.bytes) / dt;
                double alpha = 1 - Math.Exp(-dt / 1.2);
                _speed += alpha * (inst - _speed);
            }
            if (_last is null || t - _last.Value.t >= 0.05) _last = (t, bytes);
            // Estimate: the whole ~15 s window, so the remaining time doesn't jump around.
            var first = _samples.Peek();
            if (t - first.t > 1.0) _avgSpeed = (bytes - first.bytes) / (t - first.t);
        }
    }

    private void OnLine(string line)
    {
        var e = LogParser.Parse(line);
        lock (_lock)
        {
            switch (e.Kind)
            {
                case LogEntryKind.File when !e.IsExtra:
                    _files++;
                    if (e.Size > 0) _bytesFromLog += e.Size;
                    _current = e.Path;
                    _lastError = null;
                    break;
                case LogEntryKind.Error:
                    _lastError = new ErrorInfo { Time = DateTime.Now, Code = e.ErrorCode, Path = e.Path, RobocopyText = e.Text };
                    _errors.Add(_lastError);
                    break;
                case LogEntryKind.Other when _lastError is not null && _lastError.Message.Length == 0 && line.Trim().Length > 0:
                    // The line right after an error line is robocopy's description of the error.
                    _lastError.Message = line.Trim();
                    break;
            }
        }
        EntryParsed?.Invoke(e);
    }

    private static string Win32Message(int code)
    {
        try { return new Win32Exception(code).Message; }
        catch (Exception) { return $"Error {code}"; }
    }

    public void Dispose()
    {
        if (!_process.HasExited) Cancel();
        _process.Dispose();
    }
}
