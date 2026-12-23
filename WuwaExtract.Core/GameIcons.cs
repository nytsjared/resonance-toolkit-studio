using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion.Textures;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>
/// The game's own icons that the Studio window shows, read from the user's install when needed (nothing is copied).
/// Each slot lists where the picture lives (newest guess first) and how it is shown; the window draws its own
/// fallback glyph whenever a slot cannot be read, so a game update that moves a file only costs the picture.
/// </summary>
public static class GameIcons
{
    public enum Look { Tint, Own }

    /// <param name="Package">package path under /Game/Aki/UI/ (a texture, or a sprite of a sprite sheet)</param>
    public sealed record Source(string Package);

    public sealed record Slot(string Id, Look Look, int Expected, params Source[] Sources);

    const string C = "UIResources/Common/";
    static Source S(string p) => new("/Game/Aki/UI/" + p);

    /// <summary>Every icon the window uses. The window binds to the ids, never to the paths.</summary>
    public static readonly IReadOnlyDictionary<string, Slot> Slots = new[]
    {
        // characters mode: groups
        new Slot("group.characters", Look.Tint, 108, S(C + "Atlas/TabIcon/SP_IconRole")),
        new Slot("element.1", Look.Own, 128, S(C + "Image/IconElement128/T_IconElementIce")),
        new Slot("element.2", Look.Own, 128, S(C + "Image/IconElement128/T_IconElementFire")),
        new Slot("element.3", Look.Own, 128, S(C + "Image/IconElement128/T_IconElementThunder")),
        new Slot("element.4", Look.Own, 128, S(C + "Image/IconElement128/T_IconElementWind")),
        new Slot("element.5", Look.Own, 128, S(C + "Image/IconElement128/T_IconElementLight")),
        new Slot("element.6", Look.Own, 128, S(C + "Image/IconElement128/T_IconElementDark")),
        new Slot("ui.star", Look.Tint, 52, S(C + "Atlas/_SpriteTextures/SP_ComStar")),
        new Slot("ui.queue", Look.Tint, 64, S(C + "Atlas/_SpriteTextures/SP_IconSave"), S(C + "Atlas/SP_IconSave")),
        new Slot("group.npcs", Look.Tint, 108, S(C + "Atlas/TabIcon/SP_IconPartner")),
        new Slot("group.monsters", Look.Tint, 108, S(C + "Image/Com/Icon/T_ComIconMst")),
        new Slot("group.weapons", Look.Tint, 108, S(C + "Atlas/TabIcon/SP_IconArchiveWeapon")),
        new Slot("group.misc", Look.Tint, 60, S(C + "Image/UiIconTips/T_IconTips_Daoju_UI")),
        new Slot("group.all", Look.Tint, 108, S(C + "Atlas/TabIcon/SP_IconGuideAll")),
        // weapon types (type from the weapon id: 2101 broadblade ... 2105 rectifier)
        new Slot("weapon.broadblade", Look.Tint, 128, S(C + "Image/Com/Icon/T_ComIconBroadblade")),
        new Slot("weapon.sword", Look.Tint, 128, S(C + "Image/Com/Icon/T_ComIconSword")),
        new Slot("weapon.pistols", Look.Tint, 128, S(C + "Image/Com/Icon/T_ComIconPistols")),
        new Slot("weapon.gauntlets", Look.Tint, 128, S(C + "Image/Com/Icon/T_ComIconGauntlets")),
        new Slot("weapon.rectifier", Look.Tint, 128, S(C + "Image/Com/Icon/T_ComIconRectifier")),
        // world assets mode: the game menu's co-op globe; categories without a game icon use the window's own drawing
        new Slot("world.globe", Look.Tint, 128, S("UIResources/UiFunc/Atlas/SP_FightIconOnline")),
        new Slot("scene.plants", Look.Tint, 96, S(C + "Atlas/WorldMapIcon/SP_IconMap_Mark_05_UI")),
        new Slot("scene.rocks", Look.Tint, 96, S(C + "Atlas/WorldMapIcon/SP_IconMap_Mark_03_UI")),
        new Slot("scene.props", Look.Tint, 96, S("UIResources/UiArchive/Atlas/SP_ArchiveCailiao")),
        // map export mode
        new Slot("map.compass", Look.Tint, 128, S("UIResources/UiFunc/Atlas/SP_FuncIconMap"), S(C + "Atlas/TabIcon/SP_IconMapOverview")),
        new Slot("map.compass.small", Look.Tint, 108, S(C + "Atlas/TabIcon/SP_IconGuideCompass")),
        new Slot("map.pin", Look.Tint, 96, S(C + "Atlas/WorldMapIcon/SP_IconMap_Target_1_UI")),
        // region marks for regions the country tables give no emblem (the game's region tab icons, then its archive area icons)
        new Slot("region.lahairoi", Look.Tint, 64, S(C + "Atlas/TabIcon/SP_IconLahailuo"), S("UIResources/UiArchive/Atlas/SP_ArchiveAreaLahailuo")),
        new Slot("region.blackshores", Look.Tint, 64, S(C + "Atlas/TabIcon/SP_IconHeihaian2"), S("UIResources/UiArchive/Atlas/SP_ArchiveAreaHeihaian")),
        new Slot("region.rinascita", Look.Tint, 64, S(C + "Atlas/TabIcon/SP_IconLinaxita"), S("UIResources/UiArchive/Atlas/SP_ArchiveAreaLinaxita")),
        new Slot("region.huanglong", Look.Tint, 64, S(C + "Atlas/TabIcon/SP_IconHuanglong"), S("UIResources/UiArchive/Atlas/SP_ArchiveAreaDragon")),
        new Slot("map.waypoint", Look.Own, 128, S(C + "Image/IconWorldMap/T_IconMap_CS_01_UI")),
        // shared controls and the header
        new Slot("ui.filter", Look.Tint, 108, S(C + "Atlas/TabIcon/SP_IconMap2")),
        new Slot("ui.favourite", Look.Tint, 96, S(C + "Atlas/WorldMapIcon/SP_IconMap_Mark_02_UI")),
        new Slot("ui.settings", Look.Tint, 108, S("UIResources/UiFunc/Atlas/SP_FuncIconSetup")),
        new Slot("ui.clean", Look.Tint, 96, S(C + "Atlas/PopupIcon/SP_IconClean")),
        new Slot("ui.delete", Look.Tint, 96, S(C + "Atlas/PopupIcon/SP_IconDel")),
        // scenery for the stage backdrop when nothing is selected (no characters in these)
        new Slot("backdrop.1", Look.Own, 688, S(C + "Image/MapExplore/T_MapExplore01")),
        new Slot("backdrop.2", Look.Own, 688, S(C + "Image/MapExplore/T_MapExplore11")),
        new Slot("backdrop.3", Look.Own, 1536, S(C + "Image/Archive/T_ArchiveGeography_02_UI")),
        // the Studio's start page: night cliffs, moon on the right (no characters)
        new Slot("backdrop.start", Look.Own, 2560, S(C + "Image/BgCg/Loading/T_Bgloading03803")),
    }.ToDictionary(s => s.Id);

