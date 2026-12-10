using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using RaGUI.Core.Hardware;
using RaGUI.Core.Robocopy;

namespace RaGUI.Core.Preview;

public enum Severity { Info, Warning, Danger, Blocker }

public sealed class SafetyIssue
{
    public Severity Severity { get; init; }
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    /// <summary>A switch that resolves the issue when added to the command (offered as a button), or null.</summary>
    public string? FixSwitch { get; init; }
    public string FixLabel { get; init; } = "";
    public override string ToString() => $"[{Severity}] {Title}";
}

public sealed class SafetyReport
{
    public List<SafetyIssue> Issues { get; } = new();
    public bool Blocked => Issues.Any(i => i.Severity == Severity.Blocker);
    public bool HasDanger => Issues.Any(i => i.Severity >= Severity.Danger);
    /// <summary>The user must type this word to proceed (many deletions), or null.</summary>
    public string? TypedConfirmation { get; set; }
}

public static class SafetyCheck
{
    public const long FatMaxFile = 4L * 1024 * 1024 * 1024 - 1;

    public static bool IsElevated()
    {
        try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
        catch (Exception) { return false; }
    }

    /// <summary>Checks that need no dry run: same folder, nesting. Run these before anything else.</summary>
    public static SafetyReport CheckPaths(RoboCommand cmd)
    {
        var r = new SafetyReport();
        if (string.IsNullOrWhiteSpace(cmd.Source) || string.IsNullOrWhiteSpace(cmd.Target))
        {
            r.Issues.Add(new SafetyIssue { Severity = Severity.Blocker, Title = "Pick a source and a target folder." });
            return r;
        }
        string src, dst;
        try
        {
            src = RoboCommand.FullDir(cmd.Source);
            dst = RoboCommand.FullDir(cmd.Target);
        }
        catch (Exception e)
        {
            r.Issues.Add(new SafetyIssue { Severity = Severity.Blocker, Title = "A folder path isn't valid.", Detail = e.Message });
            return r;
        }

        if (!Directory.Exists(src))
            r.Issues.Add(new SafetyIssue { Severity = Severity.Blocker, Title = "The source folder doesn't exist.", Detail = src });

        if (Same(src, dst))
            r.Issues.Add(new SafetyIssue { Severity = Severity.Blocker, Title = "Source and target are the same folder." });
        else if (IsInside(dst, src) && !cmd.Options.IsSet("/LEV"))
            r.Issues.Add(new SafetyIssue
            {
                Severity = Severity.Blocker,
                Title = "The target is inside the source.",
                Detail = "Robocopy would copy the folder into itself again and again. Pick a target outside the source, or exclude it with /XD.",
            });
        else if (IsInside(src, dst) && cmd.Options.DeletesInTarget)
            r.Issues.Add(new SafetyIssue
            {
                Severity = Severity.Blocker,
                Title = "The source is inside the target, and mirroring is on.",
                Detail = "Mirror would delete everything in the target that isn't in the source, which is almost certainly not what you want.",
            });
        return r;
    }

