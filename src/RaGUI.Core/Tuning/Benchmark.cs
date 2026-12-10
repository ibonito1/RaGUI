using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RaGUI.Core.Tuning;

public sealed class BenchmarkTrial
{
    public TuneSetting Setting { get; init; } = new();
    public int Round { get; init; }
    public long Bytes { get; init; }
    public int Files { get; init; }
    public TimeSpan Elapsed { get; init; }
    public double MBps => Elapsed.TotalSeconds > 0 ? Bytes / 1048576.0 / Elapsed.TotalSeconds : 0;
    public override string ToString() => $"R{Round} {Setting.Describe()}: {MBps:0} MB/s ({Files} files, {Bytes / 1048576.0:0} MB)";
}

public sealed class BenchmarkResult
{
    public TuneSetting? Winner { get; init; }
    public double WinnerMBps { get; init; }
    public List<BenchmarkTrial> Trials { get; } = new();
    public string? SkipReason { get; init; }
    public TimeSpan Duration { get; init; }
    /// <summary>Set when the test folder could not be removed: it still holds copies of the user's files.</summary>
    public string? LeftoverFolder { get; init; }
}

/// <summary>
/// The benchmark had to stop. <see cref="IsAccessProblem"/> means the target refused a write (access denied,
/// logon or network failure, disk full): the real copy would hit the same wall, so callers should not start it.
/// </summary>
public sealed class BenchmarkException : Exception
{
    public BenchmarkException(string message, bool isAccessProblem, string? leftoverFolder, Exception? inner = null)
        : base(message, inner)
    {
        IsAccessProblem = isAccessProblem;
        LeftoverFolder = leftoverFolder;
    }

    public bool IsAccessProblem { get; }
    /// <summary>The test folder if it could not be removed (it holds copies of the user's files).</summary>
    public string? LeftoverFolder { get; }
}

public sealed class BenchmarkOptions
{
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(25);
    /// <summary>Below this many files with distinct content per trial, a benchmark can't tell thread counts apart.</summary>
    public int MinFilesPerTrial { get; init; } = 12;
}

