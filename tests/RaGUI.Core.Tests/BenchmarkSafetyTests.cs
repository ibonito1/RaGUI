using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using RaGUI.Core.Config;
using RaGUI.Core.Hardware;
using RaGUI.Core.Jobs;
using RaGUI.Core.Robocopy;
using RaGUI.Core.Run;
using RaGUI.Core.Tuning;
using Xunit;

namespace RaGUI.Core.Tests;

/// <summary>
/// The write benchmark must never touch a network share, must look like an ordinary copy, must stop at the first
/// refused write, and must say so when it leaves files behind. Everything here runs on local temp folders.
/// </summary>
public class BenchmarkSafetyTests
{
    private static readonly TuneSetting[] Cands =
        { new() { Threads = 0 }, new() { Threads = 4 }, new() { Threads = 8 }, new() { Threads = 16 } };

    private static SizeProfile Medium => SizeProfile.From(Enumerable.Range(0, 3102).Select(_ => 1_350_000L));

    private static (string, long)[] MakeSources(TempTree t, int count, string ext)
    {
        for (int i = 0; i < count; i++) TempTree.WriteBytes(t.Src($@"d{i % 5}\img{i}{ext}"), 48 * 1024 + i * 256, i);
        return Directory.GetFiles(t.Source, "*", SearchOption.AllDirectories).Select(f => (f, new FileInfo(f).Length)).ToArray();
    }

    [Theory]
    [InlineData(DeviceClass.NetworkGigabit)]
    [InlineData(DeviceClass.NetworkFast)]
    [InlineData(DeviceClass.NetworkWifi)]
    [InlineData(DeviceClass.NetworkUnknown)]
    [InlineData(DeviceClass.Unknown)]
    public void Plan_never_offers_a_benchmark_for_network_or_unknown_targets(DeviceClass target)
    {
        var tuner = new AutoTuner(new AppConfig(), new Capabilities(new[] { "/MT" }, "test"));
        var src = new DriveProfile { Class = DeviceClass.NvmeSsd, DeviceId = "nvme" };
        var dst = new DriveProfile { Class = target, DeviceId = "dst" };
        var plan = tuner.QuickPlan(src, dst, Medium);
        Assert.NotNull(plan.BenchmarkSkipReason);
    }

    [Fact]
    public void Plan_still_offers_a_benchmark_between_local_ssds()
    {
        var tuner = new AutoTuner(new AppConfig(), new Capabilities(new[] { "/MT" }, "test"));
        var plan = tuner.QuickPlan(new DriveProfile { Class = DeviceClass.NvmeSsd, DeviceId = "a" },
            new DriveProfile { Class = DeviceClass.SataSsd, DeviceId = "b" }, Medium);
        Assert.Null(plan.BenchmarkSkipReason);
    }

    [Fact]
    public async Task Benchmark_refuses_a_UNC_target_without_touching_it()
    {
        using var t = new TempTree("bench-unc");
        var files = MakeSources(t, 40, ".tif");
        // A host name that can't exist: the call must return before any network access is attempted.
        var r = await Benchmark.RunAsync(files, @"\\ragui-test-host.invalid\share\folder", Cands);
        Assert.Null(r.Winner);
        Assert.NotNull(r.SkipReason);
        Assert.Empty(r.Trials);
    }

    [Theory]
    [InlineData(@"\\server\share\x", true)]
    [InlineData(@"\\?\UNC\server\share\x", true)]
    [InlineData(@"C:\Temp", false)]
    [InlineData(@"\\?\C:\Temp", false)]
    public void Network_paths_are_recognised(string path, bool expected) =>
        Assert.Equal(expected, Benchmark.IsNetworkPath(path));

    [Fact]
    public async Task Benchmark_writes_visible_copies_with_their_real_names_and_cleans_up()
    {
        using var t = new TempTree("bench-names");
        var files = MakeSources(t, 120, ".tif");
        var seen = new ConcurrentBag<string>();
        using var watcher = new FileSystemWatcher(t.Target) { IncludeSubdirectories = true, EnableRaisingEvents = true };
        watcher.Created += (_, e) => seen.Add(e.FullPath);

        var r = await Benchmark.RunAsync(files, t.Target, Cands, new BenchmarkOptions { Budget = TimeSpan.FromSeconds(3) });
        await Task.Delay(300); // let the watcher deliver its last events

        Assert.NotNull(r.Winner);
        Assert.Null(r.LeftoverFolder);
        Assert.Empty(Directory.GetFileSystemEntries(t.Target));
        var root = Assert.Single(seen.Select(p => p.Substring(t.Target.Length + 1).Split('\\')[0]).Distinct());
        Assert.StartsWith("RaGUI speed test", root);
        Assert.Contains("safe to delete", root);
        var created = seen.Where(p => p.Count(ch => ch == '\\') - t.Target.Count(ch => ch == '\\') == 3).ToList(); // root\trial\file
        Assert.NotEmpty(created);
        Assert.All(created, p => Assert.EndsWith(".tif", p));
    }

