using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>An NPC look: a PD_NpcSetupData DataAsset (Character/NPC/&lt;Body&gt;/Data/.../DA_*), the game's description of one
/// named face / suit / hair combination. The entity templates point at it (db_template.templateconfig
/// ModelComponent.ModelType.NpcModel.Da, Type "Da"; 12,164 of the templates in 3.x), placed entities may override it the same
/// way, and the template's BaseInfoComponent.TidName names it. The DataAsset itself names the meshes (Skel_Body / Skel_Main,
/// Skel_Face, Skel_Hair, Skel_BodyUp, Skel_BodyDown, ChildParts), their materials (Skel_Body_Mat + _Extra, Face_Mat, Hair_Mat,
/// Skel_BodyUp_Mat, Skel_BodyDown_Mat), the outline materials (ReferencedOulineMaterials) and colours / hidden bones.</summary>
public static class NpcLooks
{
    public const string SetupClass = "PD_NpcSetupData_C";
    public const string DataRoot = "Client/Content/Aki/Character/NPC/";

    /// <summary>One mesh of a look: its role (body, face, hair, body_up, body_down, part; body_low = a Skel_Main *_Low mesh, the
    /// game's low-detail stand-in, not part of the look's model), the DataAsset property naming it and the mesh package; the
    /// materials of that part (the main one first, then the extras), as packages.</summary>
    public record LookMesh(string Role, string Property, string Mesh, IReadOnlyList<string> Materials);

    /// <summary>The parsed DataAsset: its meshes, the outline materials and every other property as exported (object references
    /// normalised to package paths where they resolve).</summary>
    public record Look(string Setup, IReadOnlyList<LookMesh> Meshes, IReadOnlyList<string> Outline, JObject Properties)
    {
        /// <summary>The mesh packages the look's model needs, in DataAsset order, without duplicates and without the body_low stand-in.</summary>
        public List<string> MeshPackages => Meshes.Where(m => m.Role != "body_low").Select(m => m.Mesh).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        /// <summary>Every material package of the look: the parts' materials and the outline materials.</summary>
        public List<string> MaterialPackages => Meshes.SelectMany(m => m.Materials).Concat(Outline).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // DataAsset mesh property -> (role, main material property, extra materials property)
    static readonly (string prop, string role, string mat, string extra)[] Parts =
    {
        ("Skel_Body", "body", "Skel_Body_Mat", "Skel_Body_Mat_Extra"),
        ("Skel_Main", "body", "Skel_Body_Mat", "Skel_Body_Mat_Extra"),
        ("Skel_Face", "face", "Face_Mat", "Face_Mat_Extra"),
        ("Skel_Hair", "hair", "Hair_Mat", "Hair_Mat_Extra"),
        ("Skel_BodyUp", "body_up", "Skel_BodyUp_Mat", "Skel_BodyUp_Mat_Extra"),
        ("Skel_BodyDown", "body_down", "Skel_BodyDown_Mat", "Skel_BodyDown_Mat_Extra"),
    };

    /// <summary>Is this package a setup DataAsset by its path (a DA_* package in a Data folder below Character/NPC)?</summary>
    public static bool IsSetupPath(string package) =>
        package != null && package.StartsWith(DataRoot, StringComparison.OrdinalIgnoreCase)
        && package.Contains("/Data/", StringComparison.OrdinalIgnoreCase)
        && package.Substring(package.LastIndexOf('/') + 1).StartsWith("DA_", StringComparison.OrdinalIgnoreCase);

    /// <summary>Every setup DataAsset package in the paks (by path; the class is checked when it is read).</summary>
    public static List<string> SetupPackages(IFileProvider prov) =>
        prov.Files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
            .Select(k => k.Substring(0, k.Length - ".uasset".Length)).Where(IsSetupPath).Distinct(StringComparer.OrdinalIgnoreCase)   // a package in two archives is listed once
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    static string Pkg(JToken t) => t?["ObjectPath"] is JValue v && v.Type == JTokenType.String ? Rules.Normalize((string)v, out _) : null;

    static List<string> Pkgs(JToken t) => t is JArray a ? a.Select(Pkg).Where(p => p != null).ToList() : Pkg(t) is { } p ? new List<string> { p } : new List<string>();