/// <summary>
/// Short real-data benchmark for LOCAL targets. Each candidate copies a *different* slice of the actual source files
/// into a visible, plainly named test folder on the target (so cached reads don't flatter later trials), using the
/// same Windows copy engine robocopy uses (CopyFileEx, with no-buffering for /J), with the candidate's thread count.
/// Every file is flushed to disk so write caching can't flatter a trial either. Candidates are narrowed by
/// successive halving.
///
/// It must never run against a network share: bursts of new files that are deleted again moments later are what
/// file servers' and endpoint ransomware protection look for, and those can cut the user off the shares.
/// <see cref="AutoTuner"/> refuses network targets, and so does this class as a last line of defence.
///
/// Copies keep their file names and extensions. The first write the target refuses stops the benchmark with a
/// <see cref="BenchmarkException"/>. If the test folder cannot be removed, its path is reported, never swallowed.
/// </summary>
public static class Benchmark
{
    public static async Task<BenchmarkResult> RunAsync(
        IReadOnlyList<(string path, long size)> sourceFiles,
        string targetDir,
        IReadOnlyList<TuneSetting> candidates,
        BenchmarkOptions? options = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        options ??= new BenchmarkOptions();
        if (IsNetworkPath(targetDir))
            return new BenchmarkResult { SkipReason = "The target is a network share: no test writes there." };
        var sw = Stopwatch.StartNew();
        var cands = candidates.Distinct().ToList();
        if (cands.Count <= 1)
            return new BenchmarkResult { Winner = cands.FirstOrDefault(), SkipReason = "Only one sensible setting.", Duration = sw.Elapsed };
        if (sourceFiles.Count < options.MinFilesPerTrial * 2)
            return new BenchmarkResult { SkipReason = "Too few files for threads to make a difference.", Duration = sw.Elapsed };

        // Deterministic shuffle so results are reproducible for the same job.
        var rnd = new Random(sourceFiles.Count * 7919 + (int)(sourceFiles.Sum(f => f.size) % 100003));
        var pool = new Queue<(string path, long size)>(sourceFiles.OrderBy(_ => rnd.Next()));

        string benchRoot;
        try { benchRoot = CreateBenchFolder(targetDir); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            throw new BenchmarkException($"Couldn't create a test folder next to {targetDir}: {e.Message}", IsAccessError(e), null, e);
        }
        var trials = new List<BenchmarkTrial>();
        BenchmarkResult? done = null;
        Exception? failure = null;
        try
        {
            int rounds = (int)Math.Ceiling(Math.Log(cands.Count, 2));
            var alive = cands;
            for (int round = 1; alive.Count > 1 && !ct.IsCancellationRequested; round++)
            {
                double remaining = options.Budget.TotalSeconds - sw.Elapsed.TotalSeconds;
                int roundsLeft = Math.Max(1, rounds - round + 1);
                var perTrial = TimeSpan.FromSeconds(Math.Max(1.0, remaining / roundsLeft / alive.Count));
                var roundTrials = new List<BenchmarkTrial>();
                foreach (var c in alive)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report($"Testing {c.Describe()}…");
                    var trial = await Task.Run(() => RunTrial(c, round, pool, sourceFiles, Path.Combine(benchRoot, $"r{round}-{roundTrials.Count}"), perTrial, ct), ct)
                        .ConfigureAwait(false);
                    roundTrials.Add(trial);
                    trials.Add(trial);
                }
                alive = roundTrials.OrderByDescending(t => t.MBps).Take(Math.Max(1, alive.Count / 2)).Select(t => t.Setting).ToList();
                if (sw.Elapsed > options.Budget) break;
            }
            // Winner: best average across all its trials, preferring later (longer) rounds.
            var best = trials
                .GroupBy(t => t.Setting)
                .Select(g => (setting: g.Key, round: g.Max(t => t.Round), mbps: g.Where(t => t.Round == g.Max(x => x.Round)).Average(t => t.MBps)))
                .OrderByDescending(x => x.round).ThenByDescending(x => x.mbps)
                .First();
            done = new BenchmarkResult { Winner = best.setting, WinnerMBps = best.mbps, Duration = sw.Elapsed, LeftoverFolder = Cleanup(benchRoot) };
            done.Trials.AddRange(trials);
            return done;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            failure = e;
            var leftover = Cleanup(benchRoot);
            if (e is BenchmarkException be) throw new BenchmarkException(be.Message, be.IsAccessProblem, leftover, be.InnerException);
            throw new BenchmarkException(e.Message, IsAccessError(e), leftover, e);
        }
        finally
        {
            // Cancelled: still clean up (the success and failure paths did already).
            if (done is null && failure is null) Cleanup(benchRoot);
        }
    }

    /// <summary>Deletes the test folder; returns its path if that failed, so the caller can tell the user.</summary>
    private static string? Cleanup(string dir) => DeleteFolder(dir) ? null : dir;

    private static BenchmarkTrial RunTrial(TuneSetting s, int round, Queue<(string path, long size)> pool,
        IReadOnlyList<(string path, long size)> all, string dir, TimeSpan cap, CancellationToken ct)
    {
        try { Directory.CreateDirectory(dir); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            throw new BenchmarkException($"The target refused a new folder ({dir}): {e.Message}", IsAccessError(e), null, e);
        }
        int threads = Math.Max(1, s.Threads);
        int fatalCode = 0;
        string fatalPath = "";
        long bytes = 0;
        int files = 0, seq = 0;
        var deadline = Stopwatch.StartNew();
        var stop = 0;
        var queueLock = new object();

        (string path, long size)? Next()
        {
            lock (queueLock)
            {
                if (pool.Count == 0)
                    foreach (var f in all) pool.Enqueue(f); // ran out of fresh files: reuse (rare, only small jobs)
                return pool.Dequeue();
            }
        }

        void Worker()
        {
            while (Volatile.Read(ref stop) == 0 && !ct.IsCancellationRequested)
            {
                var f = Next();
                if (f is null) break;
                // Keep the real name and extension (a number in front keeps names unique when files repeat).
                var target = Path.Combine(dir, $"{Interlocked.Increment(ref seq):D4} {Path.GetFileName(f.Value.path)}");
                long copiedThisFile = 0;
                bool ok = CopyOne(f.Value.path, target, s.Unbuffered, s.Compress, done =>
                {
                    Interlocked.Add(ref bytes, done - copiedThisFile);
                    copiedThisFile = done;
                    return deadline.Elapsed < cap && Volatile.Read(ref stop) == 0 && !ct.IsCancellationRequested;
                });
                if (ok)
                {
                    Flush(target);
                    Interlocked.Increment(ref files);
                }
                else
                {
                    int err = Marshal.GetLastWin32Error();
                    if (IsFatalTargetError(err) && Interlocked.CompareExchange(ref fatalCode, err, 0) == 0)
                    {
                        fatalPath = target;
                        Interlocked.Exchange(ref stop, 1); // stop at the first refusal: no retry storm against the target
                    }
                }
                if (deadline.Elapsed >= cap) Interlocked.Exchange(ref stop, 1);
            }
        }

        var workers = Enumerable.Range(0, threads).Select(_ => new Thread(Worker) { IsBackground = true }).ToList();
        workers.ForEach(w => w.Start());
        workers.ForEach(w => w.Join());
        var elapsed = deadline.Elapsed;
        if (fatalCode != 0)
            throw new BenchmarkException($"The target refused a write ({fatalPath}): {new Win32Exception(fatalCode).Message}", true, null);
        DeleteFolder(dir);
        return new BenchmarkTrial { Setting = s, Round = round, Bytes = Interlocked.Read(ref bytes), Files = files, Elapsed = elapsed };
    }

    // ---------- Native copy ----------
    private const uint COPY_FILE_NO_BUFFERING = 0x00001000;
    private const uint COPY_FILE_REQUEST_COMPRESSED_TRAFFIC = 0x10000000;
    private const uint PROGRESS_CONTINUE = 0, PROGRESS_CANCEL = 1;

    private delegate uint CopyProgressRoutine(long total, long transferred, long streamSize, long streamTransferred,
        uint streamNumber, uint reason, IntPtr src, IntPtr dst, IntPtr data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CopyFileEx(string existing, string newFile, CopyProgressRoutine? progress, IntPtr data, ref int cancel, uint flags);

    private static bool CopyOne(string src, string dst, bool unbuffered, bool compress, Func<long, bool> onProgress)
    {
        int cancel = 0;
        CopyProgressRoutine cb = (total, transferred, _, _, _, _, _, _, _) => onProgress(transferred) ? PROGRESS_CONTINUE : PROGRESS_CANCEL;
        uint flags = (unbuffered ? COPY_FILE_NO_BUFFERING : 0) | (compress ? COPY_FILE_REQUEST_COMPRESSED_TRAFFIC : 0);
        bool ok = CopyFileEx(LongPath(src), LongPath(dst), cb, IntPtr.Zero, ref cancel, flags);
        GC.KeepAlive(cb);
        return ok;
    }

    private static void Flush(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 4096, FileOptions.None);
            fs.Flush(true);
        }
        catch (Exception) { }
    }

    private static string LongPath(string p) =>
        p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p :
        p.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + p.Substring(2) :
        @"\\?\" + p;

    private static string CreateBenchFolder(string targetDir)
    {
        var parent = targetDir;
        while (!Directory.Exists(parent))
        {
            var up = Path.GetDirectoryName(parent);
            if (string.IsNullOrEmpty(up) || up == parent) throw new DirectoryNotFoundException(targetDir);
            parent = up!;
        }
        // Visible and self-explanatory, so anyone who finds it knows what it is.
        var dir = Path.Combine(parent, $"RaGUI speed test {Guid.NewGuid().ToString("N").Substring(0, 8)} (safe to delete)");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Deletes a folder tree, retrying briefly. False if it (or part of it) is still there.</summary>
    internal static bool DeleteFolder(string dir)
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
        return !Directory.Exists(dir);
    }

    internal static bool IsNetworkPath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path.Substring(4);
        else if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return !string.IsNullOrEmpty(root) && new DriveInfo(root!).DriveType == DriveType.Network;
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or System.Security.SecurityException) { return false; }
    }

    // Errors that say "the target won't take this": access, logon, network, space. Not, e.g., a locked source file.
    private static bool IsFatalTargetError(int code) => code is
        5      // access denied
        or 19  // write protected
        or 53 or 59 or 64 or 67 // network path not found / unexpected network error / name deleted / name not found
        or 65  // network access denied
        or 86 or 1326 or 1244 or 1219 // bad password / logon failure / not authenticated / conflicting credentials
        or 112 or 39; // disk full

    private static bool IsAccessError(Exception e) =>
        e is UnauthorizedAccessException
        || (e is IOException && IsFatalTargetError(Marshal.GetHRForException(e) & 0xFFFF))
        || e is BenchmarkException { IsAccessProblem: true };
}
