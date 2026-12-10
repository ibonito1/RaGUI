using System;
using System.Collections.Generic;
using System.Linq;

namespace RaGUI.Core.Robocopy;

public enum OptionKind
{
    /// <summary>Present or absent, e.g. /E.</summary>
    Flag,
    /// <summary>Integer value, e.g. /MT:16.</summary>
    Number,
    /// <summary>Letter set, e.g. /COPY:DAT.</summary>
    Letters,
    /// <summary>Free text value, e.g. /RH:0800-1800 or /MAXAGE:20240101.</summary>
    Text,
    /// <summary>Space-separated list after the switch, e.g. /XF *.tmp *.bak.</summary>
    List,
}

public enum Danger
{
    None,
    /// <summary>Changes the source or behaves unexpectedly (e.g. /MOV, /B).</summary>
    Caution,
    /// <summary>Can delete data in the target (e.g. /MIR, /PURGE).</summary>
    Destructive,
}

/// <summary>One robocopy switch, described once. Builder, parser and the options editor are all driven by this table.</summary>
public sealed class OptionDef
{
    public OptionDef(string sw, string category, OptionKind kind, string title, string help)
    {
        Switch = sw;
        Category = category;
        Kind = kind;
        Title = title;
        Help = help;
    }

    /// <summary>Canonical upper-case switch without value, e.g. "/MT".</summary>
    public string Switch { get; }
    public string Category { get; }
    public OptionKind Kind { get; }
    public string Title { get; }
    public string Help { get; }
    public Danger Danger { get; init; }
    public bool NeedsAdmin { get; init; }
    /// <summary>Allowed letters for <see cref="OptionKind.Letters"/>.</summary>
    public string? Letters { get; init; }
    public int Min { get; init; }
    public int Max { get; init; } = int.MaxValue;
    /// <summary>For Number kind: robocopy accepts the bare switch too (e.g. /MT means /MT:8).</summary>
    public bool ValueOptional { get; init; }
    /// <summary>Mutually exclusive group name; setting one clears the others.</summary>
    public string? Group { get; init; }
    /// <summary>Switches only present on newer robocopy builds; hidden when <see cref="Capabilities"/> says unsupported.</summary>
    public bool Modern { get; init; }
    /// <summary>Controlled by RaGUI's engine; never emitted from user options.</summary>
    public bool Reserved { get; init; }

    public override string ToString() => Switch;
}

public static class OptionCatalog
{
    public const string CatCopy = "Copy";
    public const string CatSelect = "File selection";
    public const string CatRetry = "Retry";
    public const string CatPerf = "Performance";
    public const string CatSchedule = "Monitoring & timing";
    public const string CatLog = "Logging";
    public const string CatEngine = "Engine (managed by RaGUI)";

    public static IReadOnlyList<OptionDef> All { get; } = Build();

    private static readonly Dictionary<string, OptionDef> BySwitch =
        All.ToDictionary(o => o.Switch, StringComparer.OrdinalIgnoreCase);

    public static OptionDef? Find(string sw) => BySwitch.TryGetValue(sw, out var d) ? d : null;

    public static OptionDef Get(string sw) =>
        Find(sw) ?? throw new ArgumentException($"Unknown robocopy switch {sw}", nameof(sw));

