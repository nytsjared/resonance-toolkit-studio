// ---- WuWa World Asset Picker cache (our own code). ----
// The scene mesh catalog (WuwaExtract.SceneCatalog) per game build, kept on disk so the picker opens at once. A game update
// changes the key (the pak files differ); the catalog of the build before is kept as previous.json, which gives the picker's
// "New in this version". Favourites are a plain list of package paths.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WuwaExtract;
using ResonanceStudio.Base;

namespace ResonanceStudio.ViewModels;

public static class WuwaWorldAssetCache
{
    /// <summary>Bump whenever SceneCatalog's rules change, so catalogs written by older rules are rebuilt.</summary>
    private const int CodeVersion = 5;   // 5: Map_4 procedural maps under New Federation; 2: kits per folder; 3: a package in two archives listed once; 4: meshes from outside Scene/Assets

    private static string Dir => Path.Combine(StudioData.Local, "WuwaWorldAssets");
    private static string PreviousFile => Path.Combine(Dir, "previous.json");
    private static string FavouritesFile => Path.Combine(Dir, "favourites.json");

    public static string Key() => WuwaCatalogCache.Key("scene_assets_v" + CodeVersion);
    private static string CatalogFile(string key) => Path.Combine(Dir, $"catalog_{key}.json");

    public static List<SceneCatalog.Entry> TryRead(string key)
    {
        try
        {
            string f = CatalogFile(key);
            if (!File.Exists(f)) return null;
            // the entries straight from the file: the list is long, and as one text and one tree it took several times its size
            using var r = new JsonTextReader(new StreamReader(f));
            while (r.Read())
                if (r.TokenType == JsonToken.PropertyName && r.Depth == 1 && (string)r.Value == "entries")
                {
                    r.Read();
                    return new JsonSerializer { ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver() }
                        .Deserialize<List<SceneCatalog.Entry>>(r) is { Count: > 0 } l ? l : null;
                }
            return null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Writes the catalog of this key; a catalog of another key becomes previous.json first, but only when it is of
    /// another game build (a catalog rebuilt after a code change on the same build would otherwise wipe "New in this version").</summary>
    public static void Write(string key, List<SceneCatalog.Entry> entries, string gameVersion)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var older = new DirectoryInfo(Dir).GetFiles("catalog_*.json").Where(f => !f.Name.Equals(Path.GetFileName(CatalogFile(key)), StringComparison.OrdinalIgnoreCase))
                                              .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            if (older.Count > 0 && GameVersionOf(older[0].FullName) is { } ov && ov != gameVersion) File.Copy(older[0].FullName, PreviousFile, true);
            foreach (var f in older) f.Delete();
            File.WriteAllText(CatalogFile(key), SceneCatalog.ToJson(entries, gameVersion).ToString(Formatting.None), new UTF8Encoding(false));
        }
        catch (Exception) { /* the cache is only an optimisation */ }
    }

    private static string GameVersionOf(string file)
    {
        try
        {
            using var r = new JsonTextReader(new StreamReader(file));   // the header comes first: stop at game_version
            while (r.Read())
                if (r.TokenType == JsonToken.PropertyName && (string)r.Value == "game_version") return r.ReadAsString();
        }
        catch (Exception) { }
        return null;
    }

    /// <summary>The packages of the build before (previous.json), or null when there is none yet.</summary>
    public static HashSet<string> PreviousPackages()
    {
        try
        {
            if (!File.Exists(PreviousFile)) return null;
            var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var r = new JsonTextReader(new StreamReader(PreviousFile));
            while (r.Read())
                if (r.TokenType == JsonToken.PropertyName && r.Depth == 3 && (string)r.Value == "package" && r.ReadAsString() is { } p)
                    packages.Add(p);
            return packages.Count > 0 ? packages : null;
        }
        catch (Exception) { return null; }
    }

    public static void Clear()
    {
        try { foreach (var f in new DirectoryInfo(Dir).GetFiles("catalog_*.json")) f.Delete(); } catch (Exception) { }
    }

    public static HashSet<string> ReadFavourites()
    {
        try
        {
            return File.Exists(FavouritesFile)
                ? JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(FavouritesFile))?.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception) { return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
    }

    public static void WriteFavourites(IEnumerable<string> packages)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FavouritesFile, JsonConvert.SerializeObject(packages.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(), Formatting.Indented));
        }
        catch (Exception) { }
    }
}
