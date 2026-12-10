using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;

namespace RaGUI.Core.Robocopy;

/// <summary>
/// Which switches this machine's robocopy supports. Read from "robocopy /?"; switch names are never translated,
/// so this works on any Windows language.
/// </summary>
public sealed class Capabilities
{
    private static readonly Regex SwitchAtLineStart = new(@"^\s*(/[A-Za-z0-9]+[+\-]?)", RegexOptions.Compiled);

    private readonly HashSet<string> _switches;

    public Capabilities(IEnumerable<string> switches, string version)
    {
        _switches = new HashSet<string>(switches, StringComparer.OrdinalIgnoreCase);
        Version = version;
    }

    public string Version { get; }
    public IReadOnlyCollection<string> Switches => _switches;

    public bool Supports(string sw) => _switches.Contains(RoboOptions.Canon(sw));

    public bool Supports(OptionDef def) => !def.Modern || Supports(def.Switch);

    public static Capabilities Parse(string helpText, string version = "")
    {
        var found = new List<string>();
        foreach (var line in helpText.Split('\n'))
        {
            var m = SwitchAtLineStart.Match(line);
            if (m.Success) found.Add(m.Groups[1].Value.ToUpperInvariant());
        }
        return new Capabilities(found.Distinct(), version);
    }

    private static Capabilities? _cached;

    /// <summary>Runs "robocopy /?" once per app session.</summary>
    public static Capabilities Detect()
    {
        if (_cached is not null) return _cached;
        string text = "";
        try
        {
            var psi = new ProcessStartInfo(CommandBuilder.RobocopyPath, "/?")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using var p = Process.Start(psi)!;
            text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
        }
        catch (Exception)
        {
            // Fall back to a conservative set below.
        }

        string version = "";
        try { version = FileVersionInfo.GetVersionInfo(CommandBuilder.RobocopyPath).FileVersion ?? ""; }
        catch (Exception) { }

        var caps = Parse(text, version);
        if (caps._switches.Count < 20)
        {
            // Help output unreadable: assume the Windows 10 baseline, no modern switches.
            caps = new Capabilities(OptionCatalog.All.Where(o => !o.Modern).Select(o => o.Switch), version);
        }
        return _cached = caps;
    }
}
