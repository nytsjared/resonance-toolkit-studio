using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>What the game's tables say about World Partition data layers:
/// db_datalayer.db `datalayerconfig` (Id, DataLayer, CnName, LevelId, InitLoad; field order from the game's
/// DataLayerConfig.js) and every `SwitchDataLayers` action of the quest, level-play and entity configs (which layer ids
/// one action loads and unloads). Layers swapped by one action replace each other; they are put in one group.</summary>
public static class DataLayerRules
{
    public sealed class Layer
    {
        public int Id; public string Name, CnName; public int LevelId; public bool InitLoad;
        public int LoadedBy, UnloadedBy;
        public readonly SortedSet<string> SwappedWith = new(StringComparer.Ordinal);
        public string Group;
    }

    public sealed class Rules
    {
        public readonly Dictionary<string, Layer> ByName = new(StringComparer.OrdinalIgnoreCase);
        public int Actions;
        public readonly List<string> Notes = new();
    }

    const string Db = "Client/Content/Aki/ConfigDB/";
    static readonly Regex LoadFirst = new(@"""SwitchDataLayers"",""Params"":\{""LoadDataLayers"":\[([0-9,]*)\],""UnloadDataLayers"":\[([0-9,]*)\]", RegexOptions.Compiled);
    static readonly Regex UnloadFirst = new(@"""SwitchDataLayers"",""Params"":\{""UnloadDataLayers"":\[([0-9,]*)\],""LoadDataLayers"":\[([0-9,]*)\]", RegexOptions.Compiled);

    static Rules cache;
    static readonly object Lock = new();

    const string EditorConfig = "Client/Content/Aki/Config/UniverseEditorConfig/";
    static readonly Dictionary<string, string> Folders = new() { ["db_questnodedata.db"] = "Quests", ["db_levelplaynodedata.db"] = "LevelPlays" };

    const byte SwitchDataLayers = 242;   // the action's number in the files' union of action kinds

    /// <summary>The "switch data layers" actions of a quest or level play file. An action is a table {1 its kind, 2 its data};
    /// this kind's data is {0 layers to load, 1 layers to unload}. The file is searched for such tables instead of being walked
    /// from its root, and only lists of known layers count.</summary>
    static IEnumerable<(List<int> load, List<int> unload)> SwitchActions(byte[] b, Func<int, bool> known)
    {
        int Field(int t, int i, int fields)
        {   // the place of a table's field, 0 = absent, -1 = no table here
            if (t < 4 || t + 4 > b.Length) return -1;
            long vt = (long)t - BitConverter.ToInt32(b, t);
            if (vt < 0 || vt + 4 > b.Length || vt % 2 != 0) return -1;
            int size = BitConverter.ToUInt16(b, (int)vt);
            if (size < 4 || size % 2 != 0 || size > 4 + 2 * fields || vt + size > b.Length) return -1;
            if (6 + 2 * i > size) return 0;
            int o = BitConverter.ToUInt16(b, (int)vt + 4 + 2 * i);
            return o == 0 ? 0 : t + o + 4 <= b.Length || i == 1 && t + o < b.Length ? t + o : -1;
        }
        List<int> Layers(int p)
        {
            var list = new List<int>();
            if (p == 0) return list;
            if (p < 0 || p % 4 != 0) return null;
            long v = p + (long)BitConverter.ToUInt32(b, p);
            if (v % 4 != 0 || v + 4 > b.Length) return null;
            uint n = BitConverter.ToUInt32(b, (int)v);
            if (n > 64 || v + 4 + 4 * n > b.Length) return null;
            for (int i = 0; i < n; i++) { int id = BitConverter.ToInt32(b, (int)v + 4 + 4 * i); if (!known(id)) return null; list.Add(id); }
            return list;
        }
        for (int t = 4; t + 4 <= b.Length; t += 4)
        {
            int kind = Field(t, 1, 3);
            if (kind <= 0 || b[kind] != SwitchDataLayers) continue;
            int data = Field(t, 2, 3);
            if (data <= 0 || data % 4 != 0) continue;
            long d = data + (long)BitConverter.ToUInt32(b, data);
            if (d % 4 != 0 || d + 4 > b.Length) continue;
            var load = Layers(Field((int)d, 0, 3)); var unload = Layers(Field((int)d, 1, 3));
            if (load != null && unload != null && load.Count + unload.Count > 0) yield return (load, unload);
        }
    }

    /// <summary>The config name of a world layer instance: DLIWA_DataLayerRuntime_Night -> DataLayerRuntime_Night.</summary>
    public static string ConfigName(string layer) => layer.StartsWith("DLIWA_") ? layer.Substring(6) : layer;
    /// <summary>A short name: DLIWA_DataLayerRuntime_DLTask_ZQ01 -> DLTask_ZQ01.</summary>
    public static string Short(string layer)
    {
        var s = ConfigName(layer);
        foreach (var p in new[] { "DataLayerRuntime_", "DataLayerEditor_", "DataLayerPlatform_" })
            if (s.StartsWith(p)) return s.Substring(p.Length);
        return s;
    }

    public static Rules Read(IFileProvider prov, Action<string> log = null)
    {
        lock (Lock)
        {
            if (cache != null) return cache;
            var r = new Rules();
            var byId = new Dictionary<int, Layer>();
            try
            {
                foreach (var (_, row) in Weapons.Table(prov, "db_datalayer.db", "datalayerconfig", "Id"))
                {
                    var l = new Layer { Id = row.Int(0), Name = row.Str(1), CnName = row.Str(2), LevelId = row.Int(3), InitLoad = row.Bool(4) };
                    if (l.Name == null) continue;
                    byId[l.Id] = l; r.ByName[l.Name] = l;
                }
            }
            catch (Exception e) { r.Notes.Add("db_datalayer.db not read: " + e.Message); }

            var partners = new Dictionary<int, HashSet<int>>();
            var unknown = new SortedSet<int>();
            foreach (var (db, sql) in new[]
                     {
                         ("db_questnodedata.db", "SELECT BinData FROM questnodedata"),
                         ("db_levelplaynodedata.db", "SELECT BinData FROM levelplaynodedata"),
                         ("db_level_entity.db", "SELECT BinData FROM levelentityconfig"),
                     })
            {
                try
                {
                    // from 4.0 on the quests and level plays are files of their own (FlatBuffers), not tables
                    if (Folders.TryGetValue(db, out var folder) && !prov.TryGetGameFile(Db + db, out _))
                    {
                        int before = r.Actions;
                        foreach (var path in prov.Files.Keys.Where(k => k.StartsWith(EditorConfig + folder + "/", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
                            if (prov.TrySaveAsset(path, out var file))
                                foreach (var (load, unload) in SwitchActions(file, byId.ContainsKey)) Add(load, unload);
                        if (r.Actions == before) r.Notes.Add($"{folder}: no data layer switches found (changed layout?)");
                        continue;
                    }
                    ModelNames.Rows(prov, Db + db, sql, rd =>
                    {
                        if (rd.IsDBNull(0) || rd.GetValue(0) is not byte[] b) return;
                        var s = Encoding.Latin1.GetString(b);
                        if (!s.Contains("SwitchDataLayers")) return;
                        foreach (Match m in LoadFirst.Matches(s)) Add(Ids(m.Groups[1].Value), Ids(m.Groups[2].Value));
                        foreach (Match m in UnloadFirst.Matches(s)) Add(Ids(m.Groups[2].Value), Ids(m.Groups[1].Value));
                    });
                }
                catch (Exception e) { r.Notes.Add($"{db} not read: {e.Message}"); }
            }

            void Add(List<int> load, List<int> unload)
            {
                r.Actions++;
                foreach (var i in load) if (byId.TryGetValue(i, out var l)) l.LoadedBy++; else unknown.Add(i);
                foreach (var i in unload) if (byId.TryGetValue(i, out var l)) l.UnloadedBy++; else unknown.Add(i);
                foreach (var a in load)
                    foreach (var u in unload)
                    {
                        if (!byId.ContainsKey(a) || !byId.ContainsKey(u)) continue;
                        (partners.TryGetValue(a, out var pa) ? pa : partners[a] = new()).Add(u);
                        (partners.TryGetValue(u, out var pu) ? pu : partners[u] = new()).Add(a);
                    }
            }
            static List<int> Ids(string s) => s.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();

            // groups: connected layers (swapped by one action, directly or through others); named after the first member
            var seen = new HashSet<int>();
            foreach (var start in partners.Keys.OrderBy(k => byId[k].Name, StringComparer.Ordinal))
            {
                if (!seen.Add(start)) continue;
                var members = new List<int> { start };
                for (int q = 0; q < members.Count; q++)
                    foreach (var p in partners[members[q]])
                        if (seen.Add(p)) members.Add(p);
                string g = Short(members.Select(m => byId[m].Name).Min(StringComparer.Ordinal));
                foreach (var m in members)
                {
                    byId[m].Group = g;
                    foreach (var p in partners[m]) byId[m].SwappedWith.Add(byId[p].Name);
                }
            }
            if (unknown.Count > 0) r.Notes.Add($"{unknown.Count} layer ids in switch actions are not in datalayerconfig: {string.Join(", ", unknown.Take(10))}");
            log?.Invoke($"data layers: {r.ByName.Count} configured, {r.Actions} switch actions in the quest / level configs, " +
                        $"{r.ByName.Values.Select(l => l.Group).Where(g => g != null).Distinct().Count()} groups of layers that replace each other");
            return cache = r;
        }
    }

    /// <summary>kind (base / time_of_day / quest / editor / distance / other) and group of a world layer instance.</summary>
    public static (string kind, string group, string note) Classify(string layer, bool activated, Rules rules)
    {
        string s = Short(layer), cfg = ConfigName(layer);
        rules.ByName.TryGetValue(cfg, out var info);
        if (cfg.StartsWith("DataLayerEditor_")) return ("editor", null, "editor-only layer");
        if (s is "Night" or "DayTime") return ("time_of_day", "time_of_day", "switched by the time of day in native code (no game script or table names it); day is 6:00-18:00 in the game's time conditions");
        if (s.StartsWith("DLTask_")) return ("quest", info?.Group, info == null ? "not in the game's data-layer table" : null);
        if (s is "SSuperFar" or "HLOD" or "GenerateHLOD" or "GenerateHLOD_Middle" or "GenerateHLOD_Small") return ("distance", null, null);
        if (s is "EncloseSpace" or "EncloseSpaceSub" or "EncloseSpaceRoom" or "EncloseSpaceSubRoom")
            return ("other", "enclose_space", "switched by the game when the player enters a cave or room: inside, EncloseSpace on and EncloseSpaceSub off; outside, the reverse");
        if (cfg.StartsWith("DataLayerPlatform_")) return ("other", "platform", "platform layer");
        if (s.StartsWith("HideIn")) return ("other", "quality", "hidden at a render-quality setting");
        if (activated) return ("base", null, null);
        return ("other", null, null);
    }

    public static JObject LayerJson(Layer l) => l == null ? null : new JObject
    {
        ["id"] = l.Id, ["level_id"] = l.LevelId, ["init_load"] = l.InitLoad, ["switch_loads"] = l.LoadedBy, ["switch_unloads"] = l.UnloadedBy,
        ["swapped_with"] = new JArray(l.SwappedWith.Select(x => "DLIWA_" + x)),
    };
}
