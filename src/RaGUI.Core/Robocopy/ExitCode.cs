using System;
using System.Collections.Generic;

namespace RaGUI.Core.Robocopy;

[Flags]
public enum ExitBits
{
    None = 0,
    FilesCopied = 1,
    ExtrasFound = 2,
    Mismatches = 4,
    Failures = 8,
    Fatal = 16,
}

public enum Outcome { Success, SuccessWithNotes, PartialFailure, Fatal, Cancelled }

/// <summary>Robocopy's exit code is a bitmask: 0-7 is success, 8 and above means something failed.</summary>
public readonly struct ExitCode
{
    public ExitCode(int raw, bool cancelled = false)
    {
        Raw = raw;
        Cancelled = cancelled;
    }

    public int Raw { get; }
    public bool Cancelled { get; }
    public ExitBits Bits => (ExitBits)(Raw & 0x1F);
    public bool IsSuccess => !Cancelled && Raw >= 0 && Raw < 8;

    public Outcome Outcome =>
        Cancelled ? Outcome.Cancelled :
        (Bits & ExitBits.Fatal) != 0 ? Outcome.Fatal :
        (Bits & ExitBits.Failures) != 0 ? Outcome.PartialFailure :
        (Bits & ExitBits.Mismatches) != 0 ? Outcome.SuccessWithNotes :
        Outcome.Success;

    public string Headline => Outcome switch
    {
        Outcome.Cancelled => "Cancelled",
        Outcome.Fatal => "Robocopy could not run the job",
        Outcome.PartialFailure => "Finished, but some files failed",
        Outcome.SuccessWithNotes => "Finished, with mismatches to check",
        _ => Raw == 0 ? "Already up to date, nothing to copy" : "Finished successfully",
    };

    /// <summary>One plain-language line per set bit.</summary>
    public IReadOnlyList<string> Explain()
    {
        var l = new List<string>();
        if (Cancelled) { l.Add("The job was cancelled before it finished."); return l; }
        if (Raw == 0) l.Add("No files needed copying: source and target already match.");
        if ((Bits & ExitBits.FilesCopied) != 0) l.Add("Files were copied.");
        if ((Bits & ExitBits.ExtrasFound) != 0) l.Add("The target has extra files that aren't in the source.");
        if ((Bits & ExitBits.Mismatches) != 0) l.Add("Some files or folders didn't match (e.g. a file in the source is a folder in the target).");
        if ((Bits & ExitBits.Failures) != 0) l.Add("Some files could not be copied, even after retries. See the error list.");
        if ((Bits & ExitBits.Fatal) != 0) l.Add("A serious error stopped robocopy: bad parameters, a missing folder, or no access.");
        return l;
    }

    public override string ToString() => $"{Raw} ({Bits})";
}
