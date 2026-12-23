using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The entities placed in the game's maps (ConfigDB db_level_entity.levelentityconfig, 214,835 rows in 3.x) with
/// what they show: each row names its entity template (BlueprintType = db_template.templateconfig BlueprintType, unique
/// per template) and carries its own component JSON, whose BaseInfoComponent.TidName / ModelComponent override the
/// template's. In-game names often come from there, not from the template: BP_NH_MaleM_174's only template is called
/// "S.I.G.M.A." (a copy of S.I.G.M.A.'s template), the entity placed with it in map 906 "Arsenio".</summary>
public static class PlacedEntities
{
    public const string LevelEntityDb = "Client/Content/Aki/ConfigDB/db_level_entity.db";

    /// <summary>One placed entity: its effective model (ModelType.ModelId, or 0), blueprint path and NPC mesh path (as
    /// written, /Game/...; null when absent) and name key (TidName), each its own value, else its template's.</summary>
    public record Placed(int Model, string BlueprintPath, string MeshPath, string TidName, string Da = null);

    static JObject FirstJson(byte[] b)
    {
        if (b == null) return null;
        var s = System.Text.Encoding.UTF8.GetString(b);
        int i = s.IndexOf("{\"", StringComparison.Ordinal);
        if (i < 0) return null;
        try
        {
            using var r = new JsonTextReader(new StringReader(s.Substring(i))) { DateParseHandling = DateParseHandling.None };
            return JToken.ReadFrom(r) as JObject;
        }
        catch (JsonException) { return null; }
    }

    static (int model, string bp, string mesh, string da) ModelOf(JObject j)
    {
        if (j?.SelectToken("ModelComponent.ModelType") is not JObject mt) return (0, null, null, null);
        int model = mt["ModelId"] is JValue { Type: JTokenType.Integer } m ? (int)m : 0;
        string bp = mt["BlueprintPath"] is JValue { Type: JTokenType.String } p ? (string)p : null;
        string mesh = mt.SelectToken("NpcModel.Mesh") is JValue { Type: JTokenType.String } ms ? (string)ms : null;
        // NpcModel {Type "Da", Da}: the NPC look (PD_NpcSetupData package, /Game/...); as a package path
        string da = mt.SelectToken("NpcModel.Da") is JValue { Type: JTokenType.String } d && ((string)d).StartsWith("/Game/", StringComparison.Ordinal) ? Rules.Normalize((string)d, out _) : null;
        return (model, bp, mesh, da);
    }

    static string TidOf(JObject j) => j?.SelectToken("BaseInfoComponent.TidName") is JValue { Type: JTokenType.String } t ? (string)t : null;

    /// <summary>Every placed entity with a model or a name.</summary>
    public static List<Placed> Read(IFileProvider prov)
    {
        var templates = new Dictionary<string, JObject>(StringComparer.Ordinal);
        foreach (var t in EntityTemplates.Read(prov))
            if (t.Type != null) templates[t.Type] = FirstJson(System.Text.Encoding.UTF8.GetBytes(t.Text));
        var list = new List<Placed>();
        if (!prov.TryGetGameFile(LevelEntityDb, out _)) return list;
        ModelNames.Rows(prov, LevelEntityDb, "SELECT BlueprintType, BinData FROM levelentityconfig", rd =>
        {
            if (rd.IsDBNull(1)) return;
            var own = FirstJson((byte[])rd.GetValue(1));
            var tpl = rd.IsDBNull(0) ? null : templates.GetValueOrDefault(rd.GetString(0));
            var m = ModelOf(own);
            if (m.model == 0 && m.bp == null && m.mesh == null && m.da == null) m = ModelOf(tpl);
            string tid = TidOf(own) ?? TidOf(tpl);
            if (m.model != 0 || m.bp != null || m.mesh != null || m.da != null || tid != null) list.Add(new Placed(m.model, m.bp, m.mesh, tid, m.da));
        });
        return list;
    }

    /// <summary>A placeholder name the game shows for an unknown entity ("???"): not a name.</summary>
    public static bool IsPlaceholder(string name) => string.IsNullOrWhiteSpace(name) || name.Trim().All(c => c == '?' || c == '？');

    /// <summary>The name more than half of these placements show (placeholders left out), else null: a blueprint or model
    /// shared by many different NPCs (BP_NH_FemaleM_Base: Lenore, Tulia, Inara ...) gets none.</summary>
    public static string Majority(IEnumerable<string> names)
    {
        var real = names.Where(n => !IsPlaceholder(n)).ToList();
        if (real.Count == 0) return null;
        var top = real.GroupBy(n => n, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First();
        return top.Count() * 2 > real.Count ? top.Key : null;
    }
}
