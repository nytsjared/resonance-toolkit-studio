using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.FileProvider;

namespace WuwaExtract;

/// <summary>The picker's Utilities group: bikes, boats, gliders, wings, bike parts and the mech, worked out from the folder (no catalog
/// rebuild), and the bikes' game names and pictures from the bike table (db_MotorDIY.db, as VehicleDiy reads it).</summary>
public static class Vehicles
{
    public const string Bikes = "Bikes", Boats = "Boats", Gliders = "Gliders", Wings = "Wings", BikeParts = "Bike parts", Mechs = "Mechs", MechParts = "Mech parts", Other = "Other vehicles";
    /// <summary>The order of the folders in the picker.</summary>
    public static readonly string[] Folders = { Bikes, Mechs, Boats, Gliders, Wings, BikeParts, MechParts, Other };

    const string C = "Client/Content/Aki/Character/";

    /// <summary>The vehicle folder of a catalog entry's folder, or null when it is not a vehicle.</summary>
    public static string FolderOf(string folder)
    {
        if (folder == null || !folder.StartsWith(C, StringComparison.OrdinalIgnoreCase)) return null;
        string p = folder.Substring(C.Length) + "/";
        bool Under(string s) => p.StartsWith(s, StringComparison.OrdinalIgnoreCase);
        if (Under("Vehicle/Motor/")) return Bikes;
        if (Under("Vehicle/Gongduola")) return Boats;
        if (Under("Weapon/Prop/Huaxiangsan/")) return Gliders;
        if (Under("Weapon/Prop/AoxiangWing/")) return Wings;
        if (Under("Prop/MotorProp/") || Under("Weapon/Prop/Vehicle/")) return BikeParts;
        if (Under("MobilityKit/Mech/MechProp/")) return MechParts;
        if (Under("MobilityKit/Mech/")) return Mechs;
        if (Under("Vehicle/")) return Other;
        return null;
    }

    /// <summary>Blueprints of a vehicle that are parts of it, not one (components, abilities, sequencer).</summary>
    public static bool IsHelper(string folder) =>
        folder != null && (folder.EndsWith("/Component", StringComparison.OrdinalIgnoreCase) || folder.EndsWith("/Abilities", StringComparison.OrdinalIgnoreCase)
                           || folder.EndsWith("/Seq", StringComparison.OrdinalIgnoreCase));

    /// <summary>A plain name for a vehicle entry the game's tables do not name (by the leaf of its blueprint or folder), or null.</summary>
    public static string PlainName(string leaf) => leaf switch
    {
        "Motor_BaseVehicle_MINI_BugFinder" => "Mini-game bike",
        "Motor_BaseVehicle_Photo" => "Photo mode bike",
        "EParagliderMd10011" => "Default glider",
        "EParagliderMd10011_1" => "Default glider 2",
        "ESoarWingMd10011" => "Default wings",
        "EMotorcycleTrailMd10011" => "Light trail",
        "EMotorcycleTrailMd10012" => "Light trail 2",
        "EMotorcycleFunnelsMd10011" => "Exhausts",
        "EMotorDikuaiwingMd10011" => "Bike wings",
        "EMotorYangyangwingMd10011" => "Bike wings · Yangyang",
        "R1MechAircraftA101_L" => "Thruster · Left", "R1MechAircraftA101_R" => "Thruster · Right",
        "R1MechHand01_L" => "Forearm launcher · Left", "R1MechHand01_R" => "Forearm launcher · Right",
        "R1MechShoulder01_L" => "Shoulder launcher · Left", "R1MechShoulder01_R" => "Shoulder launcher · Right",
        "R1MechSwordA101" => "Mech sword A101", "R1MechSwordS101" => "Mech sword S101",
        "Glidingmotor" => "Glide wings",
        "Gongduola" => "Gondola", "Gongduola2" => "Gondola 2", "Gongduola_Fishingboat" => "Fishing boat",
        _ => null,
    };

    /// <summary>What a bike without an owner is for (the tile's second line), by its blueprint name, or null.</summary>
    public static string BikeNote(string blueprintName) => blueprintName switch
    {
        "BP_Motor_BaseVehicle" => "default", "BP_Motor_BaseVehicle_MINI_BugFinder" => "mini-game", "BP_Motor_BaseVehicle_Photo" => "photo mode", _ => null,
    };

    /// <summary>Parts whose mesh is a flat glowing strip (a white bar as a picture): shown with a drawing instead.</summary>
    public static bool FlatPart(string leaf) => leaf.StartsWith("EMotorcycleTrail", StringComparison.OrdinalIgnoreCase);

    /// <summary>One bike of the game's bike table.</summary>
    public record Bike(long Id, string Name, string Blueprint, string Icon, int Sort, string Owner, IReadOnlyList<string> Skins);

