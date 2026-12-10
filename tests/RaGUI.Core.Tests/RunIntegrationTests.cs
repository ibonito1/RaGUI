using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RaGUI.Core.Preview;
using RaGUI.Core.Robocopy;
using RaGUI.Core.Run;
using Xunit;

namespace RaGUI.Core.Tests;

/// <summary>Runs the real robocopy.exe on temp folders.</summary>
public class RunIntegrationTests
{
    [Fact]
    public async Task Dry_run_classifies_every_case()
    {
        using var t = new TempTree("classify");
        var now = DateTime.Now;
        TempTree.Write(t.Src("new.txt"), "new");
        TempTree.Write(t.Src(@"sub\updated.txt"), "v2 longer", now);
        TempTree.Write(t.Dst(@"sub\updated.txt"), "v1", now.AddDays(-3));
        TempTree.Write(t.Src(@"sub\older.txt"), "old content", now.AddDays(-10));
        TempTree.Write(t.Dst(@"sub\older.txt"), "newer in target", now);
        // What a cancelled copy leaves: an empty target file stamped with the time of the cancel.
        TempTree.Write(t.Src(@"sub\half.bin"), new string('h', 4000), now.AddDays(-10));
        TempTree.Write(t.Dst(@"sub\half.bin"), "", now);
        TempTree.Write(t.Src("same.txt"), "same", now.AddDays(-1));
        TempTree.Write(t.Dst("same.txt"), "same", now.AddDays(-1));
        TempTree.Write(t.Src(@"sub\deep\Ümlaut ñ 日本.txt"), "unicode");
        TempTree.Write(t.Src(@"newdir\in-new-dir.bin"), new string('x', 5000));
        TempTree.Write(t.Dst("extra.txt"), "extra");
        TempTree.Write(t.Dst(@"extradir\inner\gone.txt"), "gone");

        var cmd = new RoboCommand { Source = t.Source, Target = t.Target };
        cmd.Options.Set("/MIR");
        var p = await DryRun.RunAsync(cmd, t.LogPath("dry"));

        Assert.True(p.ExitCode.IsSuccess, p.ExitCode.ToString());
        string Rel(ChangeKind k) => string.Join(",", p.Changes.Where(c => c.Kind == k).Select(c => c.RelativePath).OrderBy(s => s));
        Assert.Equal(@"new.txt,newdir\in-new-dir.bin,sub\deep\Ümlaut ñ 日本.txt", Rel(ChangeKind.New));
        Assert.Equal(@"sub\half.bin,sub\updated.txt", Rel(ChangeKind.Update));
        Assert.Equal(@"sub\older.txt", Rel(ChangeKind.OverwriteNewer));
        Assert.Equal(@"extra.txt,extradir\inner\gone.txt", Rel(ChangeKind.Delete));
        Assert.Equal(@"extradir,extradir\inner", Rel(ChangeKind.DeleteFolder));
        Assert.Equal(@"newdir,sub\deep", Rel(ChangeKind.NewFolder));
        long expectedBytes = new[] { "new.txt", @"sub\updated.txt", @"sub\half.bin", @"sub\older.txt", @"sub\deep\Ümlaut ñ 日本.txt", @"newdir\in-new-dir.bin" }
            .Sum(r => new FileInfo(t.Src(r)).Length);
        Assert.Equal(expectedBytes, p.BytesToCopy);
        Assert.Equal(0, p.Changes.Count(c => c.RelativePath == "same.txt"));
        Assert.Equal(2, p.FilesToDelete);

        Assert.True(p.Changes.Single(c => c.RelativePath == @"sub\half.bin").Unfinished);

        // A full-size file stamped while a cancelled copy ran is a leftover too, but only RaGUI's record shows it.
        var older = p.Changes.Single(c => c.RelativePath == @"sub\older.txt");
        p.MarkUnfinished((path, time) => false);
        Assert.Equal(ChangeKind.OverwriteNewer, older.Kind);
        var cfg = new RaGUI.Core.Config.AppConfig();
        cfg.Interrupted.Add(new RaGUI.Core.Config.InterruptedRun { Target = t.Target, StartedUtc = DateTime.UtcNow.AddMinutes(-1), EndedUtc = DateTime.UtcNow });
        p.MarkUnfinished(cfg.WrittenByInterruptedRun);
        Assert.Equal(ChangeKind.Update, older.Kind);
        Assert.True(older.Unfinished);

        // Without /MIR the extras are kept, not deleted.
        cmd.Options.Set("/E");
        var p2 = await DryRun.RunAsync(cmd, t.LogPath("dry2"));
        Assert.Equal(0, p2.FilesToDelete);
        Assert.True(File.Exists(t.Dst("extra.txt")));
    }

