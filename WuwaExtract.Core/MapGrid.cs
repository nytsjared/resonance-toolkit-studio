using System.Diagnostics;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>A counts grid beside a map manifest, WW_Map_&lt;place&gt;_Grid.json: 16 m cells with the placements, lights,
/// effects and decals whose pivot lies in each, the meshes and materials those placements use, and how far the largest
/// of them reaches. The importer adds up the cells under a moving box instead of reading the whole manifest. Built from
/// the manifest while it is still in memory.</summary>
public static class MapGrid
{
    public const string Format = "wuwa.map_grid";
    public const int Version = 1;
    public const double CellCm = 1600;
    public const double KeptRadiusCm = 2500;   // a FastGeo placement at least this big (bounds sphere radius) is always kept

    sealed class Cell
    {
        public int Placements, Kept, Landscape, Lights, Effects, Decals; public double Reach;
        public readonly SortedSet<int> Meshes = new(), Materials = new();
    }

    static bool WaterPath(string p) => p != null && (p.Contains("/Water/", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(p) is { } n && (n.Contains("Water", StringComparison.OrdinalIgnoreCase) || n.Contains("Ocean", StringComparison.OrdinalIgnoreCase)
                                            || n.Contains("River", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Writes the grid beside the manifest; returns its path, or null when the manifest has no placements.</summary>
    public static string Write(JObject doc, List<string> spill, double[] meshRadius, string manifestPath, Action<string> log = null)
    {
        var sw = Stopwatch.StartNew();
        JToken Unspill(JToken t) => t is JValue { Value: string s } && spill != null && s.StartsWith(MapManifest.Ctx.SpillMark, StringComparison.Ordinal)
            ? JToken.Parse(spill[int.Parse(s.Substring(MapManifest.Ctx.SpillMark.Length), System.Globalization.CultureInfo.InvariantCulture)]) : t;
        var meshes = doc["meshes"] as JArray ?? new JArray();
        var materials = doc["materials"] as JArray ?? new JArray();
        var matIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < materials.Count; i++) if ((string)materials[i]["package"] is { } mp) matIndex.TryAdd(mp, i);

        // the materials a placement renders with: per mesh slot, the override when there is one, else the slot's own
        List<int> MaterialsOf(JObject e, int mesh)
        {
            var list = new List<int>();
            var slots = mesh >= 0 && mesh < meshes.Count ? meshes[mesh]["slots"] as JArray : null;
            var ov = e["override_materials"] as JArray;
            int n = Math.Max(slots?.Count ?? 0, ov?.Count ?? 0);
            for (int s = 0; s < n; s++)
            {
                var o = ov != null && s < ov.Count ? ov[s] : null;
                int? idx = o switch
                {
                    JValue { Type: JTokenType.Integer } v => (int)v,
                    JObject oo when oo["parent"]?.Type == JTokenType.Integer => (int)oo["parent"],
                    _ => null,
                };
                if (idx == null && slots != null && s < slots.Count && (string)slots[s]["material"] is { } sp && matIndex.TryGetValue(sp, out int si)) idx = si;
                if (idx is int k) list.Add(k);
            }
            return list;
        }

        // the pivots first (cm), then the grid around them and the box
        var items = new List<(double x, double y, int kind, int mesh, List<int> mats, bool kept, double reach)>();   // kind 0 placement, 1 landscape, 2 light, 3 effect, 4 decal
        static double[] Loc(JToken w) => (w?["location"] as JArray)?.ToObject<double[]>();
        static double MaxScale(JToken w) => (w?["scale"] as JArray)?.Select(x => Math.Abs((double)x)).DefaultIfEmpty(1).Max() ?? 1;
        double Radius(int mesh) => meshRadius != null && mesh >= 0 && mesh < meshRadius.Length ? meshRadius[mesh] : 0;
        bool KeptPlacement(string where, List<int> mats) =>
            where != null && where.Contains("WP_Grid_CustomSuperFar", StringComparison.Ordinal)
            || mats.Any(m => WaterPath((string)materials[m]["package"]));

        foreach (var e in (doc["components"] as JArray ?? new JArray()).OfType<JObject>())
        {
            if (e["mesh"]?.Type != JTokenType.Integer || Loc(e["world"]) is not { } p) continue;
            int mesh = (int)e["mesh"]; var mats = MaterialsOf(e, mesh);
            items.Add((p[0], p[1], 0, mesh, mats, KeptPlacement((string)e["id"], mats), Radius(mesh) * MaxScale(e["world"])));
        }
        foreach (var e in (doc["instances"] as JArray ?? new JArray()).OfType<JObject>())
        {
            int mesh = e["mesh"]?.Type == JTokenType.Integer ? (int)e["mesh"] : -1;
            var mats = MaterialsOf(e, mesh);
            bool kept = KeptPlacement((string)e["id"], mats);
            foreach (var t in (Unspill(e["transforms"]) as JArray ?? new JArray()).OfType<JObject>())
                if (Loc(t) is { } p) items.Add((p[0], p[1], 0, mesh, mats, kept, Radius(mesh) * MaxScale(t)));
        }
        foreach (var e in (doc["fastgeo"] as JArray ?? new JArray()).OfType<JObject>())
        {
            int mesh = e["mesh"]?.Type == JTokenType.Integer ? (int)e["mesh"] : -1;
            var b = e["world_bounds"] as JObject;
            double[] p = b?["Origin"] is JObject o ? new[] { (double)o["X"], (double)o["Y"] } : Loc(e["world"]);
            if (p == null) continue;
            double r = (double?)b?["SphereRadius"] ?? Radius(mesh) * MaxScale(e["world"]);
            var mats = MaterialsOf(e, mesh);
            items.Add((p[0], p[1], 0, mesh, mats, r >= KeptRadiusCm || KeptPlacement((string)e["container"], mats), r));
        }
        foreach (var e in (doc["landscape"] as JArray ?? new JArray()).OfType<JObject>())
            if (Loc(e["world"]) is { } p) items.Add((p[0], p[1], 1, -1, null, true, 0));
        foreach (var (key, kind) in new[] { ("lights", 2), ("effects", 3), ("decals", 4) })
            foreach (var e in (doc[key] as JArray ?? new JArray()).OfType<JObject>())
                if (Loc(e["world"]) is { } p) items.Add((p[0], p[1], kind, -1, null, false, 0));
        if (items.Count == 0) return null;

        // the origin: the box's min corner, moved out to the lowest pivot (cells reach beyond the box, and every placement
        // is counted once)
        var box = (doc["box"] as JArray)?.ToObject<double[]>();
        double minX = items.Min(i => i.x), minY = items.Min(i => i.y), maxX = items.Max(i => i.x), maxY = items.Max(i => i.y);
        if (box is { Length: 4 }) { minX = Math.Min(minX, box[0]); minY = Math.Min(minY, box[1]); maxX = Math.Max(maxX, box[2]); maxY = Math.Max(maxY, box[3]); }
        minX = Math.Floor(minX / CellCm) * CellCm; minY = Math.Floor(minY / CellCm) * CellCm;
        int cols = Math.Max(1, (int)Math.Floor((maxX - minX) / CellCm) + 1), rows = Math.Max(1, (int)Math.Floor((maxY - minY) / CellCm) + 1);

        var cells = new Dictionary<(int c, int r), Cell>();
        foreach (var it in items)
        {
            var key = ((int)Math.Floor((it.x - minX) / CellCm), (int)Math.Floor((it.y - minY) / CellCm));
            if (!cells.TryGetValue(key, out var cell)) cells[key] = cell = new Cell();
            switch (it.kind)
            {
                case 0:
                    cell.Placements++;
                    cell.Reach = Math.Max(cell.Reach, it.reach);
                    if (it.kept) { cell.Kept++; break; }
                    if (it.mesh >= 0) cell.Meshes.Add(it.mesh);
                    foreach (var m in it.mats) cell.Materials.Add(m);
                    break;
                case 1: cell.Landscape++; break;
                case 2: cell.Lights++; break;
                case 3: cell.Effects++; break;
                case 4: cell.Decals++; break;
            }
        }

        string gridPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, Path.GetFileNameWithoutExtension(manifestPath) + "_Grid.json");
        string tmp = gridPath + ".tmp";
        AtomicFile.Making(tmp); AtomicFile.Making(gridPath);
        using (var fs = new StreamWriter(tmp, false, new UTF8Encoding(false), 1 << 16))
        using (var w = new JsonTextWriter(fs))
        {
            w.WriteStartObject();
            void P(string n, object v) { w.WritePropertyName(n); w.WriteValue(v); }
            P("format", Format); P("version", Version);
            P("manifest", Path.GetFileName(manifestPath)); P("manifest_generated", (string)doc["generated"]);
            P("game_version", (string)doc["game_version"]); P("tool", "wuwa_extract");
            P("generated", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            P("note", "placements = instances (each one) + mesh components + FastGeo, counted at their pivot (FastGeo: bounds centre); " +
                      "kept = of those, the ones always kept: on a CustomSuperFar cell, a water material, or FastGeo with a bounds radius of at " +
                      $"least {KeptRadiusCm:0} cm; landscape = landscape components (not in placements); meshes and materials = indices into " +
                      "this file's tables (the manifest's own order), used by the placements that are not kept; reach_cm = the largest bounds " +
                      "radius x scale of a placement in the cell; every placement of the manifest is counted, whatever its data layer");
            w.WritePropertyName("origin_cm"); w.WriteStartArray(); w.WriteValue(minX); w.WriteValue(minY); w.WriteEndArray();
            P("cell_cm", CellCm); P("columns", cols); P("rows", rows); P("kept_radius_cm", KeptRadiusCm);
            w.WritePropertyName("meshes"); w.WriteStartArray();
            foreach (var m in meshes) w.WriteValue((string)m["object"] is { } on ? (string)m["package"] + ":" + on : (string)m["package"]);
            w.WriteEndArray();
            w.WritePropertyName("materials"); w.WriteStartArray();
            foreach (var m in materials) w.WriteValue((string)m["package"]);
            w.WriteEndArray();
            w.WritePropertyName("cells"); w.WriteStartArray();
            foreach (var ((c, r), cell) in cells.OrderBy(k => k.Key.r).ThenBy(k => k.Key.c))
            {
                w.WriteStartObject();
                P("c", c); P("r", r); P("placements", cell.Placements); P("kept", cell.Kept);
                if (cell.Landscape > 0) P("landscape", cell.Landscape);
                P("lights", cell.Lights); P("effects", cell.Effects); P("decals", cell.Decals); P("reach_cm", Math.Round(cell.Reach));
                w.WritePropertyName("meshes"); w.WriteStartArray(); foreach (var m in cell.Meshes) w.WriteValue(m); w.WriteEndArray();
                w.WritePropertyName("materials"); w.WriteStartArray(); foreach (var m in cell.Materials) w.WriteValue(m); w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        File.Move(tmp, gridPath, true);
        log?.Invoke($"map: counts grid {cols} x {rows} cells of {CellCm / 100:0} m, {cells.Count} with something, {items.Count(i => i.kind == 0)} placements -> {gridPath} " +
                    $"({new FileInfo(gridPath).Length / 1024} KB, {sw.Elapsed.TotalSeconds:F1} s)");
        return gridPath;
    }
}
