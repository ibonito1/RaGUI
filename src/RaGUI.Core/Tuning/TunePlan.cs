using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using RaGUI.Core.Robocopy;

namespace RaGUI.Core.Tuning;

/// <summary>The performance knobs RaGUI tunes. Threads = 0 means robocopy's classic single-threaded mode (no /MT).</summary>
public sealed record TuneSetting
{
    [JsonProperty("threads")] public int Threads { get; init; }
    [JsonProperty("unbuffered")] public bool Unbuffered { get; init; }
    [JsonProperty("compress")] public bool Compress { get; init; }

    public void ApplyTo(RoboOptions o)
    {
        if (Threads > 0) o.Set("/MT", Threads); else o.Remove("/MT");
        o.Flag("/J", Unbuffered);
        o.Flag("/COMPRESS", Compress);
        if (Threads > 0) { o.Remove("/IPG"); o.Remove("/LFSM"); } // incompatible with /MT
    }

    public string Describe()
    {
        var parts = new List<string> { Threads > 0 ? $"{Threads} threads" : "1 thread" };
        if (Unbuffered) parts.Add("unbuffered I/O");
        if (Compress) parts.Add("network compression");
        return string.Join(" · ", parts);
    }

    public override string ToString() => Describe();
}

public enum TuneSource { Rules, Benchmark, Cache }

public sealed class TunePlan
{
    public TuneSetting Setting { get; init; } = new();
    /// <summary>Settings worth trying in a benchmark, best guess first.</summary>
    public IReadOnlyList<TuneSetting> Candidates { get; init; } = Array.Empty<TuneSetting>();
    public TuneSource Source { get; init; }
    public double? MeasuredMBps { get; init; }
    /// <summary>Plain-language reasons, shown in the route card's details.</summary>
    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();
    /// <summary>Why no benchmark ran (null if one could run).</summary>
    public string? BenchmarkSkipReason { get; set; }
    /// <summary>Expected throughput in MB/s, from the benchmark/cache or the slower device's typical speed.</summary>
    public double EstimatedMBps { get; init; }

    public TimeSpan? Estimate(long bytes) =>
        EstimatedMBps > 0 && bytes > 0 ? TimeSpan.FromSeconds(bytes / (EstimatedMBps * 1024 * 1024)) : null;

    public TunePlan With(TuneSetting s, TuneSource src, double? mbps, string reason) => new()
    {
        Setting = s,
        Candidates = Candidates,
        Source = src,
        MeasuredMBps = mbps,
        Reasons = Reasons.Concat(new[] { reason }).ToList(),
        BenchmarkSkipReason = BenchmarkSkipReason,
        EstimatedMBps = mbps ?? EstimatedMBps,
    };
}
