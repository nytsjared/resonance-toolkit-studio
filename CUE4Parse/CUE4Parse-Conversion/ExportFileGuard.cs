using System;
using System.Collections.Concurrent;
using System.IO;

namespace CUE4Parse_Conversion;

/// <summary>
/// Lets a front end say "these files were written by a higher-priority export, don't overwrite them".
/// Used so that .json files saved by the Properties export win over the .json files the Models export
/// (material json etc.) would write to the very same path when both are ticked together.
/// </summary>
public static class ExportFileGuard
{
    private static readonly ConcurrentDictionary<string, byte> Paths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True while a multi-type export is running; only then are paths remembered.</summary>
    public static bool Active { get; private set; }

    public static void Begin()
    {
        Paths.Clear();
        Active = true;
    }

    /// <param name="keepProtected">Keep the protected paths (exports were only queued and will be written later).</param>
    public static void End(bool keepProtected)
    {
        Active = false;
        if (!keepProtected) Paths.Clear();
    }

    /// <summary>Call when a queued export has finished; forgets the paths unless a multi-type run is still going.</summary>
    public static void ClearIfIdle()
    {
        if (!Active) Paths.Clear();
    }

    public static void Protect(string path)
    {
        if (Active) Paths[Normalize(path)] = 0;
    }

    public static bool IsProtected(string path) => !Paths.IsEmpty && Paths.ContainsKey(Normalize(path));

    private static string Normalize(string path) => Path.GetFullPath(path).Replace('/', '\\');
}