    [Fact]
    public async Task Progress_is_monotonic_and_reaches_exactly_100_percent_with_MT()
    {
        using var t = new TempTree("progress");
        TempTree.WriteBytes(t.Src("big.bin"), 400L << 20);
        for (int i = 0; i < 400; i++) TempTree.WriteBytes(t.Src($@"small\f{i}.dat"), 1000 + i * 37, i);

        var cmd = new RoboCommand { Source = t.Source, Target = t.Target };
        cmd.Options.Set("/MT", 32).Set("/J");
        var preview = await DryRun.RunAsync(cmd, t.LogPath("dry"));
        long expected = new DirectoryInfo(t.Source).GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        Assert.Equal(expected, preview.BytesToCopy);
        Assert.Equal(401, preview.FilesToCopy);

        using var run = RoboRun.Start(new RunRequest
        {
            Command = cmd, LogPath = t.LogPath(), ExpectedBytes = preview.BytesToCopy, ExpectedFiles = preview.FilesToCopy,
        });
        var fractions = new List<double>();
        while (!run.Completion.IsCompleted)
        {
            fractions.Add(run.Snapshot().Fraction);
            await Task.Delay(20);
        }
        var exit = await run.Completion;
        var final = run.Snapshot();

        Assert.Equal(1, exit.Raw);
        Assert.Equal(1.0, final.Fraction, 6);
        Assert.Equal(expected, final.BytesDone);
        Assert.Equal(401, final.FilesDone);
        for (int i = 1; i < fractions.Count; i++) Assert.True(fractions[i] >= fractions[i - 1], "progress went backwards");
        Assert.Equal(expected, new DirectoryInfo(t.Target).GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length));
    }

    [Fact]
    public async Task Pause_freezes_progress_and_resume_finishes()
    {
        using var t = new TempTree("pause");
        TempTree.WriteBytes(t.Src("big.bin"), 1L << 30);
        var cmd = new RoboCommand { Source = t.Source, Target = t.Target };
        cmd.Options.Set("/J"); // unbuffered so it can't finish instantly from cache

        using var run = RoboRun.Start(new RunRequest { Command = cmd, LogPath = t.LogPath(), ExpectedBytes = 1L << 30, ExpectedFiles = 1 });
        await WaitFor(() => run.Snapshot().BytesDone > 0 || run.Completion.IsCompleted, 10000);
        if (run.Completion.IsCompleted) return; // machine too fast to observe; nothing to assert

        run.Pause();
        await Task.Delay(300);
        var a = run.Snapshot();
        await Task.Delay(700);
        var b = run.Snapshot();
        Assert.Equal(RunState.Paused, b.State);
        Assert.Equal(a.BytesDone, b.BytesDone);

        run.Resume();
        var exit = await run.Completion;
        Assert.True(exit.IsSuccess);
        Assert.Equal(1.0, run.Snapshot().Fraction, 6);
    }

    [Fact]
    public async Task Cancel_kills_robocopy()
    {
        using var t = new TempTree("cancel");
        TempTree.WriteBytes(t.Src("big.bin"), 1L << 30);
        var cmd = new RoboCommand { Source = t.Source, Target = t.Target };
        cmd.Options.Set("/J");
        using var run = RoboRun.Start(new RunRequest { Command = cmd, LogPath = t.LogPath(), ExpectedBytes = 1L << 30 });
        run.Pause();
        run.Cancel();
        var exit = await run.Completion;
        Assert.True(exit.Cancelled);
        Assert.Equal(Outcome.Cancelled, exit.Outcome);
    }

    [Fact]
    public async Task Locked_file_is_reported_as_error_with_message()
    {
        using var t = new TempTree("locked");
        TempTree.Write(t.Src("ok.txt"), "ok");
        TempTree.Write(t.Src("locked.txt"), "locked");
        var cmd = new RoboCommand { Source = t.Source, Target = t.Target };
        cmd.Options.Set("/R", 0).Set("/W", 0);
        using var fs = new FileStream(t.Src("locked.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        using var run = RoboRun.Start(new RunRequest { Command = cmd, LogPath = t.LogPath() });
        var exit = await run.Completion;
        Assert.Equal(Outcome.PartialFailure, exit.Outcome);
        var err = Assert.Single(run.Errors);
        Assert.Equal(32, err.Code);
        Assert.EndsWith("locked.txt", err.Path);
        Assert.NotEmpty(err.Message);
    }

    private static async Task WaitFor(Func<bool> cond, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < ms) await Task.Delay(10);
    }
}
