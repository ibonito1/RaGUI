using System.IO;
using System.Linq;
using RaGUI.Core.Jobs;
using RaGUI.Core.Robocopy;
using Xunit;

namespace RaGUI.Core.Tests;

public class JobPlannerTests
{
    [Fact]
    public void Folders_go_into_target_and_files_are_grouped()
    {
        using var t = new TempTree("plan");
        Directory.CreateDirectory(t.Src("Photos"));
        TempTree.Write(t.Src("a.txt"), "a");
        TempTree.Write(t.Src("b.txt"), "b");
        TempTree.Write(t.Src(@"sub\c.txt"), "c");

        var jobs = JobPlanner.Plan(new[] { t.Src("Photos"), t.Src("a.txt"), t.Src("b.txt"), t.Src(@"sub\c.txt") }, t.Target, Operation.Copy, RoboOptions.SafeDefaults());
        Assert.Equal(3, jobs.Count);
        var folder = jobs[0].Command;
        Assert.Equal(Path.Combine(t.Target, "Photos"), folder.Target);
        Assert.True(folder.Options.IsSet("/E"));

        var files = jobs.Single(j => j.Command.Files.Count == 2).Command;
        Assert.Equal(new[] { "a.txt", "b.txt" }, files.Files);
        Assert.False(files.Options.IsSet("/E"));
        Assert.Equal(RoboCommand.NormalizeDir(t.Target), files.Target);
    }

    [Fact]
    public void Operations_set_the_right_switches()
    {
        using var t = new TempTree("ops");
        Directory.CreateDirectory(t.Src("X"));
        var mirror = JobPlanner.Plan(new[] { t.Src("X") }, t.Target, Operation.Mirror, RoboOptions.SafeDefaults()).Single();
        Assert.True(mirror.Command.Options.IsMirror);

        var move = JobPlanner.Plan(new[] { t.Src("X") }, t.Target, Operation.Move, RoboOptions.SafeDefaults()).Single();
        Assert.True(move.Command.Options.IsSet("/MOVE"));
        Assert.True(move.CanRename); // same volume, target\X doesn't exist yet

        JobPlanner.Rename(move);
        Assert.True(Directory.Exists(Path.Combine(t.Target, "X")));
        Assert.False(Directory.Exists(t.Src("X")));
    }
}