    /// <summary>The look a setup DataAsset describes (its exported JSON), or null when the package is not one.</summary>
    public static Look Parse(string setup, JArray exports)
    {
        string leaf = setup.Substring(setup.LastIndexOf('/') + 1);
        var obj = exports.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == SetupClass && string.Equals((string)o["Name"], leaf, StringComparison.OrdinalIgnoreCase))
                  ?? exports.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == SetupClass);
        if (obj?["Properties"] is not JObject props) return null;
        var meshes = new List<LookMesh>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (prop, role, mat, extra) in Parts)
        {
            var mesh = Pkg(props[prop]);
            used.Add(prop); used.Add(mat); used.Add(extra);
            if (mesh == null) continue;
            var mats = Pkgs(props[mat]).Concat(Pkgs(props[extra])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // one mesh named by two properties (Skel_Main = Skel_Body, Skel_BodyUp = Skel_Body): one entry, the materials joined
            if (meshes.FindIndex(m => m.Mesh.Equals(mesh, StringComparison.OrdinalIgnoreCase)) is var dup && dup >= 0)
            {
                var d = meshes[dup];
                meshes[dup] = d with { Materials = d.Materials.Concat(mats).Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
                continue;
            }
            string r = prop == "Skel_Main" && mesh.EndsWith("_Low", StringComparison.OrdinalIgnoreCase) ? "body_low" : role;
            meshes.Add(new LookMesh(r, prop, mesh, mats));
        }
        // ChildParts: extra meshes (each an object with its own mesh / materials, or a plain mesh reference)
        if (props["ChildParts"] is JArray parts)
        {
            foreach (var part in parts)
            {
                string mesh = Pkg(part) ?? Pkg(part?["SkeletalMesh"]) ?? Pkg(part?["Mesh"]) ?? Pkg(part?["Skel_Body"]);
                if (mesh == null) continue;
                var mats = new List<string>();
                if (part is JObject po) foreach (var kv in po) if (kv.Key.Contains("Mat", StringComparison.Ordinal)) mats.AddRange(Pkgs(kv.Value));
                if (meshes.Any(m => m.Mesh.Equals(mesh, StringComparison.OrdinalIgnoreCase))) continue;
                meshes.Add(new LookMesh("part", "ChildParts", mesh, mats.Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
            }
            used.Add("ChildParts");
        }
        var outline = Pkgs(props["ReferencedOulineMaterials"]);
        used.Add("ReferencedOulineMaterials"); used.Add("NativeClass");
        var rest = new JObject();
        foreach (var kv in props)
            if (!used.Contains(kv.Key)) rest[kv.Key] = Normalised(kv.Value);
        return new Look(setup, meshes, outline, rest);
    }

    /// <summary>Object references as package paths (an {ObjectName, ObjectPath} pair -> "Client/Content/..."), the rest as it is.</summary>
    static JToken Normalised(JToken t)
    {
        if (t is JObject o && o["ObjectPath"] is JValue && o.Count <= 2 && o["ObjectName"] != null) return Rules.Normalize((string)o["ObjectPath"], out _) ?? (JToken)o;
        if (t is JArray a) return new JArray(a.Select(Normalised));
        if (t is JObject oo) { var r = new JObject(); foreach (var kv in oo) r[kv.Key] = Normalised(kv.Value); return r; }
        return t;
    }

    /// <summary>Reads and parses one setup DataAsset from the paks; null when missing or not a setup.</summary>
    public static Look Read(IFileProvider prov, string setup)
    {
        if (!prov.TryGetGameFile(setup, out var gf)) return null;
        try
        {
            var exports = JArray.Parse(JsonConvert.SerializeObject(prov.LoadPackage(gf).GetExports()));
            return Parse(setup, exports);
        }
        catch (Exception) { return null; }
    }

    /// <summary>The look as the catalog writes it.</summary>
    public static JObject ToJson(Look look) => new()
    {
        ["setup"] = look.Setup,
        ["meshes"] = new JArray(look.Meshes.Select(m => new JObject
        {
            ["role"] = m.Role, ["property"] = m.Property, ["mesh"] = m.Mesh, ["materials"] = new JArray(m.Materials),
        })),
        ["outline_materials"] = new JArray(look.Outline),
        ["properties"] = look.Properties,
    };
}
