using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RaGUI.Core.Robocopy;

public sealed class ParseResult
{
    public RoboCommand Command { get; } = new() { Options = new RoboOptions() };
    /// <summary>Switches RaGUI manages itself (logging etc.) that were dropped.</summary>
    public List<string> Ignored { get; } = new();
    /// <summary>Switches RaGUI doesn't know; kept in <see cref="RoboCommand.ExtraArgs"/>.</summary>
    public List<string> Unknown { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>Reads a pasted robocopy command line back into a <see cref="RoboCommand"/>.</summary>
public static class CommandParser
{
    public static ParseResult Parse(string commandLine)
    {
        var res = new ParseResult();
        var tokens = CommandLine.Split(commandLine);
        if (tokens.Count > 0)
        {
            var first = Path.GetFileName(tokens[0]).ToLowerInvariant();
            if (first is "robocopy" or "robocopy.exe") tokens.RemoveAt(0);
        }

        var positional = new List<string>();
        int i = 0;
        while (i < tokens.Count)
        {
            var tok = tokens[i];
            if (!IsSwitch(tok))
            {
                positional.Add(tok);
                i++;
                continue;
            }

            SplitSwitch(tok, out var name, out var value);
            var def = OptionCatalog.Find(name);
            if (def is null)
            {
                res.Unknown.Add(tok);
                res.Command.ExtraArgs.Add(tok);
                i++;
                continue;
            }
            if (def.Reserved)
            {
                res.Ignored.Add(tok);
                i++;
                continue;
            }

            switch (def.Kind)
            {
                case OptionKind.Flag:
                    if (value is not null)
                    {
                        // e.g. /LFSM:10G — keep it verbatim
                        res.Unknown.Add(tok);
                        res.Command.ExtraArgs.Add(tok);
                    }
                    else res.Command.Options.Set(def.Switch);
                    i++;
                    break;
                case OptionKind.List:
                    var items = new List<string>(res.Command.Options.GetList(def.Switch));
                    if (value is { Length: > 0 }) items.Add(value);
                    i++;
                    while (i < tokens.Count && !IsSwitch(tokens[i])) items.Add(tokens[i++]);
                    res.Command.Options.SetList(def.Switch, items);
                    break;
                default:
                    if (value is null && !(def.Kind == OptionKind.Number && def.ValueOptional))
                        res.Warnings.Add($"{def.Switch} needs a value.");
                    else
                        res.Command.Options.Set(def.Switch, value ?? "");
                    i++;
                    break;
            }
        }

        if (positional.Count >= 1) res.Command.Source = positional[0];
        if (positional.Count >= 2) res.Command.Target = positional[1];
        if (positional.Count > 2) res.Command.Files.AddRange(positional.Skip(2));
        if (positional.Count < 2) res.Warnings.Add("Source and target folders are both required.");
        return res;
    }

    private static bool IsSwitch(string tok) => tok.Length > 1 && tok[0] == '/';

    private static void SplitSwitch(string tok, out string name, out string? value)
    {
        int colon = tok.IndexOf(':');
        if (colon < 0) { name = tok.ToUpperInvariant(); value = null; return; }
        name = tok.Substring(0, colon).ToUpperInvariant();
        value = tok.Substring(colon + 1);
    }
}
