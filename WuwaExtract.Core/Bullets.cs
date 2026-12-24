using CUE4Parse.FileProvider;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>A bullet a notify spawns, as the chain followed it: the row of the character's DT_ReBulletDataMain* table and the
/// effect groups it brings (子弹特效DA, every 命中特效DA). Parent = the bullet whose 子子弹设置 spawns it (null for a notify's own).</summary>
public record BulletItem(string Animation, string Notify, string Bullet, string Parent, string Table, List<string> Groups, string Note);

/// <summary>Bullets an animation's notifies spawn (mirrors the add-on's bullets.py, EffectPlacerSpec P56). A skill-event notify
/// (TsAnimNotifyReSkillEvent_C, 子弹数据名) or a skill-behavior notify (TsAnimNotifySkillBehavior_C, every action's Bullets_*
/// list, bulletRowName_*) names rows of `&lt;character&gt;/Data/DT_ReBulletDataMain*`; &lt;character&gt; = the animation's folder's parent.</summary>
public static class Bullets
{
    public const string SkillEvent = "TsAnimNotifyReSkillEvent_C", SkillBehavior = "TsAnimNotifySkillBehavior_C";
    public const string Table = "DT_ReBulletDataMain";
    const string BulletName = "子弹数据名", BulletsList = "Bullets_", RowName = "bulletRowName_";
    const string Look = "表现效果设置", Effect = "子弹特效DA_", Hit = "命中特效DA_";
    const string Children = "子子弹设置", ChildId = "召唤子弹ID";

    public static bool IsBulletNotify(string type) => type is SkillEvent or SkillBehavior;

    /// <summary>(notify object name, bullet id) for every bullet notify in an animation's exports, in export order.</summary>
    public static List<(string Notify, string Bullet)> Ids(JArray exports)
    {
        var found = new List<(string, string)>();
        foreach (var o in exports.OfType<JObject>())
        {
            string type = (string)o["Type"] ?? "", name = (string)o["Name"] ?? "";
            if (!IsBulletNotify(type) || o["Properties"] is not JObject props) continue;
            if (type == SkillEvent)
            {
                var id = Id(props[BulletName]);
                if (id != null) found.Add((name, id));
                continue;
            }
            foreach (var id in BehaviorIds(props)) found.Add((name, id));
        }
        return found;
    }

    static IEnumerable<string> BehaviorIds(JToken t)
    {
        if (t is JObject o)
        {
            foreach (var p in o.Properties())
            {
                if (p.Name.StartsWith(BulletsList) && p.Value is JArray list)
                {
                    foreach (var entry in list.OfType<JObject>())
                    {
                        var id = Id(Field(entry, RowName));
                        if (id != null) yield return id;
                    }
                }
                else foreach (var id in BehaviorIds(p.Value)) yield return id;
            }
        }
        else if (t is JArray a) foreach (var c in a) foreach (var id in BehaviorIds(c)) yield return id;
    }

    static string Id(JToken t)
    {
        if (t == null || t.Type is JTokenType.Null or JTokenType.Object or JTokenType.Array) return null;
        var s = t.Type == JTokenType.Float ? ((double)t).ToString("R", System.Globalization.CultureInfo.InvariantCulture) : (string)t;
        return string.IsNullOrEmpty(s) || s == "None" || s == "0" ? null : s;
    }

    /// <summary>The value of the first key starting with prefix (the keys carry generated suffixes).</summary>
    static JToken Field(JObject o, string prefix) => o?.Properties().FirstOrDefault(p => p.Name.StartsWith(prefix))?.Value;

