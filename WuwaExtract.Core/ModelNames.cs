using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>"Export Model Names": the add-on's English name tables, from the game's ConfigDB and file tree in the paks, written
/// into the export as Client/Content/Aki/WW_ModelNames.json and WW_MonsterNames.json.
/// A port of the extract_model_names.py script + the add-on's tools/build_model_names.py, and of
/// extract_monster_names.py + tools/build_monster_names.py, rule for rule, with two differences on purpose:
/// - only what the game says: the add-on's manual_names.csv / manual_monster_names.csv and the Rover overrides stay in the add-on;
/// - folders come from the paks, not from what happens to be exported, so every model the game has is covered.
/// Texts: en/lang_multi_text.db, with the 1sthalf / 2ndhalf tables' texts over it (it holds only asterisks for their keys).</summary>
public static class ModelNames
{
    public const string ModelFile = "Client/Content/Aki/WW_ModelNames.json", MonsterFile = "Client/Content/Aki/WW_MonsterNames.json";
    const string Aki = "Client/Content/Aki/";
    const string RoleInfoDb = Aki + "ConfigDB/db_role.db", PreloadDb = Aki + "ConfigDB/db_model_config_preload.db";
    static readonly string[] MonsterClasses = { "Boss", "Elite", "ElitePro", "Lord", "Ordinary", "OrdinaryPro", "Titan" };
    static readonly Encoding Latin1 = Encoding.Latin1;
    const RegexOptions CI = RegexOptions.CultureInvariant;
    const string W = "[A-Za-z0-9_]";   // Python's \w on bytes; the paths are ASCII

    public record Result(int Models, int Monsters, string ModelPath, string MonsterPath, Dictionary<string, int> Categories,
                         Dictionary<string, int> MonsterSources, List<string> Notes, Weapons.Result Weapons = null, Catalog.Result Catalog = null);

    // ---- the paks' folder tree (real case) ----
    sealed class Tree
    {
        readonly Dictionary<string, SortedSet<string>> dirs = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, List<string>> files = new(StringComparer.OrdinalIgnoreCase);   // dir -> package paths
        readonly HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        public Tree(IFileProvider prov, string root)
        {
            foreach (var gf in prov.Files.Values)
            {
                string p = gf.Path;
                if (!p.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                int last = p.LastIndexOf('/');
                string dir = p.Substring(0, last);
                if (p.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
                {
                    if (!files.TryGetValue(dir, out var l)) files[dir] = l = new List<string>();
                    l.Add(p.Substring(0, p.Length - ".uasset".Length));
                }
                string top = root.TrimEnd('/');
                while (dir.Length > top.Length && seen.Add(dir))   // walk up once per folder
                {
                    int s = dir.LastIndexOf('/');
                    string parent = dir.Substring(0, s), leaf = dir.Substring(s + 1);
                    if (!dirs.TryGetValue(parent, out var set)) dirs[parent] = set = new SortedSet<string>(StringComparer.Ordinal);
                    set.Add(leaf);
                    dir = parent;
                }
            }
        }
        /// <summary>The subfolders of a folder, sorted as Python's sorted(os.listdir()) sorts them.</summary>
        public IEnumerable<string> Dirs(string dir) => dirs.TryGetValue(dir.TrimEnd('/'), out var s) ? s : Enumerable.Empty<string>();
        public bool IsDir(string dir) => dirs.ContainsKey(dir.TrimEnd('/')) || files.ContainsKey(dir.TrimEnd('/'));
        public IEnumerable<string> Packages(string dir) => files.TryGetValue(dir.TrimEnd('/'), out var l) ? l : Enumerable.Empty<string>();
    }

    // ---- ConfigDB ----
    internal static void Rows(IFileProvider prov, string db, string sql, Action<Microsoft.Data.Sqlite.SqliteDataReader> row) => Cues.WithConnection(prov, db, con =>
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        using var rd = cmd.ExecuteReader();
        while (rd.Read()) row(rd);
    });
    static byte[] Blob(Microsoft.Data.Sqlite.SqliteDataReader rd, int i) => rd.IsDBNull(i) ? null : rd.GetValue(i) as byte[];

    /// <summary>MultiText Id -> Content, in table order (OccupationConfig keys are read in that order, as in Python).</summary>
    internal static (Dictionary<string, string> text, List<string> order, int fromFirstHalf) Texts(IFileProvider prov)
    {
        var text = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<string>();
        int extra = 0;
        foreach (var db in new[] { Roles.LangDb, Roles.LangDbFirstHalf, Roles.LangDbSecondHalf })
        {
            string path = string.Format(db, "en");
            if (!prov.TryGetGameFile(path, out _)) continue;
            bool first = db == Roles.LangDb;
            Rows(prov, path, "SELECT Id, Content FROM MultiText", rd =>
            {
                string k = rd.IsDBNull(0) ? null : rd.GetValue(0).ToString(), v = rd.IsDBNull(1) ? "" : rd.GetValue(1)?.ToString() ?? "";
                if (k == null) return;
                if (first) { if (!text.ContainsKey(k)) order.Add(k); text[k] = v; }
                else if (v.Length > 0) { if (!text.ContainsKey(k)) { order.Add(k); extra++; } text[k] = v; }
            });
        }
        return (text, order, extra);
    }
    static string T(Dictionary<string, string> text, string key) => key != null && text.TryGetValue(key, out var v) ? v ?? "" : "";