    // whose bike each frame is (the table has no owner column; the same list as the add-on's)
    static readonly Dictionary<long, string> Owners = new() { [89400002] = "Aemeath", [89400003] = "Hiyuki", [89400004] = "Yangyang", [89400005] = "Mengzhou" };

    /// <summary>The mechs of the game's mech table by blueprint package: name, picture and the names of their paint presets.</summary>
    static void ReadMechs(IFileProvider prov, string language, Dictionary<string, Bike> result)
    {
        try
        {
            if (!prov.TryGetGameFile("Client/Content/Aki/ConfigDB/db_Mecha.db", out _)) return;   // before 4.0
            var models = Weapons.Table(prov, "db_Mecha.db", "mechamodel", "Id");
            var presets = Weapons.Table(prov, "db_Mecha.db", "mechapreset", "Id");
            // MechaModel: 1 Name, 3 the avatar picture, 8 ModelId
            static List<string> Keys(Weapons.Fb r) => Enumerable.Range(1, 3).Select(i => { try { return r.Str(i); } catch (Exception) { return null; } }).Where(k => k != null && k.StartsWith("MechaColor_", StringComparison.Ordinal)).ToList();
            var keys = models.Select(m => m.row.Str(1)).Concat(presets.SelectMany(p => Keys(p.row))).Where(k => !string.IsNullOrEmpty(k)).Distinct().ToList();
            var text = Roles.Names(prov, language, keys);
            var pre = Roles.Preload(prov, models.Select(m => m.row.Int(8)).ToHashSet());
            foreach (var (id, r) in models)
            {
                string bp = Roles.BlueprintOf(pre.GetValueOrDefault(r.Int(8)));
                if (bp == null || text.GetValueOrDefault(r.Str(1) ?? "") is not { Length: > 0 } name) continue;
                string icon = r.Str(3);
                result[bp] = new Bike(id, name, bp, string.IsNullOrEmpty(icon) ? null : Rules.Normalize(icon, out _), 0, null,
                                      presets.SelectMany(p => Keys(p.row)).Select(k => text.GetValueOrDefault(k)).Where(n => n != null).Distinct().ToList());
            }
        }
        catch (Exception) { }
    }

    /// <summary>The bikes by blueprint package: the frame title, or the preset skin's name where two frames share a title (as
    /// the game's garage tells them apart); the frame icon; the preset skins on each frame. Empty when the table is missing.</summary>
    public static Dictionary<string, Bike> Read(IFileProvider prov, string language = "en")
    {
        var result = new Dictionary<string, Bike>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var frames = Weapons.Table(prov, "db_MotorDIY.db", "motorframe", "Id");
            var skins = Weapons.Table(prov, "db_MotorDIY.db", "motorskin", "Id");
            if (frames.Count == 0) return result;
            // MotorFrame: 5 SortIndex, 6 ModelId, 10 ModelIconPath, 12 Icon, 16 Title; MotorSkin: 5 BindFrame, 10 Name, 15 SkinIcon, 16 MainIcon
            var keys = frames.Select(f => f.row.Str(16)).Concat(skins.Select(s => s.row.Str(10))).Where(k => !string.IsNullOrEmpty(k)).Distinct().ToList();
            var text = Roles.Texts(prov, language, keys);
            if (language != "en") foreach (var (k, v) in Roles.Texts(prov, "en", keys.Where(k => !text.ContainsKey(k)).ToList())) text[k] = v;
            string T(string k) => k != null && text.TryGetValue(k, out var t) && !string.IsNullOrWhiteSpace(t) ? t : null;
            var pre = Roles.Preload(prov, frames.Select(f => f.row.Int(6)).ToHashSet());
            var titled = frames.Where(f => T(f.row.Str(16)) != null).ToList();
            foreach (var (id, r) in titled)
            {
                string bp = Roles.BlueprintOf(pre.GetValueOrDefault(r.Int(6)));
                if (bp == null) continue;
                string title = T(r.Str(16));
                var ownRows = skins.Where(s => s.row.Int(5) == id && T(s.row.Str(10)) != null).Select(s => s.row).ToList();
                var own = ownRows.Select(s => T(s.Str(10))).ToList();
                static string P(string s) => string.IsNullOrEmpty(s) ? null : Rules.Normalize(s, out _);
                string icon = P(r.Str(10)) ?? P(r.Str(12));
                // two frames with one title: the game's garage shows the skin's name and the skin's own picture (as the
                // add-on's vehicle_table.skin_for and the model library do)
                if (titled.Count(f => T(f.row.Str(16)) == title) > 1 && ownRows.Count > 0)
                { title = own[0]; icon = P(ownRows[0].Str(15)) ?? P(ownRows[0].Str(16)) ?? icon; }
                result[bp] = new Bike(id, title, bp, icon, r.Int(5), Owners.GetValueOrDefault(id), own);
            }
        }
        catch (Exception) { }
        ReadMechs(prov, language, result);
        return result;
    }
}
