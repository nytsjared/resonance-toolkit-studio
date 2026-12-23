using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>A skin's effect swaps: the skin folder's DT_ReplaceEffect table names, row by row, an effect of the character
/// (OldEffect) and the skin's own effect that plays in its place (NewEffect). Run exports every new effect with what it
/// uses (systems, materials, textures) and writes &lt;skin folder&gt;/&lt;skin&gt;.ww_replace_effects.json:
/// { tool, skin, table, rows: [ { row, old, new } ] } with game packages (Client/Content/Aki/...).
/// The character's own effects come from the character's export; an importer swaps old for new by this table.</summary>
public static class SkinEffects
{
    public const string Suffix = ".ww_replace_effects.json";
    public const string TableName = "DT_ReplaceEffect";

    /// <summary>The skin folder of a skin entry: the folder holding its Model folder (from a mesh package), else null.</summary>
    public static string FolderOf(IEnumerable<string> meshes)
    {
        string m = meshes?.FirstOrDefault();
        int i = m?.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase) ?? -1;
        return i > 0 ? m.Substring(0, i) : null;
    }

    /// <summary>Exports the new effects of the skin folder's table and writes the swap file; null when the skin has no table.</summary>
    public static string Run(ChainExtractor ex, string exportRoot, string skinFolder, Action<string> log = null)
    {
        if (skinFolder == null) return null;
        string table = skinFolder.TrimEnd('/') + "/" + TableName;
        var exports = MapManifest.Packages.Read(ex.Provider, table);
        if (exports == null) { log?.Invoke($"skin effects: {skinFolder} has no {TableName} (the skin plays the character's own effects)"); return null; }
        var rows = new JArray();
        foreach (var dt in exports.OfType<JObject>())
            if (dt["Rows"] is JObject rs)
                foreach (var row in rs.Properties())
                {
                    string oldP = null, newP = null;
                    foreach (var f in (row.Value as JObject ?? new JObject()).Properties())
                    {
                        string p = Path(f.Value);
                        if (p == null) continue;
                        if (f.Name.StartsWith("OldEffect", StringComparison.OrdinalIgnoreCase)) oldP = p;
                        else if (f.Name.StartsWith("NewEffect", StringComparison.OrdinalIgnoreCase)) newP = p;
                    }
                    rows.Add(new JObject { ["row"] = row.Name, ["old"] = oldP, ["new"] = newP });
                }
        ex.Run(table, "<skin>");
        foreach (var n in rows.Select(r => (string)r["new"]).Where(n => n != null).Distinct(StringComparer.OrdinalIgnoreCase))
            ex.Run(n, table);
        string leaf = skinFolder.TrimEnd('/'); leaf = leaf.Substring(leaf.LastIndexOf('/') + 1);
        string path = System.IO.Path.Combine(exportRoot, (skinFolder.TrimEnd('/') + "/" + leaf + Suffix).Replace('/', System.IO.Path.DirectorySeparatorChar));
        var doc = new JObject
        {
            ["tool"] = "wuwa_extract", ["skin"] = skinFolder.TrimEnd('/'), ["table"] = table,
            ["note"] = "each row: the character's effect (old) and the skin's effect that plays in its place (new); game packages",
            ["rows"] = rows,
        };
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
        AtomicFile.WriteAllText(path, doc.ToString(Formatting.Indented));
        log?.Invoke($"skin effects: {rows.Count} swaps, {rows.Count(r => r["new"]?.Type == JTokenType.String)} new effects -> {path}");
        return path;
    }

    static string Path(JToken v)
    {
        string p = (string)v?["AssetPathName"] ?? (string)v?["ObjectPath"];
        if (string.IsNullOrEmpty(p) || p == "None") return null;
        p = Rules.Normalize(p, out _) ?? p;
        return MapManifest.StripIndex(p);
    }
}
