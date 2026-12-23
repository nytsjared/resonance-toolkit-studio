using Newtonsoft.Json.Linq;

namespace WuwaExtract;

// What the extractor follows, mirroring effect_resolver.py. Everything else is counted, not followed.
public enum Want { Effect, Anim, Niagara, Mesh, Material, Texture, MatAny }

public static class Rules
{
    // keyPath is the property path below "Properties", e.g. "OverrideMaterials.ExplicitMat".
    public static Want? Classify(string exportType, string packagePath, string keyPath)
    {
        var segs = keyPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        string top = segs.Length > 0 ? segs[0] : "";
        string last = segs.Length > 0 ? segs[^1] : "";

        if (last is "EffectDataAssetRef" or "MaterialAssetData") return Want.Effect; // any anim notify
        // a MaterialController group lists its member controllers as DataMap keys ("PD_CharacterControllerData_C'<path>'"): follow them
        if (exportType == "PD_CharacterControllerDataGroup_C" && top == "DataMap" && last == "Key") return Want.MatAny;
        if (packagePath.Contains("/MaterialController/", StringComparison.OrdinalIgnoreCase)) return Want.MatAny;

        switch (exportType)
        {
            case "EffectModelGroup_C":
                return top == "EffectData" && last == "Key" ? Want.Effect : null;
            case "EffectModelSkeletalMesh_C":
                return last == "SkeletalMeshRef" ? Want.Mesh : last == "AnimationRef" ? Want.Anim : null;
            case "EffectModelNiagara_C":
                return last == "NiagaraRef" ? Want.Niagara : null;
            case "EffectModelStaticMesh_C":
                return last is "StaticMeshRef" or "MeshRef" ? Want.Mesh : null;
            case "NiagaraMeshRendererProperties":
                return top.StartsWith("ParticleMesh") || top == "Meshes" ? Want.Mesh : top == "OverrideMaterials" ? Want.Material : null;
            case "NiagaraSpriteRendererProperties":
            case "NiagaraRibbonRendererProperties":
                return top == "Material" ? Want.Material : null;
            case "SkeletalMesh":
            case "StaticMesh":
                return top is "SkeletalMaterials" or "StaticMaterials" or "Materials" ? Want.Material : null;
            case "AnimMontage":
            case "AnimComposite":
                // the sequences a montage / composite plays (a prop's montage reached through a DataAsset's AnimationRef)
                return last == "AnimReference" ? Want.Anim : null;
            case "MaterialInstanceConstant":
                return top == "Parent" ? Want.Material : top == "TextureParameterValues" ? Want.Texture : null;
        }
        return null;
    }

    public static bool TypeMatches(Want w, string type) => w switch
    {
        Want.Effect => true,
        Want.Anim => type is "AnimSequence" or "AnimMontage" or "AnimComposite",
        Want.Niagara => type == "NiagaraSystem",
        Want.Mesh => type is "StaticMesh" or "SkeletalMesh",
        Want.Material => type is "Material" or "MaterialInstanceConstant",
        Want.Texture => type.StartsWith("Texture") && !type.Contains("RenderTarget"),
        Want.MatAny => type is "Material" or "MaterialInstanceConstant" or "PD_CharacterControllerData_C" or "PD_CharacterControllerDataGroup_C" || type.StartsWith("Texture2D"),
        _ => false,
    };

    // 'Class'/Game/Aki/x/y.y', '/Game/Aki/x/y.y', 'Client/Content/Aki/x/y.N' -> 'Client/Content/Aki/x/y' or null + reason
    public static string Normalize(string raw, out string reason)
    {
        reason = null;
        var p = raw;
        int q = p.IndexOf('\'');
        if (q >= 0) { int q2 = p.LastIndexOf('\''); p = p.Substring(q + 1, (q2 > q ? q2 : p.Length) - q - 1); }
        int slash = p.LastIndexOf('/'), dot = p.LastIndexOf('.');
        if (dot > slash) p = p.Substring(0, dot);
        if (p.StartsWith("/Game/Aki/")) p = "Client/Content/Aki/" + p.Substring("/Game/Aki/".Length);
        if (p.StartsWith("/Game/__MapBaked__/")) p = "Client/Content/__MapBaked__/" + p.Substring("/Game/__MapBaked__/".Length);
        // the baked map packages (HLOD meshes, their material instances and textures) sit beside Aki
        if (!p.StartsWith("Client/Content/Aki/", StringComparison.OrdinalIgnoreCase) && !p.StartsWith("Client/Content/__MapBaked__/Aki/", StringComparison.OrdinalIgnoreCase))
        {
            reason = p.StartsWith("Engine/") || p.StartsWith("/Engine/") || p.StartsWith("/Script/") ? "engine/script path" : "outside Client/Content/Aki";
            return null;
        }
        return p;
    }

    /// <summary>'/Engine/EngineResources/X.X' -> 'Engine/Content/EngineResources/X' (engine textures a material binds, e.g.
    /// DefaultTextureCube_Low); null for anything else.</summary>
    /// <summary>An object's full path name ("/Game/x/Pkg.Outer:Sub.Object") -> its package ("Client/Content/Aki/x/Pkg"): cut at
    /// the first dot after the last slash (Normalize cuts at the last dot, which keeps the outers of a nested object).</summary>
    public static string PackageOfObjectPath(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath)) return null;
        int slash = fullPath.LastIndexOf('/'), dot = fullPath.IndexOf('.', slash + 1);
        return Normalize(dot > slash ? fullPath.Substring(0, dot) : fullPath, out _);
    }

    public static string NormalizeEngine(string raw)
    {
        var p = raw;
        int q = p.IndexOf('\'');
        if (q >= 0) { int q2 = p.LastIndexOf('\''); p = p.Substring(q + 1, (q2 > q ? q2 : p.Length) - q - 1); }
        int slash = p.LastIndexOf('/'), dot = p.LastIndexOf('.');
        if (dot > slash) p = p.Substring(0, dot);
        if (p.StartsWith("/Engine/") && !p.StartsWith("/Engine/Content/")) return "Engine/Content/" + p.Substring("/Engine/".Length);
        return p.StartsWith("Engine/Content/") ? p : null;
    }

    public static void CollectRefs(JToken t, string keyPath, List<(string key, string raw)> acc)
    {
        if (t is JObject o)
        {
            foreach (var pr in o.Properties())
            {
                if ((pr.Name is "ObjectPath" or "AssetPathName") && pr.Value.Type == JTokenType.String)
                    acc.Add((keyPath, (string)pr.Value));
                else if (pr.Name == "Key" && pr.Value.Type == JTokenType.String && ((string)pr.Value).Contains('\''))
                    acc.Add((keyPath + ".Key", (string)pr.Value));
                else
                    CollectRefs(pr.Value, keyPath.Length == 0 ? pr.Name : keyPath + "." + pr.Name, acc);
            }
        }
        else if (t is JArray a) foreach (var c in a) CollectRefs(c, keyPath, acc);
    }
}
