using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The scene mesh catalog behind the World Asset Picker: every static / skeletal mesh
/// under Scene/Assets, sorted by purpose, region and style, built from the package paths alone (no package is opened).
/// Only rules, no lists of this game version's content: a new type token lands in Other under its own name, a new country
/// or area folder becomes a region / area by its folder name, a name off the pattern lands in Other. Nothing is dropped.</summary>
public static class SceneCatalog
{
    public const string Format = "wuwa.scene_catalog";
    public const int Version = 1;
    public const string Root = "Client/Content/Aki/Scene/Assets/";
    public const string Aki = "Client/Content/Aki/";
    public const string OtherFolders = "Other folders";   // the region of meshes from outside Scene/Assets that belong to no country

    public sealed class Entry
    {
        public string Package, Name, Mesh;              // Mesh: "static" (SM_) or "skeletal" (SK_)
        public string Set, Type, Number, Variant, Size; // from SM_<Set>_<Type>_<NN><Variant><Size>; null when off the pattern
        public bool OnPattern;
        public string Group, Subtype;                   // purpose
        public string Country, Area, Look;              // Look: the country for the region filter (Common meshes: their style set's country)
        public string KindFolder;                       // Mesh, Array, Obj, Foliage, Interaction, Water, Decal, ... or null
        public bool Interactive, Generated;
        public string Kit;                              // Array meshes: <Set>_<Type>_<NN>, the variants of one kit piece
        public string[] Keywords;
        public string Source;                           // null: Scene/Assets; else the outside folder rule (Effect, Sequence, Destruction, Render, Convene, Interaction, Folder)
        public bool EffectShape;                        // effect meshes (Effect/...): an optional group, hidden by default
    }

    // ------------------------------------------------------------ meshes outside Scene/Assets
    // Folder rules, not lists: a later game version's new files in these folders are picked up, and SM_ / SK_ meshes in any
    // other top folder land in Other (with the folder as the subtype), where the self-check reports them.

