using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using RaGUI.Core.Robocopy;
using RaGUI.Core.Tuning;

namespace RaGUI.Core.Config;

public sealed class Settings
{
    [JsonProperty("theme")] public string Theme { get; set; } = "System"; // System | Light | Dark
    [JsonProperty("mode")] public string Mode { get; set; } = "Simple";   // Simple | Advanced
    [JsonProperty("autoTune")] public bool AutoTune { get; set; } = true;
    [JsonProperty("benchmark")] public bool Benchmark { get; set; } = true;
    [JsonProperty("benchmarkMinBytes")] public long BenchmarkMinBytes { get; set; } = 2L << 30;
    [JsonProperty("benchmarkMinFiles")] public long BenchmarkMinFiles { get; set; } = 20000;
    [JsonProperty("benchmarkSeconds")] public int BenchmarkSeconds { get; set; } = 25;
    /// <summary>Always show the preview before running (it's always shown when something will be deleted).</summary>
    [JsonProperty("alwaysPreview")] public bool AlwaysPreview { get; set; } = true;
    /// <summary>Above this many deletions the user must type a confirmation.</summary>
    [JsonProperty("deleteConfirmThreshold")] public int DeleteConfirmThreshold { get; set; } = 50;
    [JsonProperty("keepLogs")] public int KeepLogs { get; set; } = 50;
    [JsonProperty("defaultOptions")] public RoboOptions DefaultOptions { get; set; } = RoboOptions.SafeDefaults();
}

public sealed class TuneCacheEntry
{
    [JsonProperty("key")] public string Key { get; set; } = "";
    [JsonProperty("setting")] public TuneSetting Setting { get; set; } = new();
    [JsonProperty("benchMBps")] public double BenchMBps { get; set; }
    [JsonProperty("measured")] public DateTime Measured { get; set; }
    [JsonProperty("source")] public string SourceLabel { get; set; } = "";
    [JsonProperty("target")] public string TargetLabel { get; set; } = "";
    /// <summary>Throughput of real copies with this setting (most recent last, up to 10).</summary>
    [JsonProperty("runs")] public List<double> RunMBps { get; set; } = new();
}

public sealed class RecentPair
{
    [JsonProperty("source")] public string Source { get; set; } = "";
    [JsonProperty("target")] public string Target { get; set; } = "";
    [JsonProperty("used")] public DateTime Used { get; set; }
}

/// <summary>A copy that was cancelled or never finished: files it was writing may be incomplete.</summary>
public sealed class InterruptedRun
{
    [JsonProperty("target")] public string Target { get; set; } = "";
    [JsonProperty("started")] public DateTime StartedUtc { get; set; }
    /// <summary>Null while running; stays null if RaGUI was killed or crashed.</summary>
    [JsonProperty("ended")] public DateTime? EndedUtc { get; set; }
}

public sealed class Preset
{
    [JsonProperty("name")] public string Name { get; set; } = "";
    [JsonProperty("options")] public RoboOptions Options { get; set; } = new();
}

/// <summary>
/// Portable config: RaGUI.json next to the exe. If that folder isn't writable (e.g. Program Files), falls back to
/// %LOCALAPPDATA%\RaGUI. Never touches the registry.
/// </summary>
public sealed class AppConfig
{
    public const string FileName = "RaGUI.json";
    public const int Version = 1;

    [JsonProperty("version")] public int FileVersion { get; set; } = Version;
    [JsonProperty("settings")] public Settings Settings { get; set; } = new();
    [JsonProperty("tuneCache")] public List<TuneCacheEntry> TuneCache { get; set; } = new();
    [JsonProperty("recent")] public List<RecentPair> Recent { get; set; } = new();
    [JsonProperty("presets")] public List<Preset> Presets { get; set; } = new();
    [JsonProperty("interrupted")] public List<InterruptedRun> Interrupted { get; set; } = new();

