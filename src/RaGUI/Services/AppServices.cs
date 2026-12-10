using System.Threading.Tasks;
using RaGUI.Core.Config;
using RaGUI.Core.Robocopy;
using RaGUI.Core.Tuning;

namespace RaGUI.Services;

/// <summary>App-wide singletons. Small app, no DI container needed.</summary>
public static class AppServices
{
    private static Capabilities? _caps;

    public static AppConfig Config { get; private set; } = new();

    public static Capabilities Caps => _caps ??= Capabilities.Detect();

    public static AutoTuner Tuner => new(Config, Caps);

    public static void Init(AppConfig config)
    {
        Config = config;
        // Warm up "robocopy /?" off the UI thread.
        Task.Run(() => _caps = Capabilities.Detect());
    }
}
