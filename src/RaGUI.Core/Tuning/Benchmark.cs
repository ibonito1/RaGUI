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
}

public sealed class BenchmarkOptions
{
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(25);
    /// <summary>Below this many files with distinct content per trial, a benchmark can't tell thread counts apart.</summary>
    public int MinFilesPerTrial { get; init; } = 12;
}

/// <summary>
/// Short real-data benchmark. Each candidate copies a *different* slice of the actual source files into a hidden
/// temp folder on the target (so cached reads don't flatter later trials), using the same Windows copy engine
/// robocopy uses (CopyFileEx, with no-buffering for /J), with the candidate's thread count. Every file is flushed
/// to disk so write caching can't flatter a trial either. Candidates are narrowed by successive halving.
/// The temp folder is always deleted.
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
        var sw = Stopwatch.StartNew();
        var cands = candidates.Distinct().ToList();
        if (cands.Count <= 1)
            return new BenchmarkResult { Winner = cands.FirstOrDefault(), SkipReason = "Only one sensible setting.", Duration = sw.Elapsed };
        if (sourceFiles.Count < options.MinFilesPerTrial * 2)
            return new BenchmarkResult { SkipReason = "Too few files for threads to make a difference.", Duration = sw.Elapsed };

        // Deterministic shuffle so results are reproducible for the same job.
        var rnd = new Random(sourceFiles.Count * 7919 + (int)(sourceFiles.Sum(f => f.size) % 100003));
        var pool = new Queue<(string path, long size)>(sourceFiles.OrderBy(_ => rnd.Next()));

        var benchRoot = CreateBenchFolder(targetDir);
        var result = new BenchmarkResult();
        var trials = new List<BenchmarkTrial>();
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
            var r = new BenchmarkResult { Winner = best.setting, WinnerMBps = best.mbps, Duration = sw.Elapsed };
            r.Trials.AddRange(trials);
            return r;
        }
        finally
        {
            TryDelete(benchRoot);
        }
    }

    private static BenchmarkTrial RunTrial(TuneSetting s, int round, Queue<(string path, long size)> pool,
        IReadOnlyList<(string path, long size)> all, string dir, TimeSpan cap, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        int threads = Math.Max(1, s.Threads);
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
                var target = Path.Combine(dir, $"{Interlocked.Increment(ref seq)}.bin");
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
                if (deadline.Elapsed >= cap) Interlocked.Exchange(ref stop, 1);
            }
        }

        var workers = Enumerable.Range(0, threads).Select(_ => new Thread(Worker) { IsBackground = true }).ToList();
        workers.ForEach(w => w.Start());
        workers.ForEach(w => w.Join());
        var elapsed = deadline.Elapsed;
        TryDelete(dir);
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
        var dir = Path.Combine(parent, $".RaGUI-bench-{Guid.NewGuid():N}".Substring(0, 24));
        var di = Directory.CreateDirectory(dir);
        try { di.Attributes |= FileAttributes.Hidden; } catch (Exception) { }
        return dir;
    }

    private static void TryDelete(string dir)
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                return;
            }
            catch (Exception) { Thread.Sleep(200); }
        }
    }
}
