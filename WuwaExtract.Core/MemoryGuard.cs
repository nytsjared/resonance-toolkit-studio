using System.Diagnostics;

namespace WuwaExtract;

/// <summary>Watches the process's memory during a long run: keeps the peak, and when the private memory passes the limit it
/// cancels the run (the caller's loops check the token) so the run stops with a clear message instead of making Windows swap.</summary>
public sealed class MemoryGuard : IDisposable
{
    public const double DefaultLimitGb = 12;
    const double Gb = 1024.0 * 1024 * 1024;

    readonly CancellationTokenSource cts;
    readonly Timer timer;
    readonly long limit;
    long peak;

    public double LimitGb { get; }
    /// <summary>Peak private memory seen so far, in GB.</summary>
    public double PeakGb => Interlocked.Read(ref peak) / Gb;
    /// <summary>Set when the limit was passed (the run was cancelled for it).</summary>
    public bool Exceeded { get; private set; }
    public CancellationToken Token => cts.Token;

    public MemoryGuard(double limitGb = DefaultLimitGb, CancellationToken outer = default)
    {
        LimitGb = limitGb;
        limit = (long)(limitGb * Gb);
        cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        settled = Measure();
        timer = new Timer(_ => Sample(), null, 0, 500);
    }

    int sampling;
    long lastCollect;
    long settled;                       // the memory after the last collection
    const long Pile = 1L << 30;         // garbage that may pile up before it is collected

    static long Measure() { using var p = Process.GetCurrentProcess(); return Math.Max(p.PrivateMemorySize64, p.WorkingSet64); }

    public void Sample()
    {
        if (Interlocked.Exchange(ref sampling, 1) == 1) return;   // a sample (and its collection) is still running
        try { SampleOnce(); } finally { Volatile.Write(ref sampling, 0); }
    }

    void SampleOnce()
    {
        long now = Measure();
        // near the limit: much of it can be garbage not yet collected (large arrays of decoded meshes and textures);
        // collect once (at most every 5 s) and judge the memory after that
        // a run that reads thousands of packages leaves gigabytes of garbage that the runtime collects late while the PC has memory
        // free: also collected each time a gigabyte has come on top
        if ((limit > 0 && now > limit * 0.8 || now > settled + Pile) && Environment.TickCount64 - Interlocked.Read(ref lastCollect) > 5000)
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            Interlocked.Exchange(ref lastCollect, Environment.TickCount64);
            now = Measure();
            settled = now;
        }
        long old;
        do { old = Interlocked.Read(ref peak); } while (now > old && Interlocked.CompareExchange(ref peak, now, old) != old);
        if (limit > 0 && now > limit && !Exceeded)
        {
            Exceeded = true;
            cts.Cancel();
        }
    }

    public string Message => FormattableString.Invariant($"stopped: memory passed the {LimitGb:F0} GB limit ({PeakGb:F1} GB); use a smaller box or a higher --max-memory");

    public void Dispose()
    {
        timer.Dispose();
        Sample();
        cts.Dispose();
    }
}
