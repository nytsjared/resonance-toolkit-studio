using CUE4Parse.FileProvider;
using Microsoft.Data.Sqlite;

namespace WuwaExtract;

/// <summary>One ConfigDB gameplay cue that plays an EffectGroup on a component of the entity.
/// Field meanings are INFERRED from values (no FlatBuffers schema ships with the game): f1 group path,
/// f4 component (Mesh = the body, OtherCaseN / WeaponCase0 = BP components), f5 bone or socket,
/// f6 location (UE cm), f7 rotation (assumed Pitch, Yaw, Roll degrees), f8 scale. null = absent = 0 / 1.</summary>
public record Cue(long Id, string Group, string Component, string Bone, double[] Location, double[] Rotation, double[] Scale)
{
    /// <summary>The buffs (character states) that play this cue, filled by Cues.States. Empty = no buff in db_buff plays it.</summary>
    public List<long> Buffs { get; } = new();
    /// <summary>The group's name without its DA / Fx / Group / skill-code / character prefix (CueContents.ShortName).</summary>
    public string ShortName { get; set; }
    /// <summary>What the cue places (CueContents.Classify), set after the walk; null when not classified.</summary>
    public CueContents Contents { get; set; }
}

/// <summary>One db_buff row that plays cues of this export: a character state such as Aimisi's Level 2 (buff 1210041004).
/// Cues = the f27 entries that are in the export, in f27 order, then the cue whose id equals the buff id if f27 does not list it.
/// F27 = the f27 entries in the export; F27Elsewhere = f27 entries not in the export; SameIdCue = a cue with the buff's id is
/// in the export. Label = last path part of that same-id cue's group (invented: db_buff holds no name). Tags = the gameplay tag
/// string lists in slots f28..f38 (which slot means what is unknown; character tags are partly hashed).
/// Match = why the buff was read: "id prefix", "cue id" (buff id = a cue id), "f27" (only its f27 links it).
/// Name = the short names of its cues that place something (CueContents), distinct, in Cues order, ", "-joined; all its cues'
/// short names when none places anything. Tag = its first tag with no hashed (8 hex digit) part, raw, or null.
/// Places = the kinds its cues place, from CueContents.Order without "nothing"; empty = the state shows nothing.</summary>
public record BuffState(long Buff, string Name, string Tag, List<string> Places, string Label, string Match, List<long> Cues,
                        List<long> F27, List<long> F27Elsewhere, bool SameIdCue, SortedDictionary<string, List<string>> Tags);

public static class Cues
{
    public const string BuffEffectDb = "Client/Content/Aki/ConfigDB/db_buffeffect.db";

