// ---- WuWa fork: "check game update" self-test (our own code). ----
// Counts what the fork depends on in the mounted game files and compares them with the last run: archives that did not open,
// the encryption modes of the archive entries, package counts of the folders we read, the ConfigDB databases and tables we
// read (rows, and which FlatBuffers fields are filled, so a moved field shows up), the character catalog (entries, named
// share, how many have meshes, components and icons), the scene catalog (pattern share, Other share, groups, new top
// folders), the language tables, and sample reads of the package kinds whose layout the game has changed before (scene
// containers, instanced mesh components, effects, animations). Read-only; writes one JSON report.
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Component.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.FastGeoStreaming;
using CUE4Parse.UE4.Pak.Objects;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

public static class SelfTest
{
    public const string Format = "wuwa.selftest";
    const string Aki = "Client/Content/Aki/";

    /// <summary>Folders whose package counts we watch (prefixes under Client/Content/Aki/).</summary>
    static readonly string[] Folders =
    {
        "Character/Role/", "Character/NPC/", "Character/Monster/", "Character/Weapon/", "Character/Vision/",
        "Scene/Assets/", "Effect/", "Sequence/", "ConfigDB/", "Data/", "UI/", "Map/", "Render/",
    };

    /// <summary>The ConfigDB tables the fork reads (database, table).</summary>
    static readonly (string Db, string Table)[] Tables =
    {
        ("db_role.db", "roleinfo"), ("db_weapon.db", "weaponconf"), ("db_weapon.db", "weaponskin"),
        ("db_weapon_visible.db", "weaponvisibleconfig"), ("db_weapon_visible.db", "weaponhideconfig"),
        ("db_trial_role.db", "trialroleinfo"), ("db_trial_role.db", "trialweaponinfo"),
        ("db_calabash.db", "calabashmesh"), ("db_calabash.db", "calabashskin"),
        ("db_map.db", "akimap"), ("db_map.db", "multimap"), ("db_map.db", "blockswitch"),
        ("db_area.db", "area"), ("db_areaterminal.db", "areaterminal"), ("db_areaterminal.db", "areaterminalgroup"),
        ("db_instance_dungeon.db", "akimapsource"), ("db_datalayer.db", "datalayerconfig"),
        ("db_role.db", "roleskin"), ("db_model_config_preload.db", "modelconfigpreload"), ("db_template.db", "templateconfig"),
        ("db_monster_Info.db", "monsterinfo"), ("db_handbook.db", "animalhandbook"), ("db_handbook.db", "monsterhandbook"),
        ("db_buffeffect.db", "gameplaycue"), ("db_ai.db", "aibase"), ("db_level_entity.db", "levelentityconfig"),
        ("db_ornament.db", "Ornament"), ("db_Skin.db", "flyskinconfig"), ("db_Drinks.db", "drinksornament"),
        ("db_map_mark.db", "mapmark"), ("db_teleporter.db", "teleporter"), ("db_weather.db", "weather"), ("db_weather.db", "weatherlib"),
        ("db_PhotoNew.db", "photoweather"), ("db_MotorDIY.db", "motorsticker"), ("db_MotorDIY.db", "motorframe"), ("db_MotorDIY.db", "motorskin"),
        ("db_MotorDIY.db", "motorstickerpart"), ("db_MotorDIY.db", "motorquality"), ("db_MotorDIY.db", "motordecorations"),
        ("db_MotorDIY.db", "motordecorationspart"), ("db_questnodedata.db", "questnodedata"), ("db_levelplaynodedata.db", "levelplaynodedata"),
    };

    /// <summary>Databases read without a fixed table list (their table is looked up by name, or read through another path).</summary>
    static readonly string[] Databases = { "db_buff.db", "db_ui_resource.db", "db_device_render_feature.db" };

    static readonly Dictionary<string, string> InFolder = new(StringComparer.OrdinalIgnoreCase)
    {
        ["db_template.db"] = "Templates", ["db_questnodedata.db"] = "Quests", ["db_levelplaynodedata.db"] = "LevelPlays",
    };