    /// <summary>The first JSON object from the first '{' on (Python's json.JSONDecoder().raw_decode), or null.</summary>
    static JObject FirstJson(string s)
    {
        int i = s.IndexOf('{');
        if (i < 0) return null;
        try
        {
            using var r = new JsonTextReader(new StringReader(s.Substring(i))) { DateParseHandling = DateParseHandling.None };
            return JToken.ReadFrom(r) as JObject;
        }
        catch (Exception) { return null; }
    }
    static JToken Get(JToken j, params string[] keys) { foreach (var k in keys) { if (j is not JObject o || !o.TryGetValue(k, out j)) return null; } return j; }
    static string S(JToken t) => t is JValue { Value: string s } ? s : "";

    record Template(long Id, byte[] Bytes, string Text);
    static List<Template> Templates(IFileProvider prov)
    {
        var list = new List<Template>();
        foreach (var t in EntityTemplates.Read(prov)) list.Add(new Template(t.Id, Encoding.UTF8.GetBytes(t.Text), t.Text));
        return list;
    }

    // =====================================================================================================================
    // Model names (extract_model_names.py + build_model_names.py)

    sealed class Row
    {
        public string Cat, Body, Folder, Model, Name = "";
        public object Id;          // long, or a string ("" or "id/id/id"), as in the Python rows
        public string Owner = "";  // folder_owner
    }

    static readonly Regex RoleAbp = new($"/Character/Role/({W}+)/({W}+)/({W}+)/", CI);
    static readonly Regex WeaponPath = new($"/Character/Weapon/({W}+)/({W}+)/({W}+)/Model/", CI);
    static readonly Regex NpcMesh = new($"/Character/NPC/({W}+)/Function/({W}+)/", CI);
    static readonly Regex RoleNpcPath = new($"/NPC/RoleNPC/({W}+)/({W}+)/", CI);
    static readonly Regex TidName = new($"\"TidName\":\"({W}+)\"", CI);
    static readonly Regex RoleSkip = new(@"^(Base|Test|RBF|Gameplay|Seq|Common|ABP|Role_Lowest|NivoraRobot)|(^|_)(PiaoRouge)$|^(Dark|Thunder|Wind)(Nvzhu|Nanzhu)", RegexOptions.IgnoreCase | CI);
    static readonly Regex RoleVariant = new(@"(_(Lifu|Story|FP|Skin|Motor_Story))$|(Shen)$|GD$", RegexOptions.IgnoreCase | CI);
    static readonly Regex NpcVariant = new(@"(_Special|_\d\d)$", CI);

    static int CmpId(object a, object b) => (a, b) switch
    {
        (long x, long y) => x.CompareTo(y),
        (string x, string y) => string.CompareOrdinal(x, y),
        (long, _) => -1,
        _ => 1,
    };

