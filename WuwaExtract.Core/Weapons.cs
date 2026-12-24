using System.Text;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>"WW_Weapons.json": each playable character's weapon type, default and trial weapons,
/// weapon sockets, visibility rules and Hulu, from the game's tables, written next to the name tables by Export Model Names.
/// Field names come from the game's own FlatBuffers accessors (JavaScript Core/Define/Config/*.js); the runtime rules quoted in
/// "notes" from Game/NewWorld/Character/Common/Component/CharacterWeaponComponent.js and the two weapon notifies.
/// Sources:
/// - db_role.roleinfo: RoleType (1 = playable), MeshId, InitWeaponItemId, WeaponType, PartyId, WeaponScale, HideHuLu;
/// - Data/Entity/Sub_DT_ModelConfig/DT_ModelConfig_Player (rows of CDT_ModelConfig): per character model NormalSockets /
///   BattleSockets / 隐藏葫芦, per weapon or Hulu model 网格体 (mesh) and 动画蓝图 (anim blueprint);
/// - db_weapon.weaponconf (+ weaponskin): WeaponType, Models (= the pieces, in WeaponCase order), QualityId, HiddenTime;
/// - db_weapon_visible: weaponvisibleconfig (per role id, else row 0: BaseType per piece, tags), weaponhideconfig (HideWeaponTags);
/// - db_trial_role: trialroleinfo.TrailWeapon -> trialweaponinfo.WeaponId, counted per ParentId (the role);
/// - db_calabash: calabashmesh (PartyId -> Hulu model), calabashskin (the Terminal skins the player can equip).</summary>
public static class Weapons
{
    public const string FileName = "Client/Content/Aki/WW_Weapons.json";
    const string Db = "Client/Content/Aki/ConfigDB/";
    const string ModelConfigTable = "Client/Content/Aki/Data/Entity/Sub_DT_ModelConfig/DT_ModelConfig_Player";
    static readonly Dictionary<int, string> TypeNames = new() { [1] = "Broadblade", [2] = "Sword", [3] = "Pistols", [4] = "Gauntlets", [5] = "Rectifier" };

    public record Result(int Characters, int WeaponCount, string Path, List<string> Notes);

