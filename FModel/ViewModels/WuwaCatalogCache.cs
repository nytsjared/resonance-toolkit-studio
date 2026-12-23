// ---- WuWa catalog cache (our own code, not upstream FModel; see WUWA_INTEGRATION.md). ----
// The character picker's catalog (WuwaExtract.Roles.Catalog) and its icons, kept on disk per game build and asset language, so
// opening the picker again is instant instead of rereading the ConfigDB tables (the placed-entity table alone has 214k rows)
// and decoding ~2,000 icon textures. A game update changes the key (the pak files differ), a rule change in the catalog code
// bumps CodeVersion, and the picker's Refresh button throws every cached file away.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FModel.Settings;
using Newtonsoft.Json;
using WuwaExtract;

namespace FModel.ViewModels;

public static class WuwaCatalogCache
{
    /// <summary>Bump whenever Roles.Catalog's rules change (names, icons, entries), so caches written by older rules are rebuilt.</summary>
    private const int CodeVersion = 12;   // 12: no character heads as accessory icons; 11: accessory names; 10: a character only mentioned in dialogue; 9: a character's other form and characters only the dialogue names; 8: 2ndhalf texts, a blueprint in several archives listed once, mechs; 7: weapon parts named after their own weapon, culture-independent order; 2: NPC looks and prop owners; 3: blueprint meshes, Shipin owners, body_low; 4: names from model ids / blueprints, labels dropped; 5: a playable character keeps its own name on its monster model; 6: NPC and monster models with no blueprint

    private static string CacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FModel", "WuwaCatalog");
    /// <summary>One icon folder per game build (an update can redraw an icon under the same package name); the folders of
    /// older builds are removed the first time an icon of this build is written.</summary>
    private static string IconDirectory => _iconDirectory ??= Path.Combine(CacheDirectory, "icons", Key("icons"));
    private static string _iconDirectory;
    private static bool _oldIconsRemoved;

    /// <summary>The game's Paks folder for the selected game directory (...\Client\Content\Paks, else the directory itself).</summary>
    private static string PaksDirectory()
    {
        string game = UserSettings.Default.CurrentDir?.GameDirectory ?? "";
        string paks = Path.Combine(game, "Client", "Content", "Paks");
        if (Directory.Exists(paks)) return paks;
        paks = Path.Combine(game, "Content", "Paks");
        return Directory.Exists(paks) ? paks : game;
    }

    /// <summary>The game build as the exports stamp it ("steam build 123", "paks 2026-11-07"), or null.</summary>
    public static string GameVersion() => WuwaChainExport.GameVersionOfInstall();