    const int Fields = 72;   // FlatBuffers slots looked at per table (the highest we read is in the 60s)

    /// <summary>Archive entry encryption modes this library can read (the partial-encryption byte of each pak entry).</summary>
    static readonly int[] KnownEncryptionModes = { 0, 1, 2, 4 };

    public sealed record Result(JObject Report, List<string> Errors, List<string> Warnings, List<string> Notes);

    public static Result Run(IFileProvider prov, JObject previous, Action<string> log = null)
    {
        var errors = new List<string>(); var warnings = new List<string>(); var notes = new List<string>();
        var rep = new JObject { ["format"] = Format, ["version"] = 1, ["game_version"] = ShaderAssets.GameVersionOf(prov), ["generated"] = DateTime.UtcNow.ToString("o") };

        // archives
        log?.Invoke("archives ...");
        if (prov is AbstractVfsFileProvider vfs)
        {
            var unloaded = vfs.UnloadedVfs.Select(v => v.Name).OrderBy(n => n).ToList();
            rep["archives"] = new JObject { ["mounted"] = vfs.MountedVfs.Count, ["not_opened"] = unloaded.Count, ["not_opened_names"] = new JArray(unloaded.Take(50)) };
            if (unloaded.Count > 0) errors.Add($"{unloaded.Count} archive(s) did not open (missing key?): {string.Join(", ", unloaded.Take(5))}");
        }
        rep["files"] = prov.Files.Count;

        // archive entry encryption modes: a new mode makes every file using it unreadable (the reader throws on it)
        log?.Invoke("encryption modes ...");
        var modes = new SortedDictionary<int, long>();
        foreach (var f in prov.Files.Values)
            if (f is FPakEntry pe && pe.IsEncrypted) modes[pe.CustomData] = modes.GetValueOrDefault(pe.CustomData) + 1;
        rep["encryption_modes"] = new JObject(modes.Select(m => new JProperty(m.Key.ToString(), m.Value)));
        var unknownModes = modes.Keys.Where(m => !KnownEncryptionModes.Contains(m)).ToList();
        if (unknownModes.Count > 0) errors.Add($"archive entries use encryption mode(s) this library cannot read: {string.Join(", ", unknownModes.Select(m => $"{m} ({modes[m]:N0} files)"))}");

        // folders
        log?.Invoke("folders ...");
        var pkgs = prov.Files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && k.StartsWith(Aki, StringComparison.OrdinalIgnoreCase))
                       .Select(k => k.Substring(Aki.Length)).ToList();
        var folders = new JObject();
        foreach (var f in Folders) folders[f] = pkgs.Count(p => p.StartsWith(f, StringComparison.OrdinalIgnoreCase));
        rep["folders"] = folders;
        var dbFiles = prov.Files.Keys.Where(k => k.StartsWith(Aki + "ConfigDB/", StringComparison.OrdinalIgnoreCase) && k.EndsWith(".db", StringComparison.OrdinalIgnoreCase)).ToList();
        rep["configdb_files"] = dbFiles.Count;
        var dbSet = dbFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingDbs = Tables.Select(t => t.Db).Concat(Databases).Distinct().Where(d => !dbSet.Contains(Aki + "ConfigDB/" + d)).ToList();
        // from 4.0 on these are single files in a folder of their own
        missingDbs.RemoveAll(m => InFolder.TryGetValue(m, out var f) && prov.Files.Keys.Any(k => k.StartsWith(Aki + "Config/UniverseEditorConfig/" + f + "/", StringComparison.OrdinalIgnoreCase)));
        rep["configdb_missing"] = new JArray(missingDbs);
        foreach (var d in missingDbs) errors.Add($"database missing: {d} (renamed or moved?)");