    /// <summary>The character folder of an animation package (`.../Younuo/CommonAnim/AM_Burst01` -> `.../Younuo`), or null: the nearest
    /// folder above the animation's that has bullet tables, since clips also lie deeper (`.../CommonAnim/AimAttack/AimShot_Attack`);
    /// without any, the animation folder's parent.</summary>
    public static string CharacterFolder(string animPackage, Func<string, bool> hasTables)
    {
        var parts = animPackage.Split('/');
        for (int n = parts.Length - 2; n > 4; n--)
            if (string.Join('/', parts.Take(n)) is var folder && hasTables(folder)) return folder;
        return parts.Length < 3 ? null : string.Join('/', parts.Take(parts.Length - 2));
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IFileProvider, Lazy<Dictionary<string, List<string>>>> TableIndex = new();

    /// <summary>{character folder: its bullet tables' packages} of the whole game, read once per provider: those in its `Data` folder
    /// first, then those of the game modes' folders beside it (`RougeData`, `Data_RoleTower`), each by path.</summary>
    public static Dictionary<string, List<string>> Tables(IFileProvider prov) => TableIndex.GetValue(prov, p => new Lazy<Dictionary<string, List<string>>>(() =>
    {
        var found = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in p.Files.Keys)
        {
            if (!k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) continue;
            int slash = k.LastIndexOf('/');
            if (string.Compare(k, slash + 1, Table, 0, Table.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
            for (int at = k.IndexOf('/'); at >= 0 && at < slash; at = k.IndexOf('/', at + 1))
            {
                int next = k.IndexOf('/', at + 1);
                if (next < 0 || k.IndexOf("Data", at + 1, next - at - 1, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (!found.TryGetValue(k.Substring(0, at), out var list)) found[k.Substring(0, at)] = list = new List<string>();
                list.Add(k.Substring(0, k.Length - ".uasset".Length));
            }
        }
        foreach (var (folder, list) in found.ToList())
            found[folder] = list.OrderBy(t => t.AsSpan(folder.Length).StartsWith("/Data/", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        return found;
    })).Value;

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IFileProvider, Lazy<Dictionary<string, string>>> RowIndex = new();

    /// <summary>The playable characters' bullet table that holds a row, or null: a character with a second form uses rows of that form's
    /// tables (Cartethyia's clips, Fleurdelys' rows). Every such table is read the first time a row is looked for (about 2 s).</summary>
    public static string TableWith(IFileProvider prov, string id) => RowIndex.GetValue(prov, p => new Lazy<Dictionary<string, string>>(() =>
    {
        var tables = Tables(p).Where(t => t.Key.StartsWith("Client/Content/Aki/Character/Role/", StringComparison.OrdinalIgnoreCase)).SelectMany(t => t.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        var rows = new List<string>[tables.Count];
        Parallel.For(0, tables.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            try { rows[i] = p.LoadPackage(tables[i]).GetExports().OfType<CUE4Parse.UE4.Assets.Exports.Engine.UDataTable>().SelectMany(d => d.RowMap.Keys.Select(k => k.Text)).ToList(); }
            catch (Exception) { rows[i] = new List<string>(); }
        });
        var found = new Dictionary<string, string>();
        for (int i = 0; i < tables.Count; i++) foreach (var row in rows[i]) found.TryAdd(row, tables[i]);
        return found;
    })).Value.GetValueOrDefault(id);

    /// <summary>The effect group packages a row brings: 子弹特效DA, then every 命中特效DA ("None" dropped).</summary>
    public static List<string> Groups(JObject row)
    {
        var look = Field(row, Look) as JObject;
        var groups = new List<string>();
        void Add(JToken asset)
        {
            var raw = (string)(asset as JObject)?["AssetPathName"];
            if (string.IsNullOrEmpty(raw) || raw == "None") return;
            var p = Rules.Normalize(raw, out _);
            if (p != null && !groups.Contains(p, StringComparer.OrdinalIgnoreCase)) groups.Add(p);
        }
        Add(Field(look, Effect));
        if (Field(look, Hit) is JArray hits)
            foreach (var h in hits.OfType<JObject>()) Add(h["Value"]);
        return groups;
    }

    /// <summary>The child bullet ids a row spawns (子子弹设置[].召唤子弹ID).</summary>
    public static List<string> ChildIds(JObject row) =>
        (Field(row, Children) as JArray)?.OfType<JObject>().Select(c => Id(Field(c, ChildId))).Where(id => id != null).ToList() ?? new();
}
