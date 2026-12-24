// Resonance Toolkit: Studio - where the Studio keeps its settings and caches.
// %APPDATA%\ResonanceToolkitStudio holds the settings, %LOCALAPPDATA%\ResonanceToolkitStudio the caches, logs and the pages' own
// choices. The environment variable RESONANCE_STUDIO_DATA names another folder for both (a portable copy, or a test).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ResonanceStudio.Base;

public static class StudioData
{
    private const string Name = "ResonanceToolkitStudio";

    private static readonly string Own = Environment.GetEnvironmentVariable("RESONANCE_STUDIO_DATA") is { Length: > 0 } d ? Path.GetFullPath(d) : null;
    private static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>The settings folder.</summary>
    public static readonly string Roaming = Own ?? Path.Combine(AppData, Name);

    /// <summary>The folder of caches, logs, check reports and the pages' own choices.</summary>
    public static readonly string Local = Own ?? Path.Combine(LocalAppData, Name);

    public static string Logs => Path.Combine(Local, "Logs");

    /// <summary>The helper libraries: unpacking the archives, decoding textures.</summary>
    public static string Libraries => Path.Combine(Local, "Libraries");

    // Earlier versions of the Studio were part of FModel and kept their files in its folder. On the very first start those files are
    // copied once; after that, and on a PC where the FModel is an ordinary one, the Studio never looks there. RESONANCE_STUDIO_OTHER
    // names another folder for it (a test).
    private static readonly string EarlyOwn = Environment.GetEnvironmentVariable("RESONANCE_STUDIO_OTHER") is { Length: > 0 } o ? Path.GetFullPath(o) : null;
    private static readonly string EarlyRoaming = EarlyOwn ?? Path.Combine(AppData, "FModel"), EarlyLocal = EarlyOwn ?? Path.Combine(LocalAppData, "FModel");

    /// <summary>The settings file of an earlier Studio, set only on the very first start and only when there was one.</summary>
    public static string EarlySettings { get; private set; }

    /// <summary>Before the settings are read: makes the folders and, on the very first start, copies an early Studio's own files.
    /// Returns what happened, for the log, or null.</summary>
    public static string Prepare()
    {
        bool first = !Directory.Exists(Roaming);
        Directory.CreateDirectory(Roaming);
        Directory.CreateDirectory(Local);
        if (!first) return null;
        if (!File.Exists(Path.Combine(EarlyLocal, "WuwaSettings.json")) && !Directory.Exists(Path.Combine(EarlyLocal, "WuwaCatalog"))) return "First start: a new settings folder";
        EarlySettings = Path.Combine(EarlyRoaming, "AppSettings.json");
        try { return $"First start: {CopyOwnFiles()} files of an earlier Studio taken over"; }
        catch (Exception e) { return $"First start: an earlier Studio's files were taken over only in part ({e.GetType().Name})"; }
    }

    /// <summary>An early Studio's own files: the pages' choices, the check reports, the scene catalog with its favourites, the
    /// newest character catalog and its icons.</summary>
    private static int CopyOwnFiles()
    {
        var files = new List<string>();
        void Add(string dir, string pattern, SearchOption depth, int newest = int.MaxValue)
        {
            if (Directory.Exists(dir)) files.AddRange(new DirectoryInfo(dir).EnumerateFiles(pattern, depth).OrderByDescending(f => f.LastWriteTimeUtc).Take(newest).Select(f => f.FullName));
        }
        Add(EarlyLocal, "Wuwa*.json", SearchOption.TopDirectoryOnly);
        Add(Path.Combine(EarlyLocal, "WuwaSelfTest"), "*.json", SearchOption.TopDirectoryOnly);
        Add(Path.Combine(EarlyLocal, "WuwaWorldAssets"), "*.json", SearchOption.TopDirectoryOnly);
        Add(Path.Combine(EarlyLocal, "WuwaCatalog"), "catalog_*.json", SearchOption.TopDirectoryOnly, 1);
        Add(Path.Combine(EarlyLocal, "WuwaCatalog", "icons"), "*", SearchOption.AllDirectories);
        int n = 0;
        void Copy(string file, string to)
        {
            if (File.Exists(to)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
            n++;
        }
        foreach (var f in files) Copy(f, Path.Combine(Local, Path.GetRelativePath(EarlyLocal, f)));
        string map = Path.Combine(EarlyRoaming, "WuwaMapExport.json");
        if (File.Exists(map)) Copy(map, Path.Combine(Local, "WuwaMapExport.json"));
        return n;
    }

    /// <summary>Writes a file in one step, so an interrupted write never leaves half a file.</summary>
    public static void WriteWhole(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string tmp = file + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, file, true);
    }
}