        // tables
        log?.Invoke("tables ...");
        var tables = new JObject();
        foreach (var (db, table) in Tables)
        {
            string id = $"{db}:{table}";
            try
            {
                var rows = Weapons.Table(prov, db, table, "rowid");
                var filled = new JArray();
                for (int i = 0; i < Fields; i++) filled.Add(rows.Count == 0 ? 0 : Math.Round(rows.Count(r => r.row.Has(i)) / (double)rows.Count, 3));
                tables[id] = new JObject { ["rows"] = rows.Count, ["filled"] = filled };
                if (rows.Count == 0) errors.Add($"{id}: no rows (renamed or emptied?)");
            }
            catch (Exception e)
            {
                if (InFolder.ContainsKey(db) && !missingDbs.Contains(db)) { tables[id] = new JObject { ["files"] = InFolder[db] }; continue; }
                if (missingDbs.Contains(db)) { tables[id] = new JObject { ["error"] = "database missing" }; continue; }
                tables[id] = new JObject { ["error"] = e.Message.Split('\n')[0] };
                errors.Add($"{id}: cannot be read: {e.Message.Split('\n')[0]}");
            }
        }
        rep["tables"] = tables;

        // language tables
        var langs = new JObject();
        foreach (var l in new[] { "en", "zh-Hans", "ja" })
        {
            bool main = prov.Files.ContainsKey(string.Format(Roles.LangDb, l));
            langs[l] = main;
            if (!main) (l == "en" ? errors : warnings).Add($"language table missing: {string.Format(Roles.LangDb, l)}");
        }
        rep["languages"] = langs;

        // character catalog
        log?.Invoke("character catalog ...");
        try
        {
            var roles = Roles.Catalog(prov, "en", s => log?.Invoke("  " + s));
            var byType = new JObject(roles.GroupBy(r => r.Type.ToString()).OrderBy(g => g.Key).Select(g => new JProperty(g.Key, g.Count())));
            double named = roles.Count == 0 ? 0 : roles.Count(r => !r.Unnamed) / (double)roles.Count;
            double Share(Func<RoleEntry, bool> of, Func<RoleEntry, bool> has) { var s = roles.Where(of).ToList(); return s.Count == 0 ? 0 : Math.Round(s.Count(has) / (double)s.Count, 4); }
            rep["characters"] = new JObject
            {
                ["entries"] = roles.Count, ["named_share"] = Math.Round(named, 4), ["by_type"] = byType,
                // what the readers got out of the files: a changed blueprint or table layout shows up as a drop here
                ["with_meshes_share"] = Share(_ => true, r => r.Meshes is { Count: > 0 }),
                ["blueprints_with_components_share"] = Share(r => r.Type == EntryType.Blueprint, r => r.Components is { Count: > 0 }),
                ["with_icon_share"] = Share(r => r.Type == EntryType.Blueprint, r => r.Icon != null),
                ["blueprints_read_whole"] = Roles.ComponentFallbacks,
                ["names"] = new JArray(roles.Where(r => !r.Unnamed).Select(r => r.Name).Distinct().OrderBy(n => n, StringComparer.Ordinal)),
            };
            if (roles.Count == 0) errors.Add("character catalog is empty");
        }
        catch (Exception e) { errors.Add("character catalog failed: " + e.Message.Split('\n')[0]); }

        // scene catalog
        log?.Invoke("scene catalog ...");
        try
        {
            var entries = SceneCatalog.Build(SceneCatalog.MeshPackages(prov));
            var sc = SceneCatalog.Check(entries, null);
            rep["scene"] = new JObject
            {
                ["meshes"] = sc.Count, ["on_pattern"] = Math.Round(sc.OnPatternShare, 4), ["other"] = Math.Round(sc.OtherShare, 4),
                ["groups"] = new JObject(sc.Groups.OrderBy(g => g.Key).Select(g => new JProperty(g.Key, g.Value))),
                ["unsorted_folders"] = new JArray(entries.Where(e => e.Group == "Other" && e.Source == "Folder").Select(e => e.Subtype).Distinct().OrderBy(x => x)),
            };
            warnings.AddRange(sc.Warnings.Select(w => "scene: " + w));
        }
        catch (Exception e) { errors.Add("scene catalog failed: " + e.Message.Split('\n')[0]); }

