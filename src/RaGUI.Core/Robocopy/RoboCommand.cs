using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace RaGUI.Core.Robocopy;

/// <summary>A complete robocopy invocation: source folder, target folder, optional file filters, options.</summary>
public sealed class RoboCommand
{
    [JsonProperty("source")] public string Source { get; set; } = "";
    [JsonProperty("target")] public string Target { get; set; } = "";

    /// <summary>File names / wildcards to copy. Empty means all files (*.*).</summary>
    [JsonProperty("files")] public List<string> Files { get; set; } = new();

    [JsonProperty("options")] public RoboOptions Options { get; set; } = RoboOptions.SafeDefaults();

    /// <summary>Raw extra arguments that RaGUI doesn't model, passed through verbatim (advanced mode).</summary>
    [JsonProperty("extraArgs")] public List<string> ExtraArgs { get; set; } = new();

    public RoboCommand Clone() => new()
    {
        Source = Source,
        Target = Target,
        Files = new List<string>(Files),
        Options = Options.Clone(),
        ExtraArgs = new List<string>(ExtraArgs),
    };

    /// <summary>
    /// Normalizes a folder path for robocopy: trims whitespace and quotes, strips a trailing backslash unless
    /// the path is a drive root ("C:\") or a bare share root.
    /// </summary>
    public static string NormalizeDir(string path)
    {
        var p = path.Trim().Trim('"').Trim();
        if (p.Length == 0) return p;
        if (p.Length == 2 && p[1] == ':') return p + "\\";
        if (p.Length == 3 && p[1] == ':' && (p[2] == '\\' || p[2] == '/')) return p.Substring(0, 2) + "\\";
        while (p.Length > 3 && (p.EndsWith("\\", StringComparison.Ordinal) || p.EndsWith("/", StringComparison.Ordinal)))
            p = p.Substring(0, p.Length - 1);
        return p;
    }

    public static bool IsUnc(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal);

    public static string FullDir(string path) => NormalizeDir(Path.GetFullPath(NormalizeDir(path)));
}
