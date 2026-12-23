using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>
/// The entity templates: which model, blueprint, mesh or NPC look an entity has, and its name key. Up to 3.x they are the
/// rows of db_template.db (JSON inside the row); from 4.0 on each one is a small FlatBuffers file of its own under
/// Config/UniverseEditorConfig/Templates. Both come out as the same JSON text.
/// </summary>
internal static class EntityTemplates
{
    internal const string Folder = "Client/Content/Aki/Config/UniverseEditorConfig/Templates/";

    /// <summary>One template: its id, its key (levelentityconfig.BlueprintType) and its JSON. A row's text can have
    /// other bytes before the first '{'. For a file the JSON has ModelComponent.ModelType, BaseInfoComponent.TidName and
    /// "Paths", every other game path the file names.</summary>
    internal sealed record Template(long Id, string Type, string Text);

    static readonly ConditionalWeakTable<IFileProvider, List<Template>> Cache = new();
    static readonly Regex GamePath = new(@"/Game/[\w/.\-]+", RegexOptions.Compiled);

    internal static List<Template> Read(IFileProvider prov)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(prov, out var known)) return known;
            var list = prov.TryGetGameFile(Roles.TemplateDb, out _) ? FromTable(prov) : FromFiles(prov);
            Cache.Add(prov, list);
            return list;
        }
    }

    static List<Template> FromTable(IFileProvider prov)
    {
        var list = new List<Template>();
        ModelNames.Rows(prov, Roles.TemplateDb, "SELECT Id, BlueprintType, BinData FROM templateconfig", rd =>
        {
            if (rd.IsDBNull(2) || rd.GetValue(2) is not byte[] b) return;
            list.Add(new Template(rd.IsDBNull(0) ? 0 : Convert.ToInt64(rd.GetValue(0)), rd.IsDBNull(1) ? null : rd.GetString(1), Encoding.UTF8.GetString(b)));
        });
        return list;
    }

    static List<Template> FromFiles(IFileProvider prov)
    {
        var list = new List<Template>();
        foreach (var path in prov.Files.Keys.Where(k => k.StartsWith(Folder, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            if (!long.TryParse(Path.GetFileNameWithoutExtension(path), out _)) continue;   // the key list beside the templates
            try { if (prov.TrySaveAsset(path, out var b) && Decode(b) is { } t) list.Add(t); }
            catch (Exception) { }   // one unreadable file does not stop the list
        }
        return list.OrderBy(t => t.Id).ToList();
    }

    /// <summary>EntityTemplate: 5 key, 6 {0 components}, 7 id; a component: 0 its name, 2 its data.
    /// ModelComponent: 1 kind, 2 ModelType; BaseInfoComponent: 1 TidName.</summary>
    static Template Decode(byte[] b)
    {
        var root = new Weapons.Fb(b);
        var o = new JObject();
        foreach (var c in root.Table(6)?.Tables(0) ?? new())
        {
            string name = c.Str(0);
            if (name == "BaseInfoComponent" && c.Table(2)?.Str(1) is { } tid) o[name] = new JObject { ["TidName"] = tid };
            else if (name == "ModelComponent" && c.Table(2) is { } d && d.Table(2) is { } m && ModelType(d.Byte(1), m) is { } type) o[name] = new JObject { ["ModelType"] = type };
        }
        o["Paths"] = new JArray(GamePath.Matches(Encoding.UTF8.GetString(b)).Select(x => x.Value)
                                        .Where(p => !p.StartsWith("/Game/Aki/UniverseEditor/", StringComparison.Ordinal)).Distinct());
        return new Template(root.Int(7), root.Str(5), o.ToString(Formatting.None));
    }

    static JObject ModelType(int kind, Weapons.Fb m)
    {
        switch (kind)
        {
            case 1:   // {0 kind of model, 1 blueprint, 2 {1 mesh}}
                var animal = new JObject { ["Type"] = "Animal", ["BlueprintPath"] = m.Str(1) };
                if (m.Table(2)?.Str(1) is { } am) animal["AnimalModel"] = new JObject { ["Type"] = "Mesh", ["Mesh"] = am };
                return animal;
            case 2: return new JObject { ["Type"] = "LevelPrefab", ["PrefabPath"] = m.Str(2) };
            case 3: return new JObject { ["Type"] = "ModelId", ["ModelId"] = m.Int(1) };
            case 4:   // {1 blueprint, 2 kind of look (2 Da, 3 Mesh), 3 {1 its path}}
                var npc = new JObject { ["Type"] = "Npc", ["BlueprintPath"] = m.Str(1) };
                string look = m.Byte(2) switch { 2 => "Da", 3 => "Mesh", _ => null };
                if (look != null && m.Table(3)?.Str(1) is { } p) npc["NpcModel"] = new JObject { ["Type"] = look, [look] = p };
                return npc;
            default: return null;
        }
    }
}