    // ---- typed FlatBuffers reading (absent field = the accessor's default) ----
    internal sealed class Fb
    {
        readonly byte[] b; readonly int t;
        public Fb(byte[] bytes) { b = bytes; t = b.Length >= 8 ? (int)BitConverter.ToUInt32(b, 0) : -1; }
        Fb(byte[] bytes, int table) { b = bytes; t = table; }
        /// <summary>A nested table (e.g. an IntVector), or null when absent.</summary>
        public Fb Table(int i) { int o = Slot(i); return o == 0 ? null : new Fb(b, Ref(o)); }
        /// <summary>A vector of tables (e.g. a Transform as IntVectors), empty when absent.</summary>
        public List<Fb> Tables(int i)
        {
            var r = new List<Fb>(); int o = Slot(i); if (o == 0) return r;
            int v = Ref(o), n = (int)BitConverter.ToUInt32(b, v);
            for (int k = 0; k < n; k++) { int q = v + 4 + 4 * k; r.Add(new Fb(b, q + (int)BitConverter.ToUInt32(b, q))); }
            return r;
        }
        int Slot(int i)
        {
            if (t < 0) return 0;
            int vt = t - BitConverter.ToInt32(b, t), vs = BitConverter.ToUInt16(b, vt);
            return 4 + 2 * i < vs ? BitConverter.ToUInt16(b, vt + 4 + 2 * i) : 0;
        }
        int Ref(int o) { int p = t + o; return p + (int)BitConverter.ToUInt32(b, p); }
        public bool Has(int i) => Slot(i) != 0;   // the field is present in this row (the self-test watches which fields are filled)
        public int Int(int i, int def = 0) { int o = Slot(i); return o == 0 ? def : BitConverter.ToInt32(b, t + o); }
        public float Float(int i, float def = 0) { int o = Slot(i); return o == 0 ? def : BitConverter.ToSingle(b, t + o); }
        public bool Bool(int i, bool def = false) { int o = Slot(i); return o == 0 ? def : b[t + o] != 0; }
        public int Byte(int i) { int o = Slot(i); return o == 0 ? 0 : b[t + o]; }   // a union's kind
        public string Str(int i) { int o = Slot(i); if (o == 0) return null; int s = Ref(o); return Encoding.UTF8.GetString(b, s + 4, (int)BitConverter.ToUInt32(b, s)); }
        /// <summary>Field i when it is a string, null when it is absent or something else (a number read as an offset).</summary>
        public string TryStr(int i)
        {
            int o = Slot(i); if (o == 0 || t + o + 4 > b.Length) return null;
            long s = (long)t + o + BitConverter.ToUInt32(b, t + o);
            if (s + 4 > b.Length) return null;
            long n = BitConverter.ToUInt32(b, (int)s);
            return s + 4 + n > b.Length ? null : Encoding.UTF8.GetString(b, (int)s + 4, (int)n);
        }
        public List<int> Ints(int i)
        {
            var r = new List<int>(); int o = Slot(i); if (o == 0) return r;
            int v = Ref(o), n = (int)BitConverter.ToUInt32(b, v);
            for (int k = 0; k < n; k++) r.Add(BitConverter.ToInt32(b, v + 4 + 4 * k));
            return r;
        }
        /// <summary>A vector of float64 read as whole numbers (ids stored as doubles, e.g. MotorFrame.ModelBuff).</summary>
        public List<long> DoubleIds(int i)
        {
            var r = new List<long>(); int o = Slot(i); if (o == 0) return r;
            int v = Ref(o), n = (int)BitConverter.ToUInt32(b, v);
            for (int k = 0; k < n; k++) r.Add((long)BitConverter.ToDouble(b, v + 4 + 8 * k));
            return r;
        }
        public List<float> Floats(int i)
        {
            var r = new List<float>(); int o = Slot(i); if (o == 0) return r;
            int v = Ref(o), n = (int)BitConverter.ToUInt32(b, v);
            for (int k = 0; k < n; k++) r.Add(BitConverter.ToSingle(b, v + 4 + 4 * k));
            return r;
        }
        internal int RoleInfoShift => Cues.RoleInfoShift(b);
        public List<string> Strs(int i)
        {
            var r = new List<string>(); int o = Slot(i); if (o == 0) return r;
            int v = Ref(o), n = (int)BitConverter.ToUInt32(b, v);
            for (int k = 0; k < n; k++) { int q = v + 4 + 4 * k, s = q + (int)BitConverter.ToUInt32(b, q); r.Add(Encoding.UTF8.GetString(b, s + 4, (int)BitConverter.ToUInt32(b, s))); }
            return r;
        }
    }

    internal static List<(long key, Fb row)> Table(IFileProvider prov, string db, string table, string keyColumn)
    {
        var rows = new List<(long, Fb)>();
        ModelNames.Rows(prov, Db + db, $"SELECT {keyColumn}, BinData FROM {table}", rd =>
        {
            if (rd.IsDBNull(1) || rd.GetValue(1) is not byte[] b || b.Length < 8) return;
            rows.Add((Convert.ToInt64(rd.GetValue(0)), new Fb(b)));
        });
        return rows;
    }

    // ---- DT_ModelConfig_Player: {row name: {field prefix: value}} ----
    static Dictionary<string, Dictionary<string, JToken>> ModelConfig(IFileProvider prov)
    {
        var exports = JArray.Parse(JsonConvert.SerializeObject(prov.LoadPackage(ModelConfigTable + ".uasset").GetExports()));
        var rows = new Dictionary<string, Dictionary<string, JToken>>();
        if (exports.FirstOrDefault()?["Rows"] is not JObject jr) return rows;
        foreach (var p in jr.Properties())
            if (p.Value is JObject o)
                rows[p.Name] = o.Properties().GroupBy(f => f.Name.Split('_')[0]).ToDictionary(g => g.Key, g => g.First().Value);
        return rows;
    }
    static readonly object BodyLock = new();
    static (IFileProvider prov, Dictionary<string, string> bodies, Dictionary<string, List<string>> weapons) modelTable;
    /// <summary>The body model the game's model table gives a character blueprint (the game sets it when the character appears; the
    /// blueprint of the female Electro Rover names none itself), or null.</summary>
    public static string TableBody(IFileProvider prov, string blueprint) => ModelTable(prov).bodies.GetValueOrDefault(blueprint);