    static List<Row> ModelRows(IFileProvider prov, Dictionary<string, string> text, List<string> textOrder, List<Template> templates, Tree tree, List<string> notes)
    {
        var rows = new List<Row>();
        Rows(prov, RoleInfoDb, "SELECT Id, BinData FROM roleinfo", rd =>
        {
            var b = Blob(rd, 1); if (b == null) return;
            long i = Convert.ToInt64(rd.GetValue(0));
            var m = RoleAbp.Match(Latin1.GetString(b));
            if (m.Success) rows.Add(new Row { Cat = "Resonator", Id = i, Body = m.Groups[1].Value, Folder = m.Groups[2].Value, Model = m.Groups[3].Value, Name = T(text, $"RoleInfo_{i}_Name") });
        });
        Rows(prov, PreloadDb, "SELECT Id, BinData FROM modelconfigpreload", rd =>
        {
            var b = Blob(rd, 1); if (b == null) return;
            long i = Convert.ToInt64(rd.GetValue(0));
            foreach (Match m in WeaponPath.Matches(Latin1.GetString(b)))
                rows.Add(new Row { Cat = "Weapon", Id = i, Body = m.Groups[1].Value, Folder = m.Groups[2].Value, Model = m.Groups[3].Value, Name = T(text, $"WeaponConf_{i}_WeaponName") });
        });
        foreach (var t in templates)
        {
            if (t.Bytes == null || !t.Text.Contains("/NPC/") || !t.Text.Contains("/Function/")) continue;
            var j = FirstJson(t.Text); if (j == null) continue;
            var npcModel = Get(j, "ModelComponent", "ModelType", "NpcModel");
            string mesh = npcModel is JObject nm ? S(nm["Mesh"]) : "";
            var m = NpcMesh.Match(mesh);
            if (m.Success)
                rows.Add(new Row { Cat = "NPC", Id = t.Id, Body = m.Groups[1].Value, Folder = m.Groups[2].Value, Model = m.Groups[2].Value, Name = T(text, S(Get(j, "BaseInfoComponent", "TidName"))) });
        }

        // RoleNPC: Character/NPC/RoleNPC/<Body>/<Folder>; name = OccupationConfig_<folder>_Name, else the Resonator row of the
        // same folder (when it has one name), else the majority TidName of the templates whose path is in that folder
        var occ = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var k in textOrder)
            if (k.StartsWith("OccupationConfig_", StringComparison.Ordinal) && k.EndsWith("_Name", StringComparison.Ordinal) && k.Length >= "OccupationConfig__Name".Length)
                occ[k.Substring("OccupationConfig_".Length, k.Length - "OccupationConfig_".Length - "_Name".Length).ToLowerInvariant()] = text[k];
        var resByFolder = rows.Where(r => r.Cat == "Resonator" && r.Name.Length > 0).GroupBy(r => r.Folder.ToLowerInvariant())
                              .Select(g => (g.Key, names: g.Select(r => r.Name).Distinct().ToList())).Where(g => g.names.Count == 1)
                              .ToDictionary(g => g.Key, g => g.names[0]);
        var tidCounts = new Dictionary<string, Dictionary<string, int>>();
        foreach (var t in templates)
        {
            if (t.Bytes == null || !t.Text.Contains("/NPC/RoleNPC/")) continue;
            var mm = RoleNpcPath.Match(t.Text); var tm = TidName.Match(t.Text);
            if (mm.Success && tm.Success && T(text, tm.Groups[1].Value).Length > 0)
            {
                var c = tidCounts.TryGetValue(mm.Groups[2].Value.ToLowerInvariant(), out var cc) ? cc : tidCounts[mm.Groups[2].Value.ToLowerInvariant()] = new Dictionary<string, int>();
                string n = text[tm.Groups[1].Value];
                c[n] = c.GetValueOrDefault(n) + 1;
            }
        }
        var tidByFolder = new Dictionary<string, string>();
        foreach (var (f, c) in tidCounts)
        {   // Counter.most_common: by count, ties in first-seen order (Dictionary keeps insertion order here: no removals)
            var top = c.Select((kv, idx) => (kv.Key, kv.Value, idx)).OrderByDescending(x => x.Value).ThenBy(x => x.idx).Take(2).ToList();
            if (top.Count == 1 || top[0].Value > top[1].Value) tidByFolder[f] = top[0].Key;
        }
        const string RoleNpcRoot = Aki + "Character/NPC/RoleNPC";
        int rnTotal = 0, rnNamed = 0;
        foreach (var body in tree.Dirs(RoleNpcRoot))
        {
            if (body == "ABP_Gameplay") continue;
            foreach (var folder in tree.Dirs(RoleNpcRoot + "/" + body))
            {
                rnTotal++;
                string k = folder.ToLowerInvariant();
                string nm = occ.TryGetValue(k, out var a) ? a : resByFolder.TryGetValue(k, out var b) ? b : tidByFolder.TryGetValue(k, out var c) ? c : "";
                if (nm.Length > 0) { rnNamed++; rows.Add(new Row { Cat = "RoleNPC", Id = "", Body = body, Folder = folder, Model = folder, Name = nm }); }
            }
        }
        notes.Add($"RoleNPC folders {rnTotal}, named {rnNamed}");

        // Role folders: every character folder gets a row; name via OccupationConfig, the RoleNPC row of the same folder, or
        // the base folder (variant suffix stripped)
        const string RoleRoot = Aki + "Character/Role";
        var rolenpc = new Dictionary<string, string>();
        foreach (var r in rows.Where(r => r.Cat == "RoleNPC")) rolenpc[r.Folder.ToLowerInvariant()] = r.Name;
        (string src, string name)? Lookup(string f)
        {
            string k = f.ToLowerInvariant();
            if (occ.TryGetValue(k, out var o) && o.Length > 0) return ("OccupationConfig", o);
            if (rolenpc.TryGetValue(k, out var n) && n.Length > 0) return ("RoleNPC name", n);
            return null;
        }
        foreach (var body in tree.Dirs(RoleRoot))
        {
            if (body.StartsWith("Common", StringComparison.Ordinal) || body.StartsWith("Role_Lowest", StringComparison.Ordinal)) continue;
            foreach (var f in tree.Dirs(RoleRoot + "/" + body))
            {
                if (RoleSkip.IsMatch(f)) continue;
                var cur = rows.Where(r => r.Cat == "Resonator" && r.Body.Equals(body, StringComparison.OrdinalIgnoreCase) && r.Folder.Equals(f, StringComparison.OrdinalIgnoreCase)).ToList();
                if (cur.Any(r => r.Name.Length > 0) || rows.Any(r => r.Cat == "Resonator" && r.Folder.Equals(f, StringComparison.OrdinalIgnoreCase) && r.Name.Length > 0)) continue;
                var hit = Lookup(f);
                if (hit == null)
                {
                    string bse = RoleVariant.Replace(f, "");
                    if (bse != f && Lookup(bse) is { } b2) hit = ($"variant of {bse} via {b2.src}", b2.name);
                }
                if (cur.Count > 0) foreach (var r in cur) r.Name = hit?.name ?? "";
                else rows.Add(new Row { Cat = "Resonator", Id = "", Body = body, Folder = f, Model = f, Name = hit?.name ?? "" });
                if (hit != null) notes.Add($"role folder {body}/{f}: {hit.Value.name} ({hit.Value.src})");
            }
        }

