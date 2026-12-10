using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RaGUI.Core.Config;
using RaGUI.Core.Hardware;
using RaGUI.Core.Preview;
using RaGUI.Core.Robocopy;

namespace RaGUI.Core.Tuning;

/// <summary>Rules → (cache | benchmark) → plan. Also feeds real-copy throughput back into the cache.</summary>
public sealed class AutoTuner
{
    private readonly AppConfig _config;
    private readonly Capabilities _caps;

    public AutoTuner(AppConfig config, Capabilities caps)
    {
        _config = config;
        _caps = caps;
    }

    public static string CacheKey(DriveProfile src, DriveProfile dst, SizeProfile job) =>
        $"{src.DeviceId}>{dst.DeviceId}|{job.Mix}".ToLowerInvariant();

    /// <summary>Instant plan: cache hit or rules. Never benchmarks.</summary>
    public TunePlan QuickPlan(DriveProfile src, DriveProfile dst, SizeProfile job)
    {
        var rules = RuleMatrix.Recommend(src, dst, job, _caps.Supports("/COMPRESS"));
        string? skip = null;
        if (dst.IsNetwork || dst.Class == DeviceClass.Unknown)
            skip = "No benchmark on network targets: test writes there can look like an attack to the server's protection. "
                 + "RaGUI uses the rules and learns from real copies instead.";
        else if (!_config.Settings.Benchmark) skip = "Benchmarking is turned off in settings.";
        else if (job.TotalBytes < _config.Settings.BenchmarkMinBytes && job.FileCount < _config.Settings.BenchmarkMinFiles)
            skip = "Job is small: a benchmark would take longer than it saves.";
        else if (job.FileCount < 24) skip = "Few files: thread count makes no difference.";
        rules.BenchmarkSkipReason = skip; // a remembered result can still be measured again

        var hit = Lookup(src, dst, job);
        if (hit is not null && hit.BenchMBps > 0)
        {
            var mbps = hit.RunMBps.Count > 0 ? hit.RunMBps.Skip(Math.Max(0, hit.RunMBps.Count - 3)).Average() : hit.BenchMBps;
            return rules.With(hit.Setting, TuneSource.Cache, mbps,
                $"Remembered from a benchmark on {hit.Measured:d} for this pair of drives ({hit.BenchMBps:0} MB/s).");
        }

        return new TunePlan
        {
            Setting = rules.Setting,
            Candidates = rules.Candidates,
            Source = TuneSource.Rules,
            Reasons = rules.Reasons,
            EstimatedMBps = rules.EstimatedMBps,
            BenchmarkSkipReason = skip,
        };
    }

    public TuneCacheEntry? Lookup(DriveProfile src, DriveProfile dst, SizeProfile job) =>
        _config.TuneCache.FirstOrDefault(e => e.Key == CacheKey(src, dst, job));

    /// <summary>Runs the benchmark for a plan that allows it and stores the winner.</summary>
    public async Task<(TunePlan plan, BenchmarkResult result)> BenchmarkAsync(
        TunePlan plan, DriveProfile src, DriveProfile dst, SizeProfile job, PreviewResult preview,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        // Defence in depth: never write test files to a network share, whatever the plan says.
        if (dst.IsNetwork || dst.Class == DeviceClass.Unknown)
            return (plan, new BenchmarkResult { SkipReason = "No benchmark on network targets." });
        var files = preview.Copies.Select(c => (c.SourcePath, c.Size)).ToList();
        var result = await Benchmark.RunAsync(files, preview.Command.Target, plan.Candidates,
            new BenchmarkOptions { Budget = TimeSpan.FromSeconds(_config.Settings.BenchmarkSeconds) }, progress, ct).ConfigureAwait(false);

        if (result.Winner is null) return (plan, result);

        var key = CacheKey(src, dst, job);
        _config.TuneCache.RemoveAll(e => e.Key == key);
        _config.TuneCache.Add(new TuneCacheEntry
        {
            Key = key,
            Setting = result.Winner,
            BenchMBps = result.WinnerMBps,
            Measured = DateTime.Now,
            SourceLabel = src.Summary,
            TargetLabel = dst.Summary,
        });
        _config.TrySave();
        var reason = $"Benchmark picked {result.Winner.Describe()} ({result.WinnerMBps:0} MB/s, {result.Trials.Count} trials in {result.Duration.TotalSeconds:0} s).";
        return (plan.With(result.Winner, TuneSource.Benchmark, result.WinnerMBps, reason), result);
    }

    /// <summary>After a real copy: remember how fast it actually was.</summary>
    public void RecordRun(DriveProfile src, DriveProfile dst, SizeProfile job, TuneSetting setting, double mbps)
    {
        if (mbps <= 0) return;
        var key = CacheKey(src, dst, job);
        var e = _config.TuneCache.FirstOrDefault(x => x.Key == key);
        if (e is null)
        {
            e = new TuneCacheEntry { Key = key, Setting = setting, Measured = DateTime.Now, SourceLabel = src.Summary, TargetLabel = dst.Summary };
            _config.TuneCache.Add(e);
        }
        if (e.Setting != setting) return; // user overrode the setting: don't mix numbers
        e.RunMBps.Add(Math.Round(mbps, 1));
        if (e.RunMBps.Count > 10) e.RunMBps.RemoveAt(0);
        _config.TrySave();
    }

    public void Forget(string key)
    {
        _config.TuneCache.RemoveAll(e => e.Key == key);
        _config.TrySave();
    }
}