    /// <summary>Rows of db_buffeffect.gameplaycue whose id starts with one of the prefixes (character: RoleId, e.g. 1211 =
    /// Daniya; monster: AiId block) or whose group path contains one of the folder names (e.g. R2T1DaniyaMd10011).</summary>
    public static List<Cue> Read(IFileProvider prov, IEnumerable<string> idPrefixes, IEnumerable<string> groupFolders, string saveDbTo = null,
                                 IEnumerable<string> weaponNames = null)
    {
        var bytes = prov.SaveAsset(BuffEffectDb);
        string tmp = Path.Combine(Path.GetTempPath(), "wuwa_extract_" + Guid.NewGuid().ToString("N") + ".db");
        File.WriteAllBytes(tmp, bytes);
        if (saveDbTo != null) { Directory.CreateDirectory(Path.GetDirectoryName(saveDbTo)); File.WriteAllBytes(saveDbTo, bytes); }
        var prefixes = idPrefixes.ToList(); var folders = groupFolders.ToList();
        var weaponRx = (weaponNames ?? Array.Empty<string>()).Select(WeaponNameRegex).ToList();
        var list = new List<Cue>();
        try
        {
            using var con = new SqliteConnection($"Data Source={tmp};Mode=ReadOnly;Pooling=False");
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT Id, BinData FROM gameplaycue";
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                long id = (long)rd.GetDouble(0);
                var b = (byte[])rd["BinData"];
                var cue = Parse(id, b);
                if (cue?.Group == null) continue;
                bool byId = prefixes.Any(p => id.ToString().StartsWith(p));
                bool byFolder = folders.Any(f => cue.Group.Contains("/" + f + "/", StringComparison.OrdinalIgnoreCase));
                bool byWeapon = weaponRx.Any(rx => rx.IsMatch(cue.Group));
                if (byId || byFolder || byWeapon) list.Add(cue);
            }
        }
        finally { SqliteConnection.ClearAllPools(); try { File.Delete(tmp); } catch { } }
        return list;
    }

    /// <summary>A weapon folder name such as R5Sword505 (or R5Sword505Md20001) as it appears in a cue's group path: not glued to
    /// letters before it, not followed by another digit (R5Sword50 must not match R5Sword505).</summary>
    public static System.Text.RegularExpressions.Regex WeaponNameRegex(string name) =>
        new("(?<![A-Za-z0-9])" + System.Text.RegularExpressions.Regex.Escape(name.Trim().Trim('/')) + "(?![0-9])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public const string ModelPreloadDb = "Client/Content/Aki/ConfigDB/db_model_config_preload.db";
    public const string RoleDb = "Client/Content/Aki/ConfigDB/db_role.db";

    /// <summary>The character role ids (cue id prefixes) that use this blueprint, read from the game's own tables
    /// (field meanings INFERRED from values, checked on Daniya 1211 and Lupa 1207):
    /// 1. db_model_config_preload, table modelconfigpreload (Id INT = model id, BinData): field f1 is the blueprint
    ///    class path, e.g. "/Game/Aki/Character/Role/FemaleMS/Daniya/BP_Daniya.BP_Daniya_C" -> model 100062.
    /// 2. db_role, table roleinfo (Id INT = role id, QualityId, RoleType, BinData): field f23 (int32; f25 from 4.0, see RoleInfoShift) is the model id.
    /// A blueprint can have several roles (trial versions, Rover's elements); extra ones simply have no cues.
    /// Empty list = not a playable character (monsters use their AI id block instead; pass --cues by hand).</summary>
    public static List<long> RoleIdsForBlueprint(IFileProvider prov, string blueprint)
    {
        string bp = Rules.Normalize(blueprint, out _) ?? blueprint.Trim('/');
        var models = new HashSet<int>();
        WithDb(prov, ModelPreloadDb, "SELECT Id, BinData FROM modelconfigpreload", (id, b) =>
        {
            if (b == null || b.Length < 8) return;
            string path = Str(b, (int)U32(b, 0), 1);
            if (path != null && string.Equals(Rules.Normalize(path, out _), bp, StringComparison.OrdinalIgnoreCase))
                models.Add((int)id);
        });
        var roles = new List<long>();
        if (models.Count == 0) return roles;
        WithDb(prov, RoleDb, "SELECT Id, BinData FROM roleinfo", (id, b) =>
        {
            if (b == null || b.Length < 8) return;
            int? model = Int(b, (int)U32(b, 0), 23 + RoleInfoShift(b));
            if (model != null && models.Contains(model.Value)) roles.Add(id);
        });
        roles.Sort();
        return roles;
    }

    public const string AiDb = "Client/Content/Aki/ConfigDB/db_ai.db";

    /// <summary>The AI ids (cue id prefixes of a monster / boss) of a blueprint, read from the game's own tables (INFERRED):
    /// db_ai.db, table aibase (Id = AiId, BinData): the row holds the paths of the monster's behaviour tree and controller,
    /// /Game/Aki/AI/AIMonster/Boss/AI&lt;name&gt;/BT_&lt;name&gt; where &lt;name&gt; is the blueprint's name without "BP_"
    /// (BP_MB1MingShiHuaShenMd00601 -> AiId 80038, whose cues are 800380021 ... 800380061). Empty = no AI row names it.</summary>
    public static List<long> AiIdsForBlueprint(IFileProvider prov, string blueprint)
    {
        string bp = Rules.Normalize(blueprint, out _) ?? blueprint.Trim('/');
        string name = bp.Substring(bp.LastIndexOf('/') + 1);
        if (name.StartsWith("BP_", StringComparison.OrdinalIgnoreCase)) name = name.Substring(3);
        var needle = System.Text.Encoding.ASCII.GetBytes("/AI" + name + "/");
        var ids = new List<long>();
        WithDb(prov, AiDb, "SELECT Id, BinData FROM aibase", (id, b) =>
        {
            if (b != null && IndexOf(b, needle) >= 0) ids.Add(id);
        });
        ids.Sort();
        return ids;
    }

    static int IndexOf(byte[] hay, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= hay.Length; i++)
        {
            int k = 0; while (k < needle.Length && hay[i + k] == needle[k]) k++;
            if (k == needle.Length) return i;
        }
        return -1;
    }

    public const string BuffDb = "Client/Content/Aki/ConfigDB/db_buff.db";
    /// <summary>Gameplay tag slots of a db_buff row: vectors of strings wherever present (surveyed over all 27,393 rows).</summary>
    static readonly int[] TagSlots = { 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38 };

    /// <summary>Which buff (character state) plays which of these cues. Reads db_buff.db, table buff (Id DOUBLE, BinData);
    /// field meanings INFERRED from values: f27 = vector of float64 = cue ids (checked on the raw bytes: all 5,506 values in the
    /// table are whole numbers and gameplaycue ids). A cue whose id equals a buff id is that buff's own effect (1,571 of 3,406
    /// cues; f27 lists only 814 of them). Buffs taken: id = a cue id, or f27 names a cue of the list; the prefixes only set
    /// Match. Fills each cue's Buffs.</summary>
    public static List<BuffState> States(IFileProvider prov, IEnumerable<string> idPrefixes, IReadOnlyCollection<Cue> cues)
    {
        var prefixes = idPrefixes.ToList();
        var byId = new Dictionary<long, Cue>();
        foreach (var c in cues) byId.TryAdd(c.Id, c);
        var states = new List<BuffState>();
        if (byId.Count == 0) return states;
        WithConnection(prov, BuffDb, con =>
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = $"SELECT Id, BinData FROM \"{TableWithBinData(con, "buff")}\" ORDER BY Id";
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                long id = Convert.ToInt64(rd.GetValue(0));
                var b = rd.IsDBNull(1) ? null : (byte[])rd.GetValue(1);
                if (b == null || b.Length < 8) continue;
                int t = (int)U32(b, 0);
                var f27 = Doubles(b, t, 27);
                bool sameId = byId.ContainsKey(id);
                var inList = f27.Where(byId.ContainsKey).Distinct().ToList();
                if (!sameId && inList.Count == 0) continue;     // plays nothing of this export
                var all = new List<long>(inList);
                if (sameId && !all.Contains(id)) all.Add(id);
                var tags = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (int s in TagSlots) { var v = StrVector(b, t, s); if (v != null && v.Count > 0) tags["f" + s] = v; }
                string match = prefixes.Any(p => id.ToString().StartsWith(p)) ? "id prefix" : sameId ? "cue id" : "f27";
                var placing = all.Select(c => byId[c]).Where(c => c.Contents != null && c.Contents.Places != "nothing").ToList();
                string name = string.Join(", ", (placing.Count > 0 ? placing : all.Select(c => byId[c]))
                                                 .Select(c => c.ShortName ?? c.Id.ToString()).Distinct());
                var places = CueContents.Order.Where(k => k != "nothing" && placing.Any(c => c.Contents.Places == k)).ToList();
                string tag = tags.Values.SelectMany(v => v).FirstOrDefault(s => !s.Split('.').Any(IsHash));
                states.Add(new BuffState(id, name, tag, places, sameId ? Leaf(byId[id].Group) : null, match, all, inList,
                                         f27.Where(c => !byId.ContainsKey(c)).Distinct().ToList(), sameId, tags));
            }
        });
        foreach (var s in states)
            foreach (var c in s.Cues)
                if (!byId[c].Buffs.Contains(s.Buff)) byId[c].Buffs.Add(s.Buff);
        return states;
    }

    static bool IsHash(string part) => part.Length == 8 && part.All(Uri.IsHexDigit);

    static string Leaf(string group)
    {
        if (string.IsNullOrEmpty(group)) return null;     // some cues have an empty group (no EffectGroup)
        var p = Rules.Normalize(group, out _) ?? group;
        var leaf = p.Substring(p.LastIndexOf('/') + 1);
        return leaf.Length > 0 ? leaf : null;
    }

    /// <summary>The table to read: the expected name when the db has it, else the only table with Id + BinData columns.</summary>
    static string TableWithBinData(SqliteConnection con, string expected)
    {
        var names = new List<string>();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) names.Add(rd.GetString(0));
        }
        if (names.Contains(expected)) return expected;
        var withBin = names.Where(n =>
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = $"SELECT name FROM pragma_table_info('{n.Replace("'", "''")}')";
            using var rd = cmd.ExecuteReader();
            var cols = new List<string>();
            while (rd.Read()) cols.Add(rd.GetString(0));
            return cols.Contains("Id") && cols.Contains("BinData");
        }).ToList();
        if (withBin.Count == 1) return withBin[0];
        throw new InvalidDataException($"no table '{expected}' (tables: {string.Join(", ", names)})");
    }

    /// <summary>Copy one ConfigDB file out of the paks to a temp file, run a query, hand each (Id, BinData) row to the callback.
    /// Id is read as a number whatever its declared type (INT here, DOUBLE in gameplaycue).</summary>
    static void WithDb(IFileProvider prov, string dbPath, string sql, Action<long, byte[]> row) => WithConnection(prov, dbPath, con =>
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
            row(Convert.ToInt64(rd.GetValue(0)), rd.IsDBNull(1) ? null : (byte[])rd.GetValue(1));
    });

    /// <summary>Copy one ConfigDB file out of the paks to a temp file and open it read-only for the callback.</summary>
    internal static void WithConnection(IFileProvider prov, string dbPath, Action<SqliteConnection> body)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "wuwa_extract_" + Guid.NewGuid().ToString("N") + ".db");
        File.WriteAllBytes(tmp, prov.SaveAsset(dbPath));
        try
        {
            using var con = new SqliteConnection($"Data Source={tmp};Mode=ReadOnly;Pooling=False");
            con.Open();
            body(con);
        }
        finally { SqliteConnection.ClearAllPools(); try { File.Delete(tmp); } catch { } }
    }

    // ---- minimal FlatBuffers reading: root table, vtable slots, strings, sub-tables of float32 ----
    internal static Cue Parse(long id, byte[] b)
    {
        if (b == null || b.Length < 8) return null;
        int t = (int)U32(b, 0);
        return new Cue(id, Str(b, t, 1), Str(b, t, 4), Str(b, t, 5), Floats(b, t, 6), Floats(b, t, 7), Floats(b, t, 8));
    }

    internal static uint U32(byte[] b, int p) => BitConverter.ToUInt32(b, p);
    static int Slot(byte[] b, int t, int i)
    {
        int vt = t - BitConverter.ToInt32(b, t);
        int vs = BitConverter.ToUInt16(b, vt);
        return 4 + 2 * i < vs ? BitConverter.ToUInt16(b, vt + 4 + 2 * i) : 0;
    }
    internal static string Str(byte[] b, int t, int i)
    {
        int o = Slot(b, t, i); if (o == 0) return null;
        int p = t + o, s = p + (int)U32(b, p);
        int n = (int)U32(b, s);
        return System.Text.Encoding.UTF8.GetString(b, s + 4, n);
    }
    /// <summary>How far a roleinfo row's fields from 20 on sit behind the 3.x numbering (4.0 put two new fields before them).
    /// Every row names its body type (FemaleM, MaleXL ...), field 25 in 3.x: its place gives the shift, so a later game version
    /// that adds more fields there is read as well. 0 when the row has no body type.</summary>
    internal static int RoleInfoShift(byte[] b)
    {
        if (b == null || b.Length < 8) return 0;
        int t = (int)U32(b, 0);
        for (int i = 25; i < 40; i++)
        {
            int o = Slot(b, t, i), p = t + o;
            if (o == 0 || p + 4 > b.Length) continue;
            long s = p + (long)U32(b, p);
            if (s + 4 > b.Length) continue;
            uint n = U32(b, (int)s);
            if (n is < 4 or > 32 || s + 4 + n > b.Length) continue;
            var text = System.Text.Encoding.ASCII.GetString(b, (int)s + 4, (int)n);
            if (text.StartsWith("Female", StringComparison.Ordinal) || text.StartsWith("Male", StringComparison.Ordinal)) return i - 25;
        }
        return 0;
    }
    internal static int? Int(byte[] b, int t, int i)
    {
        int o = Slot(b, t, i); if (o == 0) return null;   // absent = the schema default (unknown), treat as no value
        return BitConverter.ToInt32(b, t + o);
    }
    /// <summary>Vector of float64 holding whole numbers (db_buff f27). Absent = empty; anything else is an error, not a guess.</summary>
    internal static List<long> Doubles(byte[] b, int t, int i)
    {
        var r = new List<long>();
        int o = Slot(b, t, i); if (o == 0) return r;
        int p = t + o, v = p + (int)U32(b, p);
        long n = U32(b, v);
        if (v + 4 + 8 * n > b.Length) throw new InvalidDataException($"f{i}: vector of {n} doubles runs past the row");
        for (int k = 0; k < n; k++)
        {
            double d = BitConverter.ToDouble(b, v + 4 + 8 * k);
            if (d != Math.Floor(d) || d < 1 || d > 9e18) throw new InvalidDataException($"f{i}[{k}] = {d}: not an id");
            r.Add((long)d);
        }
        return r;
    }
    /// <summary>Vector of strings; null when absent or when any element is not a valid NUL-terminated UTF-8 string.</summary>
    static List<string> StrVector(byte[] b, int t, int i)
    {
        int o = Slot(b, t, i); if (o == 0) return null;
        int p = t + o; long v = p + (long)U32(b, p);
        if (v + 4 > b.Length) return null;
        long n = U32(b, (int)v);
        if (v + 4 + 4 * n > b.Length) return null;
        var utf8 = new System.Text.UTF8Encoding(false, true);
        var r = new List<string>();
        for (int k = 0; k < n; k++)
        {
            long q = v + 4 + 4 * k, s = q + U32(b, (int)q);
            if (s + 4 > b.Length) return null;
            long len = U32(b, (int)s);
            if (len > 4096 || s + 4 + len >= b.Length || b[s + 4 + len] != 0) return null;
            try { r.Add(utf8.GetString(b, (int)s + 4, (int)len)); }
            catch (System.Text.DecoderFallbackException) { return null; }
        }
        return r;
    }
    static double[] Floats(byte[] b, int t, int i)
    {
        int o = Slot(b, t, i); if (o == 0) return null;
        int p = t + o, st = p + (int)U32(b, p);
        var r = new double[3];
        bool any = false;
        for (int k = 0; k < 3; k++)
        {
            int fo = Slot(b, st, k);
            if (fo != 0) { r[k] = BitConverter.ToSingle(b, st + fo); any = true; }
        }
        return any ? r : null;
    }
}
