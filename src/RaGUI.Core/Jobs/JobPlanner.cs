using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RaGUI.Core.Robocopy;

namespace RaGUI.Core.Jobs;

public enum Operation { Copy, Move, Mirror }

public sealed class Job
{
    public RoboCommand Command { get; init; } = new();
    /// <summary>A same-volume move that can be done as an instant rename instead of copying.</summary>
    public bool CanRename { get; init; }
    /// <summary>Human label, e.g. "Photos → E:\Backup\Photos".</summary>
    public string Label { get; init; } = "";
}

/// <summary>
/// Turns what the user dropped (files and/or folders) plus a target folder into robocopy jobs:
/// each folder becomes target\FolderName; loose files are grouped per parent folder and copied with file filters.
/// </summary>
public static class JobPlanner
{
    public static List<Job> Plan(IEnumerable<string> items, string target, Operation op, RoboOptions baseOptions, bool mergeFolderContents = false)
    {
        var jobs = new List<Job>();
        var tgt = RoboCommand.NormalizeDir(target);
        var list = items.Select(i => i.Trim()).Where(i => i.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var dir in list.Where(Directory.Exists))
        {
            var src = RoboCommand.NormalizeDir(dir);
            var name = Path.GetFileName(src.TrimEnd('\\'));
            var dst = mergeFolderContents || string.IsNullOrEmpty(name) /* drive root */ ? tgt : Path.Combine(tgt, name);
            var opts = baseOptions.Clone();
            ApplyOperation(opts, op, folder: true);
            jobs.Add(new Job
            {
                Command = new RoboCommand { Source = src, Target = dst, Options = opts },
                CanRename = op == Operation.Move && !Directory.Exists(dst) && SameVolume(src, dst),
                Label = $"{(string.IsNullOrEmpty(name) ? src : name)} → {dst}",
            });
        }

        foreach (var group in list.Where(File.Exists).GroupBy(f => Path.GetDirectoryName(f)!, StringComparer.OrdinalIgnoreCase))
        {
            var opts = baseOptions.Clone();
            ApplyOperation(opts, op == Operation.Mirror ? Operation.Copy : op, folder: false);
            var files = group.Select(Path.GetFileName).ToList();
            jobs.Add(new Job
            {
                Command = new RoboCommand { Source = RoboCommand.NormalizeDir(group.Key), Target = tgt, Files = files!, Options = opts },
                Label = files.Count == 1 ? $"{files[0]} → {tgt}" : $"{files.Count} files from {group.Key} → {tgt}",
            });
        }
        return jobs;
    }

    public static void ApplyOperation(RoboOptions o, Operation op, bool folder)
    {
        o.Remove("/MOV").Remove("/MOVE").Remove("/PURGE");
        if (!folder)
        {
            // Explicit files: no recursion, otherwise robocopy also picks up same-named files in subfolders.
            o.Remove("/E").Remove("/S").Remove("/MIR").Remove("/LEV");
            if (op == Operation.Move) o.Set("/MOV");
            return;
        }
        switch (op)
        {
            case Operation.Mirror:
                o.Set("/MIR");
                break;
            case Operation.Move:
                if (!o.IsSet("/S")) o.Set("/E");
                o.Set("/MOVE");
                break;
            default:
                if (o.IsMirror) o.Set("/E");
                if (!o.IsSet("/S") && !o.IsSet("/E")) o.Set("/E");
                break;
        }
    }

    private static bool SameVolume(string a, string b)
    {
        try
        {
            var ra = Path.GetPathRoot(Path.GetFullPath(a));
            var rb = Path.GetPathRoot(Path.GetFullPath(b));
            return !RoboCommand.IsUnc(a) && string.Equals(ra, rb, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    /// <summary>Instant move by renaming the folder (same volume, target doesn't exist yet).</summary>
    public static void Rename(Job job)
    {
        var parent = Path.GetDirectoryName(job.Command.Target);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        Directory.Move(job.Command.Source, job.Command.Target);
    }
}
