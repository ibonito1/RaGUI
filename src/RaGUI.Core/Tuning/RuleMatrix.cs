using System;
using System.Collections.Generic;
using System.Linq;
using RaGUI.Core.Hardware;

namespace RaGUI.Core.Tuning;

/// <summary>
/// Deterministic first guess: source device × target device × size profile → robocopy settings plus a short list of
/// alternatives for the benchmark to try.
/// </summary>
public static class RuleMatrix
{
    public static TunePlan Recommend(DriveProfile src, DriveProfile dst, SizeProfile job, bool compressSupported)
    {
        var reasons = new List<string>();
        bool spinning = src.Class.IsSpinning() || dst.Class.IsSpinning();
        bool sameDisk = src.SharesDiskWith(dst);
        bool network = src.IsNetwork || dst.IsNetwork;
        bool wifiOrSlow = src.Class is DeviceClass.NetworkWifi or DeviceClass.NetworkSlow
                          || dst.Class is DeviceClass.NetworkWifi or DeviceClass.NetworkSlow;
        bool slowFlash = src.Class.IsFlashSlow() || dst.Class.IsFlashSlow();
        bool fastLocal = !network && !spinning && !slowFlash && src.Class != DeviceClass.Unknown && dst.Class != DeviceClass.Unknown;

        int threads;
        int[] threadOptions;
        if (sameDisk && spinning)
        {
            threads = 0;
            threadOptions = new[] { 0, 2 };
            reasons.Add("Source and target are on the same hard drive: one thread avoids the read/write head jumping back and forth.");
        }
        else if (spinning)
        {
            threads = job.Mix == SizeMix.Large ? 2 : 4;
            threadOptions = new[] { 0, 2, 4, 8 };
            reasons.Add("A hard drive is involved: a few threads hide per-file overhead without making the disk seek too much.");
        }
        else if (slowFlash)
        {
            threads = 2;
            threadOptions = new[] { 0, 2, 4 };
            reasons.Add("USB sticks and SD cards slow down with many parallel writes: few threads.");
        }
        else if (network)
        {
            // Measured on a gigabit NAS with 1 MB files: 1 thread 18 MB/s, 16 threads 52, 64 threads 56. The server
            // creates files one at a time, so beyond ~8-16 threads only the load on the server grows.
            bool fastNet = src.Class == DeviceClass.NetworkFast || dst.Class == DeviceClass.NetworkFast;
            threads = wifiOrSlow ? 8 : job.Mix == SizeMix.Small ? 16 : fastNet ? 16 : 8;
            threadOptions = wifiOrSlow ? new[] { 4, 8, 16 } : new[] { 8, 16, 32 };
            reasons.Add("Network copy: several threads hide the round-trip delay of each file without overloading the server.");
        }
        else if (fastLocal)
        {
            threads = job.Mix == SizeMix.Small ? 32 : 16;
            threadOptions = new[] { 8, 16, 32, 64 };
            reasons.Add("SSD/NVMe on both sides: lots of parallel I/O keeps them busy.");
        }
        else
        {
            threads = 8;
            threadOptions = new[] { 4, 8, 16 };
            reasons.Add("Drive type not clearly known: robocopy's default of 8 threads.");
        }

        // More threads than files is pointless.
        if (job.FileCount > 0 && threads > job.FileCount) threads = (int)Math.Max(job.FileCount, threads == 0 ? 0 : 1);
        if (threads == 1) threads = 0;

        bool unbuffered = job.LargeFileByteShare >= 0.5 && job.TotalBytes >= 1L << 30;
        if (unbuffered) reasons.Add("Mostly large files: unbuffered I/O (/J) avoids filling the Windows cache.");
        bool testUnbuffered = job.LargeFileByteShare is > 0.15 and < 0.85;

        bool tryCompress = compressSupported && network && wifiOrSlow;

        var baseline = new TuneSetting { Threads = threads, Unbuffered = unbuffered };
        var candidates = new List<TuneSetting> { baseline };
        foreach (var t in threadOptions.Where(t => job.FileCount == 0 || t <= Math.Max(1, job.FileCount)))
        {
            candidates.Add(baseline with { Threads = t });
            if (testUnbuffered) candidates.Add(baseline with { Threads = t, Unbuffered = !unbuffered });
        }
        if (tryCompress) candidates.Add(baseline with { Compress = true });

        double est = Math.Min(src.Class.TypicalMBps(), dst.Class.TypicalMBps());
        if (sameDisk) est /= 2;

        return new TunePlan
        {
            Setting = baseline,
            Candidates = candidates.Distinct().ToList(),
            Source = TuneSource.Rules,
            Reasons = reasons,
            EstimatedMBps = est,
        };
    }
}