        // the game icons the Studio window shows (a moved icon only costs the picture: the window draws its own glyph)
        log?.Invoke("game icons ...");
        try
        {
            var (ok, problems) = GameIcons.Check(prov);
            rep["icons"] = new JObject { ["slots"] = GameIcons.Slots.Count, ["ok"] = ok, ["problems"] = new JArray(problems) };
            warnings.AddRange(problems);
        }
        catch (Exception e) { warnings.Add("game icon check failed: " + e.Message.Split('\n')[0]); }

        // sample reads of the package kinds whose binary layout the game has changed before
        log?.Invoke("sample reads ...");
        var probes = new JObject
        {
            ["scene_containers"] = Probe(prov, "Map/", _ => true, new[] { "FastGeoContainer", "SPFastGeoContainer" }, 4000, 40,
                o => (o as UFastGeoContainer)?.FastGeoError, log),
            ["instanced_meshes"] = Probe(prov, "Map/", _ => true, new[] { "InstancedStaticMeshComponent", "HierarchicalInstancedStaticMeshComponent", "FoliageInstancedStaticMeshComponent" }, 4000, 200,
                o => (o as UInstancedStaticMeshComponent)?.InstanceError, log),
            ["effects"] = Probe(prov, "Effect/", n => n.StartsWith("NS_", StringComparison.OrdinalIgnoreCase), new[] { "NiagaraSystem" }, 400, 40, null, log),
            ["animations"] = Probe(prov, "Character/Role/", _ => true, new[] { "AnimSequence" }, 600, 40, null, log),
            ["blueprints"] = Probe(prov, "Character/Role/", n => n.StartsWith("BP_", StringComparison.OrdinalIgnoreCase), new[] { "SCS_Node" }, 300, 100, null, log),
        };
        rep["sample_reads"] = probes;
        foreach (var p in probes.Properties())
        {
            var o = (JObject)p.Value;
            if ((int)o["read"] == 0) warnings.Add($"sample reads {p.Name}: nothing found to read (moved or renamed?)");
            else if ((int)o["errors"] > 0) errors.Add($"sample reads {p.Name}: {o["errors"]} of {o["read"]} failed, e.g. {(string)o["examples"]?[0]}");
        }

        // against the last run
        if (previous != null) Compare(rep, previous, warnings, notes);
        else notes.Add("no previous report: this run is the baseline");

