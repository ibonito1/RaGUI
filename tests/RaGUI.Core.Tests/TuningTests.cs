using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RaGUI.Core.Config;
using RaGUI.Core.Hardware;
using RaGUI.Core.Preview;
using RaGUI.Core.Robocopy;
using RaGUI.Core.Tuning;
using Xunit;
using Xunit.Abstractions;

namespace RaGUI.Core.Tests;

public class TuningTests
{
    private readonly ITestOutputHelper _out;
    public TuningTests(ITestOutputHelper output) => _out = output;

    private static DriveProfile D(DeviceClass c, params int[] disks) => new() { Class = c, DeviceId = c.ToString(), DiskNumbers = disks, FileSystem = "NTFS" };

    private static SizeProfile Small => SizeProfile.From(Enumerable.Range(0, 50000).Select(i => (long)(i % 100) * 1000));
    private static SizeProfile Large => SizeProfile.From(Enumerable.Range(0, 20).Select(_ => 4L << 30));

    [Fact]
    public void Size_profile_mix()
    {
        Assert.Equal(SizeMix.Small, Small.Mix);
        Assert.Equal(SizeMix.Large, Large.Mix);
        Assert.Equal(1.0, Large.LargeFileByteShare);
    }

    [Fact]
    public void Same_hdd_uses_single_thread()
    {
        var p = RuleMatrix.Recommend(D(DeviceClass.Hdd, 3), D(DeviceClass.Hdd, 3), Small, false);
        Assert.Equal(0, p.Setting.Threads);
        Assert.Contains(p.Candidates, c => c.Threads == 2);
    }

    [Fact]
    public void Nvme_to_nvme_small_files_uses_many_threads()
    {
        var p = RuleMatrix.Recommend(D(DeviceClass.NvmeSsd, 1), D(DeviceClass.NvmeSsd, 2), Small, false);
        Assert.Equal(32, p.Setting.Threads);
        Assert.False(p.Setting.Unbuffered);
    }

    [Fact]
    public void Large_files_get_unbuffered_and_threads_capped_by_file_count()
    {
        var job = SizeProfile.From(new[] { 8L << 30, 8L << 30, 8L << 30 });
        var p = RuleMatrix.Recommend(D(DeviceClass.NvmeSsd, 1), D(DeviceClass.SataSsd, 2), job, false);
        Assert.True(p.Setting.Unbuffered);
        Assert.Equal(3, p.Setting.Threads);
    }

    [Fact]
    public void Wifi_considers_compression_only_when_supported()
    {
        var wifi = new DriveProfile { Class = DeviceClass.NetworkWifi, DeviceId = "net:x:wifi" };
        Assert.Contains(RuleMatrix.Recommend(D(DeviceClass.NvmeSsd, 1), wifi, Small, true).Candidates, c => c.Compress);
        Assert.DoesNotContain(RuleMatrix.Recommend(D(DeviceClass.NvmeSsd, 1), wifi, Small, false).Candidates, c => c.Compress);
    }

    [Fact]
    public void Setting_applies_to_options()
    {
        var o = RoboOptions.SafeDefaults().Set("/IPG", 10);
        new TuneSetting { Threads = 16, Unbuffered = true }.ApplyTo(o);
        Assert.Equal("16", o.Get("/MT"));
        Assert.True(o.IsSet("/J"));
        Assert.False(o.IsSet("/IPG"));
        new TuneSetting { Threads = 0 }.ApplyTo(o);
        Assert.False(o.IsSet("/MT"));
        Assert.False(o.IsSet("/J"));
    }

    [Fact]
    public void Config_round_trips_and_keeps_case_insensitive_options()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ragui-tests", "cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var c = AppConfig.Load(dir);
            Assert.True(c.IsPortable);
            c.Settings.DefaultOptions.Set("/MT", 12).SetList("/XF", new[] { "*.tmp", "a b.txt" });
            c.TuneCache.Add(new TuneCacheEntry { Key = "k", Setting = new TuneSetting { Threads = 16, Unbuffered = true }, BenchMBps = 900 });
            c.AddRecent(@"C:\a", @"D:\b");
            c.Save();

            var d = AppConfig.Load(dir);
            Assert.Equal(12, d.Settings.DefaultOptions.GetInt("/mt"));
            Assert.Equal(new[] { "*.tmp", "a b.txt" }, d.Settings.DefaultOptions.GetList("/XF"));
            Assert.True(d.Settings.DefaultOptions.IsSet("/e"));
            Assert.Equal(new TuneSetting { Threads = 16, Unbuffered = true }, d.TuneCache.Single().Setting);
            Assert.Single(d.Recent);
            var json = File.ReadAllText(d.Path);
            Assert.DoesNotContain("\"Values\"", json); // options are stored once, as "values"
            _out.WriteLine(json);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Safety_blocks_nested_and_same_folders()
    {
        using var t = new TempTree("safety");
        Assert.True(SafetyCheck.CheckPaths(new RoboCommand { Source = t.Source, Target = t.Source + "\\" }).Blocked);
        Assert.True(SafetyCheck.CheckPaths(new RoboCommand { Source = t.Source, Target = Path.Combine(t.Source, "inner") }).Blocked);
        var mirrorUp = new RoboCommand { Source = t.Source, Target = t.Root };
        mirrorUp.Options.Set("/MIR");
        Assert.True(SafetyCheck.CheckPaths(mirrorUp).Blocked);
        Assert.False(SafetyCheck.CheckPaths(new RoboCommand { Source = t.Source, Target = t.Target }).Blocked);
    }