    static readonly string[] SkipFolders = { "Character/", "Scene/Assets/", "Scene/StandaloneBodySetups/", "Scene/CollisionAssets/" };
    static readonly Regex Fracture = new(@"_DM_\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex NotMeshName = new(@"(?:^T\d*_|^M_|^MI_|^MF_|^PA_|^ABP_|^BP_|^NS_|^DA_|^FT_|_Anim$|_Montage$|_PhysicsAsset$|_Skeleton$|Test)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static string SourceOf(string rel) =>
        rel.StartsWith("Effect/", StringComparison.OrdinalIgnoreCase) ? "Effect"
        : rel.StartsWith("Sequence/", StringComparison.OrdinalIgnoreCase) ? "Sequence"
        : rel.StartsWith("Scene/Destruction/", StringComparison.OrdinalIgnoreCase) ? "Destruction"
        : rel.StartsWith("Render/", StringComparison.OrdinalIgnoreCase) ? "Render"
        : rel.StartsWith("Scene/NewGacha/", StringComparison.OrdinalIgnoreCase) ? "Convene"
        : rel.StartsWith("Scene/InteractionLevel/", StringComparison.OrdinalIgnoreCase) ? "Interaction"
        : "Folder";

    static bool InMeshFolder(string rel)
    {
        var d = rel.Split('/');
        return d.Take(d.Length - 1).Any(x => x.Equals("Mesh", StringComparison.OrdinalIgnoreCase) || x.Equals("Meshes", StringComparison.OrdinalIgnoreCase) || x.Equals("Model", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Mesh packages outside Character/ and Scene/Assets/. Names decide first; packages whose name does not say mesh
    /// (cutscene props, sky meshes) are checked by their class. Effect shapes (Mod_ in Effect mesh folders) are trusted by name.</summary>
    static List<string> OutsidePackages(IFileProvider prov, List<string> all)
    {
        var list = new List<string>();
        foreach (var p in all)
        {
            string rel = p.Substring(Aki.Length), leaf = Leaf(p);
            if (SkipFolders.Any(f => rel.StartsWith(f, StringComparison.OrdinalIgnoreCase))) continue;
            if (LeaveOut.IsMatch(leaf) || Fracture.IsMatch(leaf) || NotMeshName.IsMatch(leaf)) continue;
            bool sm = leaf.StartsWith("SM_", StringComparison.OrdinalIgnoreCase), sk = leaf.StartsWith("SK_", StringComparison.OrdinalIgnoreCase);
            switch (SourceOf(rel))
            {
                case "Effect":
                    if (leaf.StartsWith("Mod_", StringComparison.OrdinalIgnoreCase) && InMeshFolder(rel)) list.Add(p);
                    break;
                case "Destruction":   // the intact breakable props; their fracture pieces are left out above
                    if (sk && IsMesh(prov, p)) list.Add(p);
                    break;
                case "Folder":        // any other top folder: mesh names only (new folders show up here, in Other)
                    if ((sm || sk) && IsMesh(prov, p)) list.Add(p);
                    break;
                default:              // Sequence, Render, Convene, Interaction
                    if ((sm || sk || leaf.StartsWith("Seq_", StringComparison.OrdinalIgnoreCase) || InMeshFolder(rel)) && IsMesh(prov, p)) list.Add(p);
                    break;
            }
        }
        return list;
    }

    static bool IsMesh(IFileProvider prov, string p) => MainClass(prov, p) is "StaticMesh" or "SkeletalMesh";

    static readonly Dictionary<string, string> RenderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GI"] = "Sky", ["Rain"] = "Rain", ["MobileLensFlare"] = "Lens flares", ["Scene"] = "Scene effects", ["FlowersGrowingEffect"] = "Growing plants",
        ["YangYangBirds"] = "Birds", ["PCG"] = "Growing and dissolving variants", ["SwingInteraction"] = "Swinging props", ["KuroTetCubemapLerp"] = "Light probes",
        ["RhythmPlay"] = "Rhythm game", ["Shaders"] = "Shader showcase",
    };

    static string Words(string s) => Regex.Replace(s ?? "", "(?<=[a-z])(?=[A-Z])", " ");

    /// <summary>Region, purpose and words of a mesh from outside Scene/Assets.</summary>
    static void Outside(Entry e, string rel, string[] d)
    {
        e.Source = SourceOf(rel);
        e.Country = OtherFolders;
        switch (e.Source)
        {
            case "Effect":
                e.EffectShape = true;
                e.Group = "Effect shapes";
                e.Subtype = d.Length > 3 && d[1].Equals("Mesh", StringComparison.OrdinalIgnoreCase) ? d[2] : d[1].Equals("Sequence", StringComparison.OrdinalIgnoreCase) ? "Cutscenes" : Words(d[1]);
                e.Keywords = new[] { "effect", "vfx", "shape" };
                break;
            case "Sequence":
                e.Group = "Cutscene props";
                e.Subtype = rel.Contains("/Seq_Prop/", StringComparison.OrdinalIgnoreCase) ? "Props" : rel.Contains("/Seq_Fx/", StringComparison.OrdinalIgnoreCase) ? "Effect props" : "Scene variants";
                e.Area = d.Length > 3 && !d[1].StartsWith("Seq_", StringComparison.OrdinalIgnoreCase) ? d[2] : null;   // Seq_Prop/<prop>/...: the folder is the prop itself
                e.Keywords = new[] { "cutscene", "sequence", "story", "prop" };
                break;
            case "Destruction":   // breakables stay in their country (Scene/Destruction/<Country>/...)
                e.Country = d.Length > 3 && Countries.TryGetValue(d[2], out var c) ? c : "Common";
                e.Group = "Props"; e.Subtype = "Breakables";
                e.Keywords = new[] { "breakable", "destructible", "prop" };
                break;
            case "Render":
            {
                string key = d.Length > 3 ? d[2] : d[1];
                if (d[1].Equals("Shaders", StringComparison.OrdinalIgnoreCase)) key = "Shaders";
                e.Group = "Sky and weather";
                e.Subtype = RenderNames.TryGetValue(key, out var rn) ? rn : Words(key);
                e.Keywords = new[] { "sky", "weather", "cloud", "render" };
                break;
            }
            case "Convene":
                e.Group = "Convene stage"; e.Subtype = "Convene stage";
                e.Keywords = new[] { "convene", "gacha", "stage" };
                break;
            case "Interaction":
                e.Country = "Common";
                e.Group = "Props"; e.Subtype = "Animated interactables";
                e.Keywords = new[] { "interactive", "animated", "prop" };
                e.Interactive = true;
                break;
            default:
                e.Group = "Other"; e.Subtype = d[0] + " folder";
                e.Keywords = Array.Empty<string>();
                break;
        }
    }

    // ------------------------------------------------------------ rules

    /// <summary>Companion packages that come along with their main mesh, and the physics shapes: never listed.</summary>
    static readonly Regex LeaveOut = new(@"(?:_Shadow|_LOD\d+|_Bill(?:_LOD\d+)?|_Proxy|_BS|_Skeleton|_PhysicsAsset|_Composite\d*|_Trun_[LR])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Generated = new(@"^S[MK]_C_UAID_", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Pattern = new(@"^S[MK]_(?:MB_)?(?<set>[A-Za-z][A-Za-z0-9]*)_(?<type>[A-Za-z][A-Za-z0-9]*)_(?<num>\d+)(?<rest>[A-Za-z]*)(?:_.*)?$", RegexOptions.CultureInvariant);

    /// <summary>Type token -> purpose group, subtype label, search words. Tokens not here land in Other.</summary>
    static readonly Dictionary<string, (string Group, string Label, string Words)> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Bui"] = ("Buildings", "Buildings", "building house facade"),
        ["Tow"] = ("Buildings", "Towers", "tower"),
        ["Roo"] = ("Buildings", "Roofs", "roof"),
        ["Win"] = ("Buildings", "Windows", "window"),
        ["Doo"] = ("Buildings", "Doors", "door"),
        ["Gat"] = ("Buildings", "Gates", "gate arch"),
        ["Gla"] = ("Buildings", "Glass", "glass"),
        ["Wal"] = ("Structure", "Walls", "wall fence"),
        ["Flo"] = ("Structure", "Floors", "floor tile platform"),
        ["Pil"] = ("Structure", "Pillars", "pillar column post"),
        ["Sta"] = ("Structure", "Stairs", "stairs steps"),
        ["Bri"] = ("Structure", "Bridges", "bridge"),
        ["Rai"] = ("Structure", "Rails", "rail railing handrail"),
        ["Edg"] = ("Structure", "Edges", "edge trim border"),
        ["Roc"] = ("Rocks and ground", "Rocks", "rock boulder cliff"),
        ["Sto"] = ("Rocks and ground", "Stones", "stone pebble"),
        ["Gro"] = ("Rocks and ground", "Ground", "ground terrain soil"),
        ["Mou"] = ("Rocks and ground", "Mountains", "mountain"),
        ["Ice"] = ("Rocks and ground", "Ice", "ice crystal frozen"),
        ["Sno"] = ("Rocks and ground", "Snow", "snow"),
        ["Tre"] = ("Trees and plants", "Trees", "tree pine trunk"),
        ["Veg"] = ("Trees and plants", "Plants", "plant vegetation flower"),
        ["Gra"] = ("Trees and plants", "Grass", "grass"),
        ["Vin"] = ("Trees and plants", "Vines", "vine ivy creeper"),
        ["Shr"] = ("Trees and plants", "Shrubs", "shrub bush"),
        ["Lea"] = ("Trees and plants", "Leaves", "leaf leaves"),
        ["Fol"] = ("Trees and plants", "Foliage", "foliage plant"),
        ["Wat"] = ("Water", "Water", "water river lake"),
        ["Fal"] = ("Water", "Waterfalls", "waterfall"),
        ["Roa"] = ("Roads", "Roads", "road street path"),
        ["Pro"] = ("Props", "Props", "prop object item"),
        ["Box"] = ("Props", "Boxes and crates", "box crate chest barrel container"),
        ["Des"] = ("Props", "Furniture", "desk table furniture"),
        ["Car"] = ("Props", "Carts and vehicles", "cart car vehicle wagon"),
        ["Ten"] = ("Props", "Tents", "tent awning canopy"),
        ["Pip"] = ("Props", "Pipes", "pipe tube"),
        ["Foo"] = ("Props", "Food", "food fruit"),
        ["Clo"] = ("Props", "Cloth", "cloth fabric curtain banner"),
        ["Shi"] = ("Props", "Ships", "ship boat"),
        ["Ele"] = ("Props", "Machines", "machine elevator device"),
        ["Dru"] = ("Props", "Drums", "drum barrel"),
        ["Spe"] = ("Props", "Special", "special"),
        ["Par"] = ("Props", "Parts", "part piece"),
        ["Lig"] = ("Lights and signs", "Lights", "light lamp lantern"),
        ["Sig"] = ("Lights and signs", "Signs", "sign signboard neon"),
        ["Eff"] = ("Effect meshes", "Effect meshes", "effect"),
        ["FX"] = ("Effect meshes", "Effect meshes", "effect"),
    };

    /// <summary>Country folders under Levels -> English region name. A folder not here is shown by its folder name.</summary>
    static readonly Dictionary<string, string> Countries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HuangLong"] = "Huanglong", ["LiNaXiTa"] = "Rinascita", ["LaHaiLuo"] = "Lahai-Roi", ["HeiHaiAn"] = "Black Shores",
        ["WuYinQu"] = "Tacet Fields", ["XinLianBang"] = "New Federation",
    };

    /// <summary>Procedural map folders (PCG/Map_&lt;major&gt;_&lt;minor&gt;_...): the major version is the country of that release.</summary>
    static readonly Dictionary<string, string> PcgMajor = new() { ["1"] = "Huanglong", ["2"] = "Rinascita", ["3"] = "Lahai-Roi", ["4"] = "New Federation" };
    static readonly Regex PcgMap = new(@"^Map_(\d+)_", RegexOptions.CultureInvariant);

    static readonly string[] KindFolders = { "Interaction", "Foliage", "Array", "Decal", "Water", "Obj", "Mesh" };
    static readonly HashSet<string> NotAreas = new(StringComparer.OrdinalIgnoreCase) { "Common", "Mesh", "Obj", "Array", "Foliage", "Interaction", "Decal", "Water", "Mat", "Tex", "Shadow", "Ind" };

    // ------------------------------------------------------------ build

    /// <summary>Package paths (no extension) of every mesh package under Scene/Assets, from the provider's file list. SM_ names
    /// are taken as they are; SK_ is also used for animations and montages, so an SK_ package counts only when its main export
    /// is a skeletal mesh (read from the package header; the mesh itself is not loaded).</summary>
    public static List<string> MeshPackages(IFileProvider prov)
    {
        var aki = prov.Files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && k.StartsWith(Aki, StringComparison.OrdinalIgnoreCase))
            .Select(k => k.Substring(0, k.Length - 7)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();   // a package in two archives is listed once
        var all = aki.Where(k => k.StartsWith(Root, StringComparison.OrdinalIgnoreCase)).ToList();
        var list = all.Where(p => Leaf(p).StartsWith("SM_", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var p in all.Where(p => Leaf(p).StartsWith("SK_", StringComparison.OrdinalIgnoreCase)))
            if (MainClass(prov, p) is { } cls && cls.Equals("SkeletalMesh", StringComparison.OrdinalIgnoreCase)) list.Add(p);
        list.AddRange(OutsidePackages(prov, aki));
        return list;
    }

    static string MainClass(IFileProvider prov, string pkg)
    {
        try
        {
            var package = prov.LoadPackage(pkg + ".uasset");
            int i = package.GetExportIndex(Leaf(pkg), StringComparison.OrdinalIgnoreCase);
            if (i < 0) i = 0;
            return new CUE4Parse.UE4.Objects.UObject.FPackageIndex(package, i + 1).ResolvedObject?.Class?.Name.Text;
        }
        catch (Exception) { return null; }
    }

    static string Leaf(string p) => p.Substring(p.LastIndexOf('/') + 1);

    public static List<Entry> Build(IEnumerable<string> packages)
    {
        var list = new List<Entry>();
        foreach (var pkg in packages)
        {
            var name = Leaf(pkg);
            if (LeaveOut.IsMatch(name)) continue;
            var e = new Entry { Package = pkg, Name = name, Mesh = name.StartsWith("SK_", StringComparison.OrdinalIgnoreCase) ? "skeletal" : "static" };
            if (!pkg.StartsWith(Root, StringComparison.OrdinalIgnoreCase))
            {
                string rel = pkg.StartsWith(Aki, StringComparison.OrdinalIgnoreCase) ? pkg.Substring(Aki.Length) : pkg;
                var pmo = Pattern.Match(name);
                if (pmo.Success) { e.OnPattern = true; e.Set = pmo.Groups["set"].Value; e.Type = pmo.Groups["type"].Value; e.Number = pmo.Groups["num"].Value; }
                Outside(e, rel, rel.Split('/'));
                list.Add(e);
                continue;
            }
            var parts = pkg.Substring(Root.Length).Split('/');
            e.KindFolder = KindFolders.FirstOrDefault(k => parts.Contains(k, StringComparer.OrdinalIgnoreCase));
            e.Interactive = parts.Contains("Interaction", StringComparer.OrdinalIgnoreCase);
            e.Generated = Generated.IsMatch(name);

            // region and area
            switch (parts[0].ToLowerInvariant())
            {
                case "levels" when parts.Length > 2:
                    e.Country = Countries.TryGetValue(parts[1], out var c) ? c : parts[1];
                    e.Area = parts.Length > 3 && !NotAreas.Contains(parts[2]) ? parts[2] : null;
                    break;
                case "pcg" when parts.Length > 2:
                    var m = PcgMap.Match(parts[1]);
                    e.Country = m.Success && PcgMajor.TryGetValue(m.Groups[1].Value, out var pc) ? pc
                              : Countries.TryGetValue(parts[1], out var pc2) ? pc2 : "Common";
                    e.Area = parts[1];
                    break;
                default:
                    e.Country = "Common";
                    e.Area = parts.Length > 2 && !NotAreas.Contains(parts[0]) ? parts[0] : null;
                    break;
            }

            // name pattern and purpose
            var pm = Pattern.Match(name);
            if (pm.Success)
            {
                e.OnPattern = true;
                e.Set = pm.Groups["set"].Value; e.Type = pm.Groups["type"].Value; e.Number = pm.Groups["num"].Value;
                var rest = pm.Groups["rest"].Value;
                if (rest.Length >= 2 && "SMLHX".Contains(char.ToUpperInvariant(rest[^1]))) { e.Size = rest[^1].ToString().ToUpperInvariant(); e.Variant = rest[..^1]; }
                else e.Variant = rest;
                if (e.KindFolder == "Array") e.Kit = $"{e.Package.Substring(0, e.Package.LastIndexOf('/') + 1)}{e.Set}_{e.Type}_{e.Number}";   // per folder: the same kit name in two folders is two kits
            }
            if (e.Generated) { e.Group = "Roads"; e.Subtype = "Generated road pieces"; e.Keywords = new[] { "road", "generated" }; }
            else if (e.Type != null && (Types.TryGetValue(e.Type, out var t) || Types.TryGetValue(e.Type.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9'), out t)))   // Pro4: a numbered family of Pro
            {
                e.Group = t.Group; e.Subtype = t.Label;
                e.Keywords = t.Words.Split(' ');
            }
            else if (e.Type != null && e.Type.Equals("Cor", StringComparison.OrdinalIgnoreCase))
            {
                (e.Group, e.Subtype, e.Keywords) = e.KindFolder == "Foliage" ? ("Trees and plants", "Coral", new[] { "coral", "sea", "plant" })
                                                                           : ("Structure", "Corridors", new[] { "corridor", "passage" });
            }
            else { e.Group = "Other"; e.Subtype = e.Type ?? "(name off the pattern)"; e.Keywords = Array.Empty<string>(); }
            list.Add(e);
        }

        // Look: a Common mesh takes the country its style set belongs to, when 90 % of that set's level meshes are in one country
        var setCountry = list.Where(x => x.Source == null && x.Set != null && x.Country != "Common" && x.Package.Substring(Root.Length).StartsWith("Levels/", StringComparison.OrdinalIgnoreCase))
            .GroupBy(x => x.Set, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, Top: g.GroupBy(x => x.Country).OrderByDescending(h => h.Count()).First(), All: g.Count()))
            .Where(x => x.Top.Count() >= 0.9 * x.All)
            .ToDictionary(x => x.Key, x => x.Top.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var e in list)
            e.Look = e.Country == "Common" && e.Set != null && (e.Source == null || e.Source == "Destruction") && setCountry.TryGetValue(e.Set, out var lc) ? lc : e.Country;

        list.Sort((a, b) => string.Compare(a.Package, b.Package, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    // ------------------------------------------------------------ file and report

    public static JObject ToJson(List<Entry> list, string gameVersion)
    {
        var settings = new JsonSerializer { NullValueHandling = NullValueHandling.Ignore, ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver() };
        return new JObject
        {
            ["format"] = Format, ["version"] = Version, ["game_version"] = gameVersion, ["generated"] = DateTime.UtcNow.ToString("o"),
            ["count"] = list.Count,
            ["groups"] = new JObject(list.GroupBy(e => e.Group).OrderBy(g => g.Key).Select(g => new JProperty(g.Key, g.Count()))),
            ["entries"] = JArray.FromObject(list, settings),
        };
    }

    /// <summary>The game's country emblems (db_areaterminal: AreaTerminalGroup, the world map's regional view), as region name
    /// (English, from the game's texts) -> emblem texture package. The picker matches them to its region names by letters only,
    /// so a renamed or new country still finds its emblem when the game names it the same way.</summary>
    public static Dictionary<string, string> RegionEmblems(IFileProvider prov)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var groups = Weapons.Table(prov, "db_areaterminal.db", "areaterminalgroup", "Id");
            var texts = Roles.Texts(prov, "en", groups.Select(g => g.row.Str(1)).Where(x => x != null).Distinct().ToList());
            foreach (var (_, row) in groups)
            {
                string key = row.Str(1), icon = row.Str(2);
                if (key == null || string.IsNullOrEmpty(icon) || !texts.TryGetValue(key, out var name) || string.IsNullOrWhiteSpace(name)) continue;
                string pk = Rules.Normalize(icon.Contains('.') ? icon.Substring(0, icon.LastIndexOf('.')) : icon, out _);
                if (pk != null) map.TryAdd(name.Trim(), pk);
            }
        }
        catch (Exception) { /* no terminal emblems */ }
        try
        {   // the countries' own logos (the Switch Map list): adds the ones the terminal groups lack, e.g. The Black Shores
            var countries = Weapons.Table(prov, "db_influence.db", "country", "Id");
            var texts = Roles.Texts(prov, "en", countries.Select(c => c.row.Str(2)).Where(x => x != null).Distinct().ToList());
            foreach (var (_, row) in countries)
            {
                string key = row.Str(2), icon = row.Str(4);
                if (key == null || string.IsNullOrEmpty(icon) || icon == "None" || !texts.TryGetValue(key, out var name) || string.IsNullOrWhiteSpace(name)) continue;
                string pk = Rules.Normalize(icon.Contains('.') ? icon.Substring(0, icon.LastIndexOf('.')) : icon, out _);
                if (pk != null) map.TryAdd(name.Trim(), pk);
            }
        }
        catch (Exception) { /* no country logos: the picker draws its own marks */ }
        return map;
    }

    /// <summary>Letters only, lower case: "Lahai-Roi" and "Lahai Roi" are the same region.</summary>
    public static string RegionKey(string name) => name == null ? "" : new string(name.Where(char.IsLetter).Select(char.ToLowerInvariant).ToArray());

    /// <summary>The entries of a file written by ToJson (the picker's disk cache).</summary>
    public static List<Entry> FromJson(JObject doc)
    {
        var settings = new JsonSerializer { ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver() };
        return (doc["entries"] as JArray)?.ToObject<List<Entry>>(settings) ?? new List<Entry>();
    }

    public sealed record Report(int Count, double OnPatternShare, double OtherShare, Dictionary<string, int> Groups, Dictionary<string, int> OtherTokens,
                                List<string> Added, List<string> Removed, List<string> NewTokens, List<string> Warnings);

    /// <summary>The self-check: counts, the share of names on the pattern and in Other, and against a previous catalog file
    /// (the last game version) the meshes added / removed and the new type tokens.</summary>
    public static Report Check(List<Entry> list, JObject previous)
    {
        int n = Math.Max(1, list.Count);   // generated road pieces never follow the name pattern: left out of its share; so are the outside folders (their own naming)
        var named = list.Where(e => !e.Generated && e.Source == null).ToList();
        double onPattern = named.Count(e => e.OnPattern) / (double)Math.Max(1, named.Count), other = list.Count(e => e.Group == "Other") / (double)n;
        var groups = list.GroupBy(e => e.Group).ToDictionary(g => g.Key, g => g.Count());
        var otherTokens = list.Where(e => e.Group == "Other").GroupBy(e => e.Subtype).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count());
        List<string> added = new(), removed = new(), newTokens = new();
        if (previous?["entries"] is JArray old)
        {
            var oldPk = old.Select(t => (string)t["package"]).Where(p => p != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var nowPk = list.Select(e => e.Package).ToHashSet(StringComparer.OrdinalIgnoreCase);
            added = nowPk.Where(p => !oldPk.Contains(p)).OrderBy(p => p).ToList();
            removed = oldPk.Where(p => !nowPk.Contains(p)).OrderBy(p => p).ToList();
            var oldTok = old.Select(t => (string)t["type"]).Where(t => t != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
            newTokens = list.Select(e => e.Type).Where(t => t != null && !oldTok.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t).ToList();
        }
        var warn = new List<string>();
        if (list.Count == 0) warn.Add("no scene meshes found: the folder layout may have changed");
        if (onPattern < 0.90) warn.Add($"only {onPattern:P0} of the names follow SM_<Set>_<Type>_<NN>: the naming may have changed");
        if (other > 0.05) warn.Add($"{other:P0} of the meshes are in Other: add their type tokens to the table");
        return new Report(list.Count, onPattern, other, groups, otherTokens, added, removed, newTokens, warn);
    }
}
