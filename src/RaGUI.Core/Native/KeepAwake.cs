using System;
using System.Threading;

namespace RaGUI.Core.Native;

/// <summary>Keeps the PC from sleeping while a copy runs. Dispose to release.</summary>
public sealed class KeepAwake : IDisposable
{
    private static int _count;

    public KeepAwake()
    {
        if (Interlocked.Increment(ref _count) == 1)
            Apply(true);
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _count) == 0)
            Apply(false);
    }

    private static void Apply(bool on)
    {
        // SetThreadExecutionState is per-thread; a dedicated thread would be cleaner, but ES_CONTINUOUS set from any
        // thread that stays alive (the UI thread) is enough for our use.
        NativeMethods.SetThreadExecutionState(on
            ? NativeMethods.EXECUTION_STATE.ES_CONTINUOUS | NativeMethods.EXECUTION_STATE.ES_SYSTEM_REQUIRED
            : NativeMethods.EXECUTION_STATE.ES_CONTINUOUS);
    }
}
