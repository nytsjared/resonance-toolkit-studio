using Newtonsoft.Json.Linq;

namespace WuwaExtract.Niagara;

// Transforms file v4: sprite and ribbon renderers (niagara_vm.py sprite_entry / ribbon_entry; NIAGARA_VM.md "Version 4").
//
// For a reader new to this: a sprite renderer draws each particle as a flat quad facing the camera (or aligned to its
// velocity, or to a custom vector); its size, rotation, colour and flipbook frame (SubImageIndex) are particle
// attributes, folded here exactly like a mesh particle's scale. A ribbon renderer joins the particles of one emitter into
// a strip, ordered by age (or RibbonLinkOrder): its shape is where those particles are. If every particle sits at the same
// place, the strip only gets a shape from the emitter moving over time, which no constant can describe.

public static class NiagaraRenderers
{
    /// <summary>One particle attribute a renderer reads: json key, binding property, default attribute name, role.</summary>
    public record Spec(string Key, string Prop, string Attr, string Role);

    /// <summary>Folds the attributes of one renderer: (bindings, attributes, runtime rows). Supplied by NiagaraTransforms.</summary>
    public delegate (JObject bindings, JObject attributes, JArray runtime) AttrFolder(JObject rprops, IEnumerable<Spec> specs);

    static readonly Spec[] DynSpecs =
    {
        new("dynamic0", "DynamicMaterialBinding", "DynamicMaterialParameter", "Dynamic"),
        new("dynamic1", "DynamicMaterial1Binding", "DynamicMaterialParameter1", "Dynamic"),
        new("dynamic2", "DynamicMaterial2Binding", "DynamicMaterialParameter2", "Dynamic"),
        new("dynamic3", "DynamicMaterial3Binding", "DynamicMaterialParameter3", "Dynamic"),
    };

    public const string SpineStatic = "every particle has the same position: the ribbon gets its shape only from the emitter / socket moving " +
                                      "over time (world-space emitter); it cannot be reduced to constants";
    public const string SpineAge = "position folds over age: the ribbon at one moment runs through particles of every age, newest (age 0, " +
                                   "head) to oldest (age 1, tail), so these points are its spine, assuming one ribbon and a steady spawn";
    public const string SpineRuntime = "position stays symbolic: no spine from the data alone";

    // ------------------------------------------------------------------ small readers (Python's .get semantics)

    static JToken G(JToken t, string key) => t is JObject o ? o[key] : null;
    static bool IsNull(JToken t) => t == null || t.Type == JTokenType.Null;
    static string EnumTail(JToken v, string dflt) => v?.Type == JTokenType.String && (string)v != "" ? ((string)v).Split("::")[^1] : dflt;
    static JToken OrNull(JToken t) => t == null ? JValue.CreateNull() : t.DeepClone();

    static JArray Vec2(JToken d, double x, double y)
    {
        var o = d as JObject;
        return new JArray(o?["X"] != null ? (double)o["X"] : x, o?["Y"] != null ? (double)o["Y"] : y);
    }

    static string PkgPath(JToken reference)
    {
        string p = reference is JObject o ? (string)o["ObjectPath"] : reference?.Type == JTokenType.String ? (string)reference : null;
        if (string.IsNullOrEmpty(p)) return null;
        if (p.Contains('\'')) p = p.Split('\'')[1];
        int dot = p.LastIndexOf('.');
        if (dot > p.LastIndexOf('/')) p = p.Substring(0, dot);
        return p.StartsWith("/Game/Aki/") ? "Client/Content/Aki/" + p.Substring("/Game/Aki/".Length) : p;
    }

    /// <summary>MaterialUserParamBinding's parameter name (a User.* material override), or null.</summary>
    static string UserParam(JObject rprops)
    {
        string n = (string)G(G(rprops["MaterialUserParamBinding"], "Parameter"), "Name");
        return !string.IsNullOrEmpty(n) && n != "None" ? n : null;
    }

    /// <summary>Renderer properties as stored, minus bindings and materials (absent = UE default).</summary>
    static JObject RawProperties(JObject rprops)
    {
        var o = new JObject();
        foreach (var p in rprops.Properties())
            if (!p.Name.EndsWith("Binding") && p.Name != "Material" && p.Name != "MaterialUserParamBinding") o[p.Name] = p.Value.DeepClone();
        return o;
    }

    static int SortHint(JObject rprops) => IsNull(rprops["SortOrderHint"]) ? 0 : (int)rprops["SortOrderHint"];
    static JToken Quality(JObject rprops) => OrNull(G(rprops["Platforms"], "QualityLevelMask"));

    // ------------------------------------------------------------------ sprite