        rep["errors"] = new JArray(errors); rep["warnings"] = new JArray(warnings); rep["notes"] = new JArray(notes);
        return new Result(rep, errors, warnings, notes);
    }

    /// <summary>Reads up to keep exports of these classes from evenly spaced packages of a folder (in name order, so every run
    /// reads the same ones) and counts the ones that throw or report a read error. Only the matching exports are loaded.</summary>
    static JObject Probe(IFileProvider prov, string folder, Func<string, bool> nameOk, string[] classes, int sample, int keep,
        Func<UObject, string> errorOf, Action<string> log)
    {
        var all = prov.Files.Keys.Where(k => k.StartsWith(Aki + folder, StringComparison.OrdinalIgnoreCase)
                                         && (k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) || k.EndsWith(".umap", StringComparison.OrdinalIgnoreCase))
                                         && nameOk(k.Substring(k.LastIndexOf('/') + 1)))
                     .OrderBy(k => k, StringComparer.Ordinal).ToList();
        int step = Math.Max(1, all.Count / Math.Max(1, sample));
        int packages = 0, read = 0, failed = 0;
        var examples = new JArray();
        for (int i = 0; i < all.Count && read < keep; i += step)
        {
            packages++;
            CUE4Parse.UE4.Assets.IPackage pkg;
            try { pkg = prov.LoadPackage(all[i]); }
            catch (Exception e) { failed++; read++; if (examples.Count < 5) examples.Add($"{all[i]}: {e.GetType().Name}: {e.Message.Split('\n')[0]}"); continue; }
            if (pkg is not CUE4Parse.UE4.Assets.Package p) continue;
            for (int x = 0; x < p.ExportMap.Length && read < keep; x++)
            {
                if (!classes.Contains(p.ResolvePackageIndex(p.ExportMap[x].ClassIndex)?.Name.Text ?? "")) continue;
                read++;
                string err;
                try { err = errorOf?.Invoke(p.ExportsLazy[x].Value); }
                catch (Exception e) { err = $"{e.GetType().Name}: {e.Message.Split('\n')[0]}"; }
                if (err == null) continue;
                failed++;
                if (examples.Count < 5) examples.Add($"{all[i]}: {p.ExportMap[x].ObjectName.Text}: {err}");
            }
        }
        log?.Invoke($"  {folder} {string.Join("/", classes)}: {read} read from {packages} packages, {failed} failed");
        return new JObject { ["candidates"] = all.Count, ["packages"] = packages, ["read"] = read, ["errors"] = failed, ["examples"] = examples };
    }

    static void Compare(JObject now, JObject old, List<string> warnings, List<string> notes)
    {
        notes.Add($"compared with {(string)old["game_version"] ?? "?"} ({(string)old["generated"] ?? "?"})");

        void Count(string what, long a, long b, double dropWarn = 0.05)
        {
            if (a == b) return;
            if (b < a * (1 - dropWarn)) warnings.Add($"{what}: {a:N0} -> {b:N0} (fewer)");
            else notes.Add($"{what}: {a:N0} -> {b:N0}");
        }

        Count("files", (long?)old["files"] ?? 0, (long?)now["files"] ?? 0);
        if (old["folders"] is JObject of && now["folders"] is JObject nf)
            foreach (var p in nf.Properties()) Count("folder " + p.Name, (long?)of[p.Name] ?? 0, (long)p.Value);

        if (old["tables"] is JObject ot && now["tables"] is JObject nt)
            foreach (var p in nt.Properties())
            {
                if (p.Value is not JObject t || ot[p.Name] is not JObject o || t["rows"] == null || o["rows"] == null) continue;
                Count("table " + p.Name, (long)o["rows"], (long)t["rows"], 0.02);
                if (t["filled"] is JArray tf && o["filled"] is JArray of2)
                    for (int i = 0; i < Math.Min(tf.Count, of2.Count); i++)
                    {
                        double a = (double)of2[i], b = (double)tf[i];
                        if (Math.Abs(a - b) >= 0.25) warnings.Add($"table {p.Name}: field {i} filled {a:P0} -> {b:P0} (a field may have moved)");
                    }
            }

        if (old["characters"] is JObject oc && now["characters"] is JObject nc)
        {
            Count("character entries", (long)oc["entries"], (long)nc["entries"], 0.02);
            double a = (double)oc["named_share"], b = (double)nc["named_share"];
            if (b < a - 0.02) warnings.Add($"named characters {a:P1} -> {b:P1}: the name tables or rules may have changed");
            var before = (oc["names"] as JArray)?.Select(x => (string)x).ToHashSet() ?? new HashSet<string>();
            foreach (var share in new[] { "with_meshes_share", "blueprints_with_components_share", "with_icon_share" })
                if (oc[share] != null && nc[share] != null && (double)nc[share] < (double)oc[share] - 0.02)
                    warnings.Add($"characters {share.Replace('_', ' ')}: {(double)oc[share]:P1} -> {(double)nc[share]:P1} (a reader may have stopped finding its data)");
            var added = (nc["names"] as JArray)?.Select(x => (string)x).Where(x => !before.Contains(x)).ToList() ?? new List<string>();
            if (added.Count > 0) notes.Add($"new named entries ({added.Count}): {string.Join(", ", added.Take(15))}{(added.Count > 15 ? " ..." : "")}");
        }

        if (old["scene"] is JObject os && now["scene"] is JObject ns)
        {
            Count("scene meshes", (long)os["meshes"], (long)ns["meshes"], 0.02);
            var oldUnsorted = (os["unsorted_folders"] as JArray)?.Select(x => (string)x).ToHashSet() ?? new HashSet<string>();
            var newUnsorted = (ns["unsorted_folders"] as JArray)?.Select(x => (string)x).Where(x => !oldUnsorted.Contains(x)).ToList() ?? new List<string>();
            if (newUnsorted.Count > 0) warnings.Add($"meshes in new top folders (World Asset Picker: Other): {string.Join(", ", newUnsorted)}");
        }
    }
}