    [Fact]
    public async Task Benchmark_stops_at_a_refused_write_and_reports_it_as_an_access_problem()
    {
        using var t = new TempTree("bench-denied");
        var files = MakeSources(t, 40, ".tif");
        Directory.CreateDirectory(t.Target);
        var me = WindowsIdentity.GetCurrent().User!;
        var deny = new FileSystemAccessRule(me, FileSystemRights.CreateDirectories | FileSystemRights.CreateFiles,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny);
        var di = new DirectoryInfo(t.Target);
        var acl = di.GetAccessControl();
        acl.AddAccessRule(deny);
        di.SetAccessControl(acl);
        try
        {
            var e = await Assert.ThrowsAsync<BenchmarkException>(() => Benchmark.RunAsync(files, t.Target, Cands));
            Assert.True(e.IsAccessProblem);
            Assert.Null(e.LeftoverFolder);
            Assert.Empty(Directory.GetFileSystemEntries(t.Target));
        }
        finally
        {
            acl = di.GetAccessControl();
            acl.RemoveAccessRule(deny);
            di.SetAccessControl(acl);
        }
    }

    [Fact]
    public void A_folder_that_cannot_be_deleted_is_reported_not_swallowed()
    {
        using var t = new TempTree("bench-leftover");
        var dir = Path.Combine(t.Target, "RaGUI speed test x (safe to delete)");
        TempTree.Write(Path.Combine(dir, "0001 a.tif"), "x");
        using (new FileStream(Path.Combine(dir, "0001 a.tif"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(Benchmark.DeleteFolder(dir));
        Assert.True(Benchmark.DeleteFolder(dir));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void Gigabit_network_copies_use_a_moderate_thread_count()
    {
        var nvme = new DriveProfile { Class = DeviceClass.NvmeSsd, DeviceId = "nvme" };
        var nas = new DriveProfile { Class = DeviceClass.NetworkGigabit, DeviceId = "net" };
        Assert.Equal(8, RuleMatrix.Recommend(nvme, nas, Medium, false).Setting.Threads);
        var tiny = SizeProfile.From(Enumerable.Range(0, 50000).Select(i => (long)(i % 100) * 1000));
        Assert.Equal(16, RuleMatrix.Recommend(nvme, nas, tiny, false).Setting.Threads);
        Assert.All(RuleMatrix.Recommend(nvme, nas, Medium, false).Candidates, c => Assert.True(c.Threads <= 32));
    }

    [Fact]
    public void Robocopy_console_errors_reach_the_result_card_when_the_log_has_none()
    {
        var outcome = new JobOutcome
        {
            Exit = new ExitCode(16),
            ConsoleLines = new[]
            {
                "-------------------------------------------------------------------------------",
                "   ROBOCOPY     ::     Robust File Copy for Windows",
                "ERROR : Invalid Parameter #3 : \"/BOGUS\"",
                "       Simple Usage :: ROBOCOPY source destination /MIR",
            },
        };
        Assert.Equal(new[] { "ERROR : Invalid Parameter #3 : \"/BOGUS\"" }, outcome.RobocopyErrorLines().ToArray());
    }

    [Fact]
    public async Task A_fatal_robocopy_run_keeps_its_error_text()
    {
        using var t = new TempTree("fatal");
        var cmd = new RoboCommand { Source = Path.Combine(t.Root, "does-not-exist"), Target = t.Target };
        cmd.Options.Set("/R", "0");
        cmd.Options.Set("/W", "0");
        using var run = RoboRun.Start(new RunRequest { Command = cmd, LogPath = t.LogPath() });
        var exit = await run.Completion;
        Assert.False(exit.IsSuccess);
        var outcome = new JobOutcome { Exit = exit, Errors = run.Errors, ConsoleLines = run.ConsoleLines };
        Assert.NotEmpty(outcome.RobocopyErrorLines());
    }
}