    public static SafetyReport Check(RoboCommand cmd, PreviewResult preview, DriveProfile? source, DriveProfile? target, int deleteConfirmThreshold)
    {
        var r = CheckPaths(cmd);
        if (r.Blocked) return r;

        if (preview.ExitCode.Outcome == Outcome.Fatal)
            r.Issues.Add(new SafetyIssue
            {
                Severity = Severity.Blocker,
                Title = "Robocopy can't run this job.",
                Detail = preview.Errors.FirstOrDefault()?.Message ?? "Check that both folders exist and that you have access.",
            });

        // ---- Deletions ----
        long delFiles = preview.FilesToDelete, delDirs = preview.FoldersToDelete;
        if (delFiles + delDirs > 0)
        {
            r.Issues.Add(new SafetyIssue
            {
                Severity = Severity.Danger,
                Title = $"{Plural(delFiles, "file")} and {Plural(delDirs, "folder")} will be DELETED in the target ({Format.Bytes(preview.BytesToDelete)}).",
                Detail = "They exist only in the target. Mirror/purge removes them. They do not go to the Recycle Bin.",
            });
            if (delFiles + delDirs >= deleteConfirmThreshold) r.TypedConfirmation = "DELETE";

            if (preview.FilesToCopy == 0 && !Directory.EnumerateFileSystemEntries(RoboCommand.FullDir(cmd.Source)).Any())
                r.Issues.Add(new SafetyIssue
                {
                    Severity = Severity.Danger,
                    Title = "The source folder is empty.",
                    Detail = "Mirroring an empty folder empties the target.",
                });
        }

        // ---- Overwriting newer files / swapped folders ----
        int newer = preview.Count(ChangeKind.OverwriteNewer);
        int updates = preview.Count(ChangeKind.Update) + newer;
        if (newer > 0)
        {
            bool looksSwapped = newer >= 5 && newer * 2 >= updates;
            r.Issues.Add(new SafetyIssue
            {
                Severity = looksSwapped ? Severity.Danger : Severity.Warning,
                Title = looksSwapped
                    ? $"Did you swap source and target? {Plural(newer, "file")} in the target are newer and would be overwritten with older versions."
                    : $"{Plural(newer, "file")} in the target are newer than in the source and will be overwritten.",
                Detail = "Turn on \"Skip older\" (/XO) to never overwrite newer files.",
            });
        }

        // ---- Leftovers of an interrupted copy ----
        if (preview.UnfinishedCount is var unfinished and > 0)
            r.Issues.Add(new SafetyIssue
            {
                Severity = Severity.Info,
                Title = $"{Plural(unfinished, "file")} left unfinished by an interrupted copy will be copied again.",
                Detail = "They were being written when that copy stopped. Keep \"Skip older\" (/XO) off for this run, or they stay incomplete.",
            });

        // ---- Space ----
        if (target is not null && target.TotalBytes > 0)
        {
            long need = preview.BytesToCopy - preview.BytesReplaced - (cmd.Options.DeletesInTarget ? preview.BytesToDelete : 0);
            if (need > target.FreeBytes)
                r.Issues.Add(new SafetyIssue
                {
                    Severity = Severity.Danger,
                    Title = $"Not enough space: needs {Format.Bytes(need)}, only {Format.Bytes(target.FreeBytes)} free on the target.",
                    Detail = "The copy would stop part-way through.",
                });
            else if (need > 0 && need > target.FreeBytes * 0.9)
                r.Issues.Add(new SafetyIssue
                {
                    Severity = Severity.Warning,
                    Title = $"The target will be almost full ({Format.Bytes(target.FreeBytes - need)} left).",
                });

            if (target.MaxFileSize is { } max)
            {
                var tooBig = preview.Copies.Where(c => c.Size > max).ToList();
                if (tooBig.Count > 0)
                    r.Issues.Add(new SafetyIssue
                    {
                        Severity = Severity.Danger,
                        Title = $"{Plural(tooBig.Count, "file")} larger than 4 GB can't be stored on this {target.FileSystem} drive.",
                        Detail = string.Join(", ", tooBig.Take(3).Select(c => Path.GetFileName(c.SourcePath))) + (tooBig.Count > 3 ? " …" : "") +
                                 "\nReformatting the drive as exFAT or NTFS removes the limit.",
                    });
            }
        }

        // ---- Options that need care ----
        if (cmd.Options.MovesSource)
            r.Issues.Add(new SafetyIssue { Severity = Severity.Info, Title = "Files are removed from the source after they're copied (move)." });

        bool needsAdmin = OptionCatalog.All.Any(o => o.NeedsAdmin && cmd.Options.IsSet(o.Switch))
                          || (cmd.Options.Get("/COPY") ?? "").IndexOfAny(new[] { 'O', 'U' }) >= 0;
        if (needsAdmin && !IsElevated())
            r.Issues.Add(new SafetyIssue
            {
                Severity = Severity.Warning,
                Title = "Some options need administrator rights.",
                Detail = "Owner/auditing info and backup mode only work when RaGUI runs as administrator. Use \"Restart as admin\".",
            });

        if (target is not null && target.IsNetwork &&
            (cmd.Options.IsSet("/COPYALL") || cmd.Options.IsSet("/SEC") || (cmd.Options.Get("/COPY") ?? "").Contains("S")))
            r.Issues.Add(new SafetyIssue
            {
                Severity = Severity.Warning,
                Title = "Copying NTFS permissions to a network share often fails on NAS devices.",
                Detail = "If you see access errors, copy data, attributes and timestamps only (/COPY:DAT).",
            });

        if (!cmd.Options.IsSet("/FFT"))
        {
            // Evidence: files that are only "changed" because one side rounds its timestamps.
            var rounded = preview.Changes.Where(c => c.OnlyTimeRounding).ToList();
            if (rounded.Count > 0)
                r.Issues.Add(new SafetyIssue
                {
                    Severity = Severity.Warning,
                    Title = $"{rounded.Count:N0} unchanged files would be copied again ({Format.Bytes(rounded.Sum(c => c.Size))}).",
                    Detail = "They have the same size, but the target stores their time up to 2 s differently. "
                           + "Turn on time tolerance (/FFT) to skip them, now and on every later run.",
                    FixSwitch = "/FFT",
                    FixLabel = "Turn on /FFT",
                });
            else if (target is not null && (target.IsFat || target.FileSystem.Equals("exFAT", StringComparison.OrdinalIgnoreCase)))
                r.Issues.Add(new SafetyIssue
                {
                    Severity = Severity.Info,
                    Title = $"{target.FileSystem} stores file times in 2-second steps.",
                    Detail = "Without time tolerance (/FFT), the next run would copy every file again.",
                    FixSwitch = "/FFT",
                    FixLabel = "Turn on /FFT",
                });
        }

        if (preview.Errors.Count > 0)
            r.Issues.Add(new SafetyIssue
            {
                Severity = Severity.Warning,
                Title = $"The preview hit {Plural(preview.Errors.Count, "error")} while listing files.",
                Detail = string.Join("\n", preview.Errors.Take(3).Select(e => $"{e.Path}: {e.Message}")),
            });

        return r;
    }

    private static bool Same(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Is <paramref name="inner"/> strictly inside <paramref name="outer"/>?</summary>
    private static bool IsInside(string inner, string outer)
    {
        var o = outer.TrimEnd('\\') + "\\";
        return inner.StartsWith(o, StringComparison.OrdinalIgnoreCase);
    }

    private static string Plural(long n, string word) => n == 1 ? $"1 {word}" : $"{n:N0} {word}s";
}
