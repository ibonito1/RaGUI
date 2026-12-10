using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;

namespace RaGUI.Core.Robocopy;

/// <summary>
/// The user's robocopy options, keyed by canonical switch ("/MT" → "16", "/E" → "", "/XF" → "*.tmp|*.bak").
/// List values are separated by '|' (a character that cannot appear in Windows file names).
/// </summary>
public sealed class RoboOptions
{
    public const char ListSeparator = '|';

    [JsonProperty("values", ObjectCreationHandling = ObjectCreationHandling.Reuse)]
    private readonly SortedDictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore] public IEnumerable<KeyValuePair<string, string>> Values => _values;

    public bool IsSet(string sw) => _values.ContainsKey(Canon(sw));

    public string? Get(string sw) => _values.TryGetValue(Canon(sw), out var v) ? v : null;

    public int? GetInt(string sw) =>
        int.TryParse(Get(sw), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;

    public IReadOnlyList<string> GetList(string sw) =>
        Get(sw) is { Length: > 0 } v ? v.Split(new[] { ListSeparator }, StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();

    /// <summary>Sets a switch. Clears other switches of the same exclusive group.</summary>
    public RoboOptions Set(string sw, string value = "")
    {
        var def = OptionCatalog.Get(sw);
        if (def.Group is { } g)
        {
            foreach (var other in OptionCatalog.All.Where(o => o.Group == g && o.Switch != def.Switch))
                _values.Remove(other.Switch);
        }
        _values[def.Switch] = def.Kind == OptionKind.Letters ? NormalizeLetters(value, def.Letters!) : value;
        return this;
    }

    public RoboOptions Set(string sw, int value) => Set(sw, value.ToString(CultureInfo.InvariantCulture));

    public RoboOptions SetList(string sw, IEnumerable<string> items) =>
        Set(sw, string.Join(ListSeparator.ToString(), items.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())));

    public RoboOptions Flag(string sw, bool on) => on ? Set(sw) : Remove(sw);

    public RoboOptions Remove(string sw)
    {
        _values.Remove(Canon(sw));
        return this;
    }

    public RoboOptions Clone()
    {
        var c = new RoboOptions();
        foreach (var kv in _values) c._values[kv.Key] = kv.Value;
        return c;
    }

    // Convenience accessors used across the app
    [JsonIgnore] public bool IsMirror => IsSet("/MIR");
    [JsonIgnore] public bool DeletesInTarget => IsSet("/MIR") || IsSet("/PURGE");
    [JsonIgnore] public bool MovesSource => IsSet("/MOV") || IsSet("/MOVE");
    [JsonIgnore] public int Threads => IsSet("/MT") ? GetInt("/MT") ?? 8 : 1;

    /// <summary>RaGUI's safe defaults: subfolders incl. empty, data+attributes+timestamps, sane retries, skip junction loops.</summary>
    public static RoboOptions SafeDefaults() =>
        new RoboOptions()
            .Set("/E")
            .Set("/COPY", "DAT")
            .Set("/DCOPY", "DAT")
            .Set("/R", 2)
            .Set("/W", 2)
            .Set("/XJ");

    internal static string Canon(string sw)
    {
        sw = sw.Trim();
        if (!sw.StartsWith("/", StringComparison.Ordinal)) sw = "/" + sw;
        return sw.ToUpperInvariant();
    }

    internal static string NormalizeLetters(string value, string allowed)
    {
        // Keep allowed letters in canonical order, drop duplicates/unknowns.
        var up = value.ToUpperInvariant();
        return new string(allowed.Where(c => up.IndexOf(c) >= 0).ToArray());
    }
}
