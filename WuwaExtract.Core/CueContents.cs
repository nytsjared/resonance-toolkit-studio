using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>What a cue puts into the scene, read from the package JSONs the walk exported (so an add-on can offer only the
/// states that place something). Places: "meshes" (a mesh DataAsset or a Niagara mesh renderer), else "sprites" (Niagara
/// sprite / ribbon renderers only), else "material" (MaterialController or material / texture swap DataAssets only), else
/// "nothing" (UI icon textures, screen / audio / post-process data, empty group, package not exported). A "meshes" cue can
/// carry sprites and material too: see the counts. Meshes = one entry per mesh the placer would create (mesh DataAsset or
/// mesh renderer; a renderer with several meshes counts each), as package names. Renderers are counted whether or not their
/// emitter is enabled. Other = export types that place nothing here; NotOnDisk = packages the walk did not write.</summary>
public record CueContents(string Places, List<string> Meshes, int MeshRenderers, int SpriteRenderers, int RibbonRenderers,
                          int MaterialControllers, List<string> Other, List<string> NotOnDisk)
{
    public static readonly string[] Order = { "meshes", "sprites", "material", "nothing" };

    /// <summary>load(package) = the package's exported JSON, or null when it is not on disk.</summary>
    public static CueContents Classify(string group, Func<string, JArray> load)
    {
        var acc = new Acc();
        string pkg = string.IsNullOrEmpty(group) ? null : Rules.Normalize(group, out _);
        if (pkg == null) acc.Other.Add(string.IsNullOrEmpty(group) ? "empty group" : "outside Client/Content/Aki");
        else Visit(pkg, load, acc, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        string places = acc.Meshes.Count > 0 ? "meshes" : acc.Sprite + acc.Ribbon > 0 ? "sprites" : acc.Mat > 0 ? "material" : "nothing";
        return new CueContents(places, acc.Meshes, acc.MeshR, acc.Sprite, acc.Ribbon, acc.Mat, acc.Other.Distinct().ToList(), acc.Missing);
    }

    class Acc
    {
        public readonly List<string> Meshes = new(), Other = new(), Missing = new();
        public int MeshR, Sprite, Ribbon, Mat;
    }

    static void Visit(string pkg, Func<string, JArray> load, Acc acc, HashSet<string> seen)
    {
        if (!seen.Add(pkg)) return;
        if (pkg.Contains("/MaterialController/", StringComparison.OrdinalIgnoreCase)) { acc.Mat++; return; }
        var exports = load(pkg);
        if (exports == null) { acc.Missing.Add(pkg); return; }
        var objs = exports.OfType<JObject>().ToList();
        if (objs.Any(o => (string)o["Type"] == "NiagaraSystem"))
        {
            foreach (var o in objs)
                switch ((string)o["Type"])
                {
                    case "NiagaraMeshRendererProperties":
                        acc.MeshR++;
                        acc.Meshes.AddRange(Refs(o, k => k.StartsWith("ParticleMesh") || k.StartsWith("Meshes")).Select(Leaf));
                        break;
                    case "NiagaraSpriteRendererProperties": acc.Sprite++; break;
                    case "NiagaraRibbonRendererProperties": acc.Ribbon++; break;
                }
            return;
        }
        var main = objs.FirstOrDefault(o => (string)o["Type"] != "KuroMaterialContainerDataCache");
        string type = (string)main?["Type"] ?? "no export";
        switch (type)
        {
            case "EffectModelGroup_C":
                foreach (var r in Refs(main, k => k.StartsWith("EffectData") && k.EndsWith(".Key"))) Visit(r, load, acc, seen);
                break;
            case "EffectModelNiagara_C":
                foreach (var r in Refs(main, k => k.EndsWith("NiagaraRef"))) Visit(r, load, acc, seen);
                break;
            case "EffectModelSkeletalMesh_C":
                acc.Meshes.AddRange(Refs(main, k => k.EndsWith("SkeletalMeshRef")).Select(Leaf));
                break;
            case "EffectModelStaticMesh_C":
                acc.Meshes.AddRange(Refs(main, k => k.EndsWith("StaticMeshRef") || k.EndsWith("MeshRef")).Select(Leaf));
                break;
            default:
                if (type.Contains("Material", StringComparison.OrdinalIgnoreCase)) acc.Mat++;   // e.g. KuroChangeMaterialsTextures
                else acc.Other.Add(type);
                break;
        }
    }

    /// <summary>Normalised package refs below Properties whose key path passes the filter.</summary>
    static IEnumerable<string> Refs(JObject export, Func<string, bool> key)
    {
        var acc = new List<(string key, string raw)>();
        if (export["Properties"] is JObject props) Rules.CollectRefs(props, "", acc);
        return acc.Where(r => key(r.key)).Select(r => Rules.Normalize(r.raw, out _)).Where(p => p != null).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    static string Leaf(string pkg) => pkg.Substring(pkg.LastIndexOf('/') + 1);

    static readonly HashSet<string> Prefixes = new(StringComparer.OrdinalIgnoreCase) { "DA", "NS", "Fx", "Group" };
    static readonly Regex SkillCode = new(@"^R\d+[A-Za-z]{0,2}\d*[A-Za-z]?$");
    static readonly Regex ModelFolder = new(@"R\d+T\d+([A-Za-z]+?)Md\d+", RegexOptions.IgnoreCase);

    /// <summary>The character's name words, from the model folders in its cue groups' paths: R2T1AimisiMd10011 -> Aimisi.</summary>
    public static HashSet<string> CharacterWords(IEnumerable<string> groups) =>
        groups.Where(g => g != null).SelectMany(g => ModelFolder.Matches(g).Select(m => m.Groups[1].Value))
              .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>A short name taken from the group's own name (no invented words): the last path part with leading tokens
    /// dropped while they are DA / NS / Fx / Group, a skill code (R1a, R1s, R2a01 ...) or one of the character words
    /// (CharacterWords). At least one token stays. DA_Fx_Aimisi_R1a_Level2 -> Level2, DA_FX_Group_Aimisi_R1a_ChibangR ->
    /// ChibangR, DA_Fx_Group_Aimisi_R1a_Execute_Hit_03 -> Execute_Hit_03. Null when there is no group.</summary>
    public static string ShortName(string group, ISet<string> characterWords)
    {
        if (string.IsNullOrEmpty(group)) return null;
        var p = Rules.Normalize(group, out _) ?? group;
        var tokens = p.Substring(p.LastIndexOf('/') + 1).Split('_').ToList();
        while (tokens.Count > 1 && (Prefixes.Contains(tokens[0]) || SkillCode.IsMatch(tokens[0]) || characterWords.Contains(tokens[0])))
            tokens.RemoveAt(0);
        return string.Join("_", tokens);
    }
}
