using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RaGUI.Core.Robocopy;

/// <summary>Windows command-line quoting and splitting (CommandLineToArgvW rules).</summary>
public static class CommandLine
{
    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
            return arg;

        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
            }
            else
            {
                sb.Append('\\', backslashes).Append(c);
            }
            backslashes = 0;
        }
        // Backslashes before the closing quote must be doubled, otherwise "C:\" would escape the quote.
        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }

    public static string Join(IEnumerable<string> args) => string.Join(" ", args.Select(Quote));

    public static List<string> Split(string commandLine)
    {
        var result = new List<string>();
        var cur = new StringBuilder();
        bool inQuotes = false, hasToken = false;
        int i = 0;
        while (i < commandLine.Length)
        {
            char c = commandLine[i];
            if (c == '\\')
            {
                int n = 0;
                while (i < commandLine.Length && commandLine[i] == '\\') { n++; i++; }
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    cur.Append('\\', n / 2);
                    if (n % 2 == 1) { cur.Append('"'); i++; }
                }
                else
                {
                    cur.Append('\\', n);
                }
                hasToken = true;
                continue;
            }
            if (c == '"')
            {
                // "" inside quotes is a literal quote
                if (inQuotes && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                {
                    cur.Append('"');
                    i += 2;
                    continue;
                }
                inQuotes = !inQuotes;
                hasToken = true;
                i++;
                continue;
            }
            if (!inQuotes && (c == ' ' || c == '\t' || c == '\r' || c == '\n'))
            {
                if (hasToken) { result.Add(cur.ToString()); cur.Clear(); hasToken = false; }
                i++;
                continue;
            }
            cur.Append(c);
            hasToken = true;
            i++;
        }
        if (hasToken) result.Add(cur.ToString());
        return result;
    }
}