    [JsonIgnore] public string Path { get; private set; } = "";
    [JsonIgnore] public bool IsPortable { get; private set; }
    [JsonIgnore] public string LogDirectory => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "RaGUI-logs");

    private static readonly JsonSerializerSettings Json = new()
    {
        Formatting = Formatting.Indented,
        NullValueHandling = NullValueHandling.Ignore,
        ObjectCreationHandling = ObjectCreationHandling.Replace,
        MissingMemberHandling = MissingMemberHandling.Ignore,
    };

    public static string ExeDirectory =>
        System.IO.Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location ?? AppDomain.CurrentDomain.BaseDirectory)!;

    public static AppConfig Load(string? directory = null)
    {
        var portableDir = directory ?? ExeDirectory;
        var portablePath = System.IO.Path.Combine(portableDir, FileName);
        var fallbackDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RaGUI");
        var fallbackPath = System.IO.Path.Combine(fallbackDir, FileName);

        string path;
        bool portable;
        if (File.Exists(portablePath) || CanWrite(portableDir)) { path = portablePath; portable = true; }
        else { Directory.CreateDirectory(fallbackDir); path = fallbackPath; portable = false; }

        AppConfig cfg;
        try
        {
            cfg = File.Exists(path)
                ? JsonConvert.DeserializeObject<AppConfig>(File.ReadAllText(path), Json) ?? new AppConfig()
                : new AppConfig();
        }
        catch (Exception)
        {
            // Corrupt file: keep a copy for the user, start fresh.
            try { File.Copy(path, path + ".broken", true); } catch (Exception) { }
            cfg = new AppConfig();
        }
        cfg.Path = path;
        cfg.IsPortable = portable;
        return cfg;
    }

    public void Save()
    {
        if (Path.Length == 0) return;
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonConvert.SerializeObject(this, Json));
        if (File.Exists(Path)) File.Replace(tmp, Path, null);
        else File.Move(tmp, Path);
    }

    public void TrySave()
    {
        try { Save(); } catch (Exception) { }
    }

    /// <summary>
    /// True if the target file's time falls inside a copy to that folder that didn't finish, i.e. the file is
    /// probably a half-written leftover (robocopy stamps the real time only when a file is complete).
    /// </summary>
    public bool WrittenByInterruptedRun(string targetFile, DateTime fileTimeUtc)
    {
        lock (Interrupted)
            foreach (var r in Interrupted)
            {
                var root = r.Target.TrimEnd('\\') + "\\";
                if (!targetFile.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                var end = (r.EndedUtc ?? r.StartedUtc.AddHours(12)).AddMinutes(5); // writes can trail the cancel
                if (fileTimeUtc >= r.StartedUtc.AddSeconds(-5) && fileTimeUtc <= end) return true;
            }
        return false;
    }

    public void AddRecent(string source, string target)
    {
        Recent.RemoveAll(r => string.Equals(r.Source, source, StringComparison.OrdinalIgnoreCase) && string.Equals(r.Target, target, StringComparison.OrdinalIgnoreCase));
        Recent.Insert(0, new RecentPair { Source = source, Target = target, Used = DateTime.Now });
        if (Recent.Count > 12) Recent.RemoveRange(12, Recent.Count - 12);
    }

    /// <summary>A fresh log path in RaGUI-logs; old logs beyond <see cref="Settings.KeepLogs"/> are pruned.</summary>
    public string NewLogPath(string kind)
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            var old = new DirectoryInfo(LogDirectory).GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).Skip(Math.Max(1, Settings.KeepLogs));
            foreach (var f in old) { try { f.Delete(); } catch (Exception) { } }
            return System.IO.Path.Combine(LogDirectory, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{kind}.log");
        }
        catch (Exception)
        {
            return System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ragui-{DateTime.Now:yyyyMMdd-HHmmss}-{kind}.log");
        }
    }

    private static bool CanWrite(string dir)
    {
        try
        {
            var probe = System.IO.Path.Combine(dir, $".ragui-write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception) { return false; }
    }
}
