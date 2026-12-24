// Resonance Toolkit: Studio - finds the Wuthering Waves install (Steam, the game's launcher, Epic) and tells whether a folder is one.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using Serilog;

namespace ResonanceStudio.Base;

public static class GameInstall
{
    public const string GameName = "Wuthering Waves";
    private const int SteamAppId = 3513350;
    private const long MaxSettingsFile = 2 * 1024 * 1024;
    private static readonly string[] SettingsExtensions = { ".json", ".ini", ".cfg", ".xml", ".txt" };
    private static readonly Regex WindowsPath = new(@"[A-Za-z]:[\\/][^""'<>|*?\r\n\t]{2,260}", RegexOptions.CultureInvariant);

    /// <summary>True when root is a Wuthering Waves install (the folder above Client).</summary>
    public static bool IsInstall(string root)
    {
        try
        {
            return !string.IsNullOrEmpty(root) &&
                   File.Exists(Path.Combine(root, "Client", "Binaries", "Win64", "Client-Win64-Shipping.exe")) &&
                   Directory.Exists(Path.Combine(root, "Client", "Content", "Paks"));
        }
        catch (Exception) { return false; }
    }

    /// <summary>Install folder -> its Client folder, which holds every archive.</summary>
    public static string ClientOf(string root) => Path.Combine(Path.GetFullPath(root), "Client");

