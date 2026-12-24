// ---- WuWa game detection (our own code, not upstream FModel): finds Wuthering Waves installs for the game selector. ----
// Hooked into GameSelectorViewModel.EnumerateDetectedGames. Sources, each checked by the install's own files (an install
// = a folder holding Client\Binaries\Win64\Client-Win64-Shipping.exe and Client\Content\Paks):
//   1. Steam (app 3513350, every Steam library);
//   2. the Windows uninstall entries (HKLM / HKLM WOW6432Node / HKCU) whose name is "Wuthering Waves...": the standalone
//      Kuro launcher registers "KRInstall Wuthering Waves Overseas" (DisplayName "Wuthering Waves", from its installer's
//      KRPluginConfig.json), Epic one of its own. Their install folder (InstallLocation / InstallPath /
//      SingleLauncherInstallPath / DisplayIcon), its "Wuthering Waves Game" subfolder and its subfolders two levels down;
//   3. the Kuro launcher's own registry key (Software\kurogame\KRLauncher, HKCU / HKLM): every path in its values;
//   4. the launcher's settings files (*.json / *.ini / *.cfg / *.xml / *.txt, up to 2 MB) in the launcher folder (two
//      levels down) and in the Kuro launcher folders under %APPDATA% / %LOCALAPPDATA% (names with "KRLauncher" or
//      "Kuro"): every Windows path written in them is checked. The launcher (3.1) keeps the game folder there as
//      gameDirPath / installDirPath (LocalGameResources.json, gameResources.json, kr_starter_cached.json), so a game
//      folder moved elsewhere is found;
//   5. Epic's LauncherInstalled.dat entries.
// The registered directory is <install>\Client (it holds Content\Paks and Content\HD), the same one a manual setup uses,
// so existing per-directory settings (keys, endpoints) carry over. Endpoint defaults: EndpointSettings.Default.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CUE4Parse.UE4.Versions;
using FModel.Settings;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using Serilog;

namespace FModel.ViewModels;

public static class WuwaGameDetection
{
    public const string GameName = "Wuthering Waves";
    public const int SteamAppId = 3513350;
    const long MaxSettingsFile = 2 * 1024 * 1024;
    static readonly string[] SettingsExtensions = { ".json", ".ini", ".cfg", ".xml", ".txt" };
    static readonly Regex WindowsPath = new(@"[A-Za-z]:[\\/][^""'<>|*?\r\n\t]{2,260}", RegexOptions.CultureInvariant);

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

    /// <summary>Install folder -> the game directory FModel loads (install\Client).</summary>
    public static string GameDirectory(string root) => Path.Combine(Path.GetFullPath(root), "Client");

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

    static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The settings a Wuthering Waves folder needs, whatever folder of the install was picked, whatever name it got and
    /// however old the saved settings are: the install's Client folder (it holds every archive), the game's engine version and
    /// an address for the keys. An address the user set stays. Settings of other games come back unchanged.</summary>
    public static DirectorySettings Ready(DirectorySettings dir)
    {
        try
        {
            if (dir == null || InstallOf(dir.GameDirectory) is not { } root) return dir;
            string target = GameDirectory(root);
            if (!SamePath(target, dir.GameDirectory))
            {
                var perDirectory = UserSettings.Default.PerDirectory;
                var known = perDirectory.FirstOrDefault(p => Path.IsPathRooted(p.Key) && SamePath(target, p.Key)).Value;
                if (known == null)
                {
                    known = (DirectorySettings) dir.Clone();
                    known.GameDirectory = target;
                    known.IsManual = false;
                    perDirectory[target] = known;
                }
                Log.Information("{GameName}: the picked folder {Old} belongs to the install in {New}", GameName, dir.GameDirectory, target);
                dir = known;
                UserSettings.Default.GameDirectory = dir.GameDirectory;
            }
            if (dir.GameName?.StartsWith(GameName, StringComparison.OrdinalIgnoreCase) != true) dir.GameName = GameName;
            if (dir.UeVersion != EGame.GAME_WutheringWaves) dir.UeVersion = EGame.GAME_WutheringWaves;
            var usual = EndpointSettings.Default(GameName);
            if (dir.Endpoints is not { Length: >= 2 }) dir.Endpoints = usual;
            else if (dir.Endpoints[0] is not { } keys || !keys.Overwrite && (!keys.IsValid || string.IsNullOrWhiteSpace(keys.Url)))
                dir.Endpoints = new[] { usual[0] }.Concat(dir.Endpoints.Skip(1)).ToArray();
        }
        catch (Exception e) { Log.Warning(e, "WuWa detection: folder settings"); }
        return dir;
    }

    /// <summary>A saved Wuthering Waves folder without settings of its own (taken over from another FModel on the first start) gets
    /// the usual ones, so the folder is not asked for again. Any other folder comes back unchanged.</summary>
    public static string Known(string gameDirectory)
    {
        var perDirectory = UserSettings.Default.PerDirectory;
        if (string.IsNullOrEmpty(gameDirectory) || perDirectory.ContainsKey(gameDirectory) || InstallOf(gameDirectory) is not { } root) return gameDirectory;
        string dir = GameDirectory(root);
        dir = perDirectory.Keys.FirstOrDefault(k => Path.IsPathRooted(k) && SamePath(k, dir)) ?? dir;
        if (!perDirectory.ContainsKey(dir)) perDirectory[dir] = DirectorySettings.Default(GameName, dir, ue: EGame.GAME_WutheringWaves);
        return UserSettings.Default.GameDirectory = dir;
    }

