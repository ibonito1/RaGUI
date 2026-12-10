using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RaGUI.Core.Run;

public enum LogEntryKind { File, Directory, Error, ErrorDetail, Other }

/// <summary>One parsed robocopy log line.</summary>
public sealed class LogEntry
{
    public LogEntryKind Kind { get; init; }
    /// <summary>Robocopy's own class label, translated by Windows (e.g. "New File" / "Neue Datei"). Display only.</summary>
    public string Label { get; init; } = "";
    /// <summary>"*EXTRA" lines: exists only in the target.</summary>
    public bool IsExtra { get; init; }
    /// <summary>File size in bytes (files) or file count (directories); -1 if unknown.</summary>
    public long Size { get; init; } = -1;
    public string Path { get; init; } = "";
    public int ErrorCode { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>
/// Parses robocopy log lines written with /BYTES /FP. Language-independent: it relies on tabs, numbers and paths,
/// never on the translated words.
/// </summary>
public static class LogParser
{
    // "2026/12/09 18:46:13 ERROR 5 (0x00000005) Copying File C:\x\y.txt" — date format and hex code are fixed,
    // the words in between are translated.
    private static readonly Regex ErrorLine = new(
        @"^(?<date>\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}) .*?(?<code>\d+) \(0x(?<hex>[0-9A-Fa-f]{8})\) (?<rest>.*)$",
        RegexOptions.Compiled);

    private static readonly Regex TrailingNumber = new(@"\s+(?<n>-?\d+)$", RegexOptions.Compiled);

    private static readonly Regex PathInText =new(@"(?<p>(?:[A-Za-z]:\\|\\\\).*)$", RegexOptions.Compiled);

    public static LogEntry Parse(string line)
    {
        if (line.Length == 0) return Other(line);

        if (line[0] == '\t')
        {
            var fields = line.Split('\t');
            // Expected shape: "", label, "", size, path   (dir lines: "", label, "", count, path\)
            string? path = null;
            long size = -1;
            string label = "";
            int pathIdx = -1;
            for (int i = fields.Length - 1; i >= 0; i--)
            {
                if (fields[i].Length > 0) { path = fields[i]; pathIdx = i; break; }
            }
            if (path is null) return Other(line);
            for (int i = pathIdx - 1; i >= 0; i--)
            {
                var f = fields[i].Trim();
                if (f.Length == 0) continue;
                if (size < 0 && long.TryParse(f, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
                {
                    size = n;
                    continue;
                }
                // Directory lines put label and count in one field: "*EXTRA Dir       -1" / "New Dir          1".
                var tail = TrailingNumber.Match(f);
                if (size < 0 && tail.Success)
                {
                    size = long.Parse(tail.Groups["n"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                    f = f.Substring(0, tail.Index).Trim();
                }
                label = f;
                break;
            }
            if (!LooksLikePath(path)) return Other(line);
            bool isDir = path.EndsWith("\\", StringComparison.Ordinal);
            return new LogEntry
            {
                Kind = isDir ? LogEntryKind.Directory : LogEntryKind.File,
                Label = label,
                IsExtra = label.StartsWith("*", StringComparison.Ordinal),
                Size = size,
                Path = path,
                Text = line,
            };
        }

        var m = ErrorLine.Match(line);
        if (m.Success)
        {
            var rest = m.Groups["rest"].Value;
            var pm = PathInText.Match(rest);
            return new LogEntry
            {
                Kind = LogEntryKind.Error,
                ErrorCode = int.Parse(m.Groups["hex"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                Path = pm.Success ? pm.Groups["p"].Value.Trim() : "",
                Text = rest.Trim(),
            };
        }

        return Other(line);
    }

    private static bool LooksLikePath(string s) =>
        (s.Length >= 3 && s[1] == ':' && s[2] == '\\') || s.StartsWith(@"\\", StringComparison.Ordinal);

    private static LogEntry Other(string line) => new() { Kind = LogEntryKind.Other, Text = line };
}