    /// <summary>The cache key of the current game build, asset language and catalog code: the game version string and the
    /// name, size and write time of every pak (a launcher patch rewrites some, a Steam update all of them), the packs and
    /// patches downloaded into Saved\Resources included.</summary>
    public static string Key(string language)
    {
        var sb = new StringBuilder();
        sb.Append(GameVersion()).Append('|').Append(language).Append("|v").Append(CodeVersion);
        try
        {
            var paks = new DirectoryInfo(PaksDirectory());
            var packs = new DirectoryInfo(Path.Combine(paks.FullName, "..", "..", "Saved", "Resources"));
            if (packs.Exists)
                foreach (var f in packs.EnumerateFiles("*.pak", SearchOption.AllDirectories).OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
                    sb.Append('|').Append(Path.GetRelativePath(packs.FullName, f.FullName)).Append(':').Append(f.Length).Append(':').Append(f.LastWriteTimeUtc.Ticks);
            if (paks.Exists)
                foreach (var f in paks.EnumerateFiles("*.pak", SearchOption.AllDirectories).OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
                    sb.Append('|').Append(f.Name).Append(':').Append(f.Length).Append(':').Append(f.LastWriteTimeUtc.Ticks);
        }
        catch (Exception) { /* an unreadable folder: the key is the version and language alone */ }
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static string CatalogFile(string key) => Path.Combine(CacheDirectory, $"catalog_{key}.json");

    private sealed class Document
    {
        public string GameVersion;
        public string Language;
        public DateTime Written;
        public List<RoleEntry> Entries;
    }

    /// <summary>The cached catalog for this key, or null (none, or unreadable).</summary>
    public static List<RoleEntry> TryRead(string key)
    {
        try
        {
            string file = CatalogFile(key);
            if (!File.Exists(file)) return null;
            var doc = JsonConvert.DeserializeObject<Document>(File.ReadAllText(file));
            return doc?.Entries is { Count: > 0 } ? doc.Entries : null;
        }
        catch (Exception) { return null; }
    }

    public static void Write(string key, string language, IReadOnlyList<RoleEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            var doc = new Document { GameVersion = GameVersion(), Language = language, Written = DateTime.UtcNow, Entries = entries.ToList() };
            File.WriteAllText(CatalogFile(key), JsonConvert.SerializeObject(doc, Formatting.None));
        }
        catch (Exception) { /* the cache is only an optimisation */ }
    }

    /// <summary>The entry keys (type|package|name) of the newest cached catalog of an earlier game build in this language, or null
    /// when this computer has none (for "New in this version").</summary>
    public static HashSet<string> PreviousEntries(string currentKey, string language)
    {
        try
        {
            if (!Directory.Exists(CacheDirectory)) return null;
            string current = GameVersion();
            foreach (var f in new DirectoryInfo(CacheDirectory).EnumerateFiles("catalog_*.json").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                if (f.Name == $"catalog_{currentKey}.json") continue;
                var doc = JsonConvert.DeserializeObject<Document>(File.ReadAllText(f.FullName));
                if (doc?.Entries == null || doc.Language != language || doc.GameVersion == current) continue;
                return doc.Entries.Select(e => $"{e.Type}|{e.Setup ?? e.Blueprint ?? e.Folder}|{e.Name}").ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception) { }
        return null;
    }

    // ---------------------------------------------------------------- icons: one PNG per icon package (icons do not change within a build)

    private static string IconFile(string package) =>
        Path.Combine(IconDirectory, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(package.ToLowerInvariant()))) + ".png");

    public static byte[] TryReadIcon(string package)
    {
        try
        {
            string file = IconFile(package);
            return File.Exists(file) ? File.ReadAllBytes(file) : null;
        }
        catch (Exception) { return null; }
    }

    public static void WriteIcon(string package, byte[] png)
    {
        try
        {
            Directory.CreateDirectory(IconDirectory);
            if (!_oldIconsRemoved)
            {
                _oldIconsRemoved = true;
                var top = new DirectoryInfo(Path.Combine(CacheDirectory, "icons"));
                foreach (var f in top.GetFiles("*.png")) f.Delete();   // the single folder of earlier versions
                foreach (var d in top.GetDirectories()) if (!d.FullName.Equals(Path.GetFullPath(IconDirectory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) d.Delete(true);
            }
            File.WriteAllBytes(IconFile(package), png);
        }
        catch (Exception) { /* the cache is only an optimisation */ }
    }

    /// <summary>Throws the cached catalogs of this game build and the icons away (the picker's Clear cache): the next open
    /// rebuilds them. Catalogs of earlier builds stay, for "New in this version".</summary>
    public static void Clear()
    {
        try
        {
            if (!Directory.Exists(CacheDirectory)) return;
            string current = GameVersion();
            foreach (var f in Directory.EnumerateFiles(CacheDirectory, "catalog_*.json"))
            {
                string v = null;
                try { v = JsonConvert.DeserializeObject<Document>(File.ReadAllText(f))?.GameVersion; } catch (Exception) { }
                if (v == null || v == current) File.Delete(f);
            }
            if (Directory.Exists(IconDirectory)) Directory.Delete(IconDirectory, true);
        }
        catch (Exception) { /* a file in use: the catalog is overwritten by the next build anyway */ }
    }
}
