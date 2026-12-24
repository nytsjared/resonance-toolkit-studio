using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>What a catalog entry is: a blueprint (character, monster, NPC ...), a skin (a character's Md2xxxx model folder), a
/// weapon or a prop (a folder with a Model subfolder; no blueprint).</summary>
public enum EntryType { Blueprint, Skin, Weapon, Prop, NpcLook }

/// <summary>A character owning a prop (its role id and name; every Rover counts as the one "Rover").</summary>
public record Owner(long? Id, string Name);

/// <summary>One mesh component a blueprint carries: CharacterMesh0 (the base) or an attached SkeletalMeshComponent /
/// StaticMeshComponent (OtherCase1 ...), its mesh package, whether the blueprint shows it (bVisible / bHiddenInGame), and its
/// attach parent component and socket (null = the root / none).</summary>
public record MeshPart(string Component, string Class, string Mesh, bool Visible, string Parent, string Socket);

/// <summary>One entry of the picker catalog. Blueprint / Folder / Icon / Meshes are package paths (Client/Content/Aki/...).
/// Blueprint null for skins, weapons and props; Meshes = the packages of the entry's Model folder (skins, weapons, props).
/// Id = its role id (playable characters and their copies), monster or weapon item id when a table names it; null otherwise.
/// Kind / Category = the first two folders below Character ("Role" / "FemaleXL", "Monster" / "Boss"). Variant "M" / "F" for
/// the two Rovers of one element.</summary>
/// NpcLook entries (NpcLooks.cs): Setup = the PD_NpcSetupData package, Blueprint = the NPC blueprint its templates use, Meshes = the
/// look's meshes, Id = the lowest template id, Unnamed when no table names it (Name is then the DataAsset's file name).
/// Prop entries: Owners = the characters the prop belongs to (Roles.PropOwners), null when none.
/// Blueprint entries: Components = the blueprint's mesh components in order (CharacterMesh0 first), Meshes = their distinct meshes.</summary>
public record RoleEntry(EntryType Type, long? Id, string Name, string Variant, string Kind, string Category, string Blueprint,
                        string Folder, string Icon, IReadOnlyList<string> Meshes, string Setup = null, IReadOnlyList<Owner> Owners = null, bool Unnamed = false,
                        IReadOnlyList<MeshPart> Components = null, string Source = null)
{
    public string FolderName => Folder.Substring(Folder.LastIndexOf('/') + 1);
    public string BlueprintName => Blueprint == null ? FolderName : Blueprint.Substring(Blueprint.LastIndexOf('/') + 1);
    public string DisplayName => Variant == null ? Name : $"{Name} ({Variant})";
    public string CategoryPath => Category == null ? Kind : Kind + "/" + Category;
    /// <summary>A character accessory: the game's accessory table names it, or it lies in one of the accessory folders. The game
    /// keeps accessories in several folders (Prop/Shipin, Weapon/Prop/Shipin, Prop/RoleProp, Weapon/Prop/Role).</summary>
    [JsonIgnore]
    public bool IsAccessory => Type == EntryType.Prop && (Source == "ornament" || Folder.Contains("/Prop/Shipin/", StringComparison.OrdinalIgnoreCase));
    /// <summary>The picker's top category: Characters (Role), Monsters (Monster), NPCs (NPC), Weapons &amp; Props (Weapon,
    /// Prop), Vehicles (bikes, boats, gliders, wings: Vehicles.FolderOf), Miscellaneous (everything else). The add-on's
    /// catalog file keeps GroupOf(Kind), without Vehicles.</summary>
    public string Group => Vehicles.FolderOf(Folder) != null ? Roles.VehiclesGroup : Roles.GroupOf(Kind);
    /// <summary>The weapon folder name (R5Sword505 ...) for a weapon, else null.</summary>
    public string WeaponName => Type == EntryType.Weapon ? ChainExport.WeaponNameOf(Folder + "/x") : null;
}

/// <summary>The picker catalog, from the game's files and tables (field meanings inferred from values, as in
/// Cues.RoleIdsForBlueprint):
/// - blueprints: every BP_* below Character/ without a character's helper blueprints (skills, input, cameras, sequencer);
///   names from db_role (RoleInfo_&lt;id&gt;_Name via model id f23 -> db_model_config_preload f1), else the name most of the
///   blueprint's placed entities show (PlacedEntities: db_level_entity, their own TidName over the template's), else the entity templates
///   (db_template: JSON ModelComponent.ModelId -> blueprint, BaseInfoComponent.TidName -> name; the most common name per
///   blueprint), else the blueprint name; icons: the role's IconRoleHead256, else db_monster_Info's IconMonsterHead of the
///   same name;
/// - skins: Role folders named *Md2xxxx (and up) with a Model folder; name and icon from db_role.roleskin rows naming the folder;
/// - weapons and props: folders below Character/Weapon and Character/Prop with a Model folder; weapon names and icons from
///   db_weapon.weaponconf (item id = model id, whose preload row names the Model mesh).</summary>
public static class Roles
{
    public const string LangDb = "Client/Content/Aki/ConfigDB/{0}/lang_multi_text.db";
    public const string LangDbFirstHalf = "Client/Content/Aki/ConfigDB/{0}/lang_multi_text_1sthalf.db";
    public const string LangDbSecondHalf = "Client/Content/Aki/ConfigDB/{0}/lang_multi_text_2ndhalf.db";
    public const string TemplateDb = "Client/Content/Aki/ConfigDB/db_template.db";
    public const string MonsterInfoDb = "Client/Content/Aki/ConfigDB/db_monster_Info.db";
    public const string WeaponDb = "Client/Content/Aki/ConfigDB/db_weapon.db";
    public const string HandbookDb = "Client/Content/Aki/ConfigDB/db_handbook.db";
    public const string CharacterRoot = "Client/Content/Aki/Character/";
    public const string Characters = "Characters", Monsters = "Monsters", Npcs = "NPCs", WeaponsAndProps = "Weapons & Props", VehiclesGroup = "Utilities", Misc = "Miscellaneous";
    public static readonly string[] Groups = { Characters, Monsters, Npcs, WeaponsAndProps, VehiclesGroup, Misc };
    const int PlayableRoleType = 1;
    /// <summary>Characters that only the dialogue names so far: their Role folder name is the pronunciation of a speaker's
    /// Chinese name and no table links the two. Folder name -> the speaker's text; a table's name wins once there is one.</summary>
    static readonly Dictionary<string, string> SpeakerOfFolder = new(StringComparer.OrdinalIgnoreCase) { ["Aimoxishi"] = "Speaker_1731_Name" };
    /// <summary>Characters the game only mentions inside dialogue lines so far, with no text of their own to read: Role folder name
    /// -> the name in those lines, English and Chinese. Used last; any name from the game's tables wins.</summary>
    static readonly Dictionary<string, (string en, string zh)> MentionedName = new(StringComparer.OrdinalIgnoreCase) { ["Sha"] = ("Cairn", "\u7802") };
    static readonly Regex MorphFolder = new(@"/Game/Aki/(Character/Role/[\w]+/[\w]+)/", RegexOptions.CultureInvariant);
    static readonly Regex HeadIcon = new(@"/Game/Aki/UI/UIResources/Common/Image/IconRoleHead256/[\x21-\x7e]+", RegexOptions.CultureInvariant);
    static readonly Regex MonsterIcon = new(@"/Game/Aki/UI/UIResources/Common/Image/IconMonsterHead/[\x21-\x7e]+", RegexOptions.CultureInvariant);
    static readonly Regex WeaponIcon = new(@"/Game/Aki/UI/UIResources/Common/Image/IconWeapon(160|80|)/[\x21-\x7e]+", RegexOptions.CultureInvariant);
    static readonly Regex WeaponSkinName = new(@"WeaponSkinConf_\d+_Name", RegexOptions.CultureInvariant);
    static readonly Regex AnimalIcon = new(@"/Game/Aki/UI/UIResources/Common/Image/IconMonHead\w*/[\x21-\x7e]+", RegexOptions.CultureInvariant);
    static readonly Regex WeaponModel = new(@"/Game/Aki/Character/Weapon/[\x21-\x7e]+?/Model/", RegexOptions.CultureInvariant);
    static readonly Regex RoleModelFolder = new(@"/Game/Aki/(Character/Role/[\w/]+?/\w+Md\d{5})/", RegexOptions.CultureInvariant);
    static readonly Regex SkinFolder = new(@"Md[2-9]\d{4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    /// <summary>Folders below the character folder that hold its animations (CommonAnim, RougeAnim ...).</summary>
    static readonly Regex AnimFolder = new("Anim", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    /// <summary>Catalog: blueprints in these folders are parts of a character (skills, input, cameras, sequencer), not one.</summary>
    static readonly HashSet<string> HelperFolders = new(StringComparer.OrdinalIgnoreCase) { "Abilities", "Seq", "Data", "Camera", "Input", "Structure", "GB", "BPData", "Common" };
    static readonly HashSet<string> SkippedKinds = new(StringComparer.OrdinalIgnoreCase) { "BaseCharacter", "BaseSeqCharacter", "SequenceCamera", "Kpose", "Input" };
    static readonly Regex HelperBlueprint = new(@"^BP_(Input|ZP_|InputComponent)|_Seq(_V2|_Link)?$|test", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string GroupOf(string kind) => kind switch
    {
        _ when kind.Equals("Role", StringComparison.OrdinalIgnoreCase) => Characters,
        _ when kind.Equals("Monster", StringComparison.OrdinalIgnoreCase) => Monsters,
        _ when kind.Equals("NPC", StringComparison.OrdinalIgnoreCase) => Npcs,
        _ when kind.Equals("Weapon", StringComparison.OrdinalIgnoreCase) || kind.Equals("Prop", StringComparison.OrdinalIgnoreCase) => WeaponsAndProps,
        _ => Misc,
    };

    record RoleRow(long Id, int RoleType, int Model, string Icon);

    /// <summary>Every role's rarity (QualityId, stars), by role id.</summary>
    public static Dictionary<long, int> Qualities(IFileProvider prov)
    {
        var d = new Dictionary<long, int>();
        Rows(prov, Cues.RoleDb, "SELECT Id, QualityId FROM roleinfo", rd =>
        {
            if (!rd.IsDBNull(0) && !rd.IsDBNull(1)) d[Convert.ToInt64(rd.GetValue(0))] = Convert.ToInt32(rd.GetValue(1));
        });
        return d;
    }

    /// <summary>A playable role's element from its id (1 ice, 2 fire, 3 thunder, 4 wind, 5 light, 6 dark: the hundreds digit of a
    /// four-digit role id), or 0.</summary>
    public static int ElementOf(long? id) => id is >= 1000 and < 2000 && (int)(id.Value / 100 % 10) is var e && e is >= 1 and <= 6 ? e : 0;

    static void Rows(IFileProvider prov, string db, string sql, Action<Microsoft.Data.Sqlite.SqliteDataReader> row) => Cues.WithConnection(prov, db, con =>
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        using var rd = cmd.ExecuteReader();
        while (rd.Read()) row(rd);
    });

    static List<RoleRow> RoleRows(IFileProvider prov, string where)
    {
        var rows = new List<RoleRow>();
        Rows(prov, Cues.RoleDb, "SELECT Id, RoleType, BinData FROM roleinfo" + where + " ORDER BY Id", rd =>
        {
            if (rd.IsDBNull(2)) return;
            var b = (byte[])rd.GetValue(2);
            if (b.Length < 8) return;
            int? model = Cues.Int(b, (int)Cues.U32(b, 0), 23 + Cues.RoleInfoShift(b));
            if (model == null) return;
            var m = HeadIcon.Match(System.Text.Encoding.ASCII.GetString(b));
            rows.Add(new RoleRow(Convert.ToInt64(rd.GetValue(0)), Convert.ToInt32(rd.GetValue(1)), model.Value, m.Success ? Rules.Normalize(m.Value, out _) : null));
        });
        return rows;
    }

    /// <summary>{model id: row bytes} of db_model_config_preload for these ids (null = all).</summary>
    internal static Dictionary<int, byte[]> Preload(IFileProvider prov, HashSet<int> models)
    {
        var rows = new Dictionary<int, byte[]>();
        Rows(prov, Cues.ModelPreloadDb, "SELECT Id, BinData FROM modelconfigpreload", rd =>
        {
            int id = Convert.ToInt32(rd.GetValue(0));
            if ((models == null || models.Contains(id)) && !rd.IsDBNull(1)) rows[id] = (byte[])rd.GetValue(1);
        });
        return rows;
    }

    /// <summary>The blueprint a preload row names (field 1), as a package path, or null.</summary>
    internal static string BlueprintOf(byte[] b)
    {
        string path = b == null || b.Length < 8 ? null : Cues.Str(b, (int)Cues.U32(b, 0), 1);
        return path == null ? null : Rules.Normalize(path, out _);
    }

    static string Variant(string folderLeaf) =>
        folderLeaf.Contains("Nanzhu", StringComparison.OrdinalIgnoreCase) ? "M" : folderLeaf.Contains("Nvzhu", StringComparison.OrdinalIgnoreCase) ? "F" : null;

    static (string kind, string category) KindOf(string path)
    {
        var rest = path.StartsWith(CharacterRoot, StringComparison.OrdinalIgnoreCase) ? path.Substring(CharacterRoot.Length) : path;
        var s = rest.Split('/');
        return (s.Length > 1 ? s[0] : "", s.Length > 2 ? s[1] : null);
    }

    static RoleEntry BlueprintEntry(string bp, long? id, string name, string icon, string source = null)
    {
        string folder = bp.Substring(0, bp.LastIndexOf('/'));
        var (kind, category) = KindOf(bp);
        return new RoleEntry(EntryType.Blueprint, id, name, Variant(folder.Substring(folder.LastIndexOf('/') + 1)), kind, category, bp, folder, icon, Array.Empty<string>(),
                             Unnamed: source == null, Source: source);
    }

    internal static Dictionary<string, string> Names(IFileProvider prov, string language, IEnumerable<string> keys)
    {
        var list = keys.Distinct().ToList();
        var names = Texts(prov, language, list);
        if (language != "en")
            foreach (var (k, v) in Texts(prov, "en", list.Where(k => !names.ContainsKey(k)).ToList())) names[k] = v;
        return names;
    }

    /// <summary>The playable characters (role table RoleType 1), by role id. language = a ConfigDB language folder (en, ja, ko,
    /// zh-Hans, zh-Hant, de, fr, es, pt, ru, th, vi, id); names missing there fall back to English, then to the folder name.</summary>
    public static List<RoleEntry> Playable(IFileProvider prov, string language = "en")
    {
        var rows = RoleRows(prov, " WHERE RoleType = " + PlayableRoleType);
        var pre = Preload(prov, rows.Select(r => r.Model).ToHashSet());
        var names = Names(prov, language, rows.Select(r => $"RoleInfo_{r.Id}_Name"));
        var list = new List<RoleEntry>();
        foreach (var r in rows)
        {
            if (BlueprintOf(pre.GetValueOrDefault(r.Model)) is not { } bp) continue;
            string folder = bp.Substring(0, bp.LastIndexOf('/'));
            string name = names.GetValueOrDefault($"RoleInfo_{r.Id}_Name") is { Length: > 0 } n ? n : folder.Substring(folder.LastIndexOf('/') + 1);
            list.Add(BlueprintEntry(bp, r.Id, name, r.Icon));
        }
        return list;
    }

    /// <summary>The picker catalog (see the class summary), sorted by name. status: progress lines (optional).</summary>
    /// <param name="looks">When given, filled with every NPC look read ({setup package: look}), for the catalog file.</param>
    public static List<RoleEntry> Catalog(IFileProvider prov, string language = "en", Action<string> status = null, Dictionary<string, NpcLooks.Look> looks = null)
    {
        using var imports = new ImportCache();   // packages several entries refer to are opened once
        // ---- files: blueprints and Model folders below Character/
        var blueprints = new List<string>();
        var modelFiles = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);   // folder holding Model/ -> its packages
        foreach (var k in prov.Files.Keys)
        {
            if (!k.StartsWith(CharacterRoot, StringComparison.OrdinalIgnoreCase) || !k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) continue;
            string pkg = k.Substring(0, k.Length - ".uasset".Length);
            int m = pkg.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase);
            if (m > 0)
            {
                var owner = pkg.Substring(0, m);
                if (!modelFiles.TryGetValue(owner, out var l)) modelFiles[owner] = l = new List<string>();
                l.Add(pkg);
                continue;
            }
            int slash = pkg.LastIndexOf('/');
            if (string.Compare(pkg, slash + 1, "BP_", 0, 3, StringComparison.OrdinalIgnoreCase) != 0) continue;
            var parts = pkg.Substring(CharacterRoot.Length).Split('/');
            if (parts.Length < 3 || SkippedKinds.Contains(parts[0])) continue;
            if (parts.Skip(1).Take(parts.Length - 2).Any(HelperFolders.Contains) || HelperBlueprint.IsMatch(parts[^1])) continue;
            blueprints.Add(pkg);
        }
        // a package in several archives (the install's and a patch's) is in the file list once per archive
        blueprints = blueprints.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var owner in modelFiles.Keys.ToList()) modelFiles[owner] = modelFiles[owner].Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // ---- tables
        status?.Invoke("Reading the role, template, monster and weapon tables ...");
        var roles = RoleRows(prov, "");
        var templates = new List<(int model, string bp, string tid, long id, string da, string mesh)>();
        foreach (var t in EntityTemplates.Read(prov))
        {
            long tplId = t.Id;
            var s = t.Text;
            int i = s.IndexOf("{\"", StringComparison.Ordinal), j = s.LastIndexOf('}');
            if (i < 0 || j <= i) continue;
            try
            {
                var o = JObject.Parse(s.Substring(i, j - i + 1));
                // ModelType "ModelId" (monsters, ...): a model id; "Npc" / "Animal": the blueprint path itself
                var model = (int?)o.SelectToken("ModelComponent.ModelType.ModelId");
                var path = (string)o.SelectToken("ModelComponent.ModelType.BlueprintPath");
                var tid = (string)o.SelectToken("BaseInfoComponent.TidName");
                string bp = path != null && path.StartsWith("/Game/", StringComparison.Ordinal) ? Rules.Normalize(path, out _) : null;
                // NPC looks: ModelType.NpcModel {Type "Da", Da: the PD_NpcSetupData package}
                var daPath = (string)o.SelectToken("ModelComponent.ModelType.NpcModel.Da");
                string da = daPath != null && daPath.StartsWith("/Game/", StringComparison.Ordinal) ? Rules.Normalize(daPath, out _) : null;
                var npcMesh = (string)o.SelectToken("ModelComponent.ModelType.NpcModel.Mesh");
                if (tid != null && (model != null || bp != null) || da != null) templates.Add((model ?? 0, bp, tid, tplId, da, npcMesh));
            }
            catch (JsonException) { }   // not a template JSON
        }
        var monsterIcons = new List<(string key, string icon)>();
        Rows(prov, MonsterInfoDb, "SELECT Id, BinData FROM monsterinfo", rd =>
        {
            if (rd.IsDBNull(1)) return;
            var m = MonsterIcon.Match(System.Text.Encoding.ASCII.GetString((byte[])rd.GetValue(1)));
            if (m.Success) monsterIcons.Add(($"MonsterInfo_{rd.GetValue(0)}_Name", Rules.Normalize(m.Value, out _)));
        });
        var weapons = new List<(long id, string icon)>();
        Rows(prov, WeaponDb, "SELECT ItemId, BinData FROM weaponconf", rd =>
        {
            if (rd.IsDBNull(1)) return;
            // the 160 px icon, else the 80 px one, else the plain one
            var icon = WeaponIcon.Matches(System.Text.Encoding.ASCII.GetString((byte[])rd.GetValue(1))).Cast<Match>()
                .OrderBy(m => m.Groups[1].Value switch { "160" => 0, "80" => 1, _ => 2 }).FirstOrDefault();
            weapons.Add((Convert.ToInt64(rd.GetValue(0)), icon != null ? Rules.Normalize(icon.Value, out _) : null));
        });
        // weapon projections (skins): field 6 = the model id; the row's own WeaponSkinConf_<n>_Name key (n is not always the row
        // id); its icon
        var weaponSkins = new List<(long id, int model, string key, string icon)>();
        Rows(prov, WeaponDb, "SELECT Id, BinData FROM weaponskin", rd =>
        {
            if (rd.IsDBNull(1)) return;
            var b = (byte[])rd.GetValue(1);
            if (b.Length < 8) return;
            int? model = Cues.Int(b, (int)Cues.U32(b, 0), 6);
            if (model == null) return;
            var text = System.Text.Encoding.ASCII.GetString(b);
            var icon = WeaponIcon.Matches(text).Cast<Match>().OrderBy(m => m.Groups[1].Value switch { "160" => 0, "80" => 1, _ => 2 }).FirstOrDefault();
            weaponSkins.Add((Convert.ToInt64(rd.GetValue(0)), model.Value, WeaponSkinName.Match(text) is { Success: true } k ? k.Value : null,
                             icon != null ? Rules.Normalize(icon.Value, out _) : null));
        });
        var animals = new List<(long id, int model, string icon)>();
        Rows(prov, HandbookDb, "SELECT Id, MeshId, BinData FROM animalhandbook", rd =>
        {
            if (rd.IsDBNull(2)) return;
            var m = AnimalIcon.Match(System.Text.Encoding.ASCII.GetString((byte[])rd.GetValue(2)));
            animals.Add((Convert.ToInt64(rd.GetValue(0)), Convert.ToInt32(rd.GetValue(1)), m.Success ? Rules.Normalize(m.Value, out _) : null));
        });
        var skins = new List<(long id, long role, string text)>();
        Rows(prov, Cues.RoleDb, "SELECT Id, RoleId, BinData FROM roleskin ORDER BY Id", rd =>
        {
            if (!rd.IsDBNull(2)) skins.Add((Convert.ToInt64(rd.GetValue(0)), Convert.ToInt64(rd.GetValue(1)), System.Text.Encoding.ASCII.GetString((byte[])rd.GetValue(2))));
        });
        // a character's other form (rolemorph: the role it belongs to, and a path in the form's own folder)
        var morphs = new List<(long role, string folder)>();
        Rows(prov, Cues.RoleDb, "SELECT RoleId, BinData FROM rolemorph ORDER BY Id", rd =>
        {
            if (!rd.IsDBNull(0) && !rd.IsDBNull(1) && MorphFolder.Match(System.Text.Encoding.ASCII.GetString((byte[])rd.GetValue(1))) is { Success: true } m)
                morphs.Add((Convert.ToInt64(rd.GetValue(0)), "Client/Content/Aki/" + m.Groups[1].Value));
        });
        var pre = Preload(prov, null);
        status?.Invoke("Reading the placed entities ...");
        var placed = PlacedEntities.Read(prov);

        status?.Invoke("Reading the names ...");
        var names = Names(prov, language, roles.Select(r => $"RoleInfo_{r.Id}_Name")
            .Concat(templates.Where(t => t.tid != null).Select(t => t.tid)).Concat(placed.Where(p => p.TidName != null).Select(p => p.TidName)).Concat(monsterIcons.Select(m => m.key))
            .Concat(weapons.Select(w => $"WeaponConf_{w.id}_WeaponName")).Concat(skins.Select(s => $"RoleSkin_{s.id}_TitleName"))
            .Concat(animals.Select(a => $"AnimalHandBook_{a.id}_Name")).Concat(weaponSkins.Where(w => w.key != null).Select(w => w.key)).Concat(SpeakerOfFolder.Values));
        string Text(string key) => names.GetValueOrDefault(key) is { Length: > 0 } t && !IsLabel(t) ? t : null;

        // blueprint -> (role id, name, icon) from the role table: playable rows first, then the named ones
        var byRole = new Dictionary<string, (long id, string name, string icon)>(StringComparer.OrdinalIgnoreCase);
        var rover = roles.Where(r => r.RoleType == PlayableRoleType && r.Icon != null && BlueprintOf(pre.GetValueOrDefault(r.Model)) is { } p && Variant(p) != null)
            .Select(r => r.Icon).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in roles.OrderBy(r => r.RoleType == PlayableRoleType ? 0 : 1).ThenBy(r => r.Id))
        {
            var r = row;
            if (BlueprintOf(pre.GetValueOrDefault(r.Model)) is not { } bp) continue;
            string name = Text($"RoleInfo_{r.Id}_Name");
            // things that are no character (a mech, a summon) can have Rover's head as a stand-in picture
            if (r.RoleType != PlayableRoleType && r.Icon != null && rover.Contains(r.Icon) && !bp.Contains("/Role/", StringComparison.OrdinalIgnoreCase)
                && Variant(bp) == null && name?.StartsWith("Rover", StringComparison.OrdinalIgnoreCase) != true) r = r with { Icon = null };
            if (byRole.TryGetValue(bp, out var have) && (have.name != null || name == null)) continue;
            byRole[bp] = (r.Id, name, r.Icon ?? have.icon);
        }
        // blueprint -> the most common template name
        var byTemplate = templates.Where(t => t.tid != null).Select(t => (bp: t.bp ?? BlueprintOf(pre.GetValueOrDefault(t.model)), name: Text(t.tid)))
            .Where(t => t.bp != null && t.name != null)
            .GroupBy(t => t.bp, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.GroupBy(t => t.name).OrderByDescending(n => n.Count()).ThenBy(n => n.Key, StringComparer.Ordinal).First().Key, StringComparer.OrdinalIgnoreCase);
        // blueprint -> the name most of its placed entities show (their own TidName, else the template's; more than half,
        // placeholders "???" left out): in-game names the templates do not carry (BP_NH_MaleM_174 = Arsenio, not the
        // template's S.I.G.M.A.); a blueprint shared by many NPCs gets none and keeps the template rule
        var byPlaced = placed.Select(p => (bp: p.BlueprintPath != null && p.BlueprintPath.StartsWith("/Game/", StringComparison.Ordinal)
                                               ? Rules.Normalize(p.BlueprintPath, out _) : BlueprintOf(pre.GetValueOrDefault(p.Model)),
                                           name: p.TidName != null ? Text(p.TidName) : null))
            .Where(p => p.bp != null && p.name != null)
            .GroupBy(p => p.bp, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, name: PlacedEntities.Majority(g.Select(p => p.name))))
            .Where(g => g.name != null)
            .ToDictionary(g => g.Key, g => g.name, StringComparer.OrdinalIgnoreCase);
        var iconByMonsterName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, icon) in monsterIcons)
            if (Text(key) is { } n && icon != null) iconByMonsterName.TryAdd(n, icon);
        // db_monster_Info is not linked to models: its icon goes to the entity of the same name, or of a name it starts
        // ("Denia" -> "Denia: Illusory Descent", "Feilian Beringal" -> "Feilian Beringal: Pillar") or ends ("Phantom: Vitreum
        // Dancer" -> "Vitreum Dancer"); the longest such monster name wins
        string MonsterIconFor(string name)
        {
            if (iconByMonsterName.TryGetValue(name, out var exact)) return exact;
            return iconByMonsterName.Where(kv => name.StartsWith(kv.Key + ":", StringComparison.OrdinalIgnoreCase) || name.StartsWith(kv.Key + " ", StringComparison.OrdinalIgnoreCase)
                                              || kv.Key.EndsWith(": " + name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(kv => kv.Key.Length).Select(kv => kv.Value).FirstOrDefault();
        }
        // animals: the handbook's model id -> blueprint, with name and icon
        var byAnimal = new Dictionary<string, (long id, string name, string icon)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, model, icon) in animals)
            if (BlueprintOf(pre.GetValueOrDefault(model)) is { } abp) byAnimal.TryAdd(abp, (id, Text($"AnimalHandBook_{id}_Name"), icon));

        // playable characters by their folder key (Role/FemaleS/Luokeke -> Roccia): a blueprint built on that key
        // (MO1LuokekeMd00001/BP_Luokeke) is that character, whatever a template names it (one names it Carlotta)
        var roleByKey = byRole.Where(kv => kv.Value.name != null)
            .Select(kv => (key: kv.Key.Split('/') is { Length: > 1 } seg ? seg[^2] : null, kv.Value.name))
            .Where(k => k.key is { Length: >= 4 })
            .GroupBy(k => k.key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.OrderBy(k => k.name, StringComparer.Ordinal).First().name, StringComparer.OrdinalIgnoreCase);
        var roleNames = new HashSet<string>(roleByKey.Values, StringComparer.OrdinalIgnoreCase);
        string RoleOfBlueprint(string bp)
        {
            string leaf = bp.Substring(bp.LastIndexOf('/') + 1), dir = bp.Split('/') is { Length: > 1 } s ? s[^2] : "";
            foreach (var (key, nm) in roleByKey)
                if (leaf.Equals("BP_" + key, StringComparison.OrdinalIgnoreCase) || dir.StartsWith("MO1" + key + "Md", StringComparison.OrdinalIgnoreCase)) return nm;
            return null;
        }

        // the other forms, by their folder: the character's name with the folder's own ending ("Aemeath (GD)")
        var byMorph = new Dictionary<string, (string name, string icon)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (roleId, folder) in morphs)
        {
            var own = byRole.FirstOrDefault(kv => kv.Value.id == roleId && kv.Value.name != null);
            if (own.Key == null) continue;
            string baseLeaf = own.Key.Split('/')[^2], leaf = folder.Substring(folder.LastIndexOf('/') + 1);
            string part = leaf.StartsWith(baseLeaf, StringComparison.OrdinalIgnoreCase) ? leaf.Substring(baseLeaf.Length).Trim('_') : leaf;
            byMorph.TryAdd(folder, (part.Length > 0 ? $"{own.Value.name} ({part})" : own.Value.name, own.Value.icon));
        }

        var list = new List<RoleEntry>();
        var unnamed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);    // blueprints no table names
        foreach (var bp in blueprints)
        {
            var role = byRole.TryGetValue(bp, out var r) ? r : default;
            var animal = byAnimal.TryGetValue(bp, out var a) ? a : default;
            string named = role.name ?? animal.name ?? byPlaced.GetValueOrDefault(bp) ?? byTemplate.GetValueOrDefault(bp);
            if (role.name == null && named != null && roleNames.Contains(named) && RoleOfBlueprint(bp) is { } own && !own.Equals(named, StringComparison.OrdinalIgnoreCase))
                named = own;   // another playable character's name on this one's model
            string source = role.name != null ? "roleinfo" : animal.name != null ? "animalhandbook" : byPlaced.ContainsKey(bp) ? "placed entity" : named != null ? "template" : null;
            string folderOf = bp.Substring(0, bp.LastIndexOf('/'));
            if (named == null && folderOf.Contains("/Character/Role/", StringComparison.OrdinalIgnoreCase)
                && SpeakerOfFolder.TryGetValue(folderOf.Substring(folderOf.LastIndexOf('/') + 1), out var speaker) && Text(speaker) is { } said)
            {
                named = said; source = "speaker";
            }
            if (named == null && folderOf.Contains("/Character/Role/", StringComparison.OrdinalIgnoreCase)
                && MentionedName.TryGetValue(folderOf.Substring(folderOf.LastIndexOf('/') + 1), out var mention))
            {
                named = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? mention.zh : mention.en; source = "dialogue";
            }
            string name = named ?? bp.Substring(bp.LastIndexOf('/') + 4);
            string icon = role.icon ?? animal.icon ?? (named != null ? MonsterIconFor(name) : null);
            if (named == null) unnamed.Add(bp);
            list.Add(BlueprintEntry(bp, role.id == 0 ? null : role.id, name, icon, source));
        }

        // variants no table names (BP_Aimisi_31story, BP_MB1DaniyaMd00102, BP_NA012_Swimming): the name and icon of the named
        // blueprint in the same folder, with the variant's own suffix
        var namedByFolder = list.Where(e => !unnamed.Contains(e.Blueprint)).GroupBy(e => e.Folder, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Id == null ? 1 : 0).ThenBy(e => e.Blueprint.Length).ThenBy(e => e.Blueprint, StringComparer.Ordinal).First(), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < list.Count; i++)
        {
            var e = list[i];
            if (!unnamed.Contains(e.Blueprint) || !namedByFolder.TryGetValue(e.Folder, out var n)) continue;
            string leaf = e.BlueprintName.Substring(3), baseLeaf = n.BlueprintName.Substring(3);
            string part = leaf.StartsWith(baseLeaf, StringComparison.OrdinalIgnoreCase) ? leaf.Substring(baseLeaf.Length).Trim('_', ' ') : leaf;
            list[i] = e with { Name = part.Length > 0 ? $"{n.Name} ({part})" : n.Name, Icon = e.Icon ?? n.Icon, Unnamed = false, Source = "sibling blueprint " + n.BlueprintName };
            unnamed.Remove(e.Blueprint);
        }
        // copies in a folder of their own: a story / memory copy next to the character (Katixiya_story beside Katixiya), a
        // monster's NPC copy (NPC/Monster/MP1ShuangZiGunMd00501_NPC for Monster/.../MP1ShuangZiGunMd00501): the name of the
        // named blueprint whose folder name this folder name starts with (same parent folder), else of the folder without "_NPC"
        var namedByLeaf = namedByFolder.Values.GroupBy(e => e.FolderName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Id == null ? 1 : 0).ThenBy(e => e.Folder, StringComparer.Ordinal).First(), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < list.Count; i++)
        {
            var e = list[i];
            if (!unnamed.Contains(e.Blueprint)) continue;
            string parent = e.Folder.Substring(0, e.Folder.LastIndexOf('/')), leaf = e.FolderName;
            var n = namedByFolder.Values.Where(x => x.Folder.Length < e.Folder.Length && x.Folder.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase)
                                                  && x.Folder.LastIndexOf('/') == parent.Length && leaf.StartsWith(x.FolderName, StringComparison.OrdinalIgnoreCase))
                                        .OrderByDescending(x => x.FolderName.Length).ThenBy(x => x.Folder, StringComparer.Ordinal).FirstOrDefault();
            string part = n != null ? leaf.Substring(n.FolderName.Length).Trim('_', ' ') : null;
            if (n == null && leaf.EndsWith("_NPC", StringComparison.OrdinalIgnoreCase) && namedByLeaf.TryGetValue(leaf.Substring(0, leaf.Length - 4), out n)) part = "NPC";
            if (n == null) continue;
            list[i] = e with { Name = string.IsNullOrEmpty(part) ? n.Name : $"{n.Name} ({part})", Icon = e.Icon ?? n.Icon, Unnamed = false, Source = "sibling folder " + n.BlueprintName };
        }
        // a character's other blueprints (its NPC, story and memory versions in NPC/RoleNPC ...): its head icon by name
        var roleIcon = list.Where(e => e.Kind.Equals("Role", StringComparison.OrdinalIgnoreCase) && e.Id != null && e.Icon != null)
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.OrderBy(e => e.Id).ThenBy(e => e.Folder, StringComparer.Ordinal).First().Icon, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < list.Count; i++)
            if (list[i].Icon == null && roleIcon.TryGetValue(list[i].Name, out var ri)) list[i] = list[i] with { Icon = ri };

        // ---- the blueprints' meshes: CharacterMesh0 first, then every attached mesh component (Blueprint.cs); the attached meshes
        // are kept per blueprint for the prop owners (only the names: keeping every blueprint's exports doubled the memory)
        status?.Invoke("Reading the blueprints' meshes ...");
        var bpAttached = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        (List<MeshPart> parts, List<string> attached) MeshesOf(RoleEntry e)
        {
            if (e.Type != EntryType.Blueprint || !prov.TryGetGameFile(e.Blueprint, out var gf)) return default;
            JArray exports;
            try { exports = ComponentExports(prov.LoadPackage(gf)); }
            catch (Exception) { return default; }
            var parts = new List<MeshPart>();
            var attached = new List<string>();
            try
            {
                if ((Blueprint.ReadCharacterMesh(exports) ?? (e.Kind.Equals("Role", StringComparison.OrdinalIgnoreCase) && Weapons.TableBody(prov, e.Blueprint) != null
                        ? Body(prov, e.Blueprint) : null)) is { } body) parts.Add(new MeshPart(body.Component, body.ComponentClass, body.Mesh, body.Visible, null, null));
                foreach (var a in Blueprint.ReadAttachments(exports))
                {
                    parts.Add(new MeshPart(a.Component, a.ComponentClass, a.Mesh, a.Visible, a.Parent, a.Bone));
                    if (a.Mesh != null) attached.Add(a.Mesh);
                }
            }
            catch (Exception) { /* an odd blueprint JSON: no components */ }
            return (parts, attached);
        }
        int bpCount = 0;
        foreach (var (e, (parts, attached)) in ReadAhead.Run(list.ToList(), MeshesOf))
        {
            int i = bpCount++;
            if (parts == null) continue;
            bpAttached[e.Blueprint] = attached;
            if (parts.Count > 0) list[i] = e with { Components = parts, Meshes = parts.Select(p => p.Mesh).Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
            if ((i + 1) % 300 == 0) status?.Invoke($"Reading the blueprints' meshes ... {i + 1}");
        }

        // ---- NPC looks: one entry per PD_NpcSetupData DataAsset. Name = the most common TidName of the templates using it, else
        // of the placed entities using it, else the same for those that name it by model id (the id's preload row holds the look),
        // else none (the file name, Unnamed); blueprint = the templates' NPC blueprint; icon = that
        // blueprint's entry's icon; folder = the blueprint's, else the folder above the first mesh's Model folder
        status?.Invoke("Reading the NPC looks ...");
        var bpEntry = list.GroupBy(e => e.Blueprint, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var lookTemplates = templates.Where(t => t.da != null).GroupBy(t => t.da, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var lookPlaced = placed.Where(p => p.Da != null && p.TidName != null).GroupBy(p => p.Da, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(p => Text(p.TidName)).Where(n => n != null).ToList(), StringComparer.OrdinalIgnoreCase);
        var idNames = new Dictionary<string, (List<string> template, List<string> placed)>(StringComparer.OrdinalIgnoreCase);
        {
            var lookOfId = new Dictionary<int, string>();
            foreach (var (id, b) in pre)
                if (LookPath.Match(System.Text.Encoding.ASCII.GetString(b)) is { Success: true } lm && Rules.Normalize(lm.Value, out _) is { } lp) lookOfId[id] = lp;
            void ByIdName(int model, string da, string tid, bool isPlaced)
            {
                if (da != null || tid == null || !lookOfId.TryGetValue(model, out var lp) || Text(tid) is not { } n || IsLabel(n) || IsSentence(n) || TestName.IsMatch(n) || IsPrompt(n)) return;
                var l = idNames.TryGetValue(lp, out var have) ? have : idNames[lp] = (new List<string>(), new List<string>());
                (isPlaced ? l.placed : l.template).Add(n);
            }
            foreach (var t in templates) ByIdName(t.model, t.da, t.tid, false);
            foreach (var p in placed) ByIdName(p.Model, p.Da, p.TidName, true);
        }
        static string MostCommon(IEnumerable<string> names) => names.Where(n => n != null && !PlacedEntities.IsPlaceholder(n)).GroupBy(n => n, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).FirstOrDefault();
        int lookCount = 0;
        foreach (var (setup, look) in ReadAhead.Run(NpcLooks.SetupPackages(prov).ToList(), s => NpcLooks.Read(prov, s)))
        {
            if (look == null) continue;
            looks?.TryAdd(setup, look);
            lookTemplates.TryGetValue(setup, out var tpls);
            string name = tpls != null ? MostCommon(tpls.Select(t => t.tid != null ? Text(t.tid) : null)) : null;
            name ??= lookPlaced.TryGetValue(setup, out var pn) ? MostCommon(pn) : null;
            string byId = null;
            if (name == null && idNames.TryGetValue(setup, out var idn))
            {
                name = MostCommon(idn.template);
                byId = name != null ? "template (model id)" : "placed entity (model id)";
                name ??= MostCommon(idn.placed);
            }
            string bp = tpls?.Select(t => t.bp).FirstOrDefault(b => b != null);
            long? id = tpls != null && tpls.Count > 0 ? tpls.Min(t => t.id) : null;
            var owner = bp != null && bpEntry.TryGetValue(bp, out var be) ? be : null;
            string firstMesh = look.MeshPackages.FirstOrDefault();
            int mi = firstMesh?.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase) ?? -1;
            string folder = owner?.Folder ?? (mi > 0 ? firstMesh.Substring(0, mi) : setup.Substring(0, setup.LastIndexOf('/')));
            var (kind, category) = KindOf(folder);
            string leaf = setup.Substring(setup.LastIndexOf('/') + 1);
            list.Add(new RoleEntry(EntryType.NpcLook, id == 0 ? null : id, name ?? leaf, null, kind, category, bp, folder, owner?.Icon, look.MeshPackages, setup, null, name == null,
                                   Source: name == null ? null : byId ?? (tpls != null && MostCommon(tpls.Select(t => t.tid != null ? Text(t.tid) : null)) != null ? "template" : "placed entity")));
            if (++lookCount % 500 == 0) status?.Invoke($"Reading the NPC looks ... {lookCount}");
        }

        // ---- skins: Role/.../<X>Md2xxxx folders with a Model folder; the roleskin row naming the folder gives title and icon
        var skinOf = new Dictionary<string, (long id, string title, string icon)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, _, text) in skins)
        {
            var icon = HeadIcon.Match(text) is { Success: true } hm ? Rules.Normalize(hm.Value, out _) : null;
            foreach (Match m in RoleModelFolder.Matches(text))
                skinOf.TryAdd("Client/Content/Aki/" + m.Groups[1].Value, (id, Text($"RoleSkin_{id}_TitleName"), icon));
        }
        var characterByFolder = list.Where(e => e.Kind.Equals("Role", StringComparison.OrdinalIgnoreCase))
            .GroupBy(e => e.Folder, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Id == null ? 1 : 0).ThenBy(e => e.Id).ThenBy(e => e.Blueprint, StringComparer.Ordinal).First(), StringComparer.OrdinalIgnoreCase);
        // folders some entry already shows (its own folder, or the folder of one of its meshes)
        var shown = new HashSet<string>(list.Select(e => e.Folder), StringComparer.OrdinalIgnoreCase);
        foreach (var e in list)
            foreach (var mesh in e.Meshes)
                if (mesh.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase) is var mi and > 0) shown.Add(mesh.Substring(0, mi));
        foreach (var (folder, files) in modelFiles)
        {
            var (kind, category) = KindOf(folder);
            string leaf = folder.Substring(folder.LastIndexOf('/') + 1);
            var meshes = files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            if (kind.Equals("Role", StringComparison.OrdinalIgnoreCase) && SkinFolder.IsMatch(leaf))
            {
                string parent = folder.Substring(0, folder.LastIndexOf('/'));
                var owner = characterByFolder.GetValueOrDefault(parent);
                var skin = skinOf.TryGetValue(folder, out var sk) ? sk : default;
                string title = skin.title ?? leaf;
                string name = owner != null ? $"{owner.Name} – {title}" : title;
                list.Add(new RoleEntry(EntryType.Skin, skin.id == 0 ? null : skin.id, name, owner?.Variant ?? Variant(leaf), kind, category, null, folder, skin.icon ?? owner?.Icon, meshes,
                                       Unnamed: skin.title == null && owner == null, Source: skin.title != null ? "roleskin" : owner != null ? "character folder" : null));
            }
            else if (kind.Equals("Weapon", StringComparison.OrdinalIgnoreCase) || kind.Equals("Prop", StringComparison.OrdinalIgnoreCase))
            {
                bool weapon = kind.Equals("Weapon", StringComparison.OrdinalIgnoreCase) && !string.Equals(category, "Prop", StringComparison.OrdinalIgnoreCase);
                list.Add(new RoleEntry(weapon ? EntryType.Weapon : EntryType.Prop, null, leaf, null, kind, category, null, folder, null, meshes, Unnamed: true));
            }
            else if (Vehicles.FolderOf(folder) == Vehicles.MechParts)
                list.Add(new RoleEntry(EntryType.Prop, null, leaf, null, kind, category, null, folder, null, meshes, Unnamed: true));
            else if ((kind.Equals("NPC", StringComparison.OrdinalIgnoreCase) || kind.Equals("Monster", StringComparison.OrdinalIgnoreCase)) && !shown.Contains(folder)
                     && !folder.Substring(CharacterRoot.Length).Split('/').Any(s => s is "Seq" or "Abilities" or "Camera" or "Input"))
            {
                // an NPC or monster model with no blueprint beside it (most NH_<Body>_0xx folders; their blueprints sit in a
                // shared BPData folder or nowhere): listed as a plain model so every body can be found
                list.Add(new RoleEntry(EntryType.Prop, null, leaf, null, kind, category, null, folder, null, meshes, Unnamed: true));
            }
        }
        // weapon names and icons: weaponconf item id = model id; its preload row names the Model mesh, so the folder
        var entryByFolder = list.Where(e => e.Type == EntryType.Weapon).ToDictionary(e => e.Folder, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, icon) in weapons)
        {
            if (!pre.TryGetValue((int)id, out var b)) continue;
            var m = WeaponModel.Match(System.Text.Encoding.ASCII.GetString(b));
            if (!m.Success) continue;
            var folder = Rules.Normalize(m.Value.TrimEnd('/'), out _);
            folder = folder?.Substring(0, folder.Length - "/Model".Length);
            if (folder == null || !entryByFolder.TryGetValue(folder, out var e) || e.Id != null) continue;
            var named = e with { Id = id, Name = Text($"WeaponConf_{id}_WeaponName") ?? e.Name, Icon = icon, Unnamed = Text($"WeaponConf_{id}_WeaponName") == null, Source = Text($"WeaponConf_{id}_WeaponName") != null ? "weaponconf" : null };
            list[list.IndexOf(e)] = named;
            entryByFolder[folder] = named;
        }
        // weapon projections: the folder their model id's preload row names, when no weapon row names it already
        foreach (var (id, model, key, icon) in weaponSkins)
        {
            if (!pre.TryGetValue(model, out var b)) continue;
            var m = WeaponModel.Match(System.Text.Encoding.ASCII.GetString(b));
            if (!m.Success) continue;
            var folder = Rules.Normalize(m.Value.TrimEnd('/'), out _);
            folder = folder?.Substring(0, folder.Length - "/Model".Length);
            if (folder == null || !entryByFolder.TryGetValue(folder, out var e) || e.Id != null) continue;
            var named = e with { Id = id, Name = (key != null ? Text(key) : null) ?? e.Name, Icon = icon ?? e.Icon, Unnamed = key == null || Text(key) == null, Source = key != null && Text(key) != null ? "weaponskin" : null };
            list[list.IndexOf(e)] = named;
            entryByFolder[folder] = named;
        }
        // weapon parts without a table row (scabbards, the right-hand knuckle, variants such as _JianXin): the name and icon of
        // their own weapon in the same weapon folder (the one whose folder name the part's starts with, else the one with the
        // same model number), with the part's own suffix; never just the first weapon found, which depends on file order
        var namedWeapons = list.Where(e => e.Type == EntryType.Weapon && e.Id != null).ToList();
        static string ModelNo(string s) => System.Text.RegularExpressions.Regex.Match(s ?? "", @"Md\d+", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } m ? m.Value.ToLowerInvariant() : null;
        for (int i = 0; i < list.Count; i++)
        {
            var e = list[i];
            if (e.Type != EntryType.Weapon || e.Id != null) continue;
            string parent = e.Folder.Substring(0, e.Folder.LastIndexOf('/'));
            string leaf = e.FolderName;
            var near = namedWeapons.Where(n => n.Folder.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n.Folder, StringComparer.Ordinal).ToList();
            var w = near.Where(n => leaf.StartsWith(n.FolderName, StringComparison.OrdinalIgnoreCase)).OrderByDescending(n => n.FolderName.Length).FirstOrDefault()
                    ?? near.FirstOrDefault(n => ModelNo(n.FolderName) is { } no && no == ModelNo(leaf))
                    ?? near.FirstOrDefault();
            if (w == null) continue;
            string part =
                leaf.Contains("Scabbard", StringComparison.OrdinalIgnoreCase) ? "scabbard"
                : leaf.EndsWith("_R", StringComparison.OrdinalIgnoreCase) ? "right"
                : leaf.EndsWith("_L", StringComparison.OrdinalIgnoreCase) ? "left"
                : leaf.StartsWith(w.FolderName, StringComparison.OrdinalIgnoreCase) ? leaf.Substring(w.FolderName.Length).Trim('_', ' ')
                : leaf;
            list[i] = e with { Name = part.Length > 0 ? $"{w.Name} ({part})" : w.Name, Icon = w.Icon, Unnamed = false, Source = "weapon part of " + w.FolderName };
        }
        status?.Invoke("Reading the prop owners ...");
        PropOwners(list, bpAttached);
        AccessoryNames(prov, language, list, status);
        status?.Invoke("Naming the rest by their models ...");
        {
            // entries no table named so far: their meshes -> a name table row, else the templates / placed entities of the model
            // ids whose preload row names the mesh. A prop or weapon is not named after its wielder (EFuludelisiDajian is held by
            // the boss "Fleurdelys", which is not the sword's name).
            var wielders = list.Where(e => e.Type == EntryType.Blueprint && !e.Unnamed && (e.Kind.Equals("Role", StringComparison.OrdinalIgnoreCase) || e.Kind.Equals("Monster", StringComparison.OrdinalIgnoreCase)))
                .Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // (a model below Character/NPC or Character/Monster is no item: the model of a named NPC has that NPC's name)
            static bool IsItem(RoleEntry e) => e.Type == EntryType.Weapon || e.Type == EntryType.Prop && (e.Folder.Contains("/NPCProp/", StringComparison.OrdinalIgnoreCase)
                || !e.Folder.Contains("/Character/NPC/", StringComparison.OrdinalIgnoreCase) && !e.Folder.Contains("/Character/Monster/", StringComparison.OrdinalIgnoreCase));
            var todo = list.Where(e => e.Unnamed && e.Type is EntryType.Prop or EntryType.Weapon or EntryType.Blueprint && e.Meshes.Count > 0).ToList();
            var found = ModelNamesFromTables(prov, language, todo.SelectMany(e => e.Meshes), pre, templates.Select(t => (t.model, t.tid, t.bp, t.mesh)), placed, names);
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (!e.Unnamed || e.Type is not (EntryType.Prop or EntryType.Weapon or EntryType.Blueprint)) continue;
                // the entry's own model first (the mesh named like its folder), then any of its meshes
                var hit = e.Meshes.OrderBy(m => m.EndsWith("/" + e.FolderName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .Select(m => found.GetValueOrDefault(m)).FirstOrDefault(f => f != null && !(IsItem(e) && wielders.Contains(f.Name)));
                if (hit != null) list[i] = e with { Name = hit.Name, Unnamed = false, Source = hit.Source };
                else if (e.Type == EntryType.Blueprint && byMorph.TryGetValue(e.Folder, out var form))   // no name of its own: the character's
                    list[i] = e with { Name = form.name, Icon = e.Icon ?? form.icon, Unnamed = false, Source = "rolemorph" };
            }
        }
        // ordinal, not the PC's culture: the list and its cache come out the same on every machine
        return list.OrderBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Folder, StringComparer.Ordinal).ToList();
    }

    /// <summary>Which characters a role prop belongs to. A role prop folder &lt;x&gt; (Character/Weapon/Prop/Role/&lt;x&gt;,
    /// Character/Prop/RoleProp/&lt;x&gt;; the catalog's Prop entries are its model folders) belongs to, in this order: 1. the
    /// character whose folder name is &lt;x&gt; without a trailing "Prop" (any case; or starts with it and "_": CalbrenaProp ->
    /// Calbrena_JiaBeiLiNa); 2. else the characters (blueprints under Character/Role) whose blueprint attaches a model of that
    /// folder (XinProp -> BP_Xinyuehu -> Hsin; monster / NPC blueprints are not owners); several owners: all of them, every Rover
    /// as the one "Rover"; none: Owners stays null. Sets Owners on the Prop entries of the list in place.</summary>
    // the role prop roots and the Shipin (accessory) roots: <x> is the folder below the root (XinyuehuProp, or a single item's
    // own folder: Prop/Shipin/ESuisuiFazanMd10011, which only the attachment rule can own)
    static readonly Regex RolePropFolder = new(@"^(Client/Content/Aki/Character/(?:Weapon/Prop/Role|Prop/RoleProp|Prop/Shipin|Weapon/Prop/Shipin)/[^/]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The exports of a blueprint package that hold its mesh components, as JSON: the native body (CharacterMesh0), the
    /// construction-script nodes (SCS_Node) and their templates (*_GEN_VARIABLE). Only these are turned into JSON: a whole
    /// blueprint (functions, graphs) is many times larger, and doing that for ~2,000 blueprints was most of the catalog's memory.
    /// The readers in Blueprint.cs see the same JSON for these exports as for the whole package.</summary>
    internal static JArray ComponentExports(CUE4Parse.UE4.Assets.IPackage package)
    {
        static bool Wanted(string name, string type) =>
            name == "CharacterMesh0" || type == "SCS_Node" || name.EndsWith("_GEN_VARIABLE", StringComparison.Ordinal);
        if (package is CUE4Parse.UE4.Assets.Package p && p.ExportsLazy.Length == p.ExportMap.Length)
        {
            // only these exports are read from the package: the export table names each one and its class without loading it
            try
            {
                var keep = new List<CUE4Parse.UE4.Assets.Exports.UObject>();
                for (int i = 0; i < p.ExportMap.Length; i++)
                {
                    var x = p.ExportMap[i];
                    if (Wanted(x.ObjectName.Text, p.ResolvePackageIndex(x.ClassIndex)?.Name.Text ?? "")) keep.Add(p.ExportsLazy[i].Value);
                }
                return JArray.Parse(JsonConvert.SerializeObject(keep));
            }
            catch (Exception) { /* an export that cannot be read on its own: read the whole package below */ }
        }
        System.Threading.Interlocked.Increment(ref ComponentFallbacks);
        return JArray.Parse(JsonConvert.SerializeObject(package.GetExports().Where(o => Wanted(o.Name, o.ExportType))));
    }

    /// <summary>How many blueprint packages had to be read whole (not export by export) by the last catalogs.</summary>
    public static int ComponentFallbacks;

    /// <summary>The names and icons of the character accessories: an Ornament row (db_ornament.db) names the accessory, its model
    /// ids are rows of CDT_DecorationConfig, and the mesh there lies in the folder of the entry. Only unnamed entries change.</summary>
    static void AccessoryNames(IFileProvider prov, string language, List<RoleEntry> list, Action<string> status)
    {
        try
        {
            var rows = Weapons.Table(prov, "db_ornament.db", "Ornament", "Id").OrderBy(r => r.key).ToList();
            if (rows.Count == 0) return;
            var names = Names(prov, language, rows.Select(r => r.row.Str(5)).Where(k => !string.IsNullOrEmpty(k)));
            var models = VehicleDiy.DecorationConfig(prov, new List<string>());
            var byFolder = new Dictionary<string, (long id, string name, string icon)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, row) in rows)
            {
                if (names.GetValueOrDefault(row.Str(5) ?? "") is not { Length: > 0 } name || IsLabel(name)) continue;
                string icon = row.Str(15) is { Length: > 0 } p ? Rules.Normalize(p, out _) : null;
                // a character's head stands in for an accessory without an icon of its own: better the picture of its model
                if (icon != null && icon.Contains("/IconRoleHead", StringComparison.OrdinalIgnoreCase)) icon = null;
                foreach (var model in row.Ints(19))
                {
                    if (!models.TryGetValue(model.ToString(), out var m)) continue;
                    bool isStatic = (bool?)VehicleDiy.Field(m, "UseStaticMesh") ?? false;
                    // the accessory's own folder: the one that holds the mesh, or the one above its Model folder
                    if (VehicleDiy.Asset(VehicleDiy.Field(m, isStatic ? "StaticMesh" : "SkeletalMesh")) is not { } mesh || mesh.LastIndexOf('/') <= 0) continue;
                    string dir = mesh.Substring(0, mesh.LastIndexOf('/'));
                    if (dir.EndsWith("/Model", StringComparison.OrdinalIgnoreCase)) dir = dir.Substring(0, dir.Length - "/Model".Length);
                    byFolder.TryAdd(dir, (id, name, icon));
                }
            }
            for (int i = 0; i < list.Count; i++)
                if (list[i] is { Unnamed: true, Type: EntryType.Prop or EntryType.Weapon } e && byFolder.TryGetValue(e.Folder, out var a))
                    list[i] = e with { Id = e.Id ?? a.id, Name = a.name, Icon = e.Icon ?? a.icon, Unnamed = false, Source = "ornament" };
        }
        catch (Exception x) when (x is not OperationCanceledException) { status?.Invoke($"The accessory names could not be read: {x.Message}"); }
    }

    static void PropOwners(List<RoleEntry> list, Dictionary<string, List<string>> bpAttached)
    {
        // entries by their role prop folder name <x> (the same name under any of the roots is one prop set: LeizhuProp, NanzhuProp)
        var groups = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Type != EntryType.Prop) continue;
            var m = RolePropFolder.Match(list[i].Folder);
            if (!m.Success) continue;
            string x = m.Groups[1].Value.Substring(m.Groups[1].Value.LastIndexOf('/') + 1);
            (groups.TryGetValue(x, out var l) ? l : groups[x] = new List<int>()).Add(i);
        }
        if (groups.Count == 0) return;
        var chars = list.Where(e => e.Type == EntryType.Blueprint && e.Kind.Equals("Role", StringComparison.OrdinalIgnoreCase)).ToList();
        // a character = the table-named blueprint (role id) of a Role folder; its variants (BP_Kmola_Md20011, "Carlotta (Md20011)")
        // count as it; every Rover as the one "Rover"
        var namedOfFolder = chars.Where(c => c.Id != null).GroupBy(c => c.Folder, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var charByName = chars.Where(c => c.Id != null && c.Variant == null).GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        Owner OwnerOf(RoleEntry c)
        {
            if (c.Variant != null) return new Owner(null, "Rover");
            if (c.Id == null && namedOfFolder.TryGetValue(c.Folder, out var n)) c = n;
            return new Owner(c.Id, c.Name);
        }
        List<Owner> Distinct(IEnumerable<RoleEntry> cs) => cs.Select(OwnerOf).GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .OrderBy(o => o.Id == null ? 1 : 0).ThenBy(o => o.Name, StringComparer.Ordinal).ToList();
        var owners = new Dictionary<string, List<Owner>>(StringComparer.OrdinalIgnoreCase);
        // 1. by name: <x> without "Prop" is a character's Role folder (or the start of one, before "_"), else the folder of one of
        // its Role NPC blueprints (NPC/RoleNPC/<Body>/Kamola -> Carlotta, whose Role folder is Kmola) naming a character
        var roleNpcs = list.Where(e => e.Type == EntryType.Blueprint && e.Folder.Contains("/NPC/RoleNPC/", StringComparison.OrdinalIgnoreCase)).ToList();
        var remaining = new List<string>();
        foreach (var leaf in groups.Keys)
        {
            string x = leaf.EndsWith("Prop", StringComparison.OrdinalIgnoreCase) ? leaf.Substring(0, leaf.Length - 4) : leaf;
            if (x.Length == 0) { remaining.Add(leaf); continue; }
            var exact = chars.Where(c => c.FolderName.Equals(x, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 0) exact = chars.Where(c => c.FolderName.StartsWith(x + "_", StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 0)
                exact = roleNpcs.Where(r => r.FolderName.Equals(x, StringComparison.OrdinalIgnoreCase) || r.FolderName.StartsWith(x + "_", StringComparison.OrdinalIgnoreCase))
                    .Select(r => charByName.GetValueOrDefault(r.Name)).Where(c => c != null).ToList();
            if (exact.Count > 0) owners[leaf] = Distinct(exact); else remaining.Add(leaf);
        }
        // 2. by attachment: a character blueprint attaching a mesh of the folder
        if (remaining.Count > 0)
        {
            var folderByMesh = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var leaf in remaining) foreach (int i in groups[leaf]) foreach (var m in list[i].Meshes) folderByMesh.TryAdd(m, leaf);
            var byFolder = new Dictionary<string, List<RoleEntry>>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in chars)
            {
                if (!bpAttached.TryGetValue(c.Blueprint, out var attachedMeshes)) continue;
                foreach (var mesh in attachedMeshes)
                    if (folderByMesh.TryGetValue(mesh, out var folder))
                        (byFolder.TryGetValue(folder, out var l) ? l : byFolder[folder] = new List<RoleEntry>()).Add(c);
            }
            foreach (var (folder, cs) in byFolder) owners[folder] = Distinct(cs);
        }
        foreach (var (folder, o) in owners) foreach (int i in groups[folder]) list[i] = list[i] with { Owners = o };
    }

    /// <summary>A game text that is a developer label, not a name: one word with an underscore ("Luxiya_NPC",
    /// "Resonsator_Xuanling_Phantom").</summary>
    public static bool IsLabel(string name) => name != null && name.Contains('_') && !name.Any(char.IsWhiteSpace);

    /// <summary>A game text that is a sentence or description, not a name: more than six words, or ending in . ! ? 。
    /// ("The Memory Shard found inside the Dark Tide").</summary>
    public static bool IsSentence(string name) =>
        name != null && (name.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length > 6 || name.TrimEnd().EndsWith('.') || name.TrimEnd().EndsWith('!') || name.TrimEnd().EndsWith('?') || name.TrimEnd().EndsWith('。'));

    /// <summary>A text of the game's own test entities ("Test", "Test Text", "test/").</summary>
    static readonly Regex TestName = new(@"^test(?:$|[\s/])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>What an entity asks to do ("Proceed to next level", "Receive buff"): several words that end in a small one.</summary>
    static bool IsPrompt(string name) => name.TrimEnd().Split(' ') is { Length: > 1 } w && w[^1].Length > 0 && char.IsLower(w[^1][0]);

    /// <summary>The NPC look a model id's preload row names.</summary>
    static readonly Regex LookPath = new(@"/Game/Aki/Character/NPC/[\x21-\x7e]+?/DA_[A-Za-z0-9_]+(?=\.)", RegexOptions.CultureInvariant);

    /// <summary>A name the game gives a model and the table it came from.</summary>
    public record FoundName(string Name, string Source);

    /// <summary>Tables whose rows name a model by its package path together with the model's own name key (a glider / wing
    /// skin, a drink garnish).</summary>
    static readonly (string db, string sql, string source, Regex key)[] PathNameTables =
    {
        ("Client/Content/Aki/ConfigDB/db_Skin.db", "SELECT BinData FROM flyskinconfig", "flyskinconfig", null),
        ("Client/Content/Aki/ConfigDB/db_Drinks.db", "SELECT BinData FROM drinksornament", "drinksornament", null),
        ("Client/Content/Aki/ConfigDB/db_DangoBrawl.db", "SELECT BinData FROM dangobrawlopponent", "dangobrawlopponent",
         new Regex(@"DangoBrawl(?:NPC|Role)_[A-Za-z0-9]+(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)),
    };
    /// <summary>Tables that name a model by its id (first column) and hold the name's key.</summary>
    static readonly (string db, string sql, string source, Regex key)[] IdNameTables =
    {
        ("Client/Content/Aki/ConfigDB/db_Dango.db", "SELECT ModelId, BinData FROM dango", "dango",
         new Regex(@"Dango_Name_[A-Za-z0-9]+(?:_[A-Za-z0-9]+)*(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)),
    };
    static readonly Regex GamePath = new(@"/Game/Aki/[\x21-\x7e]+?\.[A-Za-z0-9_]+", RegexOptions.CultureInvariant);
    static readonly Regex NameKey = new(@"[A-Za-z][A-Za-z0-9]*(?:_[A-Za-z0-9]+)*_Name(?:_\d+)?(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);

    /// <summary>Names for these mesh packages from the game's tables: 1. a name-table row naming the mesh by path with its name
    /// key (PathNameTables); 2. the entity templates and placed entities that use the mesh by model id (the ids whose
    /// db_model_config_preload row names the mesh); 3. else those whose ModelType.BlueprintPath lies in the folder holding the
    /// mesh's Model folder, or whose NpcModel.Mesh is the mesh. Each time the TidName more than half of them show
    /// (placeholders, developer labels left out). Missing meshes are absent. pre / templates / placed / names may be passed
    /// when the caller has them (Catalog), else they are read.</summary>
    public static Dictionary<string, FoundName> ModelNamesFromTables(IFileProvider prov, string language, IEnumerable<string> meshes,
        Dictionary<int, byte[]> pre = null, IEnumerable<(int model, string tid, string bp, string mesh)> templates = null, List<PlacedEntities.Placed> placed = null,
        Dictionary<string, string> names = null)
    {
        static string OwnerFolder(string pkg)
        {
            if (pkg == null) return null;
            int m = pkg.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase);
            return m > 0 ? pkg.Substring(0, m) : pkg.Contains('/') ? pkg.Substring(0, pkg.LastIndexOf('/')) : null;
        }
        static string Norm(string path) => path != null && path.StartsWith("/Game/", StringComparison.Ordinal) ? Rules.Normalize(path, out _) : path;
        var want = meshes.Where(m => m != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, FoundName>(StringComparer.OrdinalIgnoreCase);
        if (want.Count == 0) return result;
        language ??= "en";
        // 1. name tables: a row path is the mesh itself, or lies in the mesh's folder (a glider skin names its model by its
        // preview animation, Huaxiangsan/R0EParaglider001/BaseAnim/Hover_SkinPreview)
        var wantByFolder = want.GroupBy(m => OwnerFolder(m) ?? "", StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        static string RowFolder(string pkg)
        {
            foreach (var sub in new[] { "/Model/", "/BaseAnim/", "/CommonAnim/", "/Anim/" })
            {
                int i = pkg.IndexOf(sub, StringComparison.OrdinalIgnoreCase);
                if (i > 0) return pkg.Substring(0, i);
            }
            return null;
        }
        var rowHits = new List<(string mesh, List<string> keys, string source)>();
        foreach (var (db, sql, source, key) in PathNameTables)
        {
            if (!prov.TryGetGameFile(db, out _)) continue;
            Rows(prov, db, sql, rd =>
            {
                if (rd.IsDBNull(0)) return;
                var s = System.Text.Encoding.UTF8.GetString((byte[])rd.GetValue(0));
                var keys = (key ?? NameKey).Matches(s).Select(m => m.Value).Distinct().ToList();
                if (keys.Count == 0) return;
                foreach (Match m in GamePath.Matches(s))
                {
                    if (Rules.Normalize(m.Value, out _) is not { } p) continue;
                    if (want.Contains(p)) rowHits.Add((p, keys, source));
                    else if (RowFolder(p) is { } f && wantByFolder.TryGetValue(f, out var ms)) foreach (var mm in ms) rowHits.Add((mm, keys, source));
                }
            });
        }
        // 2. model ids
        pre ??= Preload(prov, null);
        var idsOf = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, b) in pre)
            foreach (Match m in GamePath.Matches(System.Text.Encoding.ASCII.GetString(b)))
                if (Rules.Normalize(m.Value, out _) is { } p && want.Contains(p))
                    (idsOf.TryGetValue(p, out var l) ? l : idsOf[p] = new HashSet<int>()).Add(id);
        var ids = idsOf.Values.SelectMany(x => x).ToHashSet();
        var idHits = new Dictionary<int, (string key, string source)>();
        foreach (var (db, sql, source, key) in IdNameTables)
        {
            if (ids.Count == 0 || !prov.TryGetGameFile(db, out _)) continue;
            Rows(prov, db, sql, rd =>
            {
                if (rd.IsDBNull(0) || rd.IsDBNull(1) || !ids.Contains(Convert.ToInt32(rd.GetValue(0)))) return;
                var k = key.Match(System.Text.Encoding.UTF8.GetString((byte[])rd.GetValue(1)));
                if (k.Success) idHits.TryAdd(Convert.ToInt32(rd.GetValue(0)), (k.Value, source));
            });
        }
        if (templates == null)
        {
            var tl = new List<(int, string, string, string)>();
            foreach (var t in EntityTemplates.Read(prov))
            {
                var s = t.Text;
                int i = s.IndexOf("{\"", StringComparison.Ordinal), j = s.LastIndexOf('}');
                if (i < 0 || j <= i) continue;
                try
                {
                    var o = JObject.Parse(s.Substring(i, j - i + 1));
                    if ((string)o.SelectToken("BaseInfoComponent.TidName") is { } tid)
                        tl.Add(((int?)o.SelectToken("ModelComponent.ModelType.ModelId") ?? 0, tid, Norm((string)o.SelectToken("ModelComponent.ModelType.BlueprintPath")), (string)o.SelectToken("ModelComponent.ModelType.NpcModel.Mesh")));
                }
                catch (JsonException) { }
            }
            templates = tl;
        }
        placed ??= PlacedEntities.Read(prov);
        var tidsOf = new Dictionary<int, List<string>>();
        // by blueprint folder / NPC mesh: {mesh owner folder: TidNames}
        var wantFolders = want.Select(OwnerFolder).Where(f => f != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tByFolder = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var pByFolder = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        void AddTo(Dictionary<string, List<string>> d, string k, string tid) => (d.TryGetValue(k, out var l) ? l : d[k] = new List<string>()).Add(tid);
        foreach (var (model, tid, bp, shown) in templates)
        {
            if (tid == null) continue;
            if (ids.Contains(model)) (tidsOf.TryGetValue(model, out var l) ? l : tidsOf[model] = new List<string>()).Add(tid);
            // the mesh it shows, which can sit on another model's blueprint; else the blueprint
            if (Norm(shown) is { } sm && want.Contains(sm) && OwnerFolder(sm) is { } sf) AddTo(tByFolder, sf, tid);
            else if (OwnerFolder(Norm(bp)) is { } f && wantFolders.Contains(f)) AddTo(tByFolder, f, tid);
        }
        var ptidsOf = new Dictionary<int, List<string>>();
        foreach (var p in placed)
        {
            if (p.TidName == null) continue;
            if (ids.Contains(p.Model)) (ptidsOf.TryGetValue(p.Model, out var l) ? l : ptidsOf[p.Model] = new List<string>()).Add(p.TidName);
            if (OwnerFolder(Norm(p.BlueprintPath)) is { } f && wantFolders.Contains(f)) AddTo(pByFolder, f, p.TidName);
            else if (Norm(p.MeshPath) is { } mp && want.Contains(mp) && OwnerFolder(mp) is { } mf) AddTo(pByFolder, mf, p.TidName);
        }
        var keysNeeded = rowHits.SelectMany(h => h.keys).Concat(idHits.Values.Select(h => h.key)).Concat(tidsOf.Values.SelectMany(x => x)).Concat(ptidsOf.Values.SelectMany(x => x))
            .Concat(tByFolder.Values.SelectMany(x => x)).Concat(pByFolder.Values.SelectMany(x => x)).Distinct().ToList();
        var text = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var k in keysNeeded) if (names != null && names.TryGetValue(k, out var v)) text[k] = v;
        foreach (var (k, v) in Names(prov, language, keysNeeded.Where(k => !text.ContainsKey(k)))) text[k] = v;
        string T(string k) => text.GetValueOrDefault(k) is { Length: > 0 } t && !IsLabel(t) && !IsSentence(t) && !PlacedEntities.IsPlaceholder(t) ? t : null;
        foreach (var (mesh, mids) in idsOf)
            foreach (var i in mids.OrderBy(i => i))
                if (!result.ContainsKey(mesh) && idHits.TryGetValue(i, out var h) && T(h.key) is { } n) result[mesh] = new FoundName(n, h.source);
        foreach (var (mesh, keys, source) in rowHits)
            if (!result.ContainsKey(mesh) && keys.Select(T).FirstOrDefault(t => t != null) is { } n) result[mesh] = new FoundName(n, source);
        foreach (var (mesh, mids) in idsOf)
        {
            if (result.ContainsKey(mesh)) continue;
            var fromTemplates = mids.SelectMany(i => tidsOf.GetValueOrDefault(i) ?? new List<string>()).Select(T).Where(n => n != null).ToList();
            var fromPlaced = mids.SelectMany(i => ptidsOf.GetValueOrDefault(i) ?? new List<string>()).Select(T).Where(n => n != null).ToList();
            var n = PlacedEntities.Majority(fromTemplates.Concat(fromPlaced));
            if (n != null) result[mesh] = new FoundName(n, fromTemplates.Contains(n) ? "template (model id)" : "placed entity (model id)");
        }
        foreach (var mesh in want)
        {
            if (result.ContainsKey(mesh) || OwnerFolder(mesh) is not { } f) continue;
            var fromTemplates = (tByFolder.GetValueOrDefault(f) ?? new List<string>()).Select(T).Where(n => n != null).ToList();
            var fromPlaced = (pByFolder.GetValueOrDefault(f) ?? new List<string>()).Select(T).Where(n => n != null).ToList();
            var n = PlacedEntities.Majority(fromTemplates.Concat(fromPlaced));
            if (n != null) result[mesh] = new FoundName(n, fromPlaced.Count >= fromTemplates.Count ? "placed entity (blueprint)" : "template (blueprint)");
        }
        return result;
    }

    /// <summary>{key: text} from a language's lang_multi_text tables (the 1sthalf / 2ndhalf ones first: the main one
    /// holds only asterisks for the keys they carry); missing keys absent.</summary>
    internal static Dictionary<string, string> Texts(IFileProvider prov, string language, List<string> keys)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var db in new[] { LangDbFirstHalf, LangDbSecondHalf, LangDb })
        {
            var path = string.Format(db, language);
            var todo = keys.Where(k => !found.ContainsKey(k)).ToList();
            if (todo.Count == 0 || !prov.TryGetGameFile(path, out _)) continue;
            Cues.WithConnection(prov, path, con =>
            {
                using var cmd = con.CreateCommand();
                cmd.CommandText = "SELECT Content FROM MultiText WHERE Id = $id";
                var p = cmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
                foreach (var k in todo)
                {
                    p.Value = k;
                    if (cmd.ExecuteScalar() is string s && s.Length > 0) found[k] = s;
                }
            });
        }
        return found;
    }

    /// <summary>The ConfigDB language folder for an FModel / CUE4Parse ELanguage name ("English", "Japanese" ...); "en" when
    /// the game has no table for it.</summary>
    public static string LanguageFolder(string elanguage) => elanguage switch
    {
        "Japanese" => "ja", "Korean" => "ko", "Chinese" => "zh-Hans", "TraditionalChinese" => "zh-Hant", "German" => "de",
        "French" => "fr", "Spanish" or "SpanishLatin" or "SpanishMexico" => "es", "Portuguese" or "PortugueseBrazil" => "pt",
        "Russian" => "ru", "Thai" => "th", "VietnameseVietnam" => "vi", "Indonesian" => "id",
        _ => "en",
    };

    /// <summary>The body mesh (CharacterMesh0) of a character blueprint, as a package path, or null.</summary>
    public static string BodyMesh(IFileProvider prov, string blueprint)
    {
        return Body(prov, blueprint)?.Mesh;
    }

    /// <summary>The body component of a blueprint. A child blueprint saves it only when it changes it: otherwise the nearest
    /// parent blueprint that sets a mesh gives it, as in the game; when none does, the game's model table names it (Weapons.TableBody).
    /// null = no body anywhere. parents = filled with the parent blueprints looked at.</summary>
    public static Attachment Body(IFileProvider prov, string blueprint, List<string> parents = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string bp = Rules.Normalize(blueprint, out _) ?? blueprint;
        while (bp != null && seen.Add(bp))
        {
            if (!prov.TryGetGameFile(bp + ".uasset", out var gf)) return null;
            var package = prov.LoadPackage(gf);
            if (Blueprint.ReadCharacterMesh(ComponentExports(package)) is { } body) return body;
            bp = ParentBlueprint(package);
            if (bp != null) parents?.Add(bp);
        }
        return Weapons.TableBody(prov, Rules.Normalize(blueprint, out _) ?? blueprint) is { } mesh
            ? new Attachment("CharacterMesh0", "SkeletalMeshComponent", mesh, null, null, null, null, null, true, null) : null;
    }

    /// <summary>The package of the blueprint a blueprint is a child of; null when its parent is an engine or script class.</summary>
    static string ParentBlueprint(CUE4Parse.UE4.Assets.IPackage package)
    {
        if (package is not CUE4Parse.UE4.Assets.Package p) return null;
        foreach (var x in p.ExportMap)
            if (p.ResolvePackageIndex(x.ClassIndex)?.Name.Text == "BlueprintGeneratedClass" && p.ResolvePackageIndex(x.SuperIndex)?.GetPathName() is { } path)
                return Rules.Normalize(path, out _);
        return null;
    }

    /// <summary>The mesh to preview for an entry: a blueprint's body mesh, else the first skeletal / static mesh of its Model
    /// folder (by name: the largest-looking first, i.e. the folder's own name; else the first package).</summary>
    public static string PreviewMesh(IFileProvider prov, RoleEntry e)
    {
        if (e.Blueprint != null && e.Setup == null) return BodyMesh(prov, e.Blueprint);
        return e.Meshes.FirstOrDefault(m => m.EndsWith("/" + e.FolderName, StringComparison.OrdinalIgnoreCase))
            ?? Thumbnails.Models(e.Meshes, e.FolderName).FirstOrDefault();
    }

    static readonly System.Text.RegularExpressions.Regex ModelStem = new(@"^(?<stem>.+?Md\d+)(?:_(?<part>.+))?$");
    static readonly System.Text.RegularExpressions.Regex NotAPart = new(@"Physics|PoseAsset|Skeleton|LOD\d|Morph|Anim", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Some characters ship their model whole and in parts side by side (R2T1ZanniMd10011 is the outfit complete,
    /// _Up1 / _Up2 / _Up3 its pieces; the blueprint names a piece and adds the others itself). For a mesh of such a model:
    /// the complete model (null if there is none) and every part (label = the part's own name, Up1), from its folder.</summary>
    public static (string Full, List<(string Label, string Package)> Parts) ModelParts(IFileProvider prov, string mesh)
    {
        var parts = new List<(string, string)>();
        int slash = mesh?.LastIndexOf('/') ?? -1;
        if (slash < 0) return (null, parts);
        string folder = mesh.Substring(0, slash + 1);
        var m = ModelStem.Match(mesh.Substring(slash + 1));
        if (!m.Success) return (null, parts);
        string stem = m.Groups["stem"].Value, full = null;
        foreach (var k in AssetsBelow(prov, folder + stem))
        {
            string pkg = k.Substring(0, k.Length - ".uasset".Length), leaf = pkg.Substring(folder.Length);
            if (leaf.Contains('/')) continue;
            if (leaf.Equals(stem, StringComparison.OrdinalIgnoreCase)) { full = pkg; continue; }
            if (leaf.Length <= stem.Length + 1 || leaf[stem.Length] != '_') continue;
            string part = leaf.Substring(stem.Length + 1);
            if (NotAPart.IsMatch(part)) continue;
            parts.Add((part, pkg));
        }
        parts.Sort((a, b) => string.Compare(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase));
        return (full, parts.Distinct().ToList());
    }

    /// <summary>Every package in the animation folders directly below the character folder (any folder whose name contains
    /// "Anim": CommonAnim, RougeAnim, BaseAnim ...), and below them. The chain export of an animation root exports what it
    /// is, so a stray non-animation package there costs one package, not a wrong result.</summary>
    public static List<string> AnimationPackages(IFileProvider prov, RoleEntry e)
    {
        // weapons and props keep their animations in their own folder or one up (Weapon/Sword/R5Sword512/CommonAnim for
        // R5Sword512/R5Sword512Md20001; Prop/RoleProp/<x>/BaseAnim); not above the category folder (Weapon/Sword/BaseAnim is shared)
        var folders = new List<string> { e.Folder };
        if (e.Type is EntryType.Weapon or EntryType.Prop)
        {
            string parent = e.Folder.Substring(0, e.Folder.LastIndexOf('/'));
            if (parent.Length > CharacterRoot.Length && parent.Substring(CharacterRoot.Length).Count(c => c == '/') >= 2) folders.Add(parent);
        }
        var list = folders.SelectMany(f => AnimationPackages(prov, f));
        if (e.Type is not (EntryType.Weapon or EntryType.Prop)) list = list.Concat(ModelAnimations(prov, e));
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static readonly Regex ModelFolder = new(@"Md(\d)\d{4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The animations kept inside a character's model folder: the hair and skirt clips that go with each body clip
    /// (Luxier/R2T1LuxierMd10011/RibbonAnim, RibbonAnim3) and those for riding (.../Gameplay/Motor/RibbonAnim). A skin has its own
    /// model folder and its own entry, so a character leaves the skins' folders out unless its own body is in one.</summary>
    static IEnumerable<string> ModelAnimations(IFileProvider prov, RoleEntry e)
    {
        string prefix = e.Folder.TrimEnd('/') + "/";
        string body = e.Meshes?.FirstOrDefault();
        return AssetsBelow(prov, prefix).Where(k =>
        {
            var dirs = k.Substring(prefix.Length).Split('/');   // the last one is the file
            if (!dirs.Take(dirs.Length - 1).Any(d => AnimFolder.IsMatch(d))) return false;
            if (e.Type == EntryType.Skin) return true;
            var m = ModelFolder.Match(dirs[0]);
            return m.Success && (m.Groups[1].Value is "0" or "1" || body != null && body.StartsWith(prefix + dirs[0] + "/", StringComparison.OrdinalIgnoreCase));
        }).Select(k => k.Substring(0, k.Length - ".uasset".Length)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase);
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IFileProvider, string[]> characterFiles = new();

    /// <summary>The .uasset files whose path starts with the prefix. Below Character/ from a sorted list made once per provider:
    /// going through every file name of the game takes a noticeable time, and the picker asks on each click.</summary>
    /// <summary>The gameplay anim blueprints directly in a model's folder (with its closing slash): ABP_&lt;model&gt;_PC, whose name does
    /// not always follow the model's.</summary>
    public static IEnumerable<string> GameplayAnimBlueprints(IFileProvider prov, string folder) =>
        AssetsBelow(prov, folder + "ABP_").Select(k => k.Substring(0, k.Length - ".uasset".Length))
            .Where(p => p.IndexOf('/', folder.Length) < 0 && p.EndsWith("_PC", StringComparison.OrdinalIgnoreCase)
                        && !p.Substring(folder.Length).StartsWith("ABP_Team_", StringComparison.OrdinalIgnoreCase)
                        && !p.Substring(folder.Length).StartsWith("ABP_Performance_", StringComparison.OrdinalIgnoreCase));

    static IEnumerable<string> AssetsBelow(IFileProvider prov, string prefix)
    {
        if (!prefix.StartsWith(CharacterRoot, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var k in prov.Files.Keys)
                if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) yield return k;
            yield break;
        }
        var all = characterFiles.GetValue(prov, p => p.Files.Keys
            .Where(k => k.StartsWith(CharacterRoot, StringComparison.OrdinalIgnoreCase) && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray());
        int i = Array.BinarySearch(all, prefix, StringComparer.OrdinalIgnoreCase);
        for (i = i < 0 ? ~i : i; i < all.Length && all[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase); i++) yield return all[i];
    }

    public static List<string> AnimationPackages(IFileProvider prov, string folder)
    {
        string prefix = folder.TrimEnd('/') + "/";
        return AssetsBelow(prov, prefix)
            .Where(k => { var rest = k.Substring(prefix.Length); int s = rest.IndexOf('/'); return s > 0 && AnimFolder.IsMatch(rest.Substring(0, s)); })
            .Select(k => k.Substring(0, k.Length - ".uasset".Length)).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
