// Resonance Toolkit: Studio - one background job at a time for work that belongs to no export.
using System;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace ResonanceStudio.Base;

public static class Work
{
    private static readonly SemaphoreSlim One = new(1, 1);

    public static bool Idle => One.CurrentCount == 1;

    /// <summary>Runs the job off the UI thread after the one before it. A failure is logged, not thrown.</summary>
    public static async Task Run(Action<CancellationToken> job, CancellationToken token = default)
    {
        await One.WaitAsync(token);
        try { await Task.Run(() => job(token), token); }
        catch (OperationCanceledException) { Log.Warning("Stopped"); }
        catch (Exception e) { Log.Error(e, "A background job failed"); }
        finally { One.Release(); }
    }
}
