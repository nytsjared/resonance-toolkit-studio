// ---- Resonance Toolkit: Studio (our own code, not upstream FModel): where the Studio keeps its settings and caches. ----
// %APPDATA%\ResonanceToolkitStudio\AppSettings.json holds the settings, %LOCALAPPDATA%\ResonanceToolkitStudio\ the caches and
// the Studio's own choices. Another FModel on the same PC has its own folders; the Studio never writes there. On its first
// start it reads them once and takes over what cannot do harm: the game folder and, when an earlier Studio was used, the output
// folders, how the window looks and that Studio's own files. Keys, key addresses, engine versions and export formats are not taken.
// The environment variable RESONANCE_STUDIO_DATA names another folder for both (a portable copy, or a test).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FModel.ViewModels;

public static class WuwaData
{
    private const string Name = "ResonanceToolkitStudio", Other = "FModel";

    private static readonly string Own = Environment.GetEnvironmentVariable("RESONANCE_STUDIO_DATA") is { Length: > 0 } d ? Path.GetFullPath(d) : null;
    private static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>The settings folder.</summary>
    public static readonly string Roaming = Own ?? Path.Combine(AppData, Name);

    /// <summary>The folder of caches, check reports and the windows' own choices.</summary>
    public static readonly string Local = Own ?? Path.Combine(LocalAppData, Name);

    /// <summary>Preview pictures an earlier Studio drew into FModel's folder: still shown, never added to.</summary>
    public static readonly string EarlierPictures = Path.Combine(LocalAppData, Other, "MeshThumbs");

    /// <summary>What the first start took over, for the log; null on every later start.</summary>
    public static string Note { get; private set; }

    /// <summary>Settings that name a folder: taken over when the folder is there.</summary>
    private static readonly string[] Folders = { "OutputDirectory", "RawDataDirectory", "PropertiesDirectory", "TextureDirectory", "AudioDirectory", "CodeDirectory", "ModelDirectory" };

    /// <summary>Settings of the look only. The preview ones are part of the pictures' names, so the pictures already drawn are found.</summary>
    private static readonly string[] Look =
    {
        "ShowChangelog", "IsLoggerExpanded", "AvalonImageSize", "AudioPlayerVolume", "ShowLeftPanel", "ShowInfoPanels", "ShowExplorerToolbar",
        "MeshPreviewQuality", "MeshPreviewAngle", "MeshPreviewFlat", "MeshPreviewEnabled", "MeshPreviewOnHover", "PreviewMaxTextureSize",
        "TextureTileSize", "ExplorerSortMode", "ExplorerViewMode",
    };

    /// <summary>Before the settings are read: makes the folders and, on the very first start, takes over from FModel's.</summary>
    public static void Prepare(string settingsFile)
    {
        bool first = !Directory.Exists(Roaming);
        Directory.CreateDirectory(Roaming);
        Directory.CreateDirectory(Local);
        if (first) TakeOver(settingsFile, Path.Combine(AppData, Other), Path.Combine(LocalAppData, Other));
    }

    /// <summary>Reads another FModel's folders and writes only into the Studio's.</summary>
    public static void TakeOver(string settingsFile, string otherRoaming, string otherLocal)
    {
        var note = new List<string>();
        bool studio = File.Exists(Path.Combine(otherLocal, "WuwaSettings.json")) || Directory.Exists(Path.Combine(otherLocal, "WuwaCatalog"));
        if (studio)
        {
            try { note.Add($"{CopyOwnFiles(otherRoaming, otherLocal)} files of an earlier Studio"); }
            catch (Exception e) { note.Add($"an earlier Studio's files only in part ({e.GetType().Name})"); }
        }
        try
        {
            string from = Path.Combine(otherRoaming, "AppSettings.json");
            if (File.Exists(from) && !File.Exists(settingsFile))
            {
                var old = JObject.Parse(File.ReadAllText(from));
                var own = new JObject();
                if (WuwaGameDetection.InstallOf((string) old["GameDirectory"]) is { } install)
                {
                    own["GameDirectory"] = WuwaGameDetection.GameDirectory(install);
                    note.Add("the game folder");
                }
                if (old["AssetLanguage"] is { Type: JTokenType.Integer } language) own["AssetLanguage"] = language;
                if (studio)
                {
                    foreach (var f in Folders) if (Directory.Exists((string) old[f])) own[f] = old[f];
                    foreach (var l in Look) if (old[l] is { Type: not JTokenType.Null } v) own[l] = v;
                    if (own["OutputDirectory"] != null) note.Add("the output folder");
                }
                File.WriteAllText(settingsFile, own.ToString(Formatting.Indented));
            }
        }
        catch (Exception e) { note.Add($"no settings ({e.GetType().Name})"); }
        Note = note.Count == 0 ? "First start: a new settings folder" : "First start, taken over from FModel's folders: " + string.Join(", ", note);
    }

    /// <summary>An earlier Studio's own files: the windows' choices, the check reports, the scene catalog with its favourites, the
    /// newest character catalog and its icons.</summary>
    private static int CopyOwnFiles(string otherRoaming, string otherLocal)
    {
        var files = new List<string>();
        void Add(string dir, string pattern, SearchOption depth, int newest = int.MaxValue)
        {
            if (Directory.Exists(dir)) files.AddRange(new DirectoryInfo(dir).EnumerateFiles(pattern, depth).OrderByDescending(f => f.LastWriteTimeUtc).Take(newest).Select(f => f.FullName));
        }
        Add(otherLocal, "Wuwa*.json", SearchOption.TopDirectoryOnly);
        Add(Path.Combine(otherLocal, "WuwaSelfTest"), "*.json", SearchOption.TopDirectoryOnly);
        Add(Path.Combine(otherLocal, "WuwaWorldAssets"), "*.json", SearchOption.TopDirectoryOnly);
        Add(Path.Combine(otherLocal, "WuwaCatalog"), "catalog_*.json", SearchOption.TopDirectoryOnly, 1);
        Add(Path.Combine(otherLocal, "WuwaCatalog", "icons"), "*", SearchOption.AllDirectories);
        int n = 0;
        void Copy(string file, string to)
        {
            if (File.Exists(to)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
            n++;
        }
        foreach (var f in files) Copy(f, Path.Combine(Local, Path.GetRelativePath(otherLocal, f)));
        string map = Path.Combine(otherRoaming, "WuwaMapExport.json");
        if (File.Exists(map)) Copy(map, Path.Combine(Local, "WuwaMapExport.json"));
        return n;
    }
}