        // Function NPC folders still without a named row: any template whose bytes name the folder (typically a montage path)
        const string NpcRoot = Aki + "Character/NPC";
        var need = new Dictionary<string, string>(StringComparer.Ordinal);   // folder -> body; later bodies win, as in the dict
        var needOrder = new List<string>();
        var haveNpc = rows.Where(r => r.Cat == "NPC" && r.Name.Length > 0).Select(r => r.Folder).ToHashSet(StringComparer.Ordinal);
        foreach (var b in tree.Dirs(NpcRoot))
        {
            if (!tree.IsDir(NpcRoot + "/" + b + "/Function")) continue;
            foreach (var f in tree.Dirs(NpcRoot + "/" + b + "/Function"))
                if (!haveNpc.Contains(f)) { if (!need.ContainsKey(f)) needOrder.Add(f); need[f] = b; }
        }
        var found = needOrder.ToDictionary(f => f, f => new Dictionary<string, List<long>>(), StringComparer.Ordinal);
        foreach (var t in templates)
        {
            if (t.Bytes == null) continue;
            string latin = null, name = null; bool tidDone = false;
            foreach (var f in needOrder)
            {
                latin ??= Latin1.GetString(t.Bytes);
                if (!latin.Contains(f, StringComparison.Ordinal)) continue;
                if (!tidDone) { var tm = TidName.Match(t.Text); name = tm.Success ? T(text, tm.Groups[1].Value) : ""; tidDone = true; }
                if (name.Length > 0) { if (!found[f].TryGetValue(name, out var ids)) found[f][name] = ids = new List<long>(); ids.Add(t.Id); }
            }
        }
        var unnamedNpc = new List<string>();
        foreach (var f in needOrder)
        {
            rows.RemoveAll(r => r.Cat == "NPC" && r.Folder == f);
            var names = found[f];
            if (names.Count > 0)
                rows.Add(new Row { Cat = "NPC", Id = string.Join("/", names.Values.SelectMany(v => v).Distinct().OrderBy(x => x).Take(3)), Body = need[f], Folder = f, Model = f,
                                   Name = string.Join(" / ", names.Keys.OrderBy(x => x, StringComparer.Ordinal)) });
            else { rows.Add(new Row { Cat = "NPC", Id = "", Body = need[f], Folder = f, Model = f }); unnamedNpc.Add(f); }
        }
        if (unnamedNpc.Count > 0) notes.Add("Function NPC folders without a name: " + string.Join(", ", unnamedNpc.OrderBy(x => x, StringComparer.Ordinal)));
        // variants of a named NPC folder (NH_FemaleM_088_Special -> NH_FemaleM_088)
        var npc = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in rows.Where(r => r.Cat == "NPC" && r.Name.Length > 0)) npc[r.Folder] = r.Name;
        foreach (var r in rows.Where(r => r.Cat == "NPC" && r.Name.Length == 0))
            if (npc.TryGetValue(NpcVariant.Replace(r.Folder, ""), out var vn)) r.Name = vn;

        // sort (category, body, folder, id), stable
        rows = rows.OrderBy(r => r.Cat, StringComparer.Ordinal).ThenBy(r => r.Body, StringComparer.Ordinal).ThenBy(r => r.Folder, StringComparer.Ordinal)
                   .ThenBy(r => r.Id, Comparer<object>.Create(CmpId)).ToList();