    /// <summary>The anim blueprints the game's model table gives a weapon model (the anim_blueprint of WW_Weapons.json is one of them: a
    /// model can have several rows).</summary>
    public static IReadOnlyList<string> TableAnimBlueprints(IFileProvider prov, string mesh) => ModelTable(prov).weapons.GetValueOrDefault(mesh) ?? new List<string>();

    static (Dictionary<string, string> bodies, Dictionary<string, List<string>> weapons) ModelTable(IFileProvider prov)
    {
        lock (BodyLock)
        {
            if (!ReferenceEquals(modelTable.prov, prov))
            {
                var bodies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var weapons = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var row in ModelConfig(prov).Values)
                    {
                        if (Asset(row, "网格体") is not { } mesh) continue;
                        if (Asset(row, "蓝图") is { } bp) bodies.TryAdd(bp, mesh);
                        if (mesh.Contains("/Character/Weapon/", StringComparison.OrdinalIgnoreCase) && Asset(row, "动画蓝图") is { } abp)
                        {
                            if (!weapons.TryGetValue(mesh, out var own)) weapons[mesh] = own = new List<string>();
                            if (!own.Contains(abp, StringComparer.OrdinalIgnoreCase)) own.Add(abp);
                        }
                    }
                }
                catch (Exception) { /* no table: only the blueprints' own bodies */ }
                modelTable = (prov, bodies, weapons);
            }
            return (modelTable.bodies, modelTable.weapons);
        }
    }
    static string Asset(Dictionary<string, JToken> row, string field)
    {
        if (row == null || !row.TryGetValue(field, out var v)) return null;
        string s = v is JObject o ? (string)o["AssetPathName"] : v.Type == JTokenType.String ? (string)v : null;
        return string.IsNullOrEmpty(s) || s == "None" ? null : Rules.Normalize(s, out _);
    }
    static List<string> Names(Dictionary<string, JToken> row, string field) =>
        row != null && row.TryGetValue(field, out var v) && v is JArray a ? a.Select(x => (string)x).ToList() : new List<string>();
    /// <summary>"Sword" from Client/Content/Aki/Character/Weapon/Sword/...</summary>
    static string WeaponFolder(string mesh) => mesh?.Split('/') is { Length: > 5 } s ? s[5] : null;
    static string Leaf(string path) => path?.Substring(path.LastIndexOf('/') + 1);

    static readonly JObject Identity = new()
    {
        ["location"] = new JArray(0.0, 0.0, 0.0), ["rotation"] = new JArray(0.0, 0.0, 0.0, 1.0), ["scale"] = new JArray(1.0, 1.0, 1.0),
    };

    public static Result Run(IFileProvider prov, string exportRoot, Action<string> log, string gameVersion = null)
    {
        var notes = new List<string>();
        var (text, _, _) = ModelNames.Texts(prov);
        string T(string k) => k != null && text.TryGetValue(k, out var v) && v.Length > 0 ? v : null;
        var mc = ModelConfig(prov);
        Dictionary<string, JToken> Mc(int id) => mc.GetValueOrDefault(id.ToString());

        // weapons (weaponconf; IsShow column kept)
        var weapons = new JObject();
        var weaponsByType = new Dictionary<int, List<int>>();
        var weaponType = new Dictionary<int, int>();
        JArray Pieces(List<int> models)
        {
            var arr = new JArray();
            for (int i = 0; i < models.Count; i++)
            {
                var row = Mc(models[i]);
                arr.Add(new JObject { ["case"] = i, ["model_id"] = models[i], ["mesh"] = Asset(row, "网格体"), ["anim_blueprint"] = Asset(row, "动画蓝图") });
                if (row == null) notes.Add($"weapon model {models[i]}: no row in DT_ModelConfig_Player");
            }
            return arr;
        }
        var isShow = new Dictionary<long, bool>();
        ModelNames.Rows(prov, Db + "db_weapon.db", "SELECT ItemId, IsShow FROM weaponconf", rd => isShow[Convert.ToInt64(rd.GetValue(0))] = !rd.IsDBNull(1) && Convert.ToInt64(rd.GetValue(1)) != 0);
        foreach (var (id, f) in Table(prov, "db_weapon.db", "weaponconf", "ItemId").OrderBy(x => x.key))
        {
            int type = f.Int(4);
            var pieces = Pieces(f.Ints(7));
            weapons[id.ToString()] = new JObject
            {
                ["name"] = T(f.Str(2)), ["type_id"] = type, ["type"] = TypeNames.GetValueOrDefault(type), ["quality"] = f.Int(3),
                ["shown_in_game"] = isShow.GetValueOrDefault(id, true), ["hidden_time"] = f.Float(36, 10f), ["pieces"] = pieces,
            };
            (weaponsByType.TryGetValue(type, out var l) ? l : weaponsByType[type] = new List<int>()).Add((int)id);
            weaponType[(int)id] = type;
        }
        var skins = new JObject();
        foreach (var (id, f) in Table(prov, "db_weapon.db", "weaponskin", "Id").OrderBy(x => x.key))
        {
            var pieces = Pieces(f.Ints(8));
            skins[id.ToString()] = new JObject { ["name"] = T(f.Str(3)), ["type_id"] = f.Int(2), ["type"] = TypeNames.GetValueOrDefault(f.Int(2)), ["quality"] = f.Int(5), ["hidden_time"] = f.Float(27, 10f), ["pieces"] = pieces };
        }

        // visibility, trial weapons, Hulu
        var visible = Table(prov, "db_weapon_visible.db", "weaponvisibleconfig", "Id").ToDictionary(x => x.key, x => x.row);
        var hideTags = Table(prov, "db_weapon_visible.db", "weaponhideconfig", "Id").ToDictionary(x => x.key, x => x.row);
        var trialWeapon = Table(prov, "db_trial_role.db", "trialweaponinfo", "Id").ToDictionary(x => x.key, x => x.row.Int(1));
        var trials = new Dictionary<int, Dictionary<int, int>>();   // role -> weapon -> count
        foreach (var (_, f) in Table(prov, "db_trial_role.db", "trialroleinfo", "Id"))
        {
            int parent = f.Int(7), w = trialWeapon.GetValueOrDefault(f.Int(14));
            if (parent == 0 || w == 0) continue;
            var c = trials.TryGetValue(parent, out var cc) ? cc : trials[parent] = new Dictionary<int, int>();
            c[w] = c.GetValueOrDefault(w) + 1;
        }
        var huluByParty = Table(prov, "db_calabash.db", "calabashmesh", "Id").ToDictionary(x => x.key, x => x.row.Int(1));
        JObject HuluModel(int model) { var row = Mc(model); return new JObject { ["model_id"] = model, ["mesh"] = Asset(row, "网格体"), ["anim_blueprint"] = Asset(row, "动画蓝图") }; }
        var huluSkins = new JObject();
        foreach (var (id, f) in Table(prov, "db_calabash.db", "calabashskin", "Id").OrderBy(x => x.key))
        {
            var hs = HuluModel(f.Int(13)); hs.AddFirst(new JProperty("name", T(f.Str(3))));
            huluSkins[id.ToString()] = hs;
        }

        // characters: playable roles (RoleType 1), keyed by their model; roles sharing a model are listed together
        var characters = new Dictionary<string, JObject>();
        foreach (var (rid, f) in Table(prov, "db_role.db", "roleinfo", "Id").OrderBy(x => x.key))
        {
            if (f.Int(2) != 1) continue;
            int d = f.RoleInfoShift, mesh = f.Int(23 + d), init = f.Int(42 + d), type = f.Int(43 + d), party = f.Int(51 + d);
            var row = Mc(mesh);
            string bodyMesh = Asset(row, "网格体");
            int mi = bodyMesh?.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase) ?? -1;
            string model = mi > 0 ? Leaf(bodyMesh.Substring(0, mi)) : Leaf(bodyMesh);   // the model folder (R2T1DaniyaMd10011 for ..._Body)
            if (model == null) { notes.Add($"role {rid} ({T(f.Str(4))}): model {mesh} has no mesh in DT_ModelConfig_Player"); continue; }
            var normal = Names(row, "NormalSockets"); var battle = Names(row, "BattleSockets");
            var scale = f.Floats(58 + d); if (scale.Count != 3) scale = new List<float> { 1, 1, 1 };
            var vis = visible.GetValueOrDefault(rid) ?? visible.GetValueOrDefault(0);
            var baseType = vis?.Ints(1) ?? new List<int>();
            bool hideHulu = f.Bool(66 + d) || (row.TryGetValue("隐藏葫芦", out var hh) && hh.Type == JTokenType.Boolean && (bool)hh);
            int huluModel = huluByParty.GetValueOrDefault(party);
            int pieceCount = init != 0 && weapons[init.ToString()]?["pieces"] is JArray ip ? ip.Count : normal.Count;
            var pieces = new JArray();
            for (int i = 0; i < Math.Max(normal.Count, pieceCount); i++)
                pieces.Add(new JObject
                {
                    ["case"] = i, ["normal_socket"] = i < normal.Count ? normal[i] : null, ["battle_socket"] = i < battle.Count ? battle[i] : null,
                    ["base_type"] = i < baseType.Count ? baseType[i] : 0,
                });
            if (normal.Count != battle.Count || normal.Count != pieceCount) notes.Add($"{model} (role {rid}): {normal.Count} normal / {battle.Count} battle sockets for {pieceCount} weapon pieces");
            var trial = trials.GetValueOrDefault((int)rid) ?? new Dictionary<int, int>();
            var entry = new JObject
            {
                ["roles"] = new JArray(new JObject
                {
                    ["id"] = rid, ["name"] = T(f.Str(4)),
                    ["visibility"] = new JObject   // per role: the Rovers of one model differ here
                    {
                        ["config_row"] = visible.ContainsKey(rid) ? rid : 0,
                        ["visible_tags"] = new JArray(vis?.Strs(2) ?? new List<string>()), ["hidden_tags"] = new JArray(vis?.Strs(3) ?? new List<string>()),
                        ["hide_weapon_tags"] = new JArray((hideTags.GetValueOrDefault(rid) ?? hideTags.GetValueOrDefault(0))?.Strs(1) ?? new List<string>()),
                    },
                }),
                ["mesh"] = bodyMesh,
                ["weapon_type_id"] = type, ["weapon_type"] = TypeNames.GetValueOrDefault(type),
                ["weapon_folder"] = WeaponFolder((string)weapons[init.ToString()]?["pieces"]?[0]?["mesh"]),
                ["default_weapon"] = init,
                ["signature"] = null,
                ["trial_weapons"] = new JArray(trial.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key)
                    .Select(kv => new JObject { ["id"] = kv.Key, ["name"] = (string)weapons[kv.Key.ToString()]?["name"], ["quality"] = weapons[kv.Key.ToString()]?["quality"], ["trials"] = kv.Value })),
                ["weapons"] = new JArray(weaponsByType.GetValueOrDefault(type) ?? new List<int>()),
                ["pieces"] = pieces,
                ["transform"] = new JObject { ["location"] = new JArray(0.0, 0.0, 0.0), ["rotation"] = new JArray(0.0, 0.0, 0.0, 1.0), ["scale"] = new JArray(scale.Select(x => (double)x)) },
                ["hulu"] = new JObject
                {
                    ["party_id"] = party, ["model_id"] = huluModel == 0 ? null : huluModel,
                    ["mesh"] = huluModel == 0 ? null : Asset(Mc(huluModel), "网格体"),
                    ["socket"] = "HuluProp01", ["transform"] = Identity.DeepClone(), ["visible"] = !hideHulu,
                },
            };
            if (huluModel == 0) notes.Add($"{model} (role {rid}): party {party} has no calabashmesh row (no default Hulu; the game uses the player's Terminal skin)");
            if (characters.TryGetValue(model.ToLowerInvariant(), out var have))
            {
                ((JArray)have["roles"]).Add(((JArray)entry["roles"])[0]);
                foreach (var k in new[] { "weapon_type_id", "default_weapon", "pieces", "transform", "hulu" })
                    if (!JToken.DeepEquals(have[k], entry[k])) notes.Add($"{model}: role {rid} differs from role {have["roles"]![0]!["id"]} in {k} (first kept)");
                continue;
            }
            characters[model.ToLowerInvariant()] = entry;
        }

        var o = new JObject
        {
            ["format"] = "wuwa.weapons", ["version"] = 1, ["game_version"] = gameVersion,
            ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["characters"] = new JObject(characters.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new JProperty(kv.Key, kv.Value))),
            ["weapons"] = weapons, ["weapon_skins"] = skins, ["hulu_skins"] = huluSkins,
            ["hulu_by_party"] = new JObject(huluByParty.OrderBy(kv => kv.Key).Select(kv => new JProperty(kv.Key.ToString(), HuluModel(kv.Value)))),
            ["notes"] = Notes(),
        };
        string path = Path.Combine(exportRoot, FileName.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, o.ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
        foreach (var n in notes) log?.Invoke("weapons: " + n);
        log?.Invoke($"weapons: {characters.Count} characters, {weapons.Count} weapons -> {path}");
        return new Result(characters.Count, weapons.Count, path, notes);
    }

    /// <summary>The runtime rules (CharacterWeaponComponent.js, TsAnimNotifyWeaponHide.js, TsAnimNotifyStateWeaponHang.js), as data
    /// for the add-on: what the tables do not say.</summary>
    static JObject Notes() => new()
    {
        ["pieces"] = "A weapon's pieces are its weaponconf Models in order; piece i is the blueprint's i-th WeaponCase component (WeaponCase0, WeaponCase1). Sword: blade + scabbard; Gauntlets: left + right; Pistols and Rectifiers have one model in the table.",
        ["sockets"] = "Weapon put away (state 0): piece i on NormalSockets[i]; drawn (state 1): on BattleSockets[i]. Both from the character's model config row.",
        ["transform"] = "Relative transform on the socket: location 0, rotation 0, scale = roleinfo WeaponScale (the same for every piece). The switch between sockets blends over the notify's 缓冲时间 (seconds; 0 = instant).",
        ["visible"] = "On spawn every piece is hidden. Drawn (state 1): shown. Put away (state 0): moved to NormalSockets and shown, then hidden after the weapon's hidden_time seconds (weaponconf HiddenTime, default 10). With hidden_time 0 it is hidden at once.",
        ["base_type"] = "weaponvisibleconfig BaseType per piece (row = the role id, else row 0): 0 = follows the show / hide requests; 1 = always hidden, unless visible_tags / hidden_tags (gameplay tags, runtime state) say otherwise.",
        ["hide_weapon_tags"] = "weaponhideconfig: while the character has any of these gameplay tags (climbing, swimming, dodging, sprinting ...) the weapon is hidden. Runtime state, not clip data.",
        ["WeaponIndex"] = "TsAnimNotifyWeaponHide.WeaponIndex = the piece (index into the WeaponCase list); -1 = every piece. Defaults when a notify does not list the field: Hide true, WeaponIndex -1, HideEffect true, UseHighPriority false.",
        ["WeaponHang"] = "TsAnimNotifyStateWeaponHang: at begin, the weapon goes to hang state Id (default 10): piece i to 新的挂载点名[i] with 挂载相对位置[i] (both lists must have one entry per piece, in piece order), blended over 缓冲时间, and shown. At end, if still in that state: 结束后状态 0 = put away (as state 0 above), 1 = drawn (BattleSockets, shown); any other value = stays where it is. Default 结束后状态 = 1.",
        ["结束后状态"] = new JObject { ["0"] = "put away: NormalSockets, then hidden after hidden_time", ["1"] = "drawn: BattleSockets, shown (default)", ["other"] = "no change: stays on the notify's sockets" },
        ["hulu"] = "The Hulu (Terminal) is a skeletal mesh on HuluProp01 with an identity relative transform, shown unless the role's HideHuLu or its model config's 隐藏葫芦 is set. Its model: the player's equipped Terminal skin (hulu_skins, one for every character), else hulu_by_party[roleinfo PartyId]. While gliding it moves to the glider's Bone_Piao012.",
        ["signature"] = "The tables name no signature weapon. trial_weapons lists the weapons the game gives the character's trial versions, most frequent first; for most 5-star characters the first 5-star one is their signature, but that is a pattern, not a field.",
        ["weapon_animation"] = "Each weapon model has its own skeleton and anim blueprint (anim_blueprint); the blueprint drives it from the character's state at run time (no table pairs weapon clips with character clips).",
        ["ui"] = "The role screen (UiRoleWeaponComponent) hangs the pieces on BattleSockets with an identity transform and shows or hides them through its own UI notify states.",
    };
}