    /// <summary>The weapon-type slot of a weapon id (2101xxxx ... 2105xxxx), or null.</summary>
    public static string WeaponTypeSlot(string weaponId) =>
        weaponId is { Length: >= 4 } && weaponId.StartsWith("210") ? weaponId[3] switch
        {
            '1' => "weapon.broadblade", '2' => "weapon.sword", '3' => "weapon.pistols", '4' => "weapon.gauntlets", '5' => "weapon.rectifier", _ => null,
        } : null;

    public sealed record Picture(int Width, int Height, byte[] Rgba, string From);

    /// <summary>Reads a slot: the first source that resolves, scaled so its longer side is at most <paramref name="maxSide"/>.
    /// Null when no source can be read (the caller draws its own glyph). Thread-safe; call off the UI thread.</summary>
    public static Picture Read(IFileProvider prov, string slotId, int maxSide, Action<string> log = null)
    {
        if (!Slots.TryGetValue(slotId, out var slot)) return null;
        foreach (var src in slot.Sources)
        {
            try
            {
                var p = ReadSource(prov, src.Package);
                if (p == null) continue;
                return Fit(p, maxSide);
            }
            catch (Exception e) { log?.Invoke($"icon {slotId}: {src.Package}: {e.Message.Split('\n')[0]}"); }
        }
        return null;
    }

    /// <summary>One plain texture package (e.g. "/Game/Aki/UI/.../T_X"), fitted so its longer side is at most maxSide; null if it is not a readable picture.</summary>
    public static Picture ReadTexture(IFileProvider prov, string package, int maxSide)
    {
        var p = Texture(prov, package);
        return p == null ? null : Fit(p, maxSide);
    }

    /// <summary>One picture by its package ("Client/Content/Aki/UI/..." or "/Game/Aki/UI/..."), at its own size: a texture, or a sprite
    /// cut out of its sheet; null if it is not a readable picture.</summary>
    public static Picture ReadPackage(IFileProvider prov, string package)
    {
        const string content = "Client/Content/";
        return ReadSource(prov, package.StartsWith(content, StringComparison.OrdinalIgnoreCase) ? "/Game/" + package[content.Length..] : package);
    }

    // ------------------------------------------------------------------ reading