        // folder_owner: yes = the row's character owns the folder (or the folder is not shared); no = borrows another's model
        static string N(string x) => Regex.Replace(x.ToLowerInvariant(), "[^a-z]", "");
        var owner = new Dictionary<string, string>(occ);
        foreach (var r in rows) if (r.Cat == "RoleNPC" && r.Name.Length > 0) owner.TryAdd(r.Folder.ToLowerInvariant(), r.Name);
        var namesOf = new Dictionary<string, HashSet<string>>();
        foreach (var r in rows.Where(r => r.Cat == "Resonator" && r.Name.Length > 0))
            (namesOf.TryGetValue(r.Folder.ToLowerInvariant(), out var s) ? s : namesOf[r.Folder.ToLowerInvariant()] = new HashSet<string>()).Add(r.Name);
        foreach (var r in rows)
        {
            if (r.Cat != "Resonator" || r.Name.Length == 0) { r.Owner = r.Name.Length > 0 ? "yes" : ""; continue; }
            if (namesOf[r.Folder.ToLowerInvariant()].Count < 2) { r.Owner = "yes"; continue; }
            if (!owner.TryGetValue(r.Folder.ToLowerInvariant(), out var o)) { r.Owner = "unknown"; continue; }
            r.Owner = N(r.Name).Contains(N(o)) || N(o).Contains(N(r.Name)) ? "yes" : "no";
            if (r.Owner == "no") notes.Add($"{r.Name} borrows the {r.Folder} model of {o}: not keyed by it");
        }
        foreach (var r in rows.Where(r => r.Owner == "unknown")) notes.Add($"{r.Name}: {r.Folder} is shared with no known owner: not keyed by it");
        return rows;
    }

    /// <summary>build_model_names.py's build(), without its OVERRIDES (the Rovers; those stay in the add-on).</summary>
    static (JObject names, Dictionary<string, int> categories) BuildModel(List<Row> rows)
    {
        var names = new Dictionary<string, List<string>>();
        var order = new List<string>();
        var cats = new Dictionary<string, int>();
        var named = rows.Where(r => r.Name.Length > 0 && r.Owner != "no" && r.Owner != "unknown").ToList();
        foreach (var r in named)
        {
            string k = r.Model.ToLowerInvariant();
            if (!names.ContainsKey(k)) { names[k] = new List<string>(); order.Add(k); cats[r.Cat] = cats.GetValueOrDefault(r.Cat) + 1; }
            if (!names[k].Contains(r.Name)) names[k].Add(r.Name);
        }
        var byFolder = new Dictionary<string, List<string>>(); var folderOrder = new List<string>();
        foreach (var r in named)
        {
            string k = (r.Folder ?? "").ToLowerInvariant();
            if (k.Length == 0 || names.ContainsKey(k)) continue;
            if (!byFolder.ContainsKey(k)) { byFolder[k] = new List<string>(); folderOrder.Add(k); }
            if (!byFolder[k].Contains(r.Name)) byFolder[k].Add(r.Name);
        }
        var o = new JObject();
        foreach (var k in order) o[k] = new JArray(names[k]);
        foreach (var k in folderOrder) o[k] = new JArray(byFolder[k]);
        return (o, cats);
    }

    /// <summary>NPC Function folders: the name most of the entities placed in the maps show (PlacedEntities: their own
    /// TidName over the template's; more than half, placeholders left out) goes first under the folder's key (added when the
    /// folder has none). The templates alone give BP_NH_MaleM_174 "S.I.G.M.A." (a copied template); its placed entity is
    /// "Arsenio".</summary>
    static void PlacedNpcNames(IFileProvider prov, Dictionary<string, string> text, JObject names, List<string> notes)
    {
        var byFolder = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in PlacedEntities.Read(prov))
        {
            string n = T(text, p.TidName);
            if (n.Length == 0) continue;
            var m = NpcMesh.Match(p.MeshPath ?? "");
            if (!m.Success) m = NpcMesh.Match(p.BlueprintPath ?? "");
            if (!m.Success) continue;
            (byFolder.TryGetValue(m.Groups[2].Value, out var l) ? l : byFolder[m.Groups[2].Value] = new List<string>()).Add(n);
        }
        foreach (var (folder, list) in byFolder.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            string top = PlacedEntities.Majority(list);
            if (top == null) continue;
            string k = folder.ToLowerInvariant();
            if (names[k] is JArray arr)
            {
                if ((string)arr[0] == top) continue;
                notes.Add($"placed NPC {folder}: {top} (before: {string.Join(", ", arr.Select(x => (string)x))})");
                foreach (var x in arr.Where(x => (string)x == top).ToList()) x.Remove();
                arr.Insert(0, top);
            }
            else { names[k] = new JArray(top); notes.Add($"placed NPC {folder}: {top} (new key)"); }
        }
    }

    // =====================================================================================================================
    // Monster names (extract_monster_names.py + build_monster_names.py)

    static readonly Regex MonPath = new($"/Character/(?:Monster|Kpose)/({W}+)/({W}+)[/.]", CI);
    static readonly Regex Stem = new(@"md?\d+.*$", RegexOptions.IgnoreCase | CI);

    static (JObject names, JObject sources, Dictionary<string, int> counts) BuildMonsters(IFileProvider prov, Dictionary<string, string> text, List<Template> templates, Tree tree, List<string> notes)
    {
        var rows = new Dictionary<(string cls, string folder), SortedSet<string>>();
        void Add(string cls, string folder, string name)
        {
            if (!rows.TryGetValue((cls, folder), out var s)) rows[(cls, folder)] = s = new SortedSet<string>(StringComparer.Ordinal);
            if (name.Length > 0) s.Add(name);
        }
        Rows(prov, Roles.MonsterInfoDb, "SELECT Id, BinData FROM monsterinfo", rd =>
        {
            var b = Blob(rd, 1); if (b == null) return;
            string name = T(text, $"MonsterInfo_{Convert.ToInt64(rd.GetValue(0))}_Name");
            foreach (Match m in MonPath.Matches(Latin1.GetString(b))) Add(m.Groups[1].Value, m.Groups[2].Value, name);
        });
        Rows(prov, Roles.HandbookDb, "SELECT Id, BinData FROM monsterhandbook", rd =>
        {
            var b = Blob(rd, 1); if (b == null) return;
            string name = T(text, $"MonsterInfo_{Convert.ToInt64(rd.GetValue(0))}_Name");
            foreach (Match m in MonPath.Matches(Latin1.GetString(b))) Add(m.Groups[1].Value, m.Groups[2].Value, name);
        });
        foreach (var t in templates)
        {
            if (t.Bytes == null || !t.Text.Contains("/Character/Monster/")) continue;
            var j = FirstJson(t.Text); if (j == null) continue;
            string name = T(text, S(Get(j, "BaseInfoComponent", "TidName")));
            foreach (Match m in MonPath.Matches(t.Text)) Add(m.Groups[1].Value, m.Groups[2].Value, name);
        }
        var sorted = rows.OrderBy(kv => kv.Key.cls, StringComparer.Ordinal).ThenBy(kv => kv.Key.folder, StringComparer.Ordinal).ToList();
        var exact = new Dictionary<string, string>();
        foreach (var (key, names) in sorted) if (names.Count > 0) exact[key.folder.ToLowerInvariant()] = string.Join(" | ", names);
        static string StemOf(string f) => Stem.Replace(f, "", 1).ToLowerInvariant();
        var sib = new Dictionary<string, HashSet<string>>();
        foreach (var (key, names) in sorted)
            foreach (var n in names)
                if (!n.StartsWith("Phantom:", StringComparison.Ordinal) && !n.StartsWith("Nightmare:", StringComparison.Ordinal))
                    (sib.TryGetValue(StemOf(key.folder), out var s) ? s : sib[StemOf(key.folder)] = new HashSet<string>()).Add(n);

        // the models: monster folders with a skeletal / static mesh in Model/ (up to two folders down)
        var outNames = new JObject(); var outSources = new JObject(); var counts = new Dictionary<string, int>();
        int folders = 0, noMesh = 0;
        foreach (var cls in MonsterClasses)
        {
            string croot = Aki + "Character/Monster/" + cls;
            foreach (var fo in tree.Dirs(croot))
            {
                folders++;
                if (!HasMesh(prov, tree, croot + "/" + fo + "/Model")) { noMesh++; continue; }
                string k = fo.ToLowerInvariant(), name, src;
                var st = sib.GetValueOrDefault(StemOf(fo)) ?? new HashSet<string>();
                if (exact.TryGetValue(k, out var e)) (name, src) = (e, "exact");
                else if (exact.TryGetValue(k + "_1", out var e1) && e1.StartsWith("Nightmare: ", StringComparison.Ordinal)) (name, src) = (e1.Substring("Nightmare: ".Length), "inferred (from _1 Nightmare variant)");
                else if (st.Count == 1) (name, src) = (st.First(), "inferred (variant sibling)");
                else if (st.Count > 1) (name, src) = ("", "ambiguous: " + string.Join(" / ", st.OrderBy(x => x, StringComparer.Ordinal)));
                else (name, src) = ("", "none");
                counts[src.Split(' ')[0].TrimEnd(':')] = counts.GetValueOrDefault(src.Split(' ')[0].TrimEnd(':')) + 1;
                if (name.Length == 0) { notes.Add($"monster {cls}/{fo}: no name ({src})"); continue; }
                if (outNames[k] is JArray arr) { if (!arr.Any(x => (string)x == name)) arr.Add(name); }
                else { outNames[k] = new JArray(name); outSources[k] = src; }
            }
        }
        notes.Add($"monster folders {folders}, without a mesh {noMesh}");
        return (outNames, outSources, counts);
    }

    static bool HasMesh(IFileProvider prov, Tree tree, string model)
    {
        if (!tree.IsDir(model)) return false;
        var pkgs = tree.Packages(model)
            .Concat(tree.Dirs(model).SelectMany(a => tree.Packages(model + "/" + a)
                .Concat(tree.Dirs(model + "/" + a).SelectMany(b => tree.Packages(model + "/" + a + "/" + b)))));
        foreach (var p in pkgs)
        {
            try
            {
                var pkg = prov.LoadPackage(p + ".uasset");
                IEnumerable<string> classes = pkg switch
                {
                    Package lp => lp.ExportMap.Select(e => e.ClassIndex?.ResolvedObject?.Name.Text),
                    IoPackage io => io.ExportMap.Select(e => io.ResolveObjectIndex(e.ClassIndex)?.Name.Text),
                    _ => Enumerable.Empty<string>(),
                };
                if (classes.Any(c => c is "SkeletalMesh" or "StaticMesh")) return true;
            }
            catch (Exception) { }
        }
        return false;
    }

    // =====================================================================================================================
    // Monster blueprint names: the variants that have no Model folder of their own (Kernel Puppet 00101-00601 draw
    // 00001's mesh with their own materials) are named per blueprint, not per folder.

    /// <summary>{blueprint package (Client/Content/Aki/..., lower case): [names]} for every blueprint under
    /// Character/Monster/ or Character/NPC/Monster/ that an entity template spawns: the template's model id
    /// (ModelComponent.ModelType.ModelId) -> db_model_config_preload field 1 (the blueprint class), named by the template's
    /// BaseInfoComponent.TidName. The names a blueprint's templates give, most used first, ties in ordinal order.</summary>
    static JObject BlueprintNames(IFileProvider prov, Dictionary<string, string> text, List<Template> templates, List<string> notes)
    {
        var bpOf = new Dictionary<long, string>();
        Rows(prov, PreloadDb, "SELECT Id, BinData FROM modelconfigpreload", rd =>
        {
            var b = Blob(rd, 1); if (b == null || b.Length < 8) return;
            string path;
            try { path = Cues.Str(b, (int)Cues.U32(b, 0), 1); } catch (Exception) { return; }
            string bp = path == null ? null : Rules.Normalize(path, out _);
            if (bp != null) bpOf[Convert.ToInt64(rd.GetValue(0))] = bp;
        });
        var counts = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var t in templates)
        {
            if (t.Bytes == null || !t.Text.Contains("\"ModelId\"")) continue;
            var j = FirstJson(t.Text); if (j == null) continue;
            if (Get(j, "ModelComponent", "ModelType", "ModelId") is not JValue { Type: JTokenType.Integer } id) continue;
            if (!bpOf.TryGetValue(Convert.ToInt64(id.Value), out var bp)) continue;
            string low = bp.ToLowerInvariant();
            if (!low.StartsWith("client/content/aki/character/monster/") && !low.StartsWith("client/content/aki/character/npc/monster/")) continue;
            string name = T(text, S(Get(j, "BaseInfoComponent", "TidName")));
            if (name.Length == 0) continue;
            if (!counts.TryGetValue(low, out var c)) counts[low] = c = new Dictionary<string, int>(StringComparer.Ordinal);
            c[name] = c.GetValueOrDefault(name) + 1;
        }
        var o = new JObject();
        foreach (var (bp, c) in counts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            o[bp] = new JArray(c.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key));
        notes.Add($"monster blueprints named by their templates: {o.Count}");
        return o;
    }

    // =====================================================================================================================

    /// <summary>Writes WW_ModelNames.json and WW_MonsterNames.json below exportRoot.</summary>
    /// <param name="language">The ConfigDB language folder of the catalog's names (Roles.LanguageFolder; the name tables are English).</param>
    public static Result Run(IFileProvider prov, string exportRoot, Action<string> log, string gameVersion = null, string language = "en", CancellationToken cancel = default)
    {
        var notes = new List<string>();
        log?.Invoke("model names: reading the text, role, preload, template, monster and handbook tables ...");
        var (text, order, extra) = Texts(prov);
        if (extra > 0) notes.Add($"{extra} texts only in the lang_multi_text half tables");
        var templates = Templates(prov);
        var tree = new Tree(prov, Aki + "Character/");
        var rows = ModelRows(prov, text, order, templates, tree, notes);
        var (names, cats) = BuildModel(rows);
        PlacedNpcNames(prov, text, names, notes);
        var (mnames, msources, mcounts) = BuildMonsters(prov, text, templates, tree, notes);
        var nameSources = ModelFolderNames(prov, names, mnames, msources, notes);   // the remaining model folders by their models
        string generated = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var model = new JObject { ["format"] = "wuwa.model_names", ["version"] = 1, ["game_version"] = gameVersion, ["generated"] = generated, ["names"] = names, ["name_sources"] = nameSources };
        var blueprints = BlueprintNames(prov, text, templates, notes);
        var monster = new JObject { ["format"] = "wuwa.monster_names", ["version"] = 1, ["game_version"] = gameVersion, ["generated"] = generated, ["names"] = mnames, ["sources"] = msources, ["blueprints"] = blueprints };
        string mp = Write(exportRoot, ModelFile, model), sp = Write(exportRoot, MonsterFile, monster);
        foreach (var n in notes) log?.Invoke("model names: " + n);
        log?.Invoke($"model names: {names.Count} keys -> {mp}; {mnames.Count} monster folders -> {sp}");
        Weapons.Result weapons = null;   // WW_Weapons.json comes with the name tables
        try { weapons = Weapons.Run(prov, exportRoot, log, gameVersion); }
        catch (Exception x) { log?.Invoke($"weapons: failed: {x.GetType().Name}: {x.Message}"); }
        Catalog.Result catalog = null;   // WW_Catalog.json + the icons of exported models
        try { catalog = Catalog.Write(prov, exportRoot, language, gameVersion, log, cancel); }
        catch (OperationCanceledException) { throw; }
        catch (Exception x) { log?.Invoke($"catalog: failed: {x.GetType().Name}: {x.Message}"); }
        try { VehicleDiy.Run(prov, exportRoot, log, gameVersion, language, cancel); }
        catch (OperationCanceledException) { throw; }
        catch (Exception x) { log?.Invoke($"vehicle DIY: failed: {x.GetType().Name}: {x.Message}"); }
        try { MechDiy.Run(prov, exportRoot, log, gameVersion, cancel); }
        catch (OperationCanceledException) { throw; }
        catch (Exception x) { log?.Invoke($"mech: failed: {x.GetType().Name}: {x.Message}"); }
        try { CharacterAccessories.Run(prov, exportRoot, log, gameVersion, language, cancel); }   // WW_CharacterAccessories.json + assets
        catch (OperationCanceledException) { throw; }
        catch (Exception x) { log?.Invoke($"character accessories: failed: {x.GetType().Name}: {x.Message}"); }
        return new Result(names.Count, mnames.Count, mp, sp, cats, mcounts, notes, weapons, catalog);
    }

    /// <summary>Names for the Character/**/&lt;folder&gt;/Model folders no rule above keyed (one-file NPCs, monster parts and summons,
    /// props): Roles.ModelNamesFromTables over the folder's meshes, the folder's own mesh first. A folder below Character/Monster
    /// goes into the monster table (mnames + msources, source "model id"), when that has no name for it; any other into names
    /// (key = the folder name, lower case). Returns {key: source} of what went into names.</summary>
    static JObject ModelFolderNames(IFileProvider prov, JObject names, JObject mnames, JObject msources, List<string> notes)
    {
        bool Has(JObject o, string key) => o[key] is JArray a && a.Count > 0;
        var meshesOf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in prov.Files.Keys)
        {
            if (!k.StartsWith(Aki + "Character/", StringComparison.OrdinalIgnoreCase) || !k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) continue;
            string pkg = k.Substring(0, k.Length - ".uasset".Length);
            int m = pkg.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase);
            if (m < 0)
            {   // a one-file model straight in its folder, named like it (NPC/MaleXL/NH_MaleXL_025/NH_MaleXL_025)
                int s1 = pkg.LastIndexOf('/'), s0 = s1 > 0 ? pkg.LastIndexOf('/', s1 - 1) : -1;
                if (s0 < 0 || !pkg.AsSpan(s0 + 1, s1 - s0 - 1).Equals(pkg.AsSpan(s1 + 1), StringComparison.OrdinalIgnoreCase)) continue;
                m = s1;
            }
            string folder = pkg.Substring(0, m), key = folder.Substring(folder.LastIndexOf('/') + 1).ToLowerInvariant();
            if (Has(names, key) || Has(mnames, key)) continue;
            (meshesOf.TryGetValue(folder, out var l) ? l : meshesOf[folder] = new List<string>()).Add(pkg);
        }
        var found = Roles.ModelNamesFromTables(prov, "en", meshesOf.Values.SelectMany(x => x));
        var sources = new JObject();
        int monsters = 0;
        // the names of characters and monsters: the wielders a prop must not be named after
        var wielders = names.Properties().Concat(mnames.Properties()).SelectMany(pr => pr.Value is JArray a ? a.Select(x => (string)x) : Enumerable.Empty<string>())
            .Where(n => n != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static bool IsItem(string folder) => folder.Contains("/Character/Weapon/", StringComparison.OrdinalIgnoreCase) || folder.Contains("/Character/Prop/", StringComparison.OrdinalIgnoreCase);
        // characters, NPCs and monsters first, so the names they get join the wielders before the props are named
        foreach (var (folder, meshes) in meshesOf.OrderBy(kv => IsItem(kv.Key) ? 1 : 0).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            string leaf = folder.Substring(folder.LastIndexOf('/') + 1), key = leaf.ToLowerInvariant();
            if (Has(names, key) || Has(mnames, key)) continue;
            // a prop or weapon is not named after its wielder (EFuludelisiDajian is held by the boss "Fleurdelys")
            bool item = IsItem(folder);
            var hit = meshes.OrderBy(p => p.EndsWith("/" + leaf, StringComparison.OrdinalIgnoreCase) ? 0 : 1).Select(p => found.GetValueOrDefault(p))
                .FirstOrDefault(f => f != null && !(item && wielders.Contains(f.Name)));
            if (hit == null) continue;
            if (!item) wielders.Add(hit.Name);
            if (folder.Contains("/Character/Monster/", StringComparison.OrdinalIgnoreCase))
            {
                mnames[key] = new JArray(hit.Name);
                msources[key] = "model id (" + hit.Source + ")";
                monsters++;
                continue;
            }
            names[key] = new JArray(hit.Name);
            sources[key] = hit.Source;
        }
        notes.Add($"model folders named by their models (name tables, model ids): {sources.Count} model keys, {monsters} monster folders, of {meshesOf.Count} not keyed before");
        return sources;
    }

    static string Write(string exportRoot, string rel, JObject o)
    {
        string path = Path.Combine(exportRoot, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, o.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
        return path;
    }
}
