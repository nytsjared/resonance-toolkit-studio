using System.Globalization;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>What a map panel asks the command-line exporter for, and the command line that does it. The panel shows metres;
/// the command line takes cm.</summary>
public sealed class MapExportRequest
{
    public string Level;                  // the world (open-world chunk) or the location level
    public bool Location;                 // a location: the whole level (with Levels: only those sublevels)
    public double[] Box;                  // cm: minX, minY, maxX, maxY
    public double[] Center; public double Radius;   // cm, instead of Box
    public double FarRingM = 1000, LandscapeRingM, RegionTerrainM;
    public string Foliage = "all";        // all | thin:<N> | near:<radius cm> | none
    public bool AllLods = true;
    public int MaxTexture = 2048;
    public bool StartState, NoAnimated, NoPlaceholders, Entities, Marks, NoAssets;
    public string[] DataLayers;
    public string[] Levels;               // a location's sublevels to read (null = all)
    public string Name, Out;
    public string PlaceName;              // the section's place name as the panel shows it (written to the manifest header)
    public string MapData;                // the map data folder (world indexes; its lists and pictures are copied to Out when they are newer); without it the exporter reads the world from the paks

    static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>The arguments after the config (no --config, --oodle or --progress).</summary>
    public List<string> Args()
    {
        var a = new List<string> { "--map", Level };
        if (Location)
        {
            if (Levels is { Length: > 0 }) { a.Add("--map-levels"); a.Add(string.Join(",", Levels)); }
            if (!string.IsNullOrEmpty(Name)) { a.Add("--name"); a.Add(Name); }
        }
        else
        {
            if (Box != null) { a.Add("--box"); a.Add(string.Join(",", Box.Select(N))); }
            else if (Center != null) { a.Add("--center"); a.Add(N(Center[0]) + "," + N(Center[1])); a.Add("--radius"); a.Add(N(Radius)); }
            if (FarRingM > 0) { a.Add("--far-ring"); a.Add(N(FarRingM * 100)); }
            if (LandscapeRingM > 0) { a.Add("--landscape-ring"); a.Add(N(LandscapeRingM * 100)); }
            if (RegionTerrainM > 0) { a.Add("--region-terrain"); a.Add(N(RegionTerrainM)); }
            if (!string.IsNullOrEmpty(Foliage) && Foliage != "all") { a.Add("--foliage"); a.Add(Foliage); }
            if (AllLods) { a.Add("--lods"); a.Add("all"); }
            if (MaxTexture > 0) { a.Add("--max-texture"); a.Add(MaxTexture.ToString(CultureInfo.InvariantCulture)); }
            if (StartState) a.Add("--start-state");
            if (NoAnimated) a.Add("--no-animated");
            if (NoPlaceholders) a.Add("--no-placeholders");
            if (Entities) a.Add("--entities");
            if (Marks) a.Add("--marks");
            if (DataLayers is { Length: > 0 }) { a.Add("--data-layers"); a.Add(string.Join(",", DataLayers)); }
            if (!string.IsNullOrEmpty(Name)) { a.Add("--name"); a.Add(Name); }
            if (!string.IsNullOrEmpty(PlaceName)) { a.Add("--place-name"); a.Add(PlaceName); }
        }
        if (!string.IsNullOrEmpty(MapData)) { a.Add("--map-data"); a.Add(MapData); }
        if (NoAssets) a.Add("--no-assets");
        if (!string.IsNullOrEmpty(Out)) { a.Add("--out"); a.Add(Out); }
        return a;
    }

    public static string Quote(string s) => s.Length > 0 && s.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? s : "\"" + s.Replace("\"", "\\\"") + "\"";

    /// <summary>The command a user can run by hand (the config file is theirs).</summary>
    public string CommandLine(string exe = "wuwa_extract") =>
        string.Join(" ", new[] { Quote(exe), "--config", "<config.json>" }.Concat(Args().Select(Quote)));
}

/// <summary>Reads what a panel shows from an export root: the location catalog, the indexes, the tiles, previous exports.
/// Nothing here reads the game files.</summary>
public static class MapPanelData
{
    public static JObject Load(string path)
    {
        try { return File.Exists(path) ? JObject.Parse(File.ReadAllText(path, Encoding.UTF8)) : null; }
        catch (JsonException) { return null; }
    }

    public static string LocationsPath(string root) => Path.Combine(root, MapLocations.OutPath.Replace('/', Path.DirectorySeparatorChar));
    public static string TilesPath(string root, int mapId) =>
        Path.Combine(root, MapTiles.Folder.Replace('/', Path.DirectorySeparatorChar), $"WW_MapTiles_{mapId}.json");

    /// <summary>The header of a manifest (everything before its first large block), read without loading the whole file.</summary>
    public static JObject ManifestHeader(string path)
    {
        var o = new JObject();
        try
        {
            using var sr = new StreamReader(path, Encoding.UTF8);
            using var jr = new JsonTextReader(sr);
            if (!jr.Read() || jr.TokenType != JsonToken.StartObject) return null;
            while (jr.Read() && jr.TokenType == JsonToken.PropertyName)
            {
                string name = (string)jr.Value;
                if (name is "levels" or "meshes" or "materials" or "actors" or "components" or "instances" or "data_layers" or "states" or "level_instances")
                {
                    if (name is "level_instances") { jr.Read(); o[name] = JToken.ReadFrom(jr); continue; }
                    if (name is "data_layers" or "states") { jr.Read(); jr.Skip(); continue; }
                    break;
                }
                jr.Read();
                o[name] = JToken.ReadFrom(jr);
            }
        }
        catch (Exception) { return null; }
        o["file"] = path;
        return o;
    }

    /// <summary>Previous exports under an export root: every WW_Map_*.json header (box, options, game version).</summary>
    public static List<JObject> History(string root)
    {
        var list = new List<JObject>();
        string maps = Path.Combine(root, "Client", "Content", "Aki", "Map");
        if (!Directory.Exists(maps)) return list;
        foreach (var f in Directory.EnumerateFiles(maps, "WW_Map_*.json", SearchOption.AllDirectories))
            if (ManifestHeader(f) is { } h && (string)h["format"] == MapManifest.Format) list.Add(h);   // not the _Effects / _Grid files beside them
        return list;
    }
}
