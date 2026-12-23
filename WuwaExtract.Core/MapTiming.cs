using System.Diagnostics;

namespace WuwaExtract;

/// <summary>Time spent per step of a map export, when the WUWA_MAP_TIMING environment variable is 1 (off otherwise).</summary>
public static class MapTiming
{
    public static readonly bool On = Environment.GetEnvironmentVariable("WUWA_MAP_TIMING") == "1";
    static readonly Dictionary<string, (double s, int n)> t = new(StringComparer.Ordinal);

    public static long Now() => On ? Stopwatch.GetTimestamp() : 0;

    public static void Add(string key, long start)
    {
        if (!On) return;
        double s = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
        lock (t) { var v = t.GetValueOrDefault(key); t[key] = (v.s + s, v.n + 1); }
    }

    /// <summary>Notes a package that took more than half a second to read.</summary>
    public static void Slow(string pkg, long start, int exports, long chars)
    {
        if (!On) return;
        double s = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
        if (s > 0.5) Console.WriteLine(FormattableString.Invariant($"slow package: {s,6:F1} s, {exports} exports, {chars / 1e6:F1} M characters of JSON: {pkg}"));
    }

    /// <summary>Logs the process memory (private bytes) and the managed heap at a point of the run.</summary>
    public static void Mem(string where, Action<string> log)
    {
        if (!On || log == null) return;
        var p = Process.GetCurrentProcess();
        log($"memory: {where}: private {p.PrivateMemorySize64 / 1e9:F1} GB, managed heap {GC.GetTotalMemory(false) / 1e9:F1} GB");
    }

    public static void Dump(Action<string> log)
    {
        if (!On || log == null) return;
        lock (t)
            foreach (var (k, v) in t.OrderByDescending(x => x.Value.s))
                log($"timing: {k,-48} {v.s,9:F1} s  x{v.n}");
    }
}