    private static List<OptionDef> Build()
    {
        var l = new List<OptionDef>();
        void Add(OptionDef d) => l.Add(d);

        // ---- Copy ----
        Add(new("/S", CatCopy, OptionKind.Flag, "Subfolders (skip empty)", "Copies subfolders, but not empty ones.") { Group = "recurse" });
        Add(new("/E", CatCopy, OptionKind.Flag, "Subfolders (incl. empty)", "Copies all subfolders, including empty ones.") { Group = "recurse" });
        Add(new("/LEV", CatCopy, OptionKind.Number, "Depth limit", "Copies only the top n levels of the source tree.") { Min = 1 });
        Add(new("/MIR", CatCopy, OptionKind.Flag, "Mirror", "Makes the target an exact copy of the source: copies subfolders AND deletes files in the target that are not in the source.") { Danger = Danger.Destructive, Group = "recurse" });
        Add(new("/PURGE", CatCopy, OptionKind.Flag, "Purge", "Deletes files and folders in the target that no longer exist in the source.") { Danger = Danger.Destructive });
        Add(new("/MOV", CatCopy, OptionKind.Flag, "Move files", "Moves files: deletes them from the source after copying. Folders stay.") { Danger = Danger.Caution, Group = "move" });
        Add(new("/MOVE", CatCopy, OptionKind.Flag, "Move files and folders", "Moves files and folders: deletes them from the source after copying.") { Danger = Danger.Caution, Group = "move" });
        Add(new("/COPY", CatCopy, OptionKind.Letters, "File properties to copy", "D=data, A=attributes, T=timestamps, S=NTFS permissions, O=owner, U=auditing, X=skip alternate data streams. Default DAT.") { Letters = "DATSOUX", Group = "copyprops" });
        Add(new("/SEC", CatCopy, OptionKind.Flag, "Copy with permissions", "Same as /COPY:DATS.") { Group = "copyprops" });
        Add(new("/COPYALL", CatCopy, OptionKind.Flag, "Copy everything", "Same as /COPY:DATSOU. Owner and auditing info usually need admin rights, and often fail on NAS targets.") { Group = "copyprops", NeedsAdmin = true });
        Add(new("/NOCOPY", CatCopy, OptionKind.Flag, "Copy no file info", "Copies no file information (useful together with /PURGE).") { Group = "copyprops" });
        Add(new("/DCOPY", CatCopy, OptionKind.Letters, "Folder properties to copy", "D=data, A=attributes, T=timestamps, E=extended attributes, X=skip alternate data streams. Default DA.") { Letters = "DATEX", Group = "dcopy" });
        Add(new("/NODCOPY", CatCopy, OptionKind.Flag, "Copy no folder info", "Copies no folder information.") { Group = "dcopy" });
        Add(new("/SECFIX", CatCopy, OptionKind.Flag, "Fix permissions", "Fixes file security on all files, even skipped ones.") { NeedsAdmin = true });
        Add(new("/TIMFIX", CatCopy, OptionKind.Flag, "Fix timestamps", "Fixes file times on all files, even skipped ones."));
        Add(new("/A+", CatCopy, OptionKind.Letters, "Add attributes", "Sets these attributes on copied files (R,A,S,H,C,N,E,T).") { Letters = "RASHCNET" });
        Add(new("/A-", CatCopy, OptionKind.Letters, "Remove attributes", "Removes these attributes from copied files (R,A,S,H,C,N,E,T).") { Letters = "RASHCNET" });
        Add(new("/CREATE", CatCopy, OptionKind.Flag, "Structure only", "Creates the folder tree and zero-length files only."));
        Add(new("/FAT", CatCopy, OptionKind.Flag, "8.3 names", "Creates target files using 8.3 FAT file names only."));
        Add(new("/256", CatCopy, OptionKind.Flag, "No long paths", "Turns off support for paths longer than 256 characters."));
        Add(new("/SJ", CatCopy, OptionKind.Flag, "Copy junctions as junctions", "Copies junctions themselves instead of their targets.") { Modern = true });
        Add(new("/SL", CatCopy, OptionKind.Flag, "Copy symlinks as links", "Copies symbolic links themselves instead of their targets."));
        Add(new("/EFSRAW", CatCopy, OptionKind.Flag, "EFS raw mode", "Copies encrypted files in EFS RAW mode."));

        // ---- Performance ----
        Add(new("/MT", CatPerf, OptionKind.Number, "Threads", "Copies with n threads (1-128). More threads help SSDs, NVMe and networks; fewer help hard drives.") { Min = 1, Max = 128, ValueOptional = true });
        Add(new("/J", CatPerf, OptionKind.Flag, "Unbuffered I/O", "Copies without the Windows file cache. Recommended for very large files."));
        Add(new("/Z", CatPerf, OptionKind.Flag, "Restartable mode", "Can resume a large file after a network drop, but is slower.") { Group = "zb" });
        Add(new("/B", CatPerf, OptionKind.Flag, "Backup mode", "Uses backup privileges to read files you otherwise can't access.") { Group = "zb", NeedsAdmin = true, Danger = Danger.Caution });
        Add(new("/ZB", CatPerf, OptionKind.Flag, "Restartable, fall back to backup", "Restartable mode; uses backup mode if access is denied.") { Group = "zb", NeedsAdmin = true });
        Add(new("/IPG", CatPerf, OptionKind.Number, "Gap between packets (ms)", "Pauses between blocks to leave bandwidth on slow links. Not compatible with /MT.") { Min = 0 });
        Add(new("/NOOFFLOAD", CatPerf, OptionKind.Flag, "No copy offload", "Copies without the Windows copy-offload mechanism.") { Modern = true });
        Add(new("/COMPRESS", CatPerf, OptionKind.Flag, "Network compression", "Asks for SMB compression during transfer, where the server supports it.") { Modern = true });

        // ---- Selection ----
        Add(new("/XF", CatSelect, OptionKind.List, "Exclude files", "Skips files matching these names, paths or wildcards."));
        Add(new("/XD", CatSelect, OptionKind.List, "Exclude folders", "Skips folders matching these names or paths."));
        Add(new("/A", CatSelect, OptionKind.Flag, "Only archive-flagged", "Copies only files with the Archive attribute set.") { Group = "archive" });
        Add(new("/M", CatSelect, OptionKind.Flag, "Only archive-flagged, then clear", "Copies only files with the Archive attribute and clears it in the source.") { Group = "archive", Danger = Danger.Caution });
        Add(new("/IA", CatSelect, OptionKind.Letters, "Include with attributes", "Includes only files with any of these attributes (R,A,S,H,C,N,E,T,O).") { Letters = "RASHCNETO" });
        Add(new("/XA", CatSelect, OptionKind.Letters, "Exclude with attributes", "Excludes files with any of these attributes (R,A,S,H,C,N,E,T,O).") { Letters = "RASHCNETO" });
        Add(new("/XC", CatSelect, OptionKind.Flag, "Skip changed", "Excludes changed files."));
        Add(new("/XN", CatSelect, OptionKind.Flag, "Skip newer", "Excludes source files newer than the target."));
        Add(new("/XO", CatSelect, OptionKind.Flag, "Skip older", "Excludes source files older than the target (never overwrite newer files)."));
        Add(new("/XX", CatSelect, OptionKind.Flag, "Ignore extras", "Does not list or touch files that exist only in the target."));
        Add(new("/XL", CatSelect, OptionKind.Flag, "Skip lonely", "Excludes files that exist only in the source (update existing files only)."));
        Add(new("/IS", CatSelect, OptionKind.Flag, "Include same", "Re-copies identical files."));
        Add(new("/IT", CatSelect, OptionKind.Flag, "Include tweaked", "Re-copies files whose attributes differ."));
        Add(new("/IM", CatSelect, OptionKind.Flag, "Include modified", "Re-copies files whose change time differs.") { Modern = true });
        Add(new("/MAX", CatSelect, OptionKind.Number, "Max size (bytes)", "Excludes files larger than n bytes.") { Min = 0 });
        Add(new("/MIN", CatSelect, OptionKind.Number, "Min size (bytes)", "Excludes files smaller than n bytes.") { Min = 0 });
        Add(new("/MAXAGE", CatSelect, OptionKind.Text, "Max age", "Excludes files older than n days, or than a date YYYYMMDD."));
        Add(new("/MINAGE", CatSelect, OptionKind.Text, "Min age", "Excludes files newer than n days, or than a date YYYYMMDD."));
        Add(new("/MAXLAD", CatSelect, OptionKind.Text, "Max last access", "Excludes files not used since n days or date YYYYMMDD."));
        Add(new("/MINLAD", CatSelect, OptionKind.Text, "Min last access", "Excludes files used since n days or date YYYYMMDD."));
        Add(new("/FFT", CatSelect, OptionKind.Flag, "FAT time tolerance", "Treats timestamps within 2 seconds as equal. Use for FAT, exFAT and many NAS targets."));
        Add(new("/DST", CatSelect, OptionKind.Flag, "DST tolerance", "Ignores one-hour time differences caused by daylight saving time."));
        Add(new("/XJ", CatSelect, OptionKind.Flag, "Skip links & junctions", "Skips symbolic links and junctions. Prevents endless loops (e.g. in user profiles)."));
        Add(new("/XJD", CatSelect, OptionKind.Flag, "Skip folder links", "Skips folder symbolic links and junctions."));
        Add(new("/XJF", CatSelect, OptionKind.Flag, "Skip file links", "Skips file symbolic links."));

        // ---- Retry ----
        Add(new("/R", CatRetry, OptionKind.Number, "Retries", "How often to retry a failed file. Robocopy's own default is 1,000,000.") { Min = 0 });
        Add(new("/W", CatRetry, OptionKind.Number, "Wait between retries (s)", "Seconds to wait between retries. Robocopy's own default is 30.") { Min = 0 });
        Add(new("/TBD", CatRetry, OptionKind.Flag, "Wait for share names", "Waits for share names to be defined (retry error 67)."));
        Add(new("/LFSM", CatRetry, OptionKind.Flag, "Low free space mode", "Pauses when the target is about to run out of space. Not compatible with /MT, /B, /ZB.") { Modern = true });

        // ---- Monitoring & timing ----
        Add(new("/MON", CatSchedule, OptionKind.Number, "Monitor: changes", "Keeps running and re-copies when more than n changes are seen.") { Min = 1 });
        Add(new("/MOT", CatSchedule, OptionKind.Number, "Monitor: minutes", "Keeps running and re-copies every m minutes if something changed.") { Min = 1 });
        Add(new("/RH", CatSchedule, OptionKind.Text, "Run hours", "Only starts new copies between these times, e.g. 2200-0600."));
        Add(new("/PF", CatSchedule, OptionKind.Flag, "Check run hours per file", "Checks run hours per file instead of per pass."));

        // ---- Logging (user-visible subset) ----
        Add(new("/V", CatLog, OptionKind.Flag, "Verbose", "Also lists skipped files."));
        Add(new("/X", CatLog, OptionKind.Flag, "Report all extras", "Reports all extra files, not just selected ones."));
        Add(new("/TS", CatLog, OptionKind.Flag, "Source timestamps", "Includes source file timestamps in the log."));

        // ---- Engine-managed (parsed but never emitted from user options) ----
        foreach (var r in new[] { "/L", "/BYTES", "/FP", "/NJH", "/NJS", "/NDL", "/NFL", "/NS", "/NC", "/NP", "/ETA", "/TEE", "/UNICODE", "/QUIT", "/NOSD", "/NODD", "/REG" })
            Add(new(r, CatEngine, OptionKind.Flag, r, "Managed by RaGUI.") { Reserved = true });
        foreach (var r in new[] { "/LOG", "/LOG+", "/UNILOG", "/UNILOG+", "/JOB", "/SAVE" })
            Add(new(r, CatEngine, OptionKind.Text, r, "Managed by RaGUI.") { Reserved = true });
        return l;
    }
}