    /// <summary>The Wuthering Waves install a picked folder belongs to: the folder itself, one above it (someone picked Client,
    /// Content or Paks), or its "Wuthering Waves Game" subfolder (the launcher's folder). Null for any other folder.</summary>
    public static string InstallOf(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return null;
            for (var d = new DirectoryInfo(path); d != null; d = d.Parent)
                if (IsInstall(d.FullName)) return d.FullName;
            string inner = Path.Combine(path, "Wuthering Waves Game");
            return IsInstall(inner) ? inner : null;
        }
        catch (Exception) { return null; }
    }

    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a game directory holds pak files (in Content\Paks, Content\HD or below it).</summary>
    public static bool HasPaks(string gameDirectory)
    {
        try
        {
            if (string.IsNullOrEmpty(gameDirectory) || !Directory.Exists(gameDirectory)) return false;
            foreach (var sub in new[] { Path.Combine("Content", "Paks"), Path.Combine("Content", "HD"), "Paks", "" })
            {
                string d = sub.Length == 0 ? gameDirectory : Path.Combine(gameDirectory, sub);
                if (Directory.Exists(d) && Directory.EnumerateFiles(d, "*.pak", sub.Length == 0 ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories).Any()) return true;
            }
        }
        catch (Exception) { }
        return false;
    }

    /// <summary>Every install found, one entry per folder: where it was found and its Client folder.</summary>
    public static List<(string Source, string Folder)> Find()
    {
        var found = new List<(string Source, string Folder)>();
        void Add(string root, string source)
        {
            if (!IsInstall(root)) return;
            string client = ClientOf(root.TrimEnd('\\', '/'));
            if (found.Any(f => SamePath(f.Folder, client))) return;
            found.Add((source, client));
            Log.Debug("Found {GameName} ({Source}) in {Folder}", GameName, source, client);
        }

        // the Steam folder can hold the launcher, with the game in its "Wuthering Waves Game" subfolder: Candidates covers both layouts
        try { if (SteamGames.FolderOf(SteamAppId) is { } steam) foreach (var root in Candidates(steam)) Add(root, "Steam"); }
        catch (Exception e) { Log.Debug(e, "Game search: Steam"); }

        foreach (var (location, name) in UninstallEntries())
        {
            string source = name.Contains("Epic", StringComparison.OrdinalIgnoreCase) ? "Epic" : "launcher";
            foreach (var root in Candidates(location)) Add(root, source);
            foreach (var root in PathsInSettingsFiles(location)) Add(root, source);
        }

        foreach (var folder in LauncherFolders())
        {
            foreach (var root in Candidates(folder)) Add(root, "launcher");
            foreach (var root in PathsInSettingsFiles(folder)) Add(root, "launcher");
        }

        foreach (var root in EpicInstalls()) Add(root, "Epic");
        return found;
    }

    /// <summary>The Client folder to open: the saved one while it holds archives, else the install a search finds (an update can move
    /// the game). Saves a new one; null when there is no install.</summary>
    public static string Current()
    {
        var s = StudioSettings.Now;
        if (InstallOf(s.GameFolder) is { } root && HasPaks(ClientOf(root))) return Use(ClientOf(root));
        if (Find().FirstOrDefault(f => HasPaks(f.Folder)).Folder is not { } found) return null;
        Log.Information("{GameName} found in {Folder}", GameName, found);
        return Use(found);

        string Use(string folder)
        {
            if (!string.Equals(folder, s.GameFolder, StringComparison.OrdinalIgnoreCase)) { s.GameFolder = folder; s.Save(); }
            return folder;
        }
    }

    /// <summary>(install folder, display name) of the uninstall entries named "Wuthering Waves..." (not other Kuro apps).</summary>
    private static IEnumerable<(string location, string name)> UninstallEntries()
    {
        var views = new (RegistryHive hive, RegistryView view)[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Registry64),
        };
        var result = new List<(string, string)>();
        foreach (var (hive, view) in views)
        {
            try
            {
                using var bk = RegistryKey.OpenBaseKey(hive, view);
                using var un = bk.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (un == null) continue;
                foreach (var sub in un.GetSubKeyNames())
                {
                    using var k = un.OpenSubKey(sub);
                    if (k?.GetValue("DisplayName") is not string name || !name.StartsWith(GameName, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var v in new[] { "InstallLocation", "InstallPath", "GameInstallPath", "InstallDir", "SingleLauncherInstallPath" })
                        if (k.GetValue(v) is string loc && loc.Trim('"', ' ').Length > 0) result.Add((loc.Trim('"', ' '), name));
                    if (k.GetValue("DisplayIcon") is string icon && icon.Trim('"', ' ').Length > 0)
                    {   // "...\launcher.exe,0" -> its folder
                        string p = icon.Trim('"', ' ').Split(',')[0];
                        try { if (Path.GetDirectoryName(p) is { Length: > 0 } dir) result.Add((dir, name)); } catch (ArgumentException) { }
                    }
                }
            }
            catch (Exception e) { Log.Debug(e, "Game search: uninstall entries"); }
        }
        return result.Distinct();
    }

    /// <summary>Folders the Kuro launcher may keep its settings or the game in: the paths in its registry key
    /// (Software\kurogame\KRLauncher, values and subkeys) and its folders under %APPDATA% / %LOCALAPPDATA%.</summary>
    private static IEnumerable<string> LauncherFolders()
    {
        var list = new List<string>();
        foreach (var (hive, view) in new[] { (RegistryHive.CurrentUser, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32) })
        {
            try
            {
                using var bk = RegistryKey.OpenBaseKey(hive, view);
                using var k = bk.OpenSubKey(@"Software\kurogame\KRLauncher");
                if (k != null) CollectRegistryPaths(k, list, 0);
            }
            catch (Exception e) { Log.Debug(e, "Game search: launcher registry"); }
        }
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var d in Directory.EnumerateDirectories(root))
                {
                    string n = Path.GetFileName(d);
                    if (n.Contains("KRLauncher", StringComparison.OrdinalIgnoreCase) || n.Contains("Kuro", StringComparison.OrdinalIgnoreCase)) list.Add(d);
                }
            }
            catch (Exception) { }
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static void CollectRegistryPaths(RegistryKey k, List<string> list, int depth)
    {
        foreach (var name in k.GetValueNames())
        {
            if (k.GetValue(name) is not string v) continue;
            foreach (Match m in WindowsPath.Matches(v))
            {
                string p = m.Value.Trim().Trim('"').TrimEnd('\\', '/');
                try { if (File.Exists(p)) p = Path.GetDirectoryName(p); } catch (Exception) { continue; }
                if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) list.Add(p);
            }
        }
        if (depth >= 2) return;
        foreach (var sub in k.GetSubKeyNames())
        {
            try { using var s = k.OpenSubKey(sub); if (s != null) CollectRegistryPaths(s, list, depth + 1); } catch (Exception) { }
        }
    }

    /// <summary>The folder itself, its "Wuthering Waves Game" subfolder and its subfolders two levels down.</summary>
    private static IEnumerable<string> Candidates(string location)
    {
        var list = new List<string> { location, Path.Combine(location, "Wuthering Waves Game") };
        try
        {
            if (!Directory.Exists(location)) return list;
            foreach (var d1 in Directory.EnumerateDirectories(location))
            {
                list.Add(d1);
                try { list.AddRange(Directory.EnumerateDirectories(d1)); } catch (Exception) { }
            }
        }
        catch (Exception) { }
        return list;
    }

    /// <summary>Install folders named in the launcher's plain-text settings files (a game folder the launcher was told to
    /// put elsewhere): each Windows path found, and its parents up to three levels, that is an install.</summary>
    private static IEnumerable<string> PathsInSettingsFiles(string location)
    {
        var roots = new List<string>();
        if (!Directory.Exists(location)) return roots;
        IEnumerable<string> files;
        try
        {
            IEnumerable<string> Files(string d) { try { return Directory.EnumerateFiles(d); } catch (Exception) { return Enumerable.Empty<string>(); } }
            IEnumerable<string> Dirs(string d) { try { return Directory.EnumerateDirectories(d); } catch (Exception) { return Enumerable.Empty<string>(); } }
            files = Files(location).Concat(Dirs(location).SelectMany(d => Files(d).Concat(Dirs(d).SelectMany(Files))));
        }
        catch (Exception) { return roots; }
        foreach (var f in files)
        {
            try
            {
                if (!SettingsExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()) || new FileInfo(f).Length > MaxSettingsFile) continue;
                string text = File.ReadAllText(f).Replace(@"\\", @"\");
                foreach (Match m in WindowsPath.Matches(text))
                {
                    string p = m.Value.Trim().TrimEnd('\\', '/', ',', ';');
                    for (int up = 0; up < 4 && !string.IsNullOrEmpty(p); up++)
                    {
                        if (IsInstall(p)) { roots.Add(p); break; }
                        try { p = Path.GetDirectoryName(p); } catch (ArgumentException) { break; }
                    }
                }
            }
            catch (Exception) { }
        }
        return roots.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Install folders from Epic's LauncherInstalled.dat (any drive) that are a Wuthering Waves install.</summary>
    private static IEnumerable<string> EpicInstalls()
    {
        var roots = new List<string>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                string dat = Path.Combine(drive.Name, @"ProgramData\Epic\UnrealEngineLauncher\LauncherInstalled.dat");
                if (!File.Exists(dat)) continue;
                foreach (var e in JObject.Parse(File.ReadAllText(dat))["InstallationList"] as JArray ?? new JArray())
                    if ((string)e["InstallLocation"] is { Length: > 0 } loc)
                        roots.AddRange(Candidates(loc).Where(IsInstall));
            }
            catch (Exception) { }
        }
        return roots;
    }
}