    [Fact]
    public async Task Safety_flags_deletions_swaps_and_fat_limit()
    {
        using var t = new TempTree("safety2");
        var now = DateTime.Now;
        for (int i = 0; i < 6; i++)
        {
            TempTree.Write(t.Src($"f{i}.txt"), "old", now.AddDays(-5));
            TempTree.Write(t.Dst($"f{i}.txt"), "newer", now);
        }
        for (int i = 0; i < 60; i++) TempTree.Write(t.Dst($@"only\x{i}.txt"), "x");
        var cmd = new RoboCommand { Source = t.Source, Target = t.Target };
        cmd.Options.Set("/MIR");
        var preview = await DryRun.RunAsync(cmd, t.LogPath());
        var fat = new DriveProfile { Class = DeviceClass.UsbFlash, FileSystem = "FAT32", FreeBytes = 1L << 40, TotalBytes = 1L << 40 };
        var rep = SafetyCheck.Check(cmd, preview, null, fat, 50);
        foreach (var i in rep.Issues) _out.WriteLine(i.ToString());
        Assert.Equal("DELETE", rep.TypedConfirmation);
        Assert.Contains(rep.Issues, i => i.Severity == Severity.Danger && i.Title.Contains("DELETED"));
        Assert.Contains(rep.Issues, i => i.Severity == Severity.Danger && i.Title.Contains("swap"));
        Assert.Contains(rep.Issues, i => i.FixSwitch == "/FFT");
        Assert.False(rep.Blocked);
    }

    [Fact]
    public async Task Fft_is_suggested_only_with_evidence_of_rounded_timestamps()
    {
        using var t = new TempTree("fft");
        var baseTime = new DateTime(2025, 3, 1, 12, 0, 0, DateTimeKind.Local);
        for (int i = 0; i < 4; i++)
        {
            TempTree.Write(t.Src($"r{i}.txt"), "same content", baseTime.AddMilliseconds(1500));
            TempTree.Write(t.Dst($"r{i}.txt"), "same content", baseTime); // target "rounded" by 1.5 s
        }
        TempTree.Write(t.Src("new.txt"), "fresh", baseTime);
        var cmd = new RoboCommand { Source = t.Source, Target = t.Target };
        var nas = new DriveProfile { Class = DeviceClass.NetworkGigabit, FileSystem = "NTFS", FreeBytes = 1L << 40, TotalBytes = 1L << 40 };

        var preview = await DryRun.RunAsync(cmd, t.LogPath());
        Assert.Equal(4, preview.Changes.Count(c => c.OnlyTimeRounding));
        var rep = SafetyCheck.Check(cmd, preview, null, nas, 50);
        var fft = Assert.Single(rep.Issues, i => i.FixSwitch == "/FFT");
        Assert.StartsWith("4 unchanged files", fft.Title);

        // With /FFT robocopy no longer lists them, and the tip disappears.
        cmd.Options.Set("/FFT");
        var preview2 = await DryRun.RunAsync(cmd, t.LogPath());
        Assert.Equal(1, preview2.FilesToCopy);
        Assert.DoesNotContain(SafetyCheck.Check(cmd, preview2, null, nas, 50).Issues, i => i.FixSwitch is not null);

        // A network target without such files gets no tip at all.
        using var clean = new TempTree("fft2");
        TempTree.Write(clean.Src("a.txt"), "a", baseTime);
        var cmd3 = new RoboCommand { Source = clean.Source, Target = clean.Target };
        var preview3 = await DryRun.RunAsync(cmd3, clean.LogPath());
        Assert.DoesNotContain(SafetyCheck.Check(cmd3, preview3, null, nas, 50).Issues, i => i.FixSwitch is not null);
    }

    [Fact]
    public async Task Benchmark_runs_cleans_up_and_picks_a_winner()
    {
        using var t = new TempTree("bench");
        for (int i = 0; i < 300; i++) TempTree.WriteBytes(t.Src($@"d{i % 7}\f{i}.bin"), 64 * 1024 + i * 512, i);
        var files = Directory.GetFiles(t.Source, "*", SearchOption.AllDirectories).Select(f => (f, new FileInfo(f).Length)).ToList();
        var cands = new[] { new TuneSetting { Threads = 0 }, new TuneSetting { Threads = 4 }, new TuneSetting { Threads = 16 }, new TuneSetting { Threads = 32 } };

        var r = await Benchmark.RunAsync(files, t.Target, cands, new BenchmarkOptions { Budget = TimeSpan.FromSeconds(4) });
        foreach (var trial in r.Trials) _out.WriteLine(trial.ToString());
        Assert.NotNull(r.Winner);
        Assert.True(r.Trials.Count >= 4);
        Assert.All(r.Trials, x => Assert.True(x.Bytes > 0));
        Assert.Empty(Directory.GetFileSystemEntries(t.Target)); // bench folder removed
    }

    [Fact]
    public void Probe_finds_this_machines_drives()
    {
        foreach (var d in DriveProbe.ProbeAllDrives()) _out.WriteLine(d.ToString());
        var sys = DriveProbe.Probe(Environment.SystemDirectory);
        Assert.NotEqual(DeviceClass.Unknown, sys.Class);
        Assert.Equal("NTFS", sys.FileSystem);
        var missing = DriveProbe.Probe(Path.Combine(Path.GetTempPath(), "does", "not", "exist", "yet"));
        Assert.Equal(sys.VolumeRoot.Substring(0, 1), missing.VolumeRoot.Substring(0, 1)); // walks up to an existing parent
    }
}