    /// <summary>True when a game directory holds pak files (in Content\Paks, Content\HD or below it).</summary>
    static bool HasPaks(string gameDirectory)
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

    /// <summary>A saved Wuthering Waves game directory that no longer holds any pak (the 2026-11 update moved the Steam install
    /// from &lt;Steam&gt;\Wuthering Waves\Client to &lt;Steam&gt;\Wuthering Waves\Wuthering Waves Game\Client): the detected install's
    /// directory, with the saved directory's settings (keys, endpoints, versions) carried over under the new path and made the
    /// current one. Returns the new directory, or null when nothing needs moving.</summary>
    public static string Relocate(string gameDirectory)
    {
        try
        {
            if (string.IsNullOrEmpty(gameDirectory) || HasPaks(gameDirectory)) return null;
            if (!UserSettings.Default.PerDirectory.TryGetValue(gameDirectory, out var old)) return null;
            if (old.UeVersion != EGame.GAME_WutheringWaves && !gameDirectory.Contains(GameName, StringComparison.OrdinalIgnoreCase)) return null;
            var found = Find().FirstOrDefault(d => HasPaks(d.GameDirectory));
            if (found == null || string.Equals(Path.GetFullPath(found.GameDirectory).TrimEnd('\\'), Path.GetFullPath(gameDirectory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return null;
            string dir = found.GameDirectory;
            if (!UserSettings.Default.PerDirectory.ContainsKey(dir))
            {
                var moved = (DirectorySettings) old.Clone();
                moved.GameDirectory = dir;
                moved.GameName = string.IsNullOrEmpty(old.GameName) || old.GameName == "Client" ? GameName : old.GameName;
                moved.IsManual = false;
                UserSettings.Default.PerDirectory[dir] = moved;
            }
            UserSettings.Default.GameDirectory = dir;
            Log.Information("{GameName}: the saved game directory {Old} holds no paks any more; moved to {New}", GameName, gameDirectory, dir);
            return dir;
        }
        catch (Exception e) { Log.Warning(e, "WuWa detection: relocate"); return null; }
    }

    /// <summary>Every install found, one entry per folder, labelled by where it was found when there are several.</summary>
    public static IEnumerable<DirectorySettings> Find()
    {
        var found = new List<(string root, string source)>();
        void Add(string root, string source)
        {
            if (!IsInstall(root)) return;
            string full = Path.GetFullPath(root).TrimEnd('\\', '/');
            if (found.Any(f => f.root.Equals(full, StringComparison.OrdinalIgnoreCase))) return;
            found.Add((full, source));
            Log.Debug("Found {GameName} ({Source}) in {Root}", GameName, source, full);
        }

        // Steam: since the 2026-11 update the Steam folder holds the Kuro launcher and the game sits in its "Wuthering Waves
        // Game" subfolder (the launcher's own layout); Candidates covers both the old and the new layout
        try { if (GameSelectorViewModel.SteamDetection.GetSteamGameById(SteamAppId) is { } steam) foreach (var root in Candidates(steam.GameRoot)) Add(root, "Steam"); }
        catch (Exception e) { Log.Debug(e, "WuWa detection: Steam"); }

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

        foreach (var (root, source) in found)
        {
            string label = found.Count > 1 ? $"{GameName} ({source})" : GameName;
            // PerDirectory is keyed case-sensitively and Steam may spell the path differently (SteamApps / steamapps):
            // reuse the spelling of a directory already set up, so its keys and endpoints carry over
            string dir = GameDirectory(root);
            dir = UserSettings.Default.PerDirectory.Keys.FirstOrDefault(k => string.Equals(Path.GetFullPath(k).TrimEnd('\\'), dir, StringComparison.OrdinalIgnoreCase)) ?? dir;
            yield return DirectorySettings.Default(label, dir, ue: EGame.GAME_WutheringWaves);
        }
    }

    /// <summary>(install folder, display name) of the uninstall entries named "Wuthering Waves..." (not other Kuro apps).</summary>
    static IEnumerable<(string location, string name)> UninstallEntries()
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
            catch (Exception e) { Log.Debug(e, "WuWa detection: uninstall entries"); }
        }
        return result.Distinct();
    }

    /// <summary>Folders the Kuro launcher may keep its settings or the game in: the paths in its registry key
    /// (Software\kurogame\KRLauncher, values and subkeys) and its folders under %APPDATA% / %LOCALAPPDATA%.</summary>
    static IEnumerable<string> LauncherFolders()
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
            catch (Exception e) { Log.Debug(e, "WuWa detection: launcher registry"); }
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

    static void CollectRegistryPaths(RegistryKey k, List<string> list, int depth)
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
    static IEnumerable<string> Candidates(string location)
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
    static IEnumerable<string> PathsInSettingsFiles(string location)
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
    static IEnumerable<string> EpicInstalls()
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
