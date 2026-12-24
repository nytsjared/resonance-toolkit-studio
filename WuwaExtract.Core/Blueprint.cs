using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>One mesh component the character BP attaches by default (SCS_Node + its *_GEN_VARIABLE template).
/// Transform values are UE units as stored (cm, degrees Pitch/Yaw/Roll); null = UE default (0 / 1).</summary>
public record Attachment(
    string Component,          // InternalVariableName, e.g. OtherCase4 (the name ConfigDB gameplay cues use)
    string ComponentClass,     // SkeletalMeshComponent / StaticMeshComponent
    string Mesh,               // package path, Client/Content/Aki/...
    string Parent,             // ParentComponentOrVariableName, e.g. CharacterMesh0 (null = BP root)
    string Bone,               // AttachToName; null = no socket (follows the parent component, e.g. leader pose)
    double[] Location, double[] Rotation, double[] Scale,  // XYZ / Pitch,Yaw,Roll / XYZ
    bool Visible,              // false when bVisible=false or bHiddenInGame=true
    string AnimClass);         // the component's own ABP, if any

/// <summary>A component's anim blueprint follow map (Kuro `AnimGraphNode_ExtraFollowAnims`): while the owner's main anim
/// instance plays the sequence named by a key, the component plays the mapped sequence (native, Expected: same start, synced).
/// Read from the ABP class default object's `ExtraRibbonAnims` (character sequence name -> prop AnimSequence package).</summary>
public record FollowMap(string Component, string AnimClass, SortedDictionary<string, string> Clips);

public static class Blueprint
{
    /// <summary>The `ExtraRibbonAnims` map of an anim blueprint's exports (its class default object), or an empty map.</summary>
    public static SortedDictionary<string, string> ReadFollowMap(JArray exports)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var o in exports.OfType<JObject>())
        {
            if (o["Properties"]?["ExtraRibbonAnims"] is not JArray pairs) continue;
            foreach (var pair in pairs.OfType<JObject>())
            {
                string key = (string)pair["Key"];
                string seq = (pair["Value"] as JObject)?["ObjectPath"] is JValue v ?   // a row can be empty (Key None, Value null)
                    Rules.Normalize((string)v, out _) : null;
                if (!string.IsNullOrEmpty(key) && seq != null) map[key] = seq;
            }
        }
        return map;
    }

    /// <summary>The one AnimSequence an anim blueprint plays by itself (an idle clip in its graph, such as a flame's `Stand1`), or
    /// null when it names none or several: a set of clips is chosen by the game's logic, not by the blueprint.</summary>
    public static string ReadOwnClip(JArray exports)
    {
        var clips = exports.Descendants().OfType<JObject>()
            .Where(o => ((o["ObjectName"] as JValue)?.Value as string)?.StartsWith("AnimSequence'", StringComparison.Ordinal) == true)
            .Select(o => (o["ObjectPath"] as JValue)?.Value as string).Where(p => !string.IsNullOrEmpty(p))
            .Select(p => Rules.Normalize(p, out _)).Where(p => p != null).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
        return clips.Count == 1 ? clips[0] : null;
    }

    static readonly string[] MeshClasses = { "SkeletalMeshComponent", "StaticMeshComponent" };

    public static List<Attachment> ReadAttachments(JArray exports)
    {
        var byName = exports.OfType<JObject>().Where(o => o["Name"] != null)
            .GroupBy(o => (string)o["Name"]).ToDictionary(g => g.Key, g => g.First());
        var list = new List<Attachment>();
        foreach (var node in exports.OfType<JObject>().Where(o => (string)o["Type"] == "SCS_Node"))
        {
            var p = node["Properties"] as JObject;
            if (p == null) continue;
            string var = (string)p["InternalVariableName"];
            string cls = ((string)p["ComponentClass"]?["ObjectName"] ?? "").Split('\'').ElementAtOrDefault(1) ?? "";
            if (!MeshClasses.Contains(cls) || var == null) continue;
            if (!byName.TryGetValue(var + "_GEN_VARIABLE", out var tmpl)) continue;
            var tp = tmpl["Properties"] as JObject ?? new JObject();
            var meshRef = tp["SkeletalMesh"] ?? tp["StaticMesh"];
            string mesh = meshRef?["ObjectPath"] is JValue v ? Rules.Normalize((string)v, out _) : null;
            if (mesh == null) continue; // empty template: set at runtime (equipped weapon WeaponCase0)
            bool visible = !((bool?)tp["bVisible"] == false || (bool?)tp["bHiddenInGame"] == true);
            string anim = tp["AnimClass"] is JObject acl && acl["ObjectPath"] is JValue av ? Rules.Normalize((string)av, out _) : null;
            list.Add(new Attachment(var, cls, mesh, (string)p["ParentComponentOrVariableName"], (string)p["AttachToName"],
                Vec(tp["RelativeLocation"], "X", "Y", "Z"), Vec(tp["RelativeRotation"], "Pitch", "Yaw", "Roll"),
                Vec(tp["RelativeScale3D"], "X", "Y", "Z"), visible, anim));
        }
        return list;
    }

    /// <summary>The native body component (CharacterMesh0): its mesh and transform, or null.</summary>
    public static Attachment ReadCharacterMesh(JArray exports)
    {
        var o = exports.OfType<JObject>().FirstOrDefault(x => (string)x["Name"] == "CharacterMesh0" && x["Properties"] is JObject p && p["SkeletalMesh"] is JObject sm && sm["ObjectPath"] is JValue);
        if (o == null) return null;
        var tp = (JObject)o["Properties"];
        string mesh = Rules.Normalize((string)tp["SkeletalMesh"]["ObjectPath"], out _);
        return mesh == null ? null : new Attachment("CharacterMesh0", "SkeletalMeshComponent", mesh, null, null,
            Vec(tp["RelativeLocation"], "X", "Y", "Z"), Vec(tp["RelativeRotation"], "Pitch", "Yaw", "Roll"),
            Vec(tp["RelativeScale3D"], "X", "Y", "Z"), true, tp["AnimClass"] is JObject acl && acl["ObjectPath"] is JValue av ? Rules.Normalize((string)av, out _) : null);
    }

    static double[] Vec(JToken t, string a, string b, string c) =>
        t == null ? null : new[] { (double?)t[a] ?? 0, (double?)t[b] ?? 0, (double?)t[c] ?? 0 };
}