    public static JObject Sprite(int ri, JObject rp, JObject rprops, bool enabled, AttrFolder fold)
    {
        string alignment = EnumTail(rprops["Alignment"], "Unaligned");
        string facing = EnumTail(rprops["FacingMode"], "FaceCamera");
        var specs = new List<Spec>
        {
            new("position", "PositionBinding", "Position", "Position"), new("color", "ColorBinding", "Color", "Color"),
            new("spriteSize", "SpriteSizeBinding", "SpriteSize", "SpriteSize"),
            new("spriteRotation", "SpriteRotationBinding", "SpriteRotation", "SpriteRotation"),
            new("subImageIndex", "SubImageIndexBinding", "SubImageIndex", "SubImageIndex"),
            new("cameraOffset", "CameraOffsetBinding", "CameraOffset", "CameraOffset"),   // cm toward the camera (CameraOffset module)
        };
        if (alignment == "VelocityAligned") specs.Add(new("velocity", "VelocityBinding", "Velocity", "Velocity"));
        if (alignment == "CustomAlignment") specs.Add(new("spriteAlignment", "SpriteAlignmentBinding", "SpriteAlignment", "Vector"));
        if (facing == "CustomFacingVector") specs.Add(new("spriteFacing", "SpriteFacingBinding", "SpriteFacing", "Vector"));
        var (bnd, attrs, rrun) = fold(rprops, specs.Concat(DynSpecs));
        return new JObject
        {
            ["export"] = ri, ["name"] = (string)rp["Name"], ["enabled"] = enabled,
            ["material"] = PkgPath(rprops["Material"]), ["materialUserParam"] = UserParam(rprops),
            ["alignment"] = alignment, ["facingMode"] = facing,
            ["pivotInUV"] = Vec2(rprops["PivotInUVSpace"], 0.5, 0.5), ["subImageSize"] = Vec2(rprops["SubImageSize"], 1.0, 1.0),
            ["subImageBlend"] = rprops["bSubImageBlend"]?.Type == JTokenType.Boolean && (bool)rprops["bSubImageBlend"],
            ["sortMode"] = EnumTail(rprops["SortMode"], "None"), ["sortOrderHint"] = SortHint(rprops),
            ["qualityLevelMask"] = Quality(rprops), ["properties"] = RawProperties(rprops),
            ["bindings"] = bnd, ["attributes"] = attrs, ["runtime"] = rrun,
        };
    }

    // ------------------------------------------------------------------ ribbon

    public static JObject Ribbon(int ri, JObject rp, JObject rprops, bool enabled, AttrFolder fold)
    {
        string facing = EnumTail(rprops["FacingMode"], "Screen");
        var specs = new List<Spec>
        {
            new("position", "PositionBinding", "Position", "Position"), new("color", "ColorBinding", "Color", "Color"),
            new("ribbonWidth", "RibbonWidthBinding", "RibbonWidth", "RibbonWidth"),
            new("ribbonTwist", "RibbonTwistBinding", "RibbonTwist", "RibbonTwist"),
            new("ribbonId", "RibbonIdBinding", "RibbonID", "Id"),
            new("ribbonLinkOrder", "RibbonLinkOrderBinding", "RibbonLinkOrder", "LinkOrder"),
        };
        // U0 override: only meaningful when UV0Settings.bEnablePerParticleUOverride (the particle writes the U of its ribbon vertex)
        if (rprops["UV0Settings"] is JObject u0s && u0s["bEnablePerParticleUOverride"]?.Type == JTokenType.Boolean && (bool)u0s["bEnablePerParticleUOverride"])
            specs.Add(new("ribbonU0Override", "U0OverrideBinding", "RibbonU0Override", "U0Override"));
        if (facing is "Custom" or "CustomSideVector") specs.Add(new("ribbonFacing", "RibbonFacingBinding", "RibbonFacing", "Vector"));
        var (bnd, attrs, rrun) = fold(rprops, specs.Concat(DynSpecs));

        // the spine: what Position gives over age
        var pos = (JObject)attrs["position"];
        var at = pos["atAge"] as JObject;
        JObject spine;
        if ((bool)pos["constant"])
            spine = new JObject { ["source"] = "static", ["points"] = new JArray(pos["value"].DeepClone()), ["inputs"] = new JArray(), ["note"] = SpineStatic };
        else if (at != null && ((JArray)at["values"]).All(row => ((JArray)row).All(v => !IsNull(v))))
            spine = new JObject { ["source"] = "age", ["points"] = at["values"].DeepClone(), ["inputs"] = new JArray(), ["note"] = SpineAge };
        else
        {
            var ins = new SortedSet<string>(rrun.Where(x => (string)x["role"] == "position").SelectMany(x => x["inputs"].Select(i => (string)i)), StringComparer.Ordinal);
            spine = new JObject { ["source"] = "runtime", ["points"] = JValue.CreateNull(), ["inputs"] = new JArray(ins), ["note"] = SpineRuntime };
        }

        return new JObject
        {
            ["export"] = ri, ["name"] = (string)rp["Name"], ["enabled"] = enabled,
            ["material"] = PkgPath(rprops["Material"]), ["materialUserParam"] = UserParam(rprops),
            ["facingMode"] = facing,
            ["uv0Settings"] = rprops["UV0Settings"] is JObject u0 ? u0.DeepClone() : new JObject(),
            ["uv1Settings"] = rprops["UV1Settings"] is JObject u1 ? u1.DeepClone() : new JObject(),
            ["tessellation"] = new JObject
            {
                ["mode"] = EnumTail(rprops["TessellationMode"], "Automatic"), ["factor"] = OrNull(rprops["TessellationFactor"]),
                ["useConstantFactor"] = rprops["bUseConstantFactor"]?.Type == JTokenType.Boolean && (bool)rprops["bUseConstantFactor"],
                ["angle"] = OrNull(rprops["TessellationAngle"]), ["curveTension"] = OrNull(rprops["CurveTension"]),
            },
            ["drawDirection"] = EnumTail(rprops["DrawDirection"], "FrontToBack"), ["sortOrderHint"] = SortHint(rprops),
            ["qualityLevelMask"] = Quality(rprops), ["properties"] = RawProperties(rprops),
            ["bindings"] = bnd, ["attributes"] = attrs, ["spine"] = spine, ["runtime"] = rrun,
        };
    }
}