    static readonly object Gate = new();
    static readonly Dictionary<string, Layout> Layouts = new(StringComparer.OrdinalIgnoreCase);   // parsed once per sheet set
    static (string key, Picture pic) _lastSheet;                                                  // the sheet last cut from

    sealed record Layout(string[] Sheets, Dictionary<string, (int sheet, float x0, float y0, float x1, float y1)> Sprites);

    static Picture ReadSource(IFileProvider prov, string package)
    {
        string name = package[(package.LastIndexOf('/') + 1)..];
        if (!prov.TryGetGameFile("Client/Content/" + package["/Game/".Length..] + ".uasset", out _)) return null;
        if (!name.StartsWith("SP_", StringComparison.OrdinalIgnoreCase) || package.Contains("/_SpriteTextures/"))   // standalone copies are plain textures
            return Texture(prov, package);

        // a sprite: its importer holds the sheet list and every sprite's rectangle
        var sp = prov.LoadPackageObject<UObject>(package + "." + name);
        var jo = JObject.FromObject(sp);
        string importer = (string)jo.SelectToken("Properties.Importer.ObjectPath");
        if (importer == null) return null;
        importer = importer[..importer.LastIndexOf('.')];   // "...TPI_x.0" -> package
        Layout lay;
        lock (Gate) Layouts.TryGetValue(importer, out lay);
        if (lay == null)
        {
            lay = ParseLayout(prov, "/" + importer.Replace("Client/Content/", "Game/"));
            lock (Gate) Layouts[importer] = lay;
        }
        if (lay == null || !lay.Sprites.TryGetValue(name, out var r) || r.sheet >= lay.Sheets.Length) return null;
        Picture sheet;
        string sheetPkg = lay.Sheets[r.sheet];
        lock (Gate) sheet = _lastSheet.key == sheetPkg ? _lastSheet.pic : null;
        if (sheet == null)
        {
            sheet = Texture(prov, sheetPkg);
            if (sheet == null) return null;
            lock (Gate) _lastSheet = (sheetPkg, sheet);
        }
        int x0 = (int)MathF.Round(r.x0 * sheet.Width), x1 = (int)MathF.Round(r.x1 * sheet.Width);
        int y0 = (int)MathF.Round(r.y0 * sheet.Height), y1 = (int)MathF.Round(r.y1 * sheet.Height);
        x0 = Math.Clamp(x0, 0, sheet.Width); x1 = Math.Clamp(x1, 0, sheet.Width); y0 = Math.Clamp(y0, 0, sheet.Height); y1 = Math.Clamp(y1, 0, sheet.Height);
        int w = x1 - x0, h = y1 - y0;
        if (w < 4 || h < 4) return null;
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++) Buffer.BlockCopy(sheet.Rgba, ((y0 + y) * sheet.Width + x0) * 4, px, y * w * 4, w * 4);
        return new Picture(w, h, px, package);
    }

    static Layout ParseLayout(IFileProvider prov, string package)
    {
        string name = package[(package.LastIndexOf('/') + 1)..];
        var p = JObject.FromObject(prov.LoadPackageObject<UObject>(package + "." + name))["Properties"];
        if (p == null) return null;
        var sheetTokens = (p["SoftAtlasTextures"] as JArray)?.Select(t => (string)t["AssetPathName"]).ToList()
                          ?? (p["AtlasTextures"] as JArray)?.Select(t => (string)t["ObjectPath"]).ToList();   // older sheets: a plain reference
        if (sheetTokens == null || sheetTokens.Count == 0) return null;
        string[] sheets = sheetTokens.Select(s =>
        {
            s = s.Contains('.') ? s[..s.LastIndexOf('.')] : s;
            return s.StartsWith("Client/Content/") ? "/" + s.Replace("Client/Content/", "Game/") : s;
        }).ToArray();
        var map = (p["SpriteAtlasTextureMap"] as JArray)?.ToDictionary(t => (int)t["Key"], t => (int)t["Value"]) ?? new();
        var info = (p["SpriteInfoMap"] as JArray)?.ToDictionary(t => (int)t["Key"], t => t["Value"]) ?? new();
        var sprites = new Dictionary<string, (int, float, float, float, float)>(StringComparer.OrdinalIgnoreCase);
        var list = p["Sprites"] as JArray;
        if (list == null) return null;
        for (int i = 0; i < list.Count; i++)
        {
            string s = list[i].Type == JTokenType.String ? (string)list[i] : (string)list[i]["AssetPathName"] ?? (string)list[i]["ObjectPath"];
            if (s == null || !info.TryGetValue(i, out var v)) continue;
            string sn = s[(s.LastIndexOf('.') + 1)..];
            float ax = (float)v["uv0X"], ay = (float)v["uv0Y"], bx = (float)v["uv3X"], by = (float)v["uv3Y"];
            sprites[sn] = (map.TryGetValue(i, out int k) ? k : 0, MathF.Min(ax, bx), MathF.Min(ay, by), MathF.Max(ax, bx), MathF.Max(ay, by));
        }
        return new Layout(sheets, sprites);
    }

    static Picture Texture(IFileProvider prov, string package)
    {
        string name = package[(package.LastIndexOf('/') + 1)..];
        var t = prov.LoadPackageObject<UTexture2D>(package + "." + name);
        var img = t?.Decode(4096);
        if (img == null || img.Width <= 0 || img.Height <= 0) return null;
        int n = img.Width * img.Height, bpp = img.Data.Length / n;
        var px = new byte[n * 4];
        switch (img.PixelFormat)
        {
            case CUE4Parse.UE4.Assets.Exports.Texture.EPixelFormat.PF_B8G8R8A8 when bpp >= 4:
                for (int i = 0; i < n; i++) { px[i * 4] = img.Data[i * 4 + 2]; px[i * 4 + 1] = img.Data[i * 4 + 1]; px[i * 4 + 2] = img.Data[i * 4]; px[i * 4 + 3] = img.Data[i * 4 + 3]; }
                break;
            case CUE4Parse.UE4.Assets.Exports.Texture.EPixelFormat.PF_R8G8B8A8 when bpp >= 4:
                Buffer.BlockCopy(img.Data, 0, px, 0, n * 4);
                break;
            default:
                if (bpp != 1) return null;
                for (int i = 0; i < n; i++) { byte g = img.Data[i]; px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = 255; px[i * 4 + 3] = g; }
                break;
        }
        return new Picture(img.Width, img.Height, px, package);
    }

    /// <summary>Box-filter downscale (premultiplied) so the longer side is at most maxSide.</summary>
    static Picture Fit(Picture p, int maxSide)
    {
        int side = Math.Max(p.Width, p.Height);
        if (maxSide <= 0 || side <= maxSide) return p;
        double s = maxSide / (double)side;
        int w = Math.Max(1, (int)Math.Round(p.Width * s)), h = Math.Max(1, (int)Math.Round(p.Height * s));
        var dst = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int sy0 = y * p.Height / h, sy1 = Math.Max(sy0 + 1, (y + 1) * p.Height / h);
            for (int x = 0; x < w; x++)
            {
                int sx0 = x * p.Width / w, sx1 = Math.Max(sx0 + 1, (x + 1) * p.Width / w);
                double r = 0, g = 0, b = 0, a = 0; int c = 0;
                for (int yy = sy0; yy < sy1; yy++)
                for (int xx = sx0; xx < sx1; xx++)
                {
                    int i = (yy * p.Width + xx) * 4; double al = p.Rgba[i + 3] / 255.0;
                    r += p.Rgba[i] * al; g += p.Rgba[i + 1] * al; b += p.Rgba[i + 2] * al; a += al; c++;
                }
                int o = (y * w + x) * 4;
                if (a > 0) { dst[o] = (byte)(r / a); dst[o + 1] = (byte)(g / a); dst[o + 2] = (byte)(b / a); }
                dst[o + 3] = (byte)Math.Round(a / c * 255);
            }
        }
        return new Picture(w, h, dst, p.From);
    }

    // ------------------------------------------------------------------ the update check

    /// <summary>For the self-test: every slot read once; a missing first source is reported with where a file of the same
    /// name now lives, if anywhere under Aki/UI.</summary>
    public static (int ok, List<string> problems) Check(IFileProvider prov)
    {
        var problems = new List<string>();
        int ok = 0;
        List<string> uiNames = null;
        foreach (var slot in Slots.Values)
        {
            var first = slot.Sources[0].Package;
            Picture p = null; string err = null;
            try { p = ReadSource(prov, first); } catch (Exception e) { err = e.Message.Split('\n')[0]; }
            if (p != null) { ok++; continue; }
            string leaf = first[(first.LastIndexOf('/') + 1)..];
            uiNames ??= prov.Files.Keys.Where(k => k.StartsWith("Client/Content/Aki/UI/", StringComparison.OrdinalIgnoreCase) && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)).ToList();
            string moved = uiNames.FirstOrDefault(k => k.EndsWith("/" + leaf + ".uasset", StringComparison.OrdinalIgnoreCase));
            bool backup = slot.Sources.Skip(1).Any(s => { try { return ReadSource(prov, s.Package) != null; } catch { return false; } });
            problems.Add($"icon {slot.Id}: {first} {(err != null ? "failed (" + err + ")" : "not found")}"
                         + (moved != null ? $", a file of that name is now at {moved[..^7]}" : "")
                         + (backup ? ", the second source still works" : ", the window draws its own glyph"));
        }
        return (ok, problems);
    }
}
