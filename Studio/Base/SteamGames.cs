// Resonance Toolkit: Studio - the install folder of a Steam game, from Steam's own library files.
// Taken over from FModel (GameSelectorViewModel, GPL-3.0) and shortened.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ResonanceStudio.Base;

public static class SteamGames
{
    private static readonly Regex Pair = new(@"\s*""(?<key>\w+)""\s+""(?<val>.*)""", RegexOptions.CultureInvariant);
    private static readonly Regex Library = new(@"""(?<path>\w:\\\\.*)""", RegexOptions.CultureInvariant);

    /// <summary>The folder a Steam game is installed in, or null.</summary>
    public static string FolderOf(int appId)
    {
        foreach (var library in Libraries())
        {
            string apps = Path.Combine(library, "steamapps"), manifest = Path.Combine(apps, $"appmanifest_{appId}.acf");
            if (!File.Exists(manifest)) continue;
            string name = File.ReadLines(manifest).Select(l => Pair.Match(l)).Where(m => m.Success && m.Groups["key"].Value.Equals("installdir", StringComparison.OrdinalIgnoreCase))
                              .Select(m => m.Groups["val"].Value).FirstOrDefault();
            if (string.IsNullOrEmpty(name)) continue;
            string folder = Path.Combine(apps, "common", name);
            if (Directory.Exists(folder)) return folder;
        }
        return null;
    }

    private static IEnumerable<string> Libraries()
    {
        if (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", "") is not string steam || !Directory.Exists(steam)) return Array.Empty<string>();
        var list = new List<string> { steam };
        string file = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(file))
            list.AddRange(File.ReadLines(file).Select(l => Library.Match(l)).Where(m => m.Success).Select(m => m.Groups["path"].Value.Replace(@"\\", @"\")).Where(Directory.Exists));
        return list.Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
