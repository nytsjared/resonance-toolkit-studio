// ==== WuWa: Map export (our own window, not upstream FModel; see WUWA_INTEGRATION.md) ====
// Chooses an open-world map (cells on the game's map tiles) or a location, and runs the command-line exporter
// (wuwa_extract.exe beside FModel) as a child process: its memory guard and a clean cancel stay with the export.
// The window reads only the exported map data (location list, world indexes, tiles, cell counts); nothing from the game files,
// except when it opens a result in the 3D viewer.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

using CUE4Parse.UE4.Objects.Engine;
using FModel.Services;
using FModel.Settings;
using FModel.ViewModels;
using Newtonsoft.Json.Linq;
using WuwaExtract;
using Path = System.IO.Path;

namespace FModel.Views;

public partial class WuwaMapExport
{
    // ------------------------------------------------------------------ state

    sealed class Cell
    {
        public string World, Name, Grid; public double X0, Y0, X1, Y1; public string[] Layers;
        public double Area => (X1 - X0) * (Y1 - Y0);
    }

    enum Mode { Cells, Box, Circle }

    string root;
    string lastMap;
    /// <summary>A level to open on instead of the last session's (right-click "Save map (WuWa)"): full path or leaf name.</summary>
    public string StartLevel { get; set; }

    /// <summary>Shows a level from FModel's "Save map": picks it in the list when the map data is already read, or once it is.</summary>
    public void OpenLevel(string level)
    {
        StartLevel = level;
        if (!loadedOnce) return;
        var item = TreeItems(MapTree.Items).FirstOrDefault(i => i.Tag is ValueTuple<JObject, JObject> tg && tg.Item2 == null
            && (string.Equals((string)tg.Item1["level"], level, StringComparison.OrdinalIgnoreCase) || string.Equals(Leaf((string)tg.Item1["level"]), Leaf(level), StringComparison.OrdinalIgnoreCase)));
        if (item != null) item.IsSelected = true;
        else Log($"{Leaf(level)} is not one of the maps here; pick it from the list, or use Export chain on the level for its packages only.");
    }
    JObject locations;
    JObject currentMap, currentRegion, currentLocation, tiles;
    string currentWorld;                         // the --map world of the current map
    string indexVersion;                         // the game version the map data was written for
    readonly List<Cell> cells = new();
    readonly HashSet<Cell> selected = new();
    readonly List<(string world, string[] layers, JObject index)> worlds = new();
    double[] freeBox; double[] circleCentre; double circleRadius;   // cm
    Mode mode = Mode.Box;
    readonly List<System.Windows.Shapes.Path> terrainPaths = new();   // the terrain tile outlines: shown in Terrain tiles mode only
    readonly List<Shape> boxDecor = new();                            // the box or circle: dark edge, white line, edge band, handles
    readonly List<Rectangle> handles = new();
    enum Drag { None, New, Move, Resize, Radius }
    Drag drag; int dragHandle; double[] dragFrom;                     // the box or circle (cx, cy, r) when the drag started
    Point lastClick = new(double.NaN, double.NaN); int clickCycle;    // Terrain tiles: the same spot again steps to the tile underneath
    bool settingSize;

    readonly ScaleTransform scale = new(1, 1);
    readonly TranslateTransform shift = new(0, 0);
    Point? dragStart; Point? panStart; Point panOrigin; Rectangle rubber;
    readonly List<UIElement> floorLayer = new();
    readonly List<TextBlock> labels = new();

    Process child;
    string lastManifest;
    string[] lastViewerLevels;
    bool loading;

    static readonly Brush CellStroke = new SolidColorBrush(Color.FromArgb(153, 200, 200, 210));
    static readonly Brush LegacyStroke = new SolidColorBrush(Color.FromArgb(150, 255, 170, 60));
    static readonly Brush SelectedStroke = new SolidColorBrush(Color.FromArgb(255, 255, 244, 214));   // the chosen place: an ivory that reads over the map's water
    static readonly Brush SelectedFill = new SolidColorBrush(Color.FromArgb(51, 255, 244, 214));      // the same ivory at 20 %
    static readonly Brush HistoryStroke = new SolidColorBrush(Color.FromArgb(235, 126, 224, 150));    // light green, apart from every other outline of the map; long dash
    static readonly Brush BoxEdgeDark = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0));
    static readonly Brush BandStroke = new SolidColorBrush(Color.FromArgb(179, 255, 255, 255));
    static readonly Color Ocean = Color.FromRgb(6, 38, 53);                                             // the sea of the game's map pictures
    static readonly Brush MissingFill = Hatch();

    static Brush Hatch()
    {
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(40, 40, 52)), null, new RectangleGeometry(new Rect(0, 0, 10, 10))));
        g.Children.Add(new GeometryDrawing(null, new Pen(new SolidColorBrush(Color.FromRgb(58, 58, 74)), 1.0), new LineGeometry(new Point(0, 10), new Point(10, 0))));
        var b = new DrawingBrush(g) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 0.08, 0.08), ViewportUnits = BrushMappingMode.RelativeToBoundingBox };
        b.Freeze();
        return b;
    }
    static readonly Brush MissingStroke = new SolidColorBrush(Color.FromArgb(128, 120, 120, 140));
    const string AreaGrid = "Area";
    static readonly Brush AreaStroke = new SolidColorBrush(Color.FromArgb(170, 170, 150, 220));
    static bool IsTerrain(string g) => g is "Grid_Landscape" or "Grid_LegacyLandscape";
    static readonly Brush BlockStroke = new SolidColorBrush(Color.FromArgb(70, 140, 200, 255));
    readonly List<System.Windows.Shapes.Path> outlinePaths = new();
    System.Windows.Shapes.Path selectionPath;

    /// <summary>Rectangles (cm) as one shape on the map.</summary>
    System.Windows.Shapes.Path AddOutlines(IEnumerable<(double x0, double y0, double x1, double y1)> rects, Brush stroke, Brush fill = null, bool track = true)
    {
        var g = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var r in rects) g.Children.Add(new RectangleGeometry(new Rect(r.x0 / 100, r.y0 / 100, Math.Max(0.01, (r.x1 - r.x0) / 100), Math.Max(0.01, (r.y1 - r.y0) / 100))));
        g.Freeze();
        var path = new System.Windows.Shapes.Path { Data = g, Stroke = stroke, Fill = fill, StrokeThickness = 1 / Math.Max(1e-6, scale.ScaleX), IsHitTestVisible = false };
        WorldCanvas.Children.Add(path);
        if (track) outlinePaths.Add(path);
        return path;
    }

    static readonly Brush SubText = new SolidColorBrush(Color.FromArgb(153, 230, 234, 240));
    readonly List<Shape> missingShapes = new();

    public WuwaMapExport()
    {
        InitializeComponent();
        WorldCanvas.RenderTransform = new TransformGroup { Children = { scale, shift } };
        void Scenery(ImageSource img) { SceneryImage.Source = img; SceneryImage.Opacity = 1; }
        if (StudioIcons.Get("backdrop.2", 256, Scenery) is { } now) Scenery(now);
        DataRootBox.Text = UserSettings.Default.PropertiesDirectory;
        OutBox.Text = UserSettings.Default.PropertiesDirectory;
        try
        {   // the folders of the last session
            if (FModel.ViewModels.WuwaSettings.Get("map_export", SettingsPath) is { } st)
            {
                if ((string)st["data"] is { Length: > 0 } d) DataRootBox.Text = d;
                if ((string)st["out"] is { Length: > 0 } o) OutBox.Text = o;
                lastMap = (string)st["map"];
            }
        }
        catch (Exception) { }
        Loaded += (_, _) => { if (loadedOnce) return; loadedOnce = true; OnModeChanged(null, null); Reload(); UpdateAll(); };   // a mode is loaded again on every switch
    }

    // the old place, read once into WuwaSettings.json
    static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FModel", "WuwaMapExport.json");
    static string CliPath => Path.Combine(AppContext.BaseDirectory, "wuwa_extract", "wuwa_extract.exe");
    static string Leaf(string p) => p == null ? null : p.Substring(p.LastIndexOf('/') + 1);
    /// <summary>A world's level name without its prefixes ("WP_3_5_JGZD" gives "JGZD", "WP_MengZhou" gives "MengZhou").</summary>
    static string ShortWorld(string w) => Regex.Replace(Leaf(w) ?? "", @"^(WP_)?(\d+_)*", "");
    static string M(double cm) => (cm / 100).ToString("0", CultureInfo.InvariantCulture);
    static double ParseD(string s, double def) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;

    // ------------------------------------------------------------------ data

    void OnReload(object sender, RoutedEventArgs e) => Reload();

    /// <summary>A folder typed into the map data box is read when the box is left (the Reload button is gone).</summary>
    void OnDataRootLeft(object sender, RoutedEventArgs e) { if (!string.Equals(DataRootBox.Text.Trim(), root, StringComparison.OrdinalIgnoreCase)) Reload(); }

    /// <summary>A typed output folder: its previous exports are listed when the box is left.</summary>
    void OnOutLeft(object sender, RoutedEventArgs e) => RefreshHistory();

    /// <summary>Memory at a loading step, appended to wuwa_map_mem.txt in FModel's local folder (for finding what a map open costs).</summary>
    internal static void Mem(string step)
    {
        if (Environment.GetEnvironmentVariable("WUWA_MAP_MEM") == null) return;   // memory notes only when asked for
        try
        {
            string f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FModel", "wuwa_map_mem.txt");
            File.AppendAllText(f, $"{DateTime.Now:HH:mm:ss.fff} {step}: working set {Environment.WorkingSet / 1048576.0:0} MB, managed {GC.GetTotalMemory(false) / 1048576.0:0} MB{Environment.NewLine}");
        }
        catch (Exception) { }
    }

    void Reload()
    {
        root = DataRootBox.Text.Trim();
        locations = MapPanelData.Load(MapPanelData.LocationsPath(root));
        MapTree.Items.Clear(); LocationList.Items.Clear(); UiSceneList.Items.Clear(); KindFilter.Items.Clear();
        DataBar.Visibility = locations == null ? Visibility.Visible : Visibility.Collapsed;
        mapNames.Clear(); areaRects.Clear();
        if (locations == null)
        {
            Log("No map data in this folder yet: press \"Build map data\" (or choose the folder that holds it).");
            SelectionText.Text = "No map data in this folder yet: press \"Build map data\" above, or choose the folder that holds it.";
            return;
        }
        var all = ((JArray)locations["locations"]).OfType<JObject>().ToList();
        BuildMapTree(all);
        KindFilter.Items.Add("All kinds");
        foreach (var k in all.Where(l => (string)l["group"] == "location").SelectMany(Kinds).Distinct().OrderBy(x => x)) KindFilter.Items.Add(k);
        KindFilter.SelectedIndex = 0;
        FillLocations();
        foreach (var loc in all.Where(l => (string)l["group"] == "ui_scene"))
            UiSceneList.Items.Add(LocationItem(loc));
        RefreshHistory();
        Mem("map list built");
        PrebuildCache();
        // the map of the last session (or the first one) opens straight away
        bool Is(System.Windows.Controls.TreeViewItem i, string level) => level != null && i.Tag is ValueTuple<JObject, JObject> tg && tg.Item2 == null
            && (string.Equals((string)tg.Item1["level"], level, StringComparison.OrdinalIgnoreCase) || string.Equals(Leaf((string)tg.Item1["level"]), Leaf(level), StringComparison.OrdinalIgnoreCase));
        var asked = StartLevel == null ? null : TreeItems(MapTree.Items).FirstOrDefault(i => Is(i, StartLevel));
        if (StartLevel != null && asked == null) Log($"{Leaf(StartLevel)} is not one of the maps here; pick it from the list, or use Export chain on the level for its packages only.");
        var start = asked ?? TreeItems(MapTree.Items).FirstOrDefault(i => Is(i, lastMap))
                    ?? TreeItems(MapTree.Items).FirstOrDefault(i => i.Tag is ValueTuple<JObject, JObject>);
        if (start != null) Dispatcher.BeginInvoke(() => start.IsSelected = true, System.Windows.Threading.DispatcherPriority.Loaded);
        Log($"map data: {all.Count} levels from {MapPanelData.LocationsPath(root)}");
    }

    static IEnumerable<TreeViewItem> TreeItems(ItemCollection items)
    {
        foreach (var x in items.OfType<TreeViewItem>())
        {
            yield return x;
            foreach (var y in TreeItems(x.Items)) yield return y;
        }
    }

    /// <summary>A country or group heading; a country with its emblem (a white mask, drawn as is on the dark list).</summary>
    FrameworkElement Heading(string text, bool country, string emblem = null)
    {
        var t = new TextBlock
        {
            Text = text, FontWeight = FontWeights.SemiBold, FontSize = country ? 16 : 13, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, country ? 6 : 3, 0, country ? 6 : 2),
        };
        if (!country) t.Foreground = SubText; else t.SetResourceReference(TextBlock.ForegroundProperty, AdonisUI.Brushes.ForegroundBrush);
        if (!country || Picture(emblem, 64) is not { } em) return t;
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new Image { Source = em, Width = 26, Height = 26, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(t);
        return sp;
    }

    /// <summary>The source list as the game's Switch Map: countries, their groups, their areas. An area with a map of its own opens that
    /// map; the others are parts of the main map and open it framed on them. Maps the game does not list go under "Other maps".</summary>
    void BuildMapTree(List<JObject> all)
    {
        var maps = all.Where(l => (string)l["group"] == "open_world_map").ToList();
        JObject MapLoc(int id) => maps.FirstOrDefault(l => (l["map_ids"] as JArray ?? new JArray()).Any(x => (int)x == id));
        var main = MapLoc(8);
        foreach (var m in maps)
        {
            int id = (int?)m["map_ids"]?.FirstOrDefault() ?? 0;
            mapNames.TryAdd((string)m["level"], (string)m["title"] ?? $"Map {id}");
        }
        var regions = (main?["regions"] as JArray ?? new JArray()).OfType<JObject>().ToList();
        foreach (var r in regions)
            if (r["world_rect"] is JArray wr && (string)r["main_area"] is { } ma) areaRects.Add(((string)main["level"], wr.ToObject<double[]>(), ma));
        // every area (for the maps the tree does not list: their area's parent area in the tree)
        var areas = (MapPanelData.Load(MapPanelData.TilesPath(root, 8))?["areas"] as JArray ?? new JArray()).OfType<JObject>()
            .Where(a => a["id"] != null).GroupBy(a => (long)a["id"]).ToDictionary(g => g.Key, g => g.First());
        var used = new HashSet<int>();

        TreeViewItem Entry(JObject loc, JObject region, string title, string sub, string picture, string emblem, string tip, bool banner = false)
        {
            var it = new TreeViewItem { HorizontalContentAlignment = HorizontalAlignment.Stretch, Header = Tile(picture, title, sub, 80, banner, emblem, 229),
                                        Tag = (loc, region), ToolTip = tip };
            if (region?["world"] != null) it.MouseDoubleClick += (_, e2) => { e2.Handled = true; SelectWholeRegion(); };
            return it;
        }
        TreeViewItem MapEntry(JObject loc, string title, string picture = null)
        {
            int id = (int?)loc["map_ids"]?.FirstOrDefault() ?? 0;
            used.Add(id);
            var t = MapPanelData.Load(MapPanelData.TilesPath(root, id));
            int nt = (t?["tiles"] as JArray)?.Count ?? 0;
            int ng = (t?["floors"] as JArray ?? new JArray()).OfType<JObject>().Select(f => (int?)f["group_id"]).Distinct().Count();
            string sub = (nt > 0 ? $"{nt} map pictures" : "no map pictures") + (ng > 0 ? $" · {ng} places with layers" : "");
            return Entry(loc, null, title ?? (string)loc["title"] ?? $"Map {id}", sub, picture ?? (string)loc["picture_file"], null,
                         $"{loc["level"]}\nmap {string.Join(", ", ((JArray)loc["map_ids"]).Select(x => (string)x))}");
        }

        var nav = locations["navigation"]?["countries"] as JArray;
        // a part of a map: framed on its name; with a region world of that name, "Select whole region" works on it
        TreeViewItem Part(JObject loc, JObject a, string onWhat)
        {
            string title = (string)a["title"];
            var region = ReferenceEquals(loc, main) ? regions.Where(r => string.Equals((string)r["main_area"], title, StringComparison.OrdinalIgnoreCase))
                                                             .OrderBy(r => (r["data_layers"] as JArray)?.Count ?? 0).FirstOrDefault() : null;
            var tag = region != null ? (JObject)region.DeepClone() : new JObject();
            tag["main_area"] = title; tag["title_key"] = a["title_key"]?.DeepClone(); tag["area_id"] = a["area_id"]?.DeepClone();
            return Entry(loc, tag, title, region != null ? onWhat + " · its own part of the world" : onWhat,
                         (string)a["picture_file"], (string)region?["emblem_file"],
                         region != null ? $"{title}: its own part of the world ({ShortWorld((string)region["world"])})" : $"{title}: framed on the {(string)loc["title"] ?? "main"} map");
        }
        // a country's emblem as the world map shows it; the Switch Map table can still name another country's for a new one
        string Emblem(JObject country)
        {
            string own = (locations["pictures"]?["regional_pictures"] as JArray ?? new JArray()).OfType<JObject>()
                .Where(x => (int?)x["country"] is { } n && n == (int?)country["country_id"]).Select(x => (string)x["emblem_file"]).FirstOrDefault(f => f != null);
            return own != null && Picture(own, 64) != null ? own : (string)country["logo_file"];
        }
        foreach (var c in (nav ?? new JArray()).OfType<JObject>())
        {
            var ci = new TreeViewItem { Header = Heading((string)c["title"] ?? "?", true, Emblem(c)), IsExpanded = false, Focusable = false };
            // groups by their parent area; a group whose parent area lies under another group's goes inside that one (Roya Frostlands
            // and Dimmr Plains under Lahai-Roi); a parent area with a map of its own opens that map
            var groups = (c["groups"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            var groupItem = new Dictionary<long, TreeViewItem>();
            var groupMap = new Dictionary<long, JObject>();
            foreach (var g in groups)
            {
                long pa = (long?)g["parent_area"] ?? 0;
                areas.TryGetValue(pa, out var parea);
                string gt = (string)g["title"];
                var gloc = (int?)parea?["map_config_id"] is int gm && gm != 0 ? MapLoc(gm) : null;
                TreeViewItem gi;
                if (gloc != null)
                {   // a group with a map of its own: the map entry, pictured by its first area
                    gi = MapEntry(gloc, gt, (g["areas"] as JArray ?? new JArray()).OfType<JObject>().Select(x => (string)x["picture_file"]).FirstOrDefault(x => x != null));
                    gi.IsExpanded = true; groupMap[pa] = gloc;
                }
                else if (gt != null) gi = new TreeViewItem { Header = Heading(gt, false), IsExpanded = true, Focusable = false };
                else gi = null;   // no groups: the areas go straight under the country
                if (gi != null) groupItem[pa] = gi;
                ItemsControl parent = (ItemsControl)gi ?? ci;
                foreach (var a in (g["areas"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    int? mid = (int?)a["map_id"];
                    if (mid != null && gloc != null && (gloc["map_ids"] as JArray ?? new JArray()).Any(x => (int)x == mid)) { parent.Items.Add(Part(gloc, a, "on this map")); continue; }
                    if (mid != null)
                    {
                        if (MapLoc(mid.Value) is not { } ml) continue;
                        parent.Items.Add(MapEntry(ml, (string)a["title"], (string)a["picture_file"]));
                        // maps the tree leaves out whose area belongs under this one (Honami City under Chronorift Metropolis)
                        foreach (var other in maps.Where(o => o != ml))
                        {
                            int oid = (int?)other["map_ids"]?.FirstOrDefault() ?? 0;
                            var oa = areas.Values.FirstOrDefault(x => (int?)x["map_config_id"] == oid);
                            for (int hop = 0; oa != null && hop < 6; hop++)
                            {
                                if ((long?)oa["father"] == (long)a["area_id"]) { parent.Items.Add(MapEntry(other, (string)oa["title"])); break; }
                                oa = (long?)oa["father"] is long f && areas.TryGetValue(f, out var fa) ? fa : null;
                            }
                        }
                        continue;
                    }
                    if (main != null) parent.Items.Add(Part(main, a, "on the main map"));
                }
            }
            // place the group items: inside the group of their parent area's parent, else under the country, in the game's order
            foreach (var g in groups)
            {
                long pa = (long?)g["parent_area"] ?? 0;
                if (!groupItem.TryGetValue(pa, out var gi)) continue;
                long up = areas.TryGetValue(pa, out var parea) ? (long?)parea["father"] ?? 0 : 0;
                if (up != 0 && up != pa && groupItem.TryGetValue(up, out var host)) host.Items.Add(gi); else ci.Items.Add(gi);
            }
            if (ci.Items.Count > 0) MapTree.Items.Add(ci);
        }
        // the maps the game's tree does not list, and the whole main map
        var rest = new TreeViewItem { Header = Heading("Other maps", true), IsExpanded = false, Focusable = false };
        if (main != null) rest.Items.Add(MapEntry(main, "Main map (all regions)"));
        foreach (var m in maps.Where(m => !used.Contains((int?)m["map_ids"]?.FirstOrDefault() ?? 0)).OrderBy(m => (int?)m["map_ids"]?.FirstOrDefault() ?? 0))
        {
            string title = (string)m["title"] ?? (regions.FirstOrDefault(r => string.Equals((string)r["world"], (string)m["level"], StringComparison.OrdinalIgnoreCase))?["main_area"] is { } ra
                ? $"{(string)ra} (its own map)" : null);
            rest.Items.Add(MapEntry(m, title));
        }
        MapTree.Items.Add(rest);
    }

    readonly Dictionary<string, string> mapNames = new(StringComparer.OrdinalIgnoreCase);
    readonly List<(string world, double[] rect, string name)> areaRects = new();

    /// <summary>The game's name of the place around a box: the smallest region of that world holding its centre, else the map's name.</summary>
    string PlaceName(string world, double[] box)
    {
        double cx = (box[0] + box[2]) / 2, cy = (box[1] + box[3]) / 2;
        var hit = areaRects.Where(a => string.Equals(a.world, world, StringComparison.OrdinalIgnoreCase) && cx >= a.rect[0] && cx <= a.rect[2] && cy >= a.rect[1] && cy <= a.rect[3])
                           .OrderBy(a => (a.rect[2] - a.rect[0]) * (a.rect[3] - a.rect[1])).Select(a => a.name).FirstOrDefault();
        return hit ?? (mapNames.TryGetValue(world ?? "", out var n) ? n : ShortWorld(world));
    }

    void OnSelectRegion(object sender, RoutedEventArgs e) => SelectWholeRegion();

    /// <summary>Every landscape cell of the chosen region: the cells of its own world, else those inside its outline.</summary>
    void SelectWholeRegion()
    {
        if (currentRegion == null || currentMap == null) return;
        string rw = (string)currentRegion["world"];
        var own = cells.Where(c => string.Equals(c.World, rw, StringComparison.OrdinalIgnoreCase)).ToList();
        if (own.Count == 0 && currentRegion["world_rect"] is JArray wr)
        {
            var b = wr.ToObject<double[]>();
            own = cells.Where(c => c.Grid is "Grid_Landscape" or AreaGrid && (c.X0 + c.X1) / 2 >= b[0] && (c.X0 + c.X1) / 2 <= b[2] && (c.Y0 + c.Y1) / 2 >= b[1] && (c.Y0 + c.Y1) / 2 <= b[3]).ToList();
        }
        if (own.Count == 0) return;
        if (mode == Mode.Cells)
        {
            selected.Clear();
            foreach (var c in own) selected.Add(c);
        }
        else
        {   // Box (and Centre and radius): a box around the region
            freeBox = new[] { own.Min(c => c.X0), own.Min(c => c.Y0), own.Max(c => c.X1), own.Max(c => c.Y1) };
            ModeBox.IsChecked = true;
        }
        UpdateAll();
    }

    void OnToggleDataBar(object sender, RoutedEventArgs e) =>
        DataBar.Visibility = DataBar.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    static IEnumerable<string> Kinds(JObject l)
    {
        foreach (var d in (l["dungeons"] as JArray ?? new JArray()).OfType<JObject>())
        {
            if ((string)d["category"] is { } c) yield return c;
            yield return ((string)d["inst_type_name"] ?? "").Replace('_', ' ');
        }
    }

    System.Windows.Threading.DispatcherTimer filterTimer;

    void OnLocationFilter(object sender, EventArgs e)
    {
        if (sender is not TextBox) { FillLocations(); return; }
        if (filterTimer == null)
        {   // typed: once, after a short pause
            filterTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            filterTimer.Tick += (_, _) => { filterTimer.Stop(); FillLocations(); };
        }
        filterTimer.Stop(); filterTimer.Start();
    }

    void OnSourceTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, SourceTabs) || !IsLoaded) return;
        if (SourceTabs.SelectedIndex == 0 && MapTree.SelectedItem is TreeViewItem { Tag: ValueTuple<JObject, JObject> tag } && currentLocation != null)
        {
            OnMapSelected(null, null);   // the canvas still holds the map: no reload
        }
        else if (SourceTabs.SelectedIndex > 0 && (SourceTabs.SelectedIndex == 1 ? LocationList : UiSceneList).SelectedItem is ListBoxItem && currentLocation == null)
            OnLocationSelected(SourceTabs.SelectedIndex == 1 ? LocationList : UiSceneList, null);
    }

    void FillLocations()
    {
        if (locations == null) return;
        LocationList.Items.Clear();
        string q = SearchBox.Text.Trim();
        string kind = KindFilter.SelectedIndex > 0 ? (string)KindFilter.SelectedItem : null;
        foreach (var loc in ((JArray)locations["locations"]).OfType<JObject>().Where(l => (string)l["group"] == "location")
                     .OrderBy(l => (string)l["kind"] == "not_in_game_files" ? 2 : (string)l["title"] == null ? 1 : 0)
                     .ThenBy(l => (string)l["title"] ?? Leaf((string)l["level"]), StringComparer.OrdinalIgnoreCase))
        {
            string title = (string)loc["title"] ?? Leaf((string)loc["level"]);
            if (q.Length > 0 && !title.Contains(q, StringComparison.OrdinalIgnoreCase) && !((string)loc["level"]).Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            if (kind != null && !Kinds(loc).Contains(kind)) continue;
            LocationList.Items.Add(LocationItem(loc));
        }
    }

    ListBoxItem LocationItem(JObject loc)
    {
        string title = (string)loc["title"] ?? Leaf((string)loc["level"]);
        string sub = string.Join(" · ", ((JArray)loc["categories"] ?? new JArray()).Select(x => (string)x).Concat(((JArray)loc["inst_types"] ?? new JArray()).Select(x => ((string)x).Replace('_', ' '))).Distinct().Take(3));
        bool missing = (string)loc["kind"] == "not_in_game_files";
        var item = new ListBoxItem { Content = Tile((string)loc["banner_file"], title, missing ? "not in the game files (not installed, or in an archive with no key)" : sub, 72), Tag = loc };
        if (missing) { item.Opacity = 0.45; item.ToolTip = "This level is not in the mounted game files: it cannot be exported"; }
        return item;
    }

    readonly Dictionary<string, BitmapImage> thumbs = new(StringComparer.OrdinalIgnoreCase);

    BitmapImage Picture(string rel, int width)
    {
        if (string.IsNullOrEmpty(rel)) return null;
        string key = rel + "|" + width;
        if (thumbs.TryGetValue(key, out var b)) return b;
        string f = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(f)) return thumbs[key] = null;
        try
        {
            if (width > 0 && SmallCopy(root, rel, width) is { } small) f = small;
            b = new BitmapImage();
            b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.UriSource = new Uri(f);
            if (width > 0) b.DecodePixelWidth = width;
            b.EndInit(); b.Freeze();
        }
        catch (Exception) { b = null; }
        return thumbs[key] = b;
    }

    // ------------------------------------------------------------------ the cache (in the map data folder, rebuilt when a source file changes)

    static string CacheDir(string dataRoot) => Path.Combine(dataRoot, ".panel_cache");

    /// <summary>A picture at the size the panel shows it, written once next to the map data (the game's map pictures are
    /// 1024 px; reading them small is most of the time a map takes to open).</summary>
    static string SmallCopy(string dataRoot, string rel, int width)
    {
        string src = Path.Combine(dataRoot, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(src)) return null;
        string dst = Path.Combine(CacheDir(dataRoot), "pictures", rel.Replace('/', Path.DirectorySeparatorChar) + "." + width + ".png");
        try
        {
            if (File.Exists(dst) && File.GetLastWriteTimeUtc(dst) >= File.GetLastWriteTimeUtc(src)) return dst;
            var b = new BitmapImage();
            b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.UriSource = new Uri(src); b.DecodePixelWidth = width; b.EndInit(); b.Freeze();
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(b));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            string part = dst + ".part" + Environment.ProcessId + "_" + Guid.NewGuid().ToString("N");
            try
            {
                using (var fs = File.Create(part)) enc.Save(fs);
                File.Move(part, dst, true);
            }
            catch (Exception) { try { File.Delete(part); } catch (Exception) { } return File.Exists(dst) ? dst : null; }
            return dst;
        }
        catch (Exception) { return null; }
    }

    /// <summary>A world index cut down to what the panel reads (cells with their outlines, layers, level instances, counts),
    /// written once next to the map data: a tenth of the size, so a map opens in about a second after the first time.</summary>
    static JObject SlimIndex(string dataRoot, string path)
    {
        if (!File.Exists(path)) return null;
        var fi = new FileInfo(path);
        string stamp = fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
        string dst = Path.Combine(CacheDir(dataRoot), "indexes", Path.GetRelativePath(dataRoot, path));
        try
        {
            if (File.Exists(dst) && MapPanelData.Load(dst) is { } hit && (string)hit["source"] == stamp) return hit;
        }
        catch (Exception) { }
        var full = MapPanelData.Load(path);
        if (full == null) return null;
        var slim = new JObject
        {
            ["source"] = stamp, ["game_version"] = full["game_version"], ["counts"] = full["counts"],
            ["level_instances"] = new JArray((full["level_instances"] as JArray ?? new JArray()).OfType<JObject>()
                .Select(li => new JObject { ["world"] = li["world"], ["data_layers"] = li["data_layers"] })),
            ["data_layers"] = new JArray((full["data_layers"] as JArray ?? new JArray()).OfType<JObject>()
                .Select(d => new JObject { ["name"] = d["name"], ["initial_runtime_state"] = d["initial_runtime_state"] })),
            ["cells"] = new JArray((full["cells"] as JArray ?? new JArray()).OfType<JObject>().Select(c =>
            {
                var o = new JObject { ["name"] = c["name"], ["grid"] = c["grid"], ["kind"] = c["kind"], ["package"] = c["package"] };
                if (c["data_layers"] is JArray dl && dl.Count > 0) o["data_layers"] = dl;
                if (c["bounds"] is JObject b && b["min"] is JArray mn && b["max"] is JArray mx)
                    o["bounds"] = new JObject { ["min"] = new JArray(mn[0], mn[1]), ["max"] = new JArray(mx[0], mx[1]) };
                return o;
            })),
        };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            string part = dst + ".part" + Environment.ProcessId + "_" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(part, slim.ToString(Newtonsoft.Json.Formatting.None));
                File.Move(part, dst, true);
            }
            catch (Exception) { try { File.Delete(part); } catch (Exception) { } }
        }
        catch (Exception) { }
        return slim;
    }

    System.Threading.CancellationTokenSource prebuild;

    /// <summary>After the lists load: the cache for every open-world map, one file at a time, in the background.</summary>
    void PrebuildCache()
    {
        prebuild?.Cancel();
        prebuild = new System.Threading.CancellationTokenSource();
        var ct = prebuild.Token;
        string dataRoot = root;
        var maps = ((JArray)locations["locations"]).OfType<JObject>().Where(l => (string)l["group"] == "open_world_map").ToList();
        Task.Run(() =>
        {
            foreach (var m in maps)
            {
                if (ct.IsCancellationRequested || LowOnMemory()) return;
                // only the map pictures are read ahead; a world's index is read when that world is opened (they are large)
                foreach (var id in (m["map_ids"] as JArray ?? new JArray()).Select(x => (int)x))
                {
                    var t = MapPanelData.Load(MapPanelData.TilesPath(dataRoot, id));
                    var files = (t?["tiles"] as JArray ?? new JArray()).OfType<JObject>()
                        .Concat((t?["floors"] as JArray ?? new JArray()).OfType<JObject>().SelectMany(f => (f["tile_entries"] as JArray ?? new JArray()).OfType<JObject>()))
                        .Where(x => (bool?)x["image_missing"] != true).Select(x => (string)x["image_file"]).Where(x => x != null);
                    foreach (var f in files)
                    {
                        if (ct.IsCancellationRequested || LowOnMemory()) return;
                        SmallCopy(dataRoot, f, 256);
                    }
                }
            }
        }, ct);
    }

    /// <summary>A list entry: picture, title, line below. Region pictures are wide banners whose art is on the right and that fade
    /// to transparent on the left (the game writes over that side): the right part is shown, over a dark backing. An emblem
    /// (a white mask) is drawn small beside the title.</summary>
    FrameworkElement Tile(string picture, string title, string sub, int width = 96, bool banner = false, string emblem = null, double textWidth = 220)
    {
        // a fixed width, so a selected row is highlighted across the list, whatever its text
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2), Width = width + 6 + textWidth };
        var holder = new Border { Width = width, Height = width * 0.5, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
                                  Background = new SolidColorBrush(Color.FromRgb(26, 24, 20)), CornerRadius = new CornerRadius(3), ClipToBounds = true };
        if (Picture(picture, banner ? 0 : width) is { } img)
        {
            ImageSource src = img;
            if (banner && img.PixelWidth > 8)
            {
                int x = (int)(img.PixelWidth * 0.45), w = img.PixelWidth - x;
                src = new CroppedBitmap(img, new Int32Rect(x, 0, w, img.PixelHeight));
            }
            holder.Child = new Image { Source = src, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center };
        }
        else holder.Child = new TextBlock { Text = "\uE826", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 18, Opacity = 0.4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(holder);
        var tx = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        if (Picture(emblem, 32) is { } em) head.Children.Add(new Image { Source = em, Width = 16, Height = 16, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
        var titleText = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = textWidth - (head.Children.Count > 0 ? 20 : 0) };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, AdonisUI.Brushes.ForegroundBrush);   // light on the dark list, selected or not
        head.Children.Add(titleText);
        tx.Children.Add(head);
        if (!string.IsNullOrEmpty(sub)) tx.Children.Add(new TextBlock { Text = sub, Foreground = SubText, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = textWidth });
        sp.Children.Add(tx);
        return sp;
    }

    /// <summary>The lists scroll about three entries per wheel step (their default is one line).</summary>
    void OnListWheel(object sender, MouseWheelEventArgs e)
    {
        if (FindScroll(sender as DependencyObject) is not { } sv) return;
        if (sv.CanContentScroll) sv.ScrollToVerticalOffset(sv.VerticalOffset - Math.Sign(e.Delta) * 3);   // item units
        else sv.ScrollToVerticalOffset(sv.VerticalOffset - e.Delta * 1.5);                               // pixels
        e.Handled = true;
    }

    static ScrollViewer FindScroll(DependencyObject d)
    {
        if (d == null) return null;
        if (d is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindScroll(VisualTreeHelper.GetChild(d, i)) is { } f) return f;
        return null;
    }

    /// <summary>A picture with nothing in it (all transparent or all black): drawn as a missing one.</summary>
    static readonly Dictionary<string, bool> blankSeen = new(StringComparer.OrdinalIgnoreCase);
    static bool BlankCached(string file, BitmapSource img)
    {
        lock (blankSeen)
            if (blankSeen.TryGetValue(file, out var b)) return b;
        bool r = Blank(img);
        lock (blankSeen) blankSeen[file] = r;
        return r;
    }

    static bool Blank(BitmapSource img)
    {
        try
        {
            var f = new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
            int w = f.PixelWidth, h = f.PixelHeight;
            var px = new byte[w * h * 4];
            f.CopyPixels(px, w * 4, 0);
            for (int i = 0; i < px.Length; i += 4 * 7)
                if (px[i + 3] > 8 && (px[i] > 12 || px[i + 1] > 12 || px[i + 2] > 12)) return false;
            return true;
        }
        catch (Exception) { return false; }
    }

    // ------------------------------------------------------------------ the map view

    void OnMapSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (MapTree.SelectedItem is not TreeViewItem { Tag: ValueTuple<JObject, JObject> tag }) return;
        var (map, region) = tag;
        ShowMapView(true);
        if (!ReferenceEquals(map, currentMap))
        {
            string before = ProgressText.Text;
            ProgressText.Text = "Loading the map…";
            Mouse.OverrideCursor = Cursors.Wait;
            Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
            try { LoadMap(map); }
            finally { Mouse.OverrideCursor = null; if (ProgressText.Text == "Loading the map…") ProgressText.Text = before; }
        }
        currentRegion = region?["world"] != null ? region : null;
        RegionButton.IsEnabled = currentRegion != null;
        double[] frame = region?["world_rect"] is JArray wr ? wr.ToObject<double[]>() : null;
        if (frame == null && (string)region?["title_key"] is { } tk
            && (tiles?["marks"] as JArray ?? new JArray()).OfType<JObject>().FirstOrDefault(m => (string)m["title_key"] == tk && m["position"] is JArray) is { } mk)
        {   // a part of the main map with no region world: about 3 km around its name
            double mx = (double)mk["position"][0], my = (double)mk["position"][1];
            frame = new[] { mx - 150000, my - 150000, mx + 150000, my + 150000 };
        }
        if (frame != null) Dispatcher.BeginInvoke(() => FitTo(frame), System.Windows.Threading.DispatcherPriority.Loaded);
        UpdateAll();
        Mem("map shown");
        Dispatcher.BeginInvoke(() => Mem("map rendered"), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    void ShowMapView(bool map)
    {
        var v = map ? Visibility.Visible : Visibility.Collapsed;
        MapArea.Visibility = v; MapToolbar.Visibility = v; HintText.Visibility = v;
        ChunkOptions.Visibility = map ? Visibility.Visible : Visibility.Collapsed;
        LocationView.Visibility = map ? Visibility.Collapsed : Visibility.Visible;
        if (map) currentLocation = null;   // the map stays loaded behind a location, for going back
    }

    void LoadMap(JObject map)
    {
        var watch = Stopwatch.StartNew();
        Mem("load map " + (string)map["level"]);
        currentMap = map; currentRegion = null;
        WorldCanvas.Children.Clear(); historyHighlight = null; outlinePaths.Clear(); boxDecor.Clear(); handles.Clear(); selectionPath = null; cells.Clear(); selected.Clear(); worlds.Clear(); labels.Clear(); floorLayer.Clear();
        freeBox = null; circleCentre = null; rubber = null;
        currentWorld = (string)map["level"];
        int id = (int?)map["map_ids"]?.FirstOrDefault() ?? 0;
        tiles = MapPanelData.Load(MapPanelData.TilesPath(root, id));

        // the worlds: the map's own and its level-instanced region worlds
        var idx = Cached(IndexPath(currentWorld));
        indexVersion = (string)idx?["game_version"];
        if (idx != null)
        {
            worlds.Add((currentWorld, Array.Empty<string>(), idx));
            foreach (var li in (idx["level_instances"] as JArray ?? new JArray()).OfType<JObject>())
                if (Cached(IndexPath((string)li["world"])) is { } sub)
                    worlds.Add(((string)li["world"], li["data_layers"]?.ToObject<string[]>() ?? Array.Empty<string>(), sub));
        }
        else Log($"no index for {currentWorld}: press \"Build map data\"");
        Mem($"indexes read ({worlds.Count} worlds)");

        // tiles (missing ones blank, with their bounds)
        missingShapes.Clear();
        // tiles with no area (a broken entry) would draw as a line across the map
        var tileList = (tiles?["tiles"] as JArray ?? new JArray()).OfType<JObject>().Where(t => t["world_rect"] is JArray wr0 && wr0.Count == 4
            && (double)wr0[2] - (double)wr0[0] >= 100 && (double)wr0[3] - (double)wr0[1] >= 100).ToList();
        // where the level has things: the bounds of its object, foliage and terrain cells (cm), for the area squares and the
        // tiles without a picture
        var content = worlds.SelectMany(x => (x.index["cells"] as JArray ?? new JArray()).OfType<JObject>())
            .Select(c => (grid: (string)c["grid"] ?? "", b: c["bounds"] as JObject))
            .Where(c => c.b != null && !c.grid.Contains("HLOD") && !c.grid.Contains("Imposter") && (c.grid.Contains("StaticMesh") || c.grid.Contains("Foliage") || IsTerrain(c.grid)))
            .Select(c => (c.grid, x0: (double)c.b["min"][0], y0: (double)c.b["min"][1], x1: (double)c.b["max"][0], y1: (double)c.b["max"][1]))
            .Where(r => r.x1 - r.x0 > 1 && r.x1 - r.x0 < 300000).ToList();
        foreach (var t in tileList)
        {
            var r = t["world_rect"].ToObject<double[]>();
            bool picture = (bool?)t["image_missing"] != true;
            if (!picture && content.Count > 0 && !content.Any(c => c.x0 < r[2] && c.x1 > r[0] && c.y0 < r[3] && c.y1 > r[1])) continue;   // nothing of the level there
            string file = ClearedCheck.IsChecked == true && (string)t["latest_image_file"] is { } lf ? lf : (string)t["image_file"];
            if ((bool?)t["image_missing"] != true && Picture(file, 256) is { } img && !BlankCached(file, img))
                Place(new Image { Source = img, Stretch = Stretch.Fill }, r);
            else
            {
                var mr = new Rectangle { Fill = MissingFill, Stroke = MissingStroke, StrokeThickness = 1, IsHitTestVisible = false };
                Place(mr, r); missingShapes.Add(mr);
            }
        }

        Mem($"tiles placed ({tileList.Count}, {content.Count} content boxes)");
        // cells: landscape cells with their real bounds; without tiles also the largest static-mesh grid, faint
        foreach (var (w, layers, index) in worlds)
            foreach (var c in (index["cells"] as JArray ?? new JArray()).OfType<JObject>())
            {
                string grid = (string)c["grid"];
                if (grid is not ("Grid_Landscape" or "Grid_LegacyLandscape") || c["bounds"] is not JObject b) continue;
                var mn = b["min"].ToObject<double[]>(); var mx = b["max"].ToObject<double[]>();
                if (mx[0] - mn[0] < 1 || mx[1] - mn[1] < 1) continue;   // the always-loaded landscape cell has no area
                var cell = new Cell
                {
                    World = w, Name = (string)c["name"], Grid = grid, X0 = mn[0], Y0 = mn[1], X1 = mx[0], Y1 = mx[1],
                    Layers = layers.Concat(c["data_layers"]?.ToObject<string[]>() ?? Array.Empty<string>()).ToArray(),
                };
                cells.Add(cell);
            }
        // drawn as one outline shape per kind: a wheel step then re-strokes two shapes, not one per cell
        // area squares where objects stand on no terrain (floating cities, platforms, interiors on a plane): clickable like cells.
        // An object cell whose centre is on no terrain cell marks every square its bounds overlap (a big platform is often one cell);
        // a cell larger than 4 squares marks only the square of its centre (its bounds are a loading range, not its content).
        var terrainCells = cells.ToList();
        // terrain cells by 504 m buckets: the test is a few lookups, not a pass over every terrain cell (Lahai-Roi: 21,000 x 1,700)
        var buckets = new Dictionary<(long, long), List<Cell>>();
        foreach (var t in terrainCells)
            for (long bx = (long)Math.Floor(t.X0 / 50400); bx <= (long)Math.Floor(t.X1 / 50400); bx++)
                for (long by = (long)Math.Floor(t.Y0 / 50400); by <= (long)Math.Floor(t.Y1 / 50400); by++)
                    (buckets.TryGetValue((bx, by), out var l) ? l : buckets[(bx, by)] = new List<Cell>()).Add(t);
        bool OnTerrain(double x, double y) => buckets.TryGetValue(((long)Math.Floor(x / 50400), (long)Math.Floor(y / 50400)), out var l)
                                              && l.Any(t => x >= t.X0 && x <= t.X1 && y >= t.Y0 && y <= t.Y1);
        var bare = content.Where(c => !IsTerrain(c.grid) && !OnTerrain((c.x0 + c.x1) / 2, (c.y0 + c.y1) / 2)).ToList();
        if (bare.Count > 0)
        {
            // the square size: from the middle 90 % of those objects, at most the map's usual terrain cell
            double Spread(IEnumerable<double> v) { var o = v.OrderBy(x => x).ToList(); return o[(int)(o.Count * 0.95)] - o[(int)(o.Count * 0.05)]; }
            double span = Math.Max(Spread(bare.Select(c => (c.x0 + c.x1) / 2)), Spread(bare.Select(c => (c.y0 + c.y1) / 2)));
            double size = new[] { 12600.0, 25200, 50400, 100800 }.FirstOrDefault(s => span / s <= 14, 100800);
            if (terrainCells.Count > 0)
                size = Math.Min(size, Math.Max(12600, terrainCells.GroupBy(t => Math.Round(t.X1 - t.X0)).OrderByDescending(g => g.Count()).First().Key));
            var keys = new HashSet<(long, long)>();
            foreach (var c in bare)
            {
                long ix0 = (long)Math.Floor(c.x0 / size), ix1 = (long)Math.Floor((c.x1 - 1) / size), iy0 = (long)Math.Floor(c.y0 / size), iy1 = (long)Math.Floor((c.y1 - 1) / size);
                if (Math.Max(c.x1 - c.x0, c.y1 - c.y0) > 4 * size) { ix0 = ix1 = (long)Math.Floor((c.x0 + c.x1) / 2 / size); iy0 = iy1 = (long)Math.Floor((c.y0 + c.y1) / 2 / size); }
                for (long ix = ix0; ix <= ix1; ix++)
                    for (long iy = iy0; iy <= iy1; iy++)
                        if (!OnTerrain((ix + 0.5) * size, (iy + 0.5) * size)) keys.Add((ix, iy));
            }
            foreach (var key in keys)
                cells.Add(new Cell
                {
                    World = currentWorld, Name = $"area {key.Item1},{key.Item2}", Grid = AreaGrid, Layers = Array.Empty<string>(),
                    X0 = key.Item1 * size, Y0 = key.Item2 * size, X1 = (key.Item1 + 1) * size, Y1 = (key.Item2 + 1) * size,
                });
        }
        terrainPaths.Clear();
        terrainPaths.Add(AddOutlines(cells.Where(c => c.Grid == "Grid_Landscape").Select(c => (c.X0, c.Y0, c.X1, c.Y1)), CellStroke));
        terrainPaths.Add(AddOutlines(cells.Where(c => c.Grid == "Grid_LegacyLandscape").Select(c => (c.X0, c.Y0, c.X1, c.Y1)), LegacyStroke));
        terrainPaths.Add(AddOutlines(cells.Where(c => c.Grid == AreaGrid).Select(c => (c.X0, c.Y0, c.X1, c.Y1)), AreaStroke));
        if (tileList.Count == 0)
            foreach (var (_, _, index) in worlds)
            {
                var sm = (index["cells"] as JArray ?? new JArray()).OfType<JObject>().Where(c => ((string)c["grid"] ?? "").StartsWith("Grid_StaticMesh_") && c["bounds"] is JObject)
                    .GroupBy(c => (string)c["grid"]).OrderByDescending(g => g.Count()).FirstOrDefault();
                AddOutlines((sm ?? Enumerable.Empty<JObject>()).Take(3000).Select(c => c["bounds"])
                    .Select(b => ((double)b["min"][0], (double)b["min"][1], (double)b["max"][0], (double)b["max"][1])), BlockStroke);
            }

        Mem($"cells drawn ({cells.Count})");
        // area names
        foreach (var m in (tiles?["marks"] as JArray ?? new JArray()).OfType<JObject>().Where(m => (int?)m["object_type"] == 1 && m["position"] is JArray && (string)m["title"] != null))
        {
            // the game's ShowRange: an upper bound = a name for the zoomed-out map (regions), a lower bound = for close up (places)
            var sr = m["show_range"] as JArray;
            string tier = sr == null ? "near" : (double)sr[1] < 9999 ? "far" : "near";
            var tb = new TextBlock { Text = (string)m["title"], Foreground = Brushes.White, IsHitTestVisible = false, Opacity = tier == "far" ? 0.95 : 0.85,
                                     FontWeight = tier == "far" ? FontWeights.SemiBold : FontWeights.Normal,
                                     Tag = (tier, (int?)m["multi_map_floor_id"] ?? 0) };
            Canvas.SetLeft(tb, (double)m["position"][0] / 100); Canvas.SetTop(tb, (double)m["position"][1] / 100);
            WorldCanvas.Children.Add(tb); labels.Add(tb);
        }

        // layers: places with upper / lower levels (the game's multimap groups), with the bounds of their pictures
        floorGroups.Clear(); activeFloor = null; levelGroup = -1; LevelBadge.Visibility = Visibility.Collapsed; LevelRow.Visibility = Visibility.Collapsed;
        foreach (var g in (tiles?["floors"] as JArray ?? new JArray()).OfType<JObject>().GroupBy(f => (int?)f["group_id"] ?? 0))
        {
            var rects = g.SelectMany(f => (f["tile_entries"] as JArray ?? new JArray()).OfType<JObject>()).Where(t => t["world_rect"] is JArray).Select(t => t["world_rect"].ToObject<double[]>()).ToList();
            if (rects.Count == 0) continue;
            floorGroups[g.Key] = (g.ToList(), new[] { rects.Min(r => r[0]), rects.Min(r => r[1]), rects.Max(r => r[2]), rects.Max(r => r[3]) });
        }

        DrawHistory();
        UpdateLegend();
        LegendMissing.Visibility = missingShapes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LegendBlocks.Visibility = tileList.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var all = cells.Count > 0 ? new[] { cells.Min(c => c.X0), cells.Min(c => c.Y0), cells.Max(c => c.X1), cells.Max(c => c.Y1) }
                : tileList.Count > 0 ? new[] { tileList.Min(t => (double)t["world_rect"][0]), tileList.Min(t => (double)t["world_rect"][1]), tileList.Max(t => (double)t["world_rect"][2]), tileList.Max(t => (double)t["world_rect"][3]) }
                : null;
        if (all != null)
        {   // after layout: a window that has just opened has no size yet
            FitTo(all);
        }
        NameBox.Text = "";
        // the estimate's full indexes are read when the first area is picked, not ahead: for the main world they take about 2 GB
        MapCellStats.Forget();
        int missingPics = missingShapes.Count;
        NoticeText.Text = tileList.Count == 0
            ? "This map has no map pictures in the game: the level is drawn by the outlines of its building blocks."
            : missingPics > 0 ? $"{missingPics} of {tileList.Count} map pictures are not in the game files: those squares are grey." : "";
        NoticeBox.Visibility = NoticeText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Log($"{Leaf(currentWorld)}: opened in {watch.Elapsed.TotalSeconds:N1} s, {cells.Count} landscape cells in {worlds.Count} world(s), {tileList.Count} tiles" +
            (tileList.Count(t => (bool?)t["image_missing"] == true) is var miss and > 0 ? $" ({miss} without a picture)" : ""));
    }

    static readonly Dictionary<string, (DateTime time, JObject doc)> jsonCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reading ahead stops when FModel uses more than 60 % of the memory it may use: the other Studio modes and the
    /// game files share it.</summary>
    static bool LowOnMemory()
    {
        var info = GC.GetGCMemoryInfo();
        // Studio keeps two other modes loaded: stop reading ahead well before the process gets large
        return Environment.WorkingSet > 2L << 30 || (info.TotalAvailableMemoryBytes > 0 && GC.GetTotalMemory(false) > info.TotalAvailableMemoryBytes * 0.4);
    }

    /// <summary>The Studio shows another mode: stop reading ahead and drop the world indexes of the other maps. The open map, its
    /// section and the settings stay; other maps are read again when they are opened.</summary>
    public void LetGo()
    {
        prebuild?.Cancel();
        StopLevelList();
        thumbs.Clear();   // location pictures: read again when shown
        MapCellStats.Forget();
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (currentWorld != null && root != null)
        {
            var path = IndexPath(currentWorld);
            keep.Add(path);
            JObject idx;
            lock (jsonCache) idx = jsonCache.TryGetValue(path, out var hit) ? hit.doc : null;
            foreach (var li in (idx?["level_instances"] as JArray ?? new JArray()).OfType<JObject>())
                if ((string)li["world"] is { } w) keep.Add(IndexPath(w));
        }
        int dropped = 0;
        lock (jsonCache)
            foreach (var k in jsonCache.Keys.Where(k => !keep.Contains(k)).ToList()) { jsonCache.Remove(k); dropped++; }
        GC.Collect(2, GCCollectionMode.Forced, false);   // in the background: a blocking one froze the window on every mode switch
    }

    /// <summary>The Studio shows this mode again: read ahead again while there is room.</summary>
    public void Resume()
    {
        if (loadedOnce && locations != null) PrebuildCache();
    }

    /// <summary>A world index (its slim copy), parsed once per change on disk.</summary>
    JObject Cached(string path) => SlimCachedFor(root, path);

    static JObject SlimCachedFor(string dataRoot, string path)
    {
        if (!File.Exists(path)) return null;
        var t = File.GetLastWriteTimeUtc(path);
        lock (jsonCache)
            if (jsonCache.TryGetValue(path, out var hit) && hit.time == t) return hit.doc;
        var doc = SlimIndex(dataRoot, path);   // outside the lock: the background job must not hold up the window
        lock (jsonCache) jsonCache[path] = (t, doc);
        return doc;
    }

    string IndexPath(string world) => IndexPathFor(root, world);

    static string IndexPathFor(string dataRoot, string world) =>
        Path.Combine(dataRoot, Path.GetDirectoryName(world.Replace('/', Path.DirectorySeparatorChar))!, "WW_MapIndex_" + Leaf(world) + ".json");

    void Place(FrameworkElement e, double[] rectCm)
    {
        Canvas.SetLeft(e, rectCm[0] / 100); Canvas.SetTop(e, rectCm[1] / 100);
        e.Width = Math.Max(0.01, (rectCm[2] - rectCm[0]) / 100); e.Height = Math.Max(0.01, (rectCm[3] - rectCm[1]) / 100);
        WorldCanvas.Children.Add(e);
    }

    readonly Dictionary<int, (List<JObject> floors, double[] bounds)> floorGroups = new();
    JObject activeFloor; int levelGroup = -1;
    bool fillingLevels;

    // ------------------------------------------------------------------ Map Level

    /// <summary>Where a level picture is drawn: a 64 x 64 grid of its tile (about 13 m a square), true where some pixel is not transparent. Read once
    /// per picture.</summary>
    readonly Dictionary<string, bool[,]> alphaMasks = new(StringComparer.OrdinalIgnoreCase);
    const int MaskSize = 64;

    bool[,] AlphaMask(string rel)
    {
        if (string.IsNullOrEmpty(rel)) return null;
        if (alphaMasks.TryGetValue(rel, out var m)) return m;
        m = null;
        try
        {
            if (Picture(rel, 256) is { } img)
            {
                var src = new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
                int w = src.PixelWidth, h = src.PixelHeight;
                var px = new byte[w * h * 4];
                src.CopyPixels(px, w * 4, 0);
                m = new bool[MaskSize, MaskSize];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        if (px[(y * w + x) * 4 + 3] > 24) m[Math.Min(MaskSize - 1, x * MaskSize / w), Math.Min(MaskSize - 1, y * MaskSize / h)] = true;
            }
        }
        catch (Exception) { m = null; }
        return alphaMasks[rel] = m;
    }

    /// <summary>How much of a level is drawn inside a rectangle (cm): the count of drawn mask squares there.</summary>
    int DrawnInside(JObject floor, double[] r)
    {
        int n = 0;
        foreach (var t in (floor["tile_entries"] as JArray ?? new JArray()).OfType<JObject>())
        {
            if (t["world_rect"] is not JArray wr || (bool?)t["image_missing"] == true) continue;
            var tr = wr.ToObject<double[]>();
            double x0 = Math.Max(tr[0], r[0]), x1 = Math.Min(tr[2], r[2]), y0 = Math.Max(tr[1], r[1]), y1 = Math.Min(tr[3], r[3]);
            if (x1 <= x0 || y1 <= y0) continue;
            if (AlphaMask((string)t["image_file"]) is not { } m) continue;
            double sx = MaskSize / (tr[2] - tr[0]), sy = MaskSize / (tr[3] - tr[1]);
            // only squares whose centre lies inside the rectangle: a cave just past the edge is not counted
            int ix0 = (int)Math.Ceiling((x0 - tr[0]) * sx - 0.5), ix1 = (int)Math.Floor((x1 - tr[0]) * sx - 0.5);
            int iy0 = (int)Math.Ceiling((y0 - tr[1]) * sy - 0.5), iy1 = (int)Math.Floor((y1 - tr[1]) * sy - 0.5);
            for (int ix = Math.Max(0, ix0); ix <= Math.Min(MaskSize - 1, ix1); ix++)
                for (int iy = Math.Max(0, iy0); iy <= Math.Min(MaskSize - 1, iy1); iy++)
                    if (m[ix, iy]) n++;
        }
        return n;
    }

    static bool IsSurface(JObject f) => f == null || ((int?)f["floor"] ?? 0) == 0;
    static string LevelName(JObject f) => (string)f["name"] ?? (((int?)f["floor"] ?? 0) > 0 ? $"Level {(int?)f["floor"]}" : $"Underground {-((int?)f["floor"] ?? 0)}");

    /// <summary>The levels drawn inside the map section (box or circle bounds, cm), as (group, floor, amount), most first.</summary>
    List<(int group, JObject floor, int n)> LevelsIn(double[] r) =>
        floorGroups.Where(g => g.Value.bounds[0] < r[2] && g.Value.bounds[2] > r[0] && g.Value.bounds[1] < r[3] && g.Value.bounds[3] > r[1])
                   .SelectMany(g => g.Value.floors.Where(f => !IsSurface(f)).Select(f => (group: g.Key, floor: f, n: DrawnInside(f, r))))
                   .Where(x => x.n > 0).OrderByDescending(x => x.n).ToList();

    List<(int group, JObject floor, int n)> levelsHere = new();
    JObject nearbyLevel;

    /// <summary>The Map Level menu and the underground line for the map section; null: no map section.</summary>
    void UpdateLevels(double[] r)
    {
        levelsHere = r == null ? new() : LevelsIn(r);
        nearbyLevel = null;
        if (r != null && levelsHere.Count == 0)
            nearbyLevel = LevelsIn(new[] { r[0] - 20000, r[1] - 20000, r[2] + 20000, r[3] + 20000 }).Select(x => x.floor).FirstOrDefault();
        int g = levelsHere.Count > 0 ? levelsHere[0].group : -1;
        if (activeFloor != null && ((int?)activeFloor["group_id"] ?? 0) != g) ShowFloor(null);
        if (g != levelGroup)
        {
            levelGroup = g;
            fillingLevels = true;
            LevelMenu.Items.Clear();
            if (g >= 0)
            {
                var floors = floorGroups[g].floors.OrderByDescending(f => (int?)f["floor"] ?? 0).ToList();
                var ground = floors.FirstOrDefault(f => ((int?)f["floor"] ?? 0) == 0);
                foreach (var f in floors.Where(f => ((int?)f["floor"] ?? 0) > 0)) LevelMenu.Items.Add(new ComboBoxItem { Content = LevelName(f), Tag = f });
                LevelMenu.Items.Add(new ComboBoxItem { Content = (string)ground?["name"] ?? "Surface", Tag = null });
                foreach (var f in floors.Where(f => ((int?)f["floor"] ?? 0) < 0)) LevelMenu.Items.Add(new ComboBoxItem { Content = LevelName(f), Tag = f });
                LevelMenu.SelectedItem = LevelMenu.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag == null);
            }
            fillingLevels = false;
        }
        LevelRow.Visibility = g >= 0 ? Visibility.Visible : Visibility.Collapsed;
        // the underground line: always there when a map section is
        UndergroundText.Inlines.Clear();
        if (r == null) return;
        var byOrder = levelsHere.OrderBy(x => x.group == g ? 0 : 1).ThenBy(x => x.group).ThenByDescending(x => (int?)x.floor["floor"] ?? 0).ToList();
        var below = byOrder.Where(x => ((int?)x.floor["floor"] ?? 0) < 0).Select(x => LevelName(x.floor)).Distinct().ToList();
        var above = byOrder.Where(x => ((int?)x.floor["floor"] ?? 0) > 0).Select(x => LevelName(x.floor)).Distinct().ToList();
        if (below.Count > 0) UndergroundText.Inlines.Add(new Run("Includes underground: " + string.Join(", ", below.Take(4)) + (below.Count > 4 ? $" and {below.Count - 4} more" : "")));
        else UndergroundText.Inlines.Add(new Run("No underground here") { Foreground = SubText });
        if (above.Count > 0) UndergroundText.Inlines.Add(new Run("\nIncludes upper levels: " + string.Join(", ", above.Take(4))));
        if (nearbyLevel != null)
        {
            var near = nearbyLevel;
            var link = new Hyperlink(new Run(LevelName(near))) { Foreground = new SolidColorBrush(Color.FromRgb(233, 208, 143)), ToolTip = "Show it on the map" };
            link.Click += (_, _) => FrameLevel(near);
            UndergroundText.Inlines.Add(new Run(" · nearby: ") { Foreground = SubText });
            UndergroundText.Inlines.Add(link);
        }
    }

    void FrameLevel(JObject f)
    {
        var rects = (f["tile_entries"] as JArray ?? new JArray()).OfType<JObject>().Where(t => t["world_rect"] is JArray).Select(t => t["world_rect"].ToObject<double[]>()).ToList();
        if (rects.Count == 0) return;
        // the drawn part only: the mask squares that are set
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var t in (f["tile_entries"] as JArray ?? new JArray()).OfType<JObject>().Where(t => t["world_rect"] is JArray))
        {
            var tr = t["world_rect"].ToObject<double[]>();
            if (AlphaMask((string)t["image_file"]) is not { } m) continue;
            double cw = (tr[2] - tr[0]) / MaskSize, ch = (tr[3] - tr[1]) / MaskSize;
            for (int ix = 0; ix < MaskSize; ix++)
                for (int iy = 0; iy < MaskSize; iy++)
                    if (m[ix, iy]) { x0 = Math.Min(x0, tr[0] + ix * cw); y0 = Math.Min(y0, tr[1] + iy * ch); x1 = Math.Max(x1, tr[0] + (ix + 1) * cw); y1 = Math.Max(y1, tr[1] + (iy + 1) * ch); }
        }
        if (x1 <= x0) { x0 = rects.Min(q => q[0]); y0 = rects.Min(q => q[1]); x1 = rects.Max(q => q[2]); y1 = rects.Max(q => q[3]); }
        double pad = Math.Max(x1 - x0, y1 - y0) * 0.3;
        FitTo(new[] { x0 - pad, y0 - pad, x1 + pad, y1 + pad });
    }

    void OnLevelChosen(object sender, SelectionChangedEventArgs e)
    {
        if (fillingLevels || !IsLoaded) return;
        ShowFloor((LevelMenu.SelectedItem as ComboBoxItem)?.Tag as JObject);
    }

    void OnBackToSurface(object sender, RoutedEventArgs e)
    {
        var surface = LevelMenu.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag == null);
        if (surface != null) LevelMenu.SelectedItem = surface; else ShowFloor(null);
    }

    /// <summary>A level over the map, as the game shows it: the surface at 35 %, the level's own pictures on top (display only:
    /// the export holds every level). Null or the ground level: the surface.</summary>
    void ShowFloor(JObject f)
    {
        if (IsSurface(f)) f = null;
        foreach (var x in floorLayer) WorldCanvas.Children.Remove(x);
        floorLayer.Clear();
        activeFloor = f;
        LevelBadge.Visibility = f == null ? Visibility.Collapsed : Visibility.Visible;
        if (f != null) LevelBadgeText.Text = "Showing: " + LevelName(f);
        foreach (var l in labels) l.Visibility = Visibility.Collapsed;
        UpdateLabels();
        if (f == null) return;
        int insertAt = Math.Min(WorldCanvas.Children.Count, (tiles?["tiles"] as JArray)?.Count ?? 0);
        // the surface at 35 %: an ocean-coloured veil at 65 % over the whole map
        var all = (tiles?["tiles"] as JArray ?? new JArray()).OfType<JObject>().Where(t => t["world_rect"] is JArray).Select(t => t["world_rect"].ToObject<double[]>()).ToList();
        if (all.Count > 0)
        {
            var veil = new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(166, Ocean.R, Ocean.G, Ocean.B)), IsHitTestVisible = false };
            Canvas.SetLeft(veil, all.Min(r => r[0]) / 100); Canvas.SetTop(veil, all.Min(r => r[1]) / 100);
            veil.Width = (all.Max(r => r[2]) - all.Min(r => r[0])) / 100; veil.Height = (all.Max(r => r[3]) - all.Min(r => r[1])) / 100;
            WorldCanvas.Children.Insert(insertAt++, veil); floorLayer.Add(veil);
        }
        foreach (var t in (f["tile_entries"] as JArray ?? new JArray()).OfType<JObject>().Where(t => t["world_rect"] is JArray))
        {
            var r = t["world_rect"].ToObject<double[]>();
            FrameworkElement el = (bool?)t["image_missing"] != true && Picture((string)t["image_file"], 256) is { } img
                ? new Image { Source = img, Stretch = Stretch.Fill } : new Rectangle { Fill = MissingFill, Stroke = Brushes.Gray, StrokeThickness = 2 };
            el.IsHitTestVisible = false;
            Canvas.SetLeft(el, r[0] / 100); Canvas.SetTop(el, r[1] / 100); el.Width = (r[2] - r[0]) / 100; el.Height = (r[3] - r[1]) / 100;
            WorldCanvas.Children.Insert(insertAt++, el);
            floorLayer.Add(el);
        }
    }

    // ------------------------------------------------------------------ the MAP SECTION block and the legend

    /// <summary>The game's name for a map section: the nearest place name (object_type 1 mark on the surface) to its centre, with a
    /// compass word when the game uses that name more than once.</summary>
    string SectionNameFor(double[] b) => SectionNameFor(b, tiles, currentWorld);

    readonly Dictionary<int, JObject> tilesById = new();

    /// <summary>The same name for a previous export: its map's tiles file, read once.</summary>
    string SectionNameForExport(JObject h, double[] b)
    {
        string world = (string)h["world"];
        if (string.Equals(world, currentWorld, StringComparison.OrdinalIgnoreCase)) return SectionNameFor(b);
        // manifests list map ids as objects ({ "map_id": 8, ... }); location entries as plain numbers
        var first = (h["map_ids"] as JArray)?.FirstOrDefault();
        int id = first is JObject fo ? (int?)fo["map_id"] ?? 0 : first is JValue fv && fv.Type == JTokenType.Integer ? (int)fv : 0;
        if (!tilesById.TryGetValue(id, out var t)) tilesById[id] = t = id > 0 && root != null ? MapPanelData.Load(MapPanelData.TilesPath(root, id)) : null;
        return SectionNameFor(b, t, world);
    }

    string SectionNameFor(double[] b, JObject tilesDoc, string world)
    {
        double cx = (b[0] + b[2]) / 2, cy = (b[1] + b[3]) / 2;
        var marks = (tilesDoc?["marks"] as JArray ?? new JArray()).OfType<JObject>()
            .Where(m => (int?)m["object_type"] == 1 && m["position"] is JArray p && p.Count >= 2 && ((double)p[0] != 0 || (double)p[1] != 0)
                        && (string)m["title"] is { Length: > 0 } t && !t.Contains("{0}") && ((int?)m["multi_map_floor_id"] ?? 0) == 0)
            // place names (shown close up) before region names (shown zoomed out, placed at the region's middle)
            .Select(m => (title: (string)m["title"], x: (double)m["position"][0], y: (double)m["position"][1],
                          near: !(m["show_range"] is JArray sr && sr.Count >= 2 && (double)sr[1] < 9999))).ToList();
        if (marks.Any(m => m.near)) marks = marks.Where(m => m.near).ToList();
        if (marks.Count == 0) return PlaceName(world, b);
        var best = marks.OrderBy(m => (m.x - cx) * (m.x - cx) + (m.y - cy) * (m.y - cy)).First();
        var same = marks.Where(m => m.title == best.title).ToList();
        if (same.Count < 2) return best.title;
        double mx = same.Average(m => m.x), my = same.Average(m => m.y), dx = best.x - mx, dy = best.y - my;
        string word = Math.Abs(dx) > Math.Abs(dy) ? (dx > 0 ? "East" : "West") : (dy > 0 ? "South" : "North");   // map Y grows southwards
        return $"{word} {best.title}";
    }

    static string Metres(double cm) => (cm / 100).ToString("N0", CultureInfo.InvariantCulture);

    void UpdateSectionBlock(double[] b)
    {
        SectionBlock.Visibility = Visibility.Visible;
        SectionName.Text = SectionNameFor(b);
        SectionSize.Text = mode == Mode.Circle ? $"Ø {Metres(2 * circleRadius)} m" : $"{Metres(b[2] - b[0])} × {Metres(b[3] - b[1])} m";
        SizeRow.Visibility = mode == Mode.Box ? Visibility.Visible : Visibility.Collapsed;
        if (mode == Mode.Box && !WidthBox.IsKeyboardFocusWithin && !DepthBox.IsKeyboardFocusWithin)
        {
            settingSize = true;
            WidthBox.Text = M(b[2] - b[0]); DepthBox.Text = M(b[3] - b[1]);
            settingSize = false;
        }
        UpdateLevels(b);
    }

    void OnSizeTyped(object sender, TextChangedEventArgs e)
    {
        if (settingSize || !IsLoaded || mode != Mode.Box || freeBox == null) return;
        double w = ParseD(WidthBox.Text, -1) * 100, d = ParseD(DepthBox.Text, -1) * 100;
        if (w < 100 || d < 100) return;
        double cx = (freeBox[0] + freeBox[2]) / 2, cy = (freeBox[1] + freeBox[3]) / 2;
        freeBox = new[] { cx - w / 2, cy - d / 2, cx + w / 2, cy + d / 2 };
        AfterTyping();
    }

    void UpdateLegend()
    {
        bool tilesMode = mode == Mode.Cells;
        Visibility V(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        LegendSection.Visibility = V(!tilesMode);
        LegendBand.Visibility = V(!tilesMode && SurroundBox.SelectedIndex != 1);
        LegendTile.Visibility = V(tilesMode && cells.Any(c => c.Grid == "Grid_Landscape"));
        LegendChosen.Visibility = V(tilesMode);
        LegendOlder.Visibility = V(tilesMode && cells.Any(c => c.Grid == "Grid_LegacyLandscape"));
        LegendArea.Visibility = V(tilesMode && cells.Any(c => c.Grid == AreaGrid));
        foreach (var p in terrainPaths) p.Visibility = V(tilesMode);
    }

    void OnMapSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (pendingFit is { } r) FitTo(r);
        UpdateLabels();
    }

    void OnClearedChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || currentMap == null) return;
        var (sx, tx, ty) = (scale.ScaleX, shift.X, shift.Y);
        var keepSel = selected.ToList(); var keepRegion = currentRegion;
        LoadMap(currentMap);
        currentRegion = keepRegion; RegionButton.IsEnabled = currentRegion != null;
        scale.ScaleX = scale.ScaleY = sx; shift.X = tx; shift.Y = ty;
        foreach (var c in cells.Where(c => keepSel.Any(k => k.Name == c.Name && k.World == c.World))) selected.Add(c);
        UpdateLabels(); UpdateAll();
    }
    void OnFit(object sender, RoutedEventArgs e)
    {
        if (cells.Count > 0) FitTo(new[] { cells.Min(c => c.X0), cells.Min(c => c.Y0), cells.Max(c => c.X1), cells.Max(c => c.Y1) });
    }

    double[] pendingFit;   // asked for while the map had no size yet (a hidden page): done once it has one

    void FitTo(double[] rectCm)
    {
        if (MapHost.ActualWidth < 100 || MapHost.ActualHeight < 100) { pendingFit = rectCm; return; }
        pendingFit = null;
        double w = Math.Max(1, (rectCm[2] - rectCm[0]) / 100), h = Math.Max(1, (rectCm[3] - rectCm[1]) / 100);
        double vw = MapHost.ActualWidth, vh = MapHost.ActualHeight;
        double s = Math.Min(vw / w, vh / h) * 0.95;
        scale.ScaleX = scale.ScaleY = s;
        shift.X = vw / 2 - (rectCm[0] + rectCm[2]) / 200 * s;
        shift.Y = vh / 2 - (rectCm[1] + rectCm[3]) / 200 * s;
        UpdateLabels();
    }

    System.Windows.Threading.DispatcherTimer labelTimer;

    /// <summary>While zooming the area names scale with the map; they are re-sized and re-checked for overlaps when the wheel stops.</summary>
    void UpdateLabelsSoon()
    {
        UpdateStrokes();
        if (labelTimer == null)
        {
            labelTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
            labelTimer.Tick += (_, _) => { labelTimer.Stop(); UpdateLabels(); };
        }
        labelTimer.Stop(); labelTimer.Start();
    }

    void UpdateStrokes()
    {
        double t = 1 / Math.Max(1e-6, scale.ScaleX);
        foreach (var o in outlinePaths) o.StrokeThickness = t;
        if (selectionPath != null) selectionPath.StrokeThickness = 1.5 * t;
        foreach (var m in missingShapes) m.StrokeThickness = t;
        foreach (var h in historyShapes.OfType<Shape>()) h.StrokeThickness = 1.5 * t;
        if (rubber != null) rubber.StrokeThickness = 2 * t;
        foreach (var d in boxDecor) d.StrokeThickness = (d.Tag is double k ? k : 2) * t;
        PlaceHandles();
    }

    void UpdateLabels()
    {
        UpdateStrokes();
        double fs = 11 / Math.Max(1e-6, scale.ScaleX);
        // area names only from about 8 m per pixel closer, and only those that do not cover another one
        var shown = new List<Rect>();
        bool close = scale.ScaleX > 0.12;
        int floorId = activeFloor != null ? (int)(long)activeFloor["id"] : 0;
        foreach (var l in labels.OrderByDescending(l => l.Tag is ValueTuple<string, int> t0 && t0.Item1 == "far").ThenBy(l => l.Text.Length))
        {
            var (tier, onFloor) = l.Tag is ValueTuple<string, int> t ? t : ("near", 0);
            l.FontSize = tier == "far" ? 15 / Math.Max(1e-6, scale.ScaleX) : fs;
            var rc = new Rect(Canvas.GetLeft(l), Canvas.GetTop(l), Math.Max(1, l.Text.Length) * l.FontSize * 0.55, l.FontSize * 1.35);
            bool wanted = (tier == "far" ? !close : close) && onFloor == floorId;
            bool show = wanted && !shown.Any(o => o.IntersectsWith(rc));
            if (show) shown.Add(rc);
            l.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    Point ToWorld(Point screen) => new((screen.X - shift.X) / scale.ScaleX * 100, (screen.Y - shift.Y) / scale.ScaleY * 100);   // cm

    void OnMapWheel(object sender, MouseWheelEventArgs e)
    {
        var p = e.GetPosition(MapHost);
        double f = Math.Pow(1.25, e.Delta / 120.0);
        scale.ScaleX *= f; scale.ScaleY *= f;
        shift.X = p.X - (p.X - shift.X) * f; shift.Y = p.Y - (p.Y - shift.Y) * f;
        UpdateLabelsSoon();
    }

    // the box handles, in screen pixels: corners 0-3 (x0y0, x1y0, x1y1, x0y1), edge middles 4-7 (top, right, bottom, left)
    const double HandlePx = 8, GrabPx = 7;

    Point[] HandlePoints(double[] b)
    {
        Point S(double x, double y) => new(x / 100 * scale.ScaleX + shift.X, y / 100 * scale.ScaleY + shift.Y);
        double mx = (b[0] + b[2]) / 2, my = (b[1] + b[3]) / 2;
        return new[] { S(b[0], b[1]), S(b[2], b[1]), S(b[2], b[3]), S(b[0], b[3]), S(mx, b[1]), S(b[2], my), S(mx, b[3]), S(b[0], my) };
    }

    /// <summary>What a press at a screen point would do with the box or circle.</summary>
    (Drag kind, int handle) HitBox(Point p)
    {
        if (mode == Mode.Box && freeBox != null)
        {
            var hp = HandlePoints(freeBox);
            for (int i = 0; i < hp.Length; i++) if ((hp[i] - p).Length <= GrabPx) return (Drag.Resize, i);
            var w = ToWorld(p);
            if (w.X > freeBox[0] && w.X < freeBox[2] && w.Y > freeBox[1] && w.Y < freeBox[3]) return (Drag.Move, -1);
        }
        if (mode == Mode.Circle && circleCentre != null)
        {
            var w = ToWorld(p);
            double d = Math.Sqrt((w.X - circleCentre[0]) * (w.X - circleCentre[0]) + (w.Y - circleCentre[1]) * (w.Y - circleCentre[1]));
            double rimPx = Math.Abs(d - circleRadius) / 100 * scale.ScaleX;
            if (rimPx <= GrabPx) return (Drag.Radius, -1);
            if (d < circleRadius) return (Drag.Move, -1);
        }
        return (Drag.New, -1);
    }

    static Cursor CursorFor(Drag kind, int handle) => kind switch
    {
        Drag.Move => Cursors.SizeAll,
        Drag.Radius => Cursors.SizeNWSE,
        Drag.Resize => handle switch { 0 or 2 => Cursors.SizeNWSE, 1 or 3 => Cursors.SizeNESW, 4 or 6 => Cursors.SizeNS, _ => Cursors.SizeWE },
        _ => Cursors.Cross,
    };

    void OnMapDown(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(MapHost);
        MapHost.CaptureMouse();
        if (e.ChangedButton is MouseButton.Right or MouseButton.Middle) { panStart = p; panOrigin = new Point(shift.X, shift.Y); return; }
        if (e.ChangedButton != MouseButton.Left) return;
        dragStart = p;
        e.Handled = true;
        (drag, dragHandle) = mode == Mode.Cells ? (Drag.New, -1) : HitBox(p);
        dragFrom = mode == Mode.Box ? freeBox?.ToArray() : circleCentre != null ? new[] { circleCentre[0], circleCentre[1], circleRadius } : null;
        if (mode == Mode.Circle && drag == Drag.New)
        {
            var w = ToWorld(p); circleCentre = new[] { w.X, w.Y }; circleRadius = Math.Max(circleRadius, 25200);
            UpdateAll();
        }
    }

    void OnMapLeave(object sender, MouseEventArgs e) => CursorChip.Visibility = Visibility.Collapsed;

    void OnMapMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(MapHost);
        var w = ToWorld(p);
        CursorText.Text = $"X {M(w.X)} m   Y {M(w.Y)} m";
        CursorChip.Visibility = Visibility.Visible;
        if (panStart is { } ps) { shift.X = panOrigin.X + p.X - ps.X; shift.Y = panOrigin.Y + p.Y - ps.Y; PlaceHandles(); return; }
        if (dragStart is not { } ds || e.LeftButton != MouseButtonState.Pressed)
        {   // hover: the cursor says what a press would do
            if (mode != Mode.Cells) { var (k, h) = HitBox(p); MapHost.Cursor = CursorFor(k, h); }
            else MapHost.Cursor = null;
            return;
        }
        var a = ToWorld(ds);
        double dx = w.X - a.X, dy = w.Y - a.Y;
        if (mode == Mode.Circle && circleCentre != null)
        {
            if (drag == Drag.Move && dragFrom != null) circleCentre = new[] { dragFrom[0] + dx, dragFrom[1] + dy };
            else circleRadius = Math.Max(100, Math.Sqrt((w.X - circleCentre[0]) * (w.X - circleCentre[0]) + (w.Y - circleCentre[1]) * (w.Y - circleCentre[1])));
            DrawSelection(); return;
        }
        if (mode == Mode.Box && dragFrom != null && drag is Drag.Move or Drag.Resize)
        {
            var b = dragFrom.ToArray();
            if (drag == Drag.Move) { b[0] += dx; b[2] += dx; b[1] += dy; b[3] += dy; }
            else
            {
                if (dragHandle is 0 or 3 or 7) b[0] = Math.Min(dragFrom[2] - 100, dragFrom[0] + dx);
                if (dragHandle is 1 or 2 or 5) b[2] = Math.Max(dragFrom[0] + 100, dragFrom[2] + dx);
                if (dragHandle is 0 or 1 or 4) b[1] = Math.Min(dragFrom[3] - 100, dragFrom[1] + dy);
                if (dragHandle is 2 or 3 or 6) b[3] = Math.Max(dragFrom[1] + 100, dragFrom[3] + dy);
            }
            freeBox = b;
            DrawSelection(); return;
        }
        if (mode == Mode.Box || (mode == Mode.Cells && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)))
        {
            if (rubber == null)
            {
                rubber = new Rectangle { Stroke = Brushes.White, StrokeThickness = 2 / scale.ScaleX, Fill = SelectedFill, IsHitTestVisible = false };
                WorldCanvas.Children.Add(rubber);
            }
            Canvas.SetLeft(rubber, Math.Min(a.X, w.X) / 100); Canvas.SetTop(rubber, Math.Min(a.Y, w.Y) / 100);
            rubber.Width = Math.Abs(w.X - a.X) / 100; rubber.Height = Math.Abs(w.Y - a.Y) / 100;
        }
    }

    void OnMapUp(object sender, MouseButtonEventArgs e)
    {
        MapHost.ReleaseMouseCapture();
        if (panStart != null) { panStart = null; return; }
        if (dragStart is not { } ds) return;
        dragStart = null;
        e.Handled = true;
        var p = e.GetPosition(MapHost);
        var a = ToWorld(ds); var b = ToWorld(p);
        bool dragged = (p - ds).Length > 4;
        if (rubber != null) { WorldCanvas.Children.Remove(rubber); rubber = null; }
        var kind = drag; drag = Drag.None;
        if (mode == Mode.Cells)
        {
            if (dragged && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {   // every tile the rectangle touches
                double x0 = Math.Min(a.X, b.X), x1 = Math.Max(a.X, b.X), y0 = Math.Min(a.Y, b.Y), y1 = Math.Max(a.Y, b.Y);
                foreach (var c in cells.Where(c => c.X0 < x1 && c.X1 > x0 && c.Y0 < y1 && c.Y1 > y0)) selected.Add(c);
            }
            else if (!dragged) ClickTile(p, b);
        }
        else if (mode == Mode.Box && kind == Drag.New && dragged)
            freeBox = new[] { Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y) };
        UpdateAll();
    }

    /// <summary>Terrain tiles: a click picks the newest tile under it; a click on the same spot again steps to the next one under
    /// it (newer, older, an area without terrain), then to none, then back to the first.</summary>
    void ClickTile(Point screen, Point world)
    {
        var under = cells.Where(c => world.X >= c.X0 && world.X <= c.X1 && world.Y >= c.Y0 && world.Y <= c.Y1)
                         .OrderBy(c => c.Grid == "Grid_Landscape" ? 0 : c.Grid == "Grid_LegacyLandscape" ? 1 : 2).ThenBy(c => c.Area).ToList();
        if (under.Count == 0) return;
        bool sameSpot = !double.IsNaN(lastClick.X) && (screen - lastClick).Length <= 4;
        lastClick = screen;
        if (under.Count == 1 || !sameSpot)
        {
            clickCycle = 0;
            if (!selected.Remove(under[0])) selected.Add(under[0]);
            if (under.Count > 1 && selected.Contains(under[0])) ShowClickNote($"{under.Count} terrain tiles here: the newer one is chosen; click again for the older one");
            return;
        }
        // the same spot: the next one under it
        foreach (var c in under) selected.Remove(c);
        clickCycle = (clickCycle + 1) % (under.Count + 1);
        if (clickCycle < under.Count)
        {
            selected.Add(under[clickCycle]);
            ShowClickNote($"{under.Count} terrain tiles here: " + (under[clickCycle].Grid == "Grid_LegacyLandscape" ? "the older one" : under[clickCycle].Grid == AreaGrid ? "the area without terrain" : "the newer one") + " is chosen");
        }
        else ShowClickNote("none of the tiles here is chosen; click again to start over");
    }

    ToolTip clickNote;
    System.Windows.Threading.DispatcherTimer clickNoteTimer;

    void ShowClickNote(string text)
    {
        clickNote ??= new ToolTip { Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse };
        clickNote.Content = text;
        clickNote.IsOpen = true;
        clickNoteTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        clickNoteTimer.Tick -= CloseClickNote; clickNoteTimer.Tick += CloseClickNote;
        clickNoteTimer.Stop(); clickNoteTimer.Start();
    }

    void CloseClickNote(object sender, EventArgs e) { clickNoteTimer.Stop(); if (clickNote != null) clickNote.IsOpen = false; }

    void OnModeChanged(object sender, RoutedEventArgs e)
    {
        var before = SelectionBox() ?? (mode == Mode.Circle && circleCentre != null
            ? new[] { circleCentre[0] - circleRadius, circleCentre[1] - circleRadius, circleCentre[0] + circleRadius, circleCentre[1] + circleRadius } : null);
        mode = ModeBox?.IsChecked == true ? Mode.Box : ModeCircle?.IsChecked == true ? Mode.Circle : Mode.Cells;
        // the area carries over: a box or circle around what was selected (the chosen tiles stay for when Terrain tiles is back)
        if (before != null && mode == Mode.Box && freeBox == null) freeBox = before;
        if (before != null && mode == Mode.Circle && circleCentre == null)
        {
            circleCentre = new[] { (before[0] + before[2]) / 2, (before[1] + before[3]) / 2 };
            circleRadius = Math.Max(before[2] - before[0], before[3] - before[1]) / 2;
        }
        if (HintText != null) HintText.Text = mode switch
        {
            Mode.Box => "Drag on the map to draw the map section; drag its handles to resize it, or inside it to move it.     Wheel: zoom  ·  right-drag: move the map",
            Mode.Circle => "Click the centre, then drag outwards; drag the rim to change the radius, or inside to move it.     Wheel: zoom  ·  right-drag: move the map",
            _ => "Click a terrain tile to choose it, click the same spot again for an older tile underneath; Shift-drag adds every tile in a rectangle.     Wheel: zoom  ·  right-drag: move the map",
        };
        if (MapHost != null) MapHost.Cursor = null;   // the Box button is checked while the window is still being built
        if (IsLoaded) { UpdateLegend(); UpdateAll(); }
    }

    void OnClearSelection(object sender, RoutedEventArgs e)
    {
        selected.Clear(); freeBox = null; circleCentre = null; plan = null;
        UpdateAll();
    }

    static bool TouchesCircle(Cell c, double cx, double cy, double r)
    {
        double dx = Math.Max(Math.Max(c.X0 - cx, 0), cx - c.X1), dy = Math.Max(Math.Max(c.Y0 - cy, 0), cy - c.Y1);
        return dx * dx + dy * dy < r * r;
    }

    Shape Decor(Shape s, double widthPx, double[] rectCm)
    {
        s.Tag = widthPx; s.IsHitTestVisible = false; s.StrokeThickness = widthPx / Math.Max(1e-6, scale.ScaleX);
        Place(s, rectCm); boxDecor.Add(s);
        return s;
    }

    void DrawSelection()
    {
        if (selectionPath != null) { WorldCanvas.Children.Remove(selectionPath); selectionPath = null; }
        foreach (var d in boxDecor) WorldCanvas.Children.Remove(d);
        boxDecor.Clear();
        foreach (var h in handles) WorldCanvas.Children.Remove(h);
        handles.Clear();
        UpdateLegend();
        // Terrain tiles: the chosen tiles in ivory
        if (mode == Mode.Cells && selected.Count > 0)
        {
            selectionPath = AddOutlines(selected.Select(c => (c.X0, c.Y0, c.X1, c.Y1)), SelectedStroke, SelectedFill, false);
            selectionPath.StrokeThickness = 2.5 / Math.Max(1e-6, scale.ScaleX);
        }
        // the edge band: how far the distant meshes and the terrain ring reach (none when Surroundings is Nothing)
        double band = SurroundBox.SelectedIndex == 1 ? 0 : Math.Max(0, ParseD(RingBox.Text, 1000)) * 100;
        if (mode == Mode.Box && freeBox != null)
        {
            var b = freeBox;
            if (band > 0)
                Decor(new Rectangle { Stroke = BandStroke, StrokeDashArray = new DoubleCollection { 2, 2 } }, 1.5, new[] { b[0] - band, b[1] - band, b[2] + band, b[3] + band });
            Decor(new Rectangle { Stroke = BoxEdgeDark }, 4, b);
            Decor(new Rectangle { Stroke = Brushes.White, Fill = SelectedFill }, 2, b);
            for (int i = 0; i < 8; i++)
            {
                var h = new Rectangle { Fill = Brushes.White, Stroke = BoxEdgeDark, IsHitTestVisible = false };
                WorldCanvas.Children.Add(h); handles.Add(h);
            }
            PlaceHandles();
        }
        if (mode == Mode.Circle && circleCentre != null)
        {
            double cx = circleCentre[0], cy = circleCentre[1], r = circleRadius;
            if (band > 0)
                Decor(new Ellipse { Stroke = BandStroke, StrokeDashArray = new DoubleCollection { 2, 2 } }, 1.5, new[] { cx - r - band, cy - r - band, cx + r + band, cy + r + band });
            Decor(new Ellipse { Stroke = BoxEdgeDark }, 4, new[] { cx - r, cy - r, cx + r, cy + r });
            Decor(new Ellipse { Stroke = Brushes.White, Fill = SelectedFill }, 2, new[] { cx - r, cy - r, cx + r, cy + r });
        }
    }

    /// <summary>The 8 box handles keep their screen size: placed again on zoom and pan.</summary>
    void PlaceHandles()
    {
        if (handles.Count != 8 || freeBox == null) return;
        double s = Math.Max(1e-6, scale.ScaleX), size = HandlePx / s;
        double mx = (freeBox[0] + freeBox[2]) / 2, my = (freeBox[1] + freeBox[3]) / 2;
        var pts = new[] { (freeBox[0], freeBox[1]), (freeBox[2], freeBox[1]), (freeBox[2], freeBox[3]), (freeBox[0], freeBox[3]),
                          (mx, freeBox[1]), (freeBox[2], my), (mx, freeBox[3]), (freeBox[0], my) };
        for (int i = 0; i < 8; i++)
        {
            var h = handles[i];
            h.Width = h.Height = size; h.StrokeThickness = 1.5 / s;
            Canvas.SetLeft(h, pts[i].Item1 / 100 - size / 2); Canvas.SetTop(h, pts[i].Item2 / 100 - size / 2);
        }
    }

    // ------------------------------------------------------------------ previous exports

    List<JObject> history = new();

    void RefreshHistory()
    {
        history = Directory.Exists(OutBox.Text.Trim()) ? MapPanelData.History(OutBox.Text.Trim()) : new List<JObject>();
        HistoryList.Items.Clear();
        string install = WuwaChainExport.GameVersionOfInstall();
        foreach (var h in history.OrderByDescending(h => (string)h["generated"]))
        {
            string ver = (string)h["game_version"];
            bool old = !string.IsNullOrEmpty(install) && !string.IsNullOrEmpty(ver) && ver != install;
            string file = (string)h["file"];
            string place = h["box"] is JArray bx
                ? $"{(string)h["place_name"] ?? SectionNameForExport(h, bx.ToObject<double[]>())} · {Metres((double)bx[2] - (double)bx[0])} × {Metres((double)bx[3] - (double)bx[1])} m"
                : (string)locations?["locations"]?.OfType<JObject>().FirstOrDefault(l => (string)l["level"] == (string)h["root_level"])?["title"] ?? Leaf((string)h["root_level"]);
            string when = DateTime.TryParse((string)h["generated"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture) : "";
            string size = File.Exists(file) ? $"{new FileInfo(file).Length / 1e6:N0} MB" : "file missing";
            var panel = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
            var head = new TextBlock { Text = (old ? "\u26A0 " : "") + place, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            if (old) head.Foreground = Brushes.Orange;
            panel.Children.Add(head);
            panel.Children.Add(new TextBlock { Text = $"{when} · {size} · {Path.GetFileNameWithoutExtension(file)}{(old ? " · older game version" : "")}", FontSize = 12, Foreground = SubText, TextTrimming = TextTrimming.CharacterEllipsis });
            var item = new ListBoxItem { Content = panel, Tag = h, ToolTip = file };
            var menu = new ContextMenu();
            var mi1 = new MenuItem { Header = "Show in folder" }; mi1.Click += (_, _) => ShowInFolder(file); menu.Items.Add(mi1);
            if (h["box"] is JArray)
            {
                var mi2 = new MenuItem { Header = "Select this area again" }; mi2.Click += (_, _) => SelectHistoryArea(h); menu.Items.Add(mi2);
            }
            item.ContextMenu = menu;
            item.MouseDoubleClick += (_, _) => ShowInFolder(file);
            HistoryList.Items.Add(item);
        }
        if (currentMap != null) DrawHistory();
    }

    static void ShowInFolder(string file)
    {
        if (File.Exists(file)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = true });
    }

    /// <summary>A previous export chosen in the list: the folder and viewer buttons act on it.</summary>
    Rectangle historyHighlight;

    void OnHistoryClick(object sender, MouseButtonEventArgs e) => OnHistorySelected(sender, null);   // the selected row clicked again: its area again

    void OnHistorySelected(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryList.SelectedItem is not ListBoxItem { Tag: JObject h }) return;
        if (h["box"] is JArray && currentLocation != null) ProgressText.Text = "That export is a map section: open the Open world tab to select its area again.";
        if (h["box"] is JArray && currentLocation == null)
        {
            if (!string.Equals((string)h["world"], currentWorld, StringComparison.OrdinalIgnoreCase))
                foreach (var ti in TreeItems(MapTree.Items))
                    if (ti.Tag is ValueTuple<JObject, JObject> tg && string.Equals((string)tg.Item1["level"], (string)h["world"], StringComparison.OrdinalIgnoreCase)) { ti.IsSelected = true; break; }
            if (string.Equals((string)h["world"], currentWorld, StringComparison.OrdinalIgnoreCase)) SelectHistoryArea(h);
        }
        lastManifest = (string)h["file"];
        FolderButton.IsEnabled = File.Exists(lastManifest);
        if (h["box"] is JArray bx && string.Equals((string)h["world"], currentWorld, StringComparison.OrdinalIgnoreCase))
            lastViewerLevels = ViewerCells(new MapExportRequest { Box = bx.ToObject<double[]>() });
        else if (h["box"] == null && (string)h["root_level"] is { } rl) lastViewerLevels = new[] { rl };
        else lastViewerLevels = null;
        ViewerButton.IsEnabled = lastViewerLevels is { Length: > 0 };
        ViewerButton.ToolTip = ViewerButton.IsEnabled ? null : "Open the map of this export first";
    }

    void SelectHistoryArea(JObject h)
    {
        if (!string.Equals((string)h["world"], currentWorld, StringComparison.OrdinalIgnoreCase)) { Log("open the map of that export first"); return; }
        var box = h["box"].ToObject<double[]>();
        // the same area again: its cells when it is made of whole landscape cells, else a box
        var exact = cells.Where(c => c.X0 >= box[0] - 1 && c.X1 <= box[2] + 1 && c.Y0 >= box[1] - 1 && c.Y1 <= box[3] + 1 && c.Grid is "Grid_Landscape" or AreaGrid).ToList();
        bool byCells = exact.Count > 0 && Math.Abs(exact.Min(c => c.X0) - box[0]) < 1 && Math.Abs(exact.Max(c => c.X1) - box[2]) < 1
                       && Math.Abs(exact.Min(c => c.Y0) - box[1]) < 1 && Math.Abs(exact.Max(c => c.Y1) - box[3]) < 1;
        if (byCells) { selected.Clear(); foreach (var c in exact) selected.Add(c); ModeCells.IsChecked = true; }
        else { freeBox = box; ModeBox.IsChecked = true; }
        string n = Path.GetFileNameWithoutExtension((string)h["file"]);
        NameBox.Text = n.StartsWith("WW_Map_") ? "" : n;
        UpdateAll();
        var pad = Math.Max(box[2] - box[0], box[3] - box[1]) * 1.5;
        Dispatcher.BeginInvoke(() => FitTo(new[] { box[0] - pad, box[1] - pad, box[2] + pad, box[3] + pad }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    readonly List<UIElement> historyShapes = new();

    void DrawHistory()
    {
        foreach (var x in historyShapes) WorldCanvas.Children.Remove(x);
        historyShapes.Clear();
        foreach (var h in history.Where(h => h["box"] is JArray && string.Equals((string)h["world"], currentWorld, StringComparison.OrdinalIgnoreCase)))
        {
            var r = new Rectangle { Stroke = HistoryStroke, StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 4, 2 }, IsHitTestVisible = false,
                                    ToolTip = Path.GetFileName((string)h["file"]) };
            Place(r, h["box"].ToObject<double[]>());
            r.StrokeThickness = 1.5 / Math.Max(1e-6, scale.ScaleX);
            historyShapes.Add(r);
        }
        LegendHistory.Visibility = historyShapes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ a location

    void OnLocationSelected(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: ListBoxItem { Tag: JObject loc } }) return;
        ShowMapView(false);
        currentLocation = loc;
        BannerImage.Source = Picture((string)loc["banner_file"], 0);
        LocTitle.Text = (string)loc["title"] ?? Leaf((string)loc["level"]);
        LocInfo.ToolTip = $"{loc["level"]}\nmap {string.Join(", ", ((JArray)loc["map_ids"]).Select(x => (string)x))}";
        LocInfo.Text = string.Join(" · ", new[] { (string)loc["kind"] is "sublevels" or "level" ? null : ((string)loc["kind"])?.Replace('_', ' '), string.Join(", ", ((JArray)loc["inst_types"] ?? new JArray()).Select(x => ((string)x).Replace('_', ' '))) }
                                          .Where(x => !string.IsNullOrEmpty(x)));
        LocDesc.Text = (string)loc["description"] ?? "";
        LocDungeons.Text = string.Join("\n", (loc["dungeons"] as JArray ?? new JArray()).OfType<JObject>().Take(40)
            .Select(d => $"{(string)d["title"] ?? "(no title)"} · {(string)d["category"] ?? ((string)d["inst_type_name"])?.Replace('_', ' ')}" +
                         (d["sub_levels"] is JArray sl && sl.Count > 0 ? " · sublevels " + string.Join(", ", sl.Select(x => Leaf((string)x))) : "")).Distinct());
        SublevelPanel.Children.Clear();
        SublevelPanel.Children.Add(new TextBlock { Text = "Reading the level list ...", Opacity = 0.7 });
        if ((string)loc["kind"] != "not_in_game_files") _ = LoadSublevelsAsync((string)loc["level"]);
        UpdateAll();
    }

    Process levelProc;
    readonly Dictionary<string, (bool ok, List<string> lines)> levelLists = new(StringComparer.OrdinalIgnoreCase);

    void StopLevelList() { try { if (levelProc is { HasExited: false }) levelProc.Kill(true); } catch (Exception) { } levelProc = null; }

    async Task LoadSublevelsAsync(string level)
    {
        List<string> lines; bool ok;
        try
        {
            if (levelLists.TryGetValue(level, out var known)) (ok, lines) = known;
            else
            {
                StopLevelList();   // a click on another location replaces the one still being read
                (ok, lines) = await RunCliAsync(new List<string> { "--list-levels", level }, null);
                if (ok) levelLists[level] = (ok, lines);
            }
        }
        catch (Exception e)
        {
            SublevelPanel.Children.Clear();
            SublevelPanel.Children.Add(new TextBlock { Text = "the level list could not be read: " + e.Message, TextWrapping = TextWrapping.Wrap });
            Log("level list: " + e);
            return;
        }
        if (currentLocation == null || (string)currentLocation["level"] != level) return;
        SublevelPanel.Children.Clear();
        var json = lines.LastOrDefault(l => l.StartsWith("["));
        if (!ok || json == null)
        {
            SublevelPanel.Children.Add(new TextBlock { Text = "the level list could not be read (see the log)" });
            foreach (var l in lines.TakeLast(8)) Log(l);
            return;
        }
        var levelList = JArray.Parse(json).OfType<JObject>().ToList();
        string rootWords = LevelWords((string)levelList.FirstOrDefault()?["name"]);
        foreach (var l in levelList)
        {
            bool isRoot = (string)l["streaming"] == "root";
            string kind = (string)l["streaming"] switch { "root" => "the level itself", "always_loaded" => "always there", "dynamic" => "loaded during play", var k => k?.Replace('_', ' ') };
            var row = new StackPanel { Margin = new Thickness(0, 1, 0, 3) };
            row.Children.Add(new TextBlock { Text = LevelWords((string)l["name"], rootWords), FontWeight = FontWeights.SemiBold });
            row.Children.Add(new TextBlock { Text = $"{kind} · {(long?)l["objects"] ?? 0:N0} objects · {(long?)l["meshes"] ?? 0:N0} meshes · {Size((double?)l["bytes"] ?? 0)}", FontSize = 12, Foreground = SubText });
            var cb = new CheckBox { Content = row, IsChecked = true, Tag = (string)l["name"], IsEnabled = !isRoot, DataContext = l,
                                    ToolTip = (isRoot ? "The level itself is always exported\n" : "") + (string)l["path"] };
            cb.Checked += OnOptionChanged; cb.Unchecked += OnOptionChanged;
            SublevelPanel.Children.Add(cb);
        }
        UpdateAll();
    }

    // ------------------------------------------------------------------ the request, the estimate

    System.Windows.Threading.DispatcherTimer typedTimer;

    /// <summary>An option changed: the estimate follows at once, for a typed value after a short pause in the typing.</summary>
    void OnOptionChanged(object sender, EventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is not TextBox) { UpdateAll(); return; }
        AfterTyping();
    }

    /// <summary>Updates the map and the estimate once the typing pauses.</summary>
    void AfterTyping()
    {
        if (typedTimer == null)
        {
            typedTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            typedTimer.Tick += (_, _) => UpdateAll();   // UpdateAll stops the timer
        }
        typedTimer.Stop(); typedTimer.Start();
    }

    /// <summary>True while the panel shows a map section's numbers: they stay, dimmed, until the next ones are worked out.</summary>
    bool estimateShown;

    void ClearEstimate()
    {
        estimateShown = false; EstimateBody.Opacity = 1;
        EstimateWarn.Visibility = Visibility.Collapsed; FitButton.Visibility = Visibility.Collapsed;
        StatsButton.Visibility = Visibility.Collapsed; EstimateNote.Visibility = Visibility.Collapsed;
    }

    /// <summary>The file name changes only the command: the estimate stays as it is while typing.</summary>
    void OnNameTyped(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded && !loading) CommandBox.Text = BuildRequest()?.CommandLine() ?? "Select an area first.";
    }

    double[] SelectionBox()
    {
        if (mode == Mode.Cells && selected.Count > 0)
            return new[] { selected.Min(c => c.X0), selected.Min(c => c.Y0), selected.Max(c => c.X1), selected.Max(c => c.Y1) };
        if (mode == Mode.Box) return freeBox;
        return null;
    }

    MapExportRequest BuildRequest()
    {
        var r = new MapExportRequest
        {
            NoAssets = AssetsCheck.IsChecked != true,
            Out = OutBox.Text.Trim(),
            MapData = root,   // the world indexes (without them every export reads the whole world from the paks first) and the shared lists
        };
        if (currentLocation != null)
        {
            r.Level = (string)currentLocation["level"]; r.Location = true;
            if (!string.IsNullOrWhiteSpace(NameBox.Text)) r.Name = NameBox.Text.Trim();
            var boxes = SublevelPanel.Children.OfType<CheckBox>().ToList();
            if (boxes.Any(b => b.IsChecked != true)) r.Levels = boxes.Where(b => b.IsChecked == true && b.IsEnabled).Select(b => (string)b.Tag).ToArray();
            return r;
        }
        if (currentMap == null) return null;
        r.Level = currentWorld;
        var box = SelectionBox();
        if (box != null) r.Box = box;
        else if (mode == Mode.Circle && circleCentre != null) { r.Center = circleCentre; r.Radius = circleRadius; }
        else return null;
        double ring = ParseD(RingBox.Text, 1000);
        int sur = SurroundBox.SelectedIndex;
        r.FarRingM = sur == 1 ? 0 : ring;
        r.LandscapeRingM = sur >= 2 ? ring : 0;
        r.RegionTerrainM = sur == 3 ? 8 : 0;
        double fv = ParseD(FoliageValueBox.Text, 4);
        r.Foliage = FoliageBox.SelectedIndex switch
        {
            1 => "thin:" + Math.Max(1, (int)fv).ToString(CultureInfo.InvariantCulture),
            2 => "near:" + (fv * 100).ToString("0", CultureInfo.InvariantCulture),
            3 => "none",
            _ => "all",
        };
        r.AllLods = LodBox.SelectedIndex == 0;
        r.MaxTexture = TextureBox.SelectedIndex switch { 1 => 0, 2 => 1024, _ => 2048 };
        r.StartState = StateBox.SelectedIndex == 1;
        r.NoAnimated = AnimatedCheck.IsChecked != true;
        r.NoPlaceholders = PlaceholderCheck.IsChecked != true;
        r.Entities = EntityCheck.IsChecked == true;
        r.Marks = MarkCheck.IsChecked == true;
        var layers = LayersBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (layers.Length > 0) r.DataLayers = layers;
        r.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? DefaultName(r) : NameBox.Text.Trim();
        r.PlaceName = SectionNameFor(r.Box ?? new[] { r.Center[0] - r.Radius, r.Center[1] - r.Radius, r.Center[0] + r.Radius, r.Center[1] + r.Radius });
        return r;
    }

    string DefaultName(MapExportRequest r)
    {
        double[] b = r.Box ?? (r.Center != null ? new[] { r.Center[0] - r.Radius, r.Center[1] - r.Radius } : new double[2]);
        string region = (string)currentRegion?["main_area"] ?? Leaf(currentRegion != null ? (string)currentRegion["world"] : currentWorld);
        region = Regex.Replace(region ?? "map", "[^A-Za-z0-9]+", "");
        return $"{region}_X{M(b[0])}_Y{M(b[1])}";
    }

    void UpdateAll()
    {
        typedTimer?.Stop();
        if (loading) return;
        DrawSelection();
        var r = BuildRequest();
        CommandBox.Text = r?.CommandLine() ?? "Select an area first.";
        estimateBlocks = false;
        ExportButton.IsEnabled = r != null && job == null && child == null;   // also while queued or starting: a second click would replace the waiting job
        UpdatePartButton();
        // the controls that only matter for some choices
        RingBox.IsEnabled = SurroundBox.SelectedIndex != 1;
        FoliageValueRow.IsEnabled = FoliageBox.SelectedIndex is 1 or 2;
        FoliageValueLabel.Text = FoliageBox.SelectedIndex == 2 ? "Radius (m)" : "Keep 1 in";
        AdonisUI.Extensions.WatermarkExtension.SetWatermark(NameBox, currentLocation != null ? "named after the location; type to add to the name"
            : r != null && currentMap != null ? DefaultName(r) : "named after the selection");
        if (currentLocation != null)
        {
            SelectionText.Text = "Location: " + LocTitle.Text; SectionBlock.Visibility = Visibility.Collapsed;
            ClearEstimate();
            LocationEstimate();
            return;
        }
        if (r == null)
        {
            SectionBlock.Visibility = Visibility.Collapsed; UpdateLevels(null);
            SelectionText.Text = currentMap == null ? "Choose a map on the left, or a location." : "Nothing selected yet: " + (mode switch
            {
                Mode.Box => "drag a box on the map.", Mode.Circle => "click a centre on the map.", _ => "click terrain tiles on the map.",
            });
            EstimateMain.Text = currentMap == null ? "Nothing chosen yet" : "Nothing selected yet";
            EstimateSub.Text = currentMap == null ? "Pick a map on the left; its size and memory show here." : "Choose a map section to see the size and memory an export needs.";
            EstimateText.Text = "";
            ClearEstimate();
            return;
        }
        double[] b = r.Box ?? new[] { r.Center[0] - r.Radius, r.Center[1] - r.Radius, r.Center[0] + r.Radius, r.Center[1] + r.Radius };
        SelectionText.Text = (mode == Mode.Cells ? $"{selected.Count} terrain tile(s): " : "") + $"X {M(b[0])} .. {M(b[2])} m, Y {M(b[1])} .. {M(b[3])} m";
        UpdateSectionBlock(b);
        Estimate(r, b);
    }

    int estimateSeq;
    int thinToFit;

    List<HashSet<Cell>> plan;

    /// <summary>The "Select part" button: the next part of the plan after the one selected (the first when the whole selection is shown).</summary>
    void UpdatePartButton()
    {
        if (plan != null && mode == Mode.Cells && selected.Count > 0 && !plan.Any(pp => pp.SetEquals(selected)) && !selected.SetEquals(plan.SelectMany(x => x)))
            plan = null;   // a new selection: the plan is worked out again by the estimate
        int at = plan?.FindIndex(pp => pp.SetEquals(selected)) ?? -1;
        int next = at + 1;
        bool show = plan != null && mode == Mode.Cells && selected.Count > 0 && next < plan.Count;
        PartButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            PartButton.Content = $"Select part {next + 1} of {plan.Count} ({plan[next].Count} cells)";
            PartButton.Tag = next;
        }
    }

    void OnSelectPart(object sender, RoutedEventArgs e)
    {
        if (plan == null || PartButton.Tag is not int k || k >= plan.Count) return;
        var part = plan[k];
        selected.Clear();
        foreach (var c in part) selected.Add(c);
        // the parts' files belong together: the whole selection's name with the part number
        var all = plan.SelectMany(x => x).ToList();
        var whole = new MapExportRequest { Box = new[] { all.Min(c => c.X0), all.Min(c => c.Y0), all.Max(c => c.X1), all.Max(c => c.Y1) } };
        NameBox.Text = $"{DefaultName(whole)}_part{k + 1}of{plan.Count}";
        UpdateAll();
        double[] b = { part.Min(c => c.X0), part.Min(c => c.Y0), part.Max(c => c.X1), part.Max(c => c.Y1) };
        double pad = Math.Max(b[2] - b[0], b[3] - b[1]) * 0.3;
        FitTo(new[] { b[0] - pad, b[1] - pad, b[2] + pad, b[3] + pad });
    }

    void OnThinToFit(object sender, RoutedEventArgs e)
    {
        if (thinToFit < 2) return;
        FoliageValueBox.Text = thinToFit.ToString(CultureInfo.InvariantCulture);
        FoliageBox.SelectedIndex = 1;
        UpdateAll();
    }
    bool estimateBlocks;

    /// <summary>The estimate, worked out in the background; only the latest selection's result is shown.</summary>
    async void Estimate(MapExportRequest r, double[] box)
    {
        int seq = ++estimateSeq;
        if (child == null) { Bar.IsIndeterminate = true; Bar.Visibility = Visibility.Visible; }
        // the numbers shown stay until the new ones are there, so the options below keep their place
        if (estimateShown) EstimateBody.Opacity = 0.5;
        else { ClearEstimate(); EstimateMain.Text = "Working it out ..."; EstimateSub.Text = ""; EstimateText.Text = ""; }
        var states = States();
        string rt = root, world = currentWorld, ver = indexVersion;
        MapCellStats.Estimate est; int missing;
        // with the meshes not on disk yet under the output folder: thousands of files to look for
        try { (est, missing) = await Task.Run(() => { var x = MapCellStats.For(rt, world, ver, box, null, r.StartState ? states["start state"] : null, states, r.Center != null ? r.Radius : 0); return (x, x.MeshList.Count(m => !File.Exists(Path.Combine(r.Out, m.Replace('/', Path.DirectorySeparatorChar) + (r.AllLods ? "_lods.uemodel" : ".uemodel"))))); }); }
        catch (Exception e) { if (seq == estimateSeq) { Bar.IsIndeterminate = false; Bar.Visibility = Visibility.Collapsed; ClearEstimate(); EstimateMain.Text = "No estimate"; EstimateSub.Text = e.Message; EstimateText.Text = ""; } return; }
        if (seq != estimateSeq) return;
        estimateShown = true; EstimateBody.Opacity = 1;
        if (child == null) { Bar.IsIndeterminate = false; Bar.Visibility = Visibility.Collapsed; }
        try
        {
            var sb = new StringBuilder();
            long inst = est.Instances;
            string fol = r.Foliage;
            if (fol.StartsWith("thin:")) inst = est.Instances / Math.Max(1, int.Parse(fol.Substring(5), CultureInfo.InvariantCulture));
            else if (fol.StartsWith("near:"))
            {
                double rr = ParseD(fol.Substring(5), 0), area = (box[2] - box[0]) * (box[3] - box[1]);
                inst = (long)(est.Instances * Math.Min(1, Math.PI * rr * rr / Math.Max(1, area)));
            }
            else if (fol == "none") inst = 0;
            sb.AppendLine($"Level parts read: {est.Cells:N0}");
            sb.AppendLine($"Placed objects: {est.Actors:N0} ({est.Components:N0} pieces, {est.FastGeo:N0} merged)");
            sb.AppendLine($"Foliage instances: {inst:N0}{(inst != est.Instances ? $" of {est.Instances:N0}" : "")}");
            sb.AppendLine("Lights: " + string.Join(" · ", est.LightsByState.Select(x => $"{x.Key} {x.Value:N0}")));
            sb.AppendLine($"Different meshes: {est.UniqueMeshes:N0}");
            sb.AppendLine($"Placement file: {est.ManifestMb:N0} MB");
            // assets not on disk yet: about their size and their textures'
            string outRoot = r.Out;
            double mb = missing * ((r.AllLods ? 0.2 : 0.1) + (r.MaxTexture == 1024 ? 0.7 : 0.87));
            if (!r.NoAssets) sb.AppendLine($"New meshes and textures: about {mb:N0} MB ({missing:N0} meshes not exported yet)");
            double Peak(long i) => Math.Round((MapCellStats.MemBaseGb + MapCellStats.MemPerMInstancesGb * i / 1e6 + MapCellStats.MemPerKCellsGb * est.Cells / 1000.0) * MapCellStats.MemMargin, 1);
            double peak = inst == est.Instances ? est.PeakGb : Peak(inst);
            sb.AppendLine($"Memory at the peak: {peak:N1} GB");
            if (r.FarRingM > 0 || r.LandscapeRingM > 0) sb.AppendLine("The distant meshes and the terrain ring are not counted.");
            var warn = new List<string>();
            double limit = MemoryGuard.DefaultLimitGb, fixedGb = MapCellStats.MemBaseGb * MapCellStats.MemMargin;
            thinToFit = 0;
            if (peak > limit)
            {
                int parts = (int)Math.Ceiling((peak - fixedGb) / Math.Max(0.1, limit - fixedGb));
                // a plan of parts that each fit: the selected cells in strips from west to east
                if (mode == Mode.Cells && selected.Count >= parts && (plan == null || !plan.Any(pp => pp.SetEquals(selected))))
                {
                    var order = selected.OrderBy(c => Math.Round(c.X0)).ThenBy(c => c.Y0).ToList();
                    int per = (int)Math.Ceiling(order.Count / (double)parts);
                    plan = Enumerable.Range(0, parts).Select(k => order.Skip(k * per).Take(per).ToHashSet()).Where(pp => pp.Count > 0).ToList();
                    UpdatePartButton();
                }
                double instMax = (limit / MapCellStats.MemMargin - MapCellStats.MemBaseGb - MapCellStats.MemPerKCellsGb * est.Cells / 1000.0) * 1e6 / MapCellStats.MemPerMInstancesGb;
                if (instMax > 1000 && est.Instances > instMax) thinToFit = (int)Math.Ceiling(est.Instances / instMax * 1.05);
                warn.Add($"Needs about {peak:N1} GB of memory, over the {limit:F0} GB limit. About 1/{parts} of this selection fits: export it in {parts} parts" +
                         (thinToFit > 1 ? ", or thin the foliage." : "."));
            }
            try
            {
                var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(outRoot))!).AvailableFreeSpace / 1e6;
                if (free < est.ManifestMb + (r.NoAssets ? 0 : mb)) warn.Add($"Only {free:N0} MB free on the output drive.");
            }
            catch (Exception) { }
            double total = est.ManifestMb + (r.NoAssets ? 0 : mb);
            EstimateMain.Text = $"{(total >= 1000 ? (total / 1000).ToString("N1") + " GB" : total.ToString("N0") + " MB")} on disk  ·  {peak:N1} GB memory";
            FitButton.Visibility = thinToFit > 1 ? Visibility.Visible : Visibility.Collapsed;
            FitButton.Content = $"Thin foliage to fit (keep 1 in {thinToFit})";
            EstimateSub.Text = $"{est.Actors:N0} objects · {inst:N0} foliage instances · {est.UniqueMeshes:N0} meshes" +
                               (r.NoAssets ? "" : missing > 0 ? $" ({missing:N0} not exported yet)" : " (all exported before)");
            EstimateWarn.Text = string.Join("\n", warn);
            EstimateWarn.Visibility = warn.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            estimateBlocks = warn.Count > 0;
            ExportButton.IsEnabled = child == null && !estimateBlocks;
            var missingStats = est.Notes.Where(n => n.StartsWith("no index or stats")).ToList();
            StatsButton.Visibility = missingStats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EstimateNote.Visibility = StatsButton.Visibility;
            if (missingStats.Count > 0)
            {
                // the time for the areas still to count only
                long n = worlds.Where(w => missingStats.Any(m => m.Contains(w.world, StringComparison.OrdinalIgnoreCase)))
                               .Sum(w => (long)((w.index["counts"]?["level_cells"] as JValue)?.Value<long>() ?? 0));
                double min = Math.Max(1, n * 0.032 / 60);
                EstimateNote.Text = $"\u26A0 Parts of {missingStats.Count} of this map's areas are not counted yet, so the numbers may be low.";
                StatsButton.Content = $"Count this map's parts (about {min:N0} min)";
            }
            if (est.Cells == 0 && missingStats.Count > 0)
            {   // nothing counted under the selection: no numbers rather than a base value and zeros
                EstimateMain.Text = "Not counted yet";
                EstimateSub.Text = "The cells here have no counts yet, so there is no estimate. Counting runs in the background; the panel stays usable.";
                EstimateNote.Visibility = Visibility.Collapsed;
                EstimateWarn.Visibility = Visibility.Collapsed; FitButton.Visibility = Visibility.Collapsed;
                estimateBlocks = false; ExportButton.IsEnabled = child == null;
                sb.Clear().AppendLine("No cell counts for the areas under the selection.");
            }
            EstimateText.Text = sb.ToString();
        }
        catch (Exception e) { EstimateText.Text = "no estimate: " + e.Message; }
    }

    /// <summary>A location's estimate from the ticked levels: their size in the game files and the meshes they place.</summary>
    void LocationEstimate()
    {
        var boxes = SublevelPanel.Children.OfType<CheckBox>().Where(b => b.IsChecked == true && b.DataContext is JObject).Select(b => (JObject)b.DataContext).ToList();
        if (boxes.Count == 0) { EstimateMain.Text = "The whole location"; EstimateSub.Text = "Reading its levels ..."; LevelSummary.Text = ""; return; }
        long objects = boxes.Sum(l => (long?)l["objects"] ?? 0), meshes = boxes.Sum(l => (long?)l["meshes"] ?? 0);
        double levelMb = boxes.Sum(l => (double?)l["bytes"] ?? 0) / 1e6;
        double disk = objects * 0.0012 + (AssetsCheck.IsChecked == true ? meshes * 1.07 : 0);
        double mem = Math.Round((MapCellStats.MemBaseGb + objects / 1e6 * 2) * MapCellStats.MemMargin, 1);
        EstimateMain.Text = $"about {(disk >= 1000 ? (disk / 1000).ToString("N1") + " GB" : Math.Max(1, disk).ToString("N0") + " MB")} on disk  ·  {mem:N1} GB memory";
        int all = SublevelPanel.Children.OfType<CheckBox>().Count();
        EstimateSub.Text = $"{boxes.Count} of {all} levels · {objects:N0} objects · up to {meshes:N0} meshes";
        LevelSummary.Text = $"{boxes.Count} of {all} levels ticked · {objects:N0} objects · {Size(levelMb * 1e6)} of level data";
        EstimateText.Text = $"Level data in the game files: {Size(levelMb * 1e6)}\nThe file is named after the level; a file name adds to it.\nMeshes shared between levels are counted once per level, so the size is an upper bound.";
    }

    static string Size(double bytes) => bytes >= 1e6 ? $"{bytes / 1e6:N1} MB" : $"{Math.Max(1, bytes / 1e3):N0} KB";

    /// <summary>A level name in plain words: "Instance_JiaoTing_01_Light" gives "JiaoTing 01, lighting".</summary>
    static string LevelWords(string name, string baseName = null)
    {
        string n = Regex.Replace(name ?? "", "^(InstanceTree|Instance|instance)_", "");
        string role = null;
        foreach (var (k, v) in new[] { ("_Light", "lighting"), ("_Audio", "sound"), ("_Effect", "effects"), ("_Fx", "effects") })
            if (n.EndsWith(k, StringComparison.OrdinalIgnoreCase)) { n = n.Substring(0, n.Length - k.Length); role = v; }
        foreach (var (k, v) in new[] { ("NPC_", "characters"), ("Quest_", "quest objects"), ("Light_", "lighting"), ("Audio_", "sound") })
            if (n.StartsWith(k, StringComparison.OrdinalIgnoreCase)) { n = n.Substring(k.Length); role = v; }
        n = Regex.Replace(n, @"(_\d+){2,}$", "");          // version digits ("JiaoTing01_2_0")
        n = Regex.Replace(n, @"([A-Za-z])(\d)", "$1 $2");   // "JiaoTing01" -> "JiaoTing 01"
        n = n.Replace('_', ' ').Trim();
        if (baseName != null && n.StartsWith(baseName, StringComparison.OrdinalIgnoreCase)) n = baseName + n.Substring(baseName.Length);
        return role == null ? n : $"{n}, {role}";
    }

    /// <summary>The states of the current map from its indexes: the start state (layers that start Activated, without editor layers),
    /// day (+ DayTime), night (+ Night).</summary>
    Dictionary<string, HashSet<string>> States()
    {
        var start = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, layers, index) in worlds)
        {
            foreach (var l in layers) start.Add(l);
            foreach (var d in (index["data_layers"] as JArray ?? new JArray()).OfType<JObject>())
                if (((string)d["initial_runtime_state"] ?? "").EndsWith("Activated") && !((string)d["name"]).Contains("DataLayerEditor_"))
                    start.Add((string)d["name"]);
        }
        var day = new HashSet<string>(start) { "DLIWA_DataLayerRuntime_DayTime" };
        var night = new HashSet<string>(start) { "DLIWA_DataLayerRuntime_Night" };
        return new Dictionary<string, HashSet<string>> { ["start state"] = start, ["day"] = day, ["night"] = night };
    }

    // ------------------------------------------------------------------ running the exporter

    /// <summary>The exporter's config, given on its standard input: the game folder and the keys FModel uses.</summary>
    static string Config()
    {
        var dir = UserSettings.Default.CurrentDir;
        string game = dir?.GameDirectory ?? UserSettings.Default.GameDirectory;
        string paks = Directory.Exists(Path.Combine(game ?? "", "Content", "Paks")) ? Path.Combine(game, "Content", "Paks") : game;
        var keys = dir?.AesKeys;
        return new JObject
        {
            ["paks"] = paks, ["mainKey"] = keys?.MainKey,
            ["dynamic"] = new JArray((keys?.DynamicKeys ?? new()).Select(k => new JObject { ["guid"] = k.Guid, ["key"] = k.Key })),
        }.ToString(Newtonsoft.Json.Formatting.None);
    }

    static string Oodle()
    {
        foreach (var n in new[] { CUE4Parse.Compression.OodleHelper.OODLE_NAME_CURRENT, CUE4Parse.Compression.OodleHelper.OODLE_NAME_OLD })
        {
            string f = Path.Combine(UserSettings.Default.OutputDirectory, ".data", n);
            if (File.Exists(f)) return f;
        }
        return null;
    }

    /// <summary>Runs the exporter with these arguments (config on stdin); progress lines go to the bar, the rest to the log.</summary>
    async Task<(bool ok, List<string> lines)> RunCliAsync(List<string> args, Action<string> onLine)
    {
        var lines = new List<string>();
        if (!File.Exists(CliPath)) { Log("The exporter is missing: " + CliPath); return (false, lines); }
        try
        {   // the native helper (animation decoding) beside the exporter
            string nat = Path.Combine(AppContext.BaseDirectory, "CUE4Parse-Natives.dll"), dst = Path.Combine(Path.GetDirectoryName(CliPath)!, "CUE4Parse-Natives.dll");
            if (File.Exists(nat) && !File.Exists(dst)) File.Copy(nat, dst);
        }
        catch (IOException) { }
        var psi = new ProcessStartInfo(CliPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("--config"); psi.ArgumentList.Add("-");
        if (Oodle() is { } o) { psi.ArgumentList.Add("--oodle"); psi.ArgumentList.Add(o); }
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = Process.Start(psi);
        if (p == null) return (false, lines);
        if (onLine != null) childId = p.Id;
        if (onLine != null) child = p;            // known at once, so Cancel stops it even before the first line
        else levelProc = p;                       // the level list: one at a time, stopped when the mode is left
        await p.StandardInput.WriteAsync(Config());
        p.StandardInput.Close();
        Task Read(StreamReader sr) => Task.Run(async () =>
        {
            string l;
            while ((l = await sr.ReadLineAsync()) != null)
            {
                lock (lines) lines.Add(l);
                var copy = l;
                if (onLine != null) await Dispatcher.InvokeAsync(() => onLine(copy));
            }
        });
        var readers = new[] { Read(p.StandardOutput), Read(p.StandardError) };
        await p.WaitForExitAsync();
        await Task.WhenAll(readers);   // every line is in (the last ones name the written file) before the result is judged
        if (onLine != null) child = null; else if (levelProc == p) levelProc = null;
        if (p.ExitCode != 0) Log($"the exporter ended with code {p.ExitCode}");
        return (p.ExitCode == 0, lines);
    }

    async void OnExport(object sender, RoutedEventArgs e)
    {
        var r = BuildRequest();
        if (r == null) return;
        ExportButton.IsEnabled = false; CancelButton.IsEnabled = true; FolderButton.IsEnabled = false; ViewerButton.IsEnabled = false;
        if (WuwaExportQueue.Busy) ProgressText.Text = "Waiting in the export queue…";
        job = WuwaExportQueue.Add("Map export", SectionName.Text is { Length: > 0 } sn ? sn : "map area", () => OnCancel(null, null));
        await job.WaitTurnAsync();   // job is set while it waits, so Cancel takes it out of the queue
        if (job.State == WuwaJobState.Cancelled) { ProgressText.Text = "Taken out of the export queue."; CancelButton.IsEnabled = false; ExportButton.IsEnabled = !estimateBlocks; job = null; return; }
        var state = WuwaJobState.Failed; string folder = null, select = null;
        try
        {
        LogBox.Clear(); Bar.Value = 0; lastManifest = null; ProgressText.Text = "Starting the exporter…"; Bar.IsIndeterminate = false; Bar.Visibility = Visibility.Visible;
        Log(r.CommandLine());
        var took = Stopwatch.StartNew();
        var args = r.Args(); args.Add("--progress");
        newFiles = Path.Combine(Path.GetTempPath(), $"wuwa_map_export_{Environment.ProcessId}_{DateTime.Now:HHmmssfff}.txt"); newFilesRoot = r.Out;
        args.Add("--list-new-files"); args.Add(newFiles);
        var (ok, lines) = await RunCliAsync(args, line =>
        {
            var m = Regex.Match(line, @"^progress: (\w+) (\d+)/(\d+)");
            if (m.Success)
            {
                double f = double.Parse(m.Groups[2].Value) / Math.Max(1, double.Parse(m.Groups[3].Value));
                Bar.Value = m.Groups[1].Value == "assets" ? 0.5 + f / 2 : f / 2;
                ProgressText.Text = $"{(m.Groups[1].Value == "assets" ? "Exporting assets" : "Reading cells")}: {m.Groups[2].Value} / {m.Groups[3].Value}";
                job?.Report(Bar.Value);
                return;
            }
            Log(line);
            var mm = Regex.Match(line, @"-> (.+?\.json) \(");
            if (line.StartsWith("map:") && mm.Success) lastManifest = mm.Groups[1].Value;
        });
        CancelButton.IsEnabled = false; ExportButton.IsEnabled = !estimateBlocks;
        bool stopped = lines.Any(l => l.Contains("stopped: memory"));
        // the exporter ends with code 1 when an asset could not be written (e.g. one the level references that is not in the
        // game files); the export itself is complete when its file was written
        int assetErrors = lines.Count(l => l.StartsWith("map: ERROR"));
        bool good = !stopped && !cancelled && lastManifest != null && File.Exists(lastManifest);
        if (good)
        {
            Bar.Value = 1;
            long size = new FileInfo(lastManifest).Length;
            ProgressText.Text = $"Last export: {Path.GetFileNameWithoutExtension(lastManifest)} · {size / 1e6:N0} MB · {DateTime.Now:HH:mm} · took {(int)took.Elapsed.TotalMinutes} min {took.Elapsed.Seconds:00} s" +
                                (ok ? "" : $" · {(assetErrors > 0 ? assetErrors.ToString(CultureInfo.InvariantCulture) : "some")} asset{(assetErrors == 1 ? "" : "s")} not written, see the log");
            if (lines.Any(l => l.StartsWith("map data: older", StringComparison.Ordinal))) ProgressText.Text += " · the map lists are older than the game: press Build map data";
            if (!ok) LogExpander.IsExpanded = true;
            FolderButton.IsEnabled = true; ViewerButton.IsEnabled = true;
            lastViewerLevels = r.Location ? new[] { r.Level } : ViewerCells(r);
            RefreshHistory();
        }
        else
        {
            ProgressText.Text = stopped ? "Stopped: the memory limit was reached. Choose fewer cells." : cancelled ? "Cancelled." : "The export failed: see the log below.";
            if (!cancelled) LogExpander.IsExpanded = true;
        }
        state = good ? WuwaJobState.Done : cancelled ? WuwaJobState.Cancelled : WuwaJobState.Failed;
        folder = good ? Path.GetDirectoryName(lastManifest) : null;
        select = good ? lastManifest : null;
        Bar.Visibility = Visibility.Collapsed;   // the summary line stays; a full bar would keep the theme's animation running
        }
        catch (Exception x)
        {
            ProgressText.Text = $"The export failed: {x.GetType().Name}: {x.Message}";
            Log(ProgressText.Text);
            LogExpander.IsExpanded = true;
            Bar.Visibility = Visibility.Collapsed;
        }
        finally
        {
            if (cancelled)
            {   // a cancelled export leaves nothing behind: the files it created go, those that were there before stay
                ProgressText.Text = "Cancelled. Removing the files it wrote…";
                var (gone, kept) = await Task.Run(RemoveNewFiles);
                ProgressText.Text = $"Cancelled. {gone:N0} new files removed" + (kept > 0 ? $", {kept:N0} could not be removed." : ".");
                Log(ProgressText.Text);
            }
            else if (newFiles != null) { try { File.Delete(newFiles); } catch (IOException) { } newFiles = null; }
            // always hand the queue back, or every later export would wait for this one until FModel restarts
            WuwaExportQueue.Finish(job, state, ProgressText.Text, folder, select);
            job = null;
            cancelled = false;
            CancelButton.IsEnabled = false; ExportButton.IsEnabled = !estimateBlocks;
        }
    }

    bool cancelled, loadedOnce;
    string newFiles, newFilesRoot;   // the running export's list of the files it creates
    int childId;

    (int removed, int failed) RemoveNewFiles()
    {
        var list = System.Threading.Interlocked.Exchange(ref newFiles, null);
        try { return list == null ? (0, 0) : AtomicFile.Undo(list, newFilesRoot, childId); }
        catch (Exception) { return (0, 1); }
    }

    /// <summary>The Studio closes: keep the folders and map, stop the exporter.</summary>
    public void Shutdown()
    {
        FModel.ViewModels.WuwaSettings.Set("map_export", new JObject { ["data"] = DataRootBox.Text.Trim(), ["out"] = OutBox.Text.Trim(), ["map"] = currentWorld });
        prebuild?.Cancel();
        try { if (child is { HasExited: false }) { child.Kill(true); child.WaitForExit(5000); RemoveNewFiles(); } } catch (Exception) { }
        StopLevelList();
    }

    WuwaExportJob job;

    void OnCancel(object sender, RoutedEventArgs e)
    {
        if (job?.State == WuwaJobState.Waiting) { WuwaExportQueue.Cancel(job); return; }
        cancelled = true;
        try { child?.Kill(true); } catch (Exception) { }
        Log("cancelled: the exporter was stopped");
    }

    void OnShowFolder(object sender, RoutedEventArgs e)
    {
        if (lastManifest != null) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{lastManifest}\"") { UseShellExecute = true });
    }

    /// <summary>The cells the viewer opens for a chunk: the selected landscape cells and the static-mesh and foliage cells in the box
    /// (at most 200, smallest grids first).</summary>
    string[] ViewerCells(MapExportRequest r)
    {
        double[] b = r.Box ?? new[] { r.Center[0] - r.Radius, r.Center[1] - r.Radius, r.Center[0] + r.Radius, r.Center[1] + r.Radius };
        var list = new List<string>();
        foreach (var (_, _, index) in worlds)
            foreach (var c in (index["cells"] as JArray ?? new JArray()).OfType<JObject>())
            {
                string g = (string)c["grid"] ?? "";
                if (c["bounds"] is not JObject bb || (string)c["kind"] != "level" || (string)c["package"] == null) continue;
                if (!(g is "Grid_Landscape" or "Grid_Foliage" || g.StartsWith("Grid_StaticMesh_"))) continue;
                if ((double)bb["min"][0] >= b[2] || (double)bb["max"][0] <= b[0] || (double)bb["min"][1] >= b[3] || (double)bb["max"][1] <= b[1]) continue;
                list.Add((string)c["package"]);
            }
        return list.Distinct().Take(200).ToArray();
    }

    void OnOpenViewer(object sender, RoutedEventArgs e)
    {
        var levels = lastViewerLevels;
        if (levels == null || levels.Length == 0) return;
        ViewerButton.IsEnabled = false;
        ProgressText.Text = $"Opening {levels.Length} part{(levels.Length == 1 ? "" : "s")} in FModel's 3D viewer (progress in the main window)…";
        var run = ApplicationService.ThreadWorkerView.Begin(ct =>
        {
            var provider = ApplicationService.ApplicationView.CUE4Parse.Provider;
            foreach (var l in levels)
            {
                ct.ThrowIfCancellationRequested();
                if (provider.TryLoadPackageObject<UWorld>(l + "." + Leaf(l), out var world)) SnooperViewModel.Instance.Load(world, ct);
            }
        });
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try { await run; ProgressText.Text = "Sent to FModel's 3D viewer: it adds them to the scene already open there."; }
            catch (Exception x) { ProgressText.Text = "The 3D viewer could not open it: " + x.Message; }
            finally { ViewerButton.IsEnabled = true; }
        });
    }

    bool sideCancel;

    /// <summary>The map data jobs (cell counts, pictures, indexes) run the exporter too: they wait in the export queue like an
    /// export, so two exporters never run at once; cancelling the job stops the exporter and the rest of the steps.</summary>
    async Task QueuedAsync(string name, Func<Task> body)
    {
        if (WuwaExportQueue.Busy) ProgressText.Text = "Waiting in the export queue…";
        var j = WuwaExportQueue.Add("Map data", name, () => { sideCancel = true; try { child?.Kill(true); } catch (Exception) { } });
        await j.WaitTurnAsync();
        if (j.State == WuwaJobState.Cancelled) { ProgressText.Text = "Taken out of the export queue."; return; }
        sideCancel = false;
        var st = WuwaJobState.Failed;
        ProgressText.Text = name + "…";
        Bar.Value = 0; Bar.IsIndeterminate = true; Bar.Visibility = Visibility.Visible;
        // the queue at the top right shows the same progress as the bar here
        void Show(object _, RoutedPropertyChangedEventArgs<double> v) => j.Report(v.NewValue);
        Bar.ValueChanged += Show;
        try { await body(); st = sideCancel ? WuwaJobState.Cancelled : WuwaJobState.Done; }
        catch (Exception x) { Log($"{name}: {x.GetType().Name}: {x.Message}"); }
        finally
        {
            Bar.ValueChanged -= Show;
            Bar.IsIndeterminate = false; Bar.Visibility = Visibility.Collapsed;
            string msg = name + (st == WuwaJobState.Done ? ": done" : st == WuwaJobState.Cancelled ? ": cancelled" : ": failed, see the run log");
            ProgressText.Text = msg;
            if (st == WuwaJobState.Failed) LogExpander.IsExpanded = true;
            WuwaExportQueue.Finish(j, st, msg);
        }
    }

    async void OnBuildStats(object sender, RoutedEventArgs e)
    {
        StatsButton.IsEnabled = false;
        try { await QueuedAsync("Cell counts", BuildStatsAsync); }
        finally { StatsButton.IsEnabled = true; }
        UpdateAll();
    }

    async Task BuildStatsAsync()
    {
        int at = 0, all = Math.Max(1, worlds.Count());
        Bar.IsIndeterminate = false;
        foreach (var (w, _, _) in worlds)
        {
            if (sideCancel) return;
            Bar.Value = (double)at++ / all;
            string sp = Path.Combine(Path.GetDirectoryName(IndexPath(w))!, "WW_MapCellStats_" + Leaf(w) + ".json");
            if (File.Exists(sp)) continue;
            Log("counting the cells of " + Leaf(w) + " ...");
            await RunCliAsync(new List<string> { "--map-cell-stats", w, "--out", root }, Log);
        }
    }

    /// <summary>Only the map pictures, names and layers (--map-tiles for every map), with FModel's keys: quick, the indexes stay.</summary>
    async void OnUpdatePictures(object sender, RoutedEventArgs e)
    {
        if (buildingData) return;
        buildingData = true; BuildDataButton.IsEnabled = false; UpdatePicturesButton.IsEnabled = false;
        try { await QueuedAsync("Map pictures", UpdatePicturesAsync); }
        finally { buildingData = false; BuildDataButton.IsEnabled = true; UpdatePicturesButton.IsEnabled = true; Bar.Visibility = Visibility.Collapsed; }
    }

    async Task UpdatePicturesAsync()
    {
        string r = DataRootBox.Text.Trim();
        var loc = MapPanelData.Load(MapPanelData.LocationsPath(r));
        var ids = ((JArray)loc?["locations"] ?? new JArray()).OfType<JObject>().Where(l => (string)l["group"] == "open_world_map")
            .SelectMany(l => (l["map_ids"] as JArray ?? new JArray()).Select(x => (string)x)).Distinct().ToList();
        if (ids.Count == 0) { Log("no map list yet: press \"Build map data\" first"); return; }
        Bar.Visibility = Visibility.Visible; Bar.IsIndeterminate = false; Bar.Value = 0;
        for (int i = 0; i < ids.Count; i++)
        {
            if (sideCancel) { ProgressText.Text = "Map pictures: cancelled"; return; }
            ProgressText.Text = $"Updating map pictures: map {ids[i]} ({i + 1} of {ids.Count})";
            await RunCliAsync(new List<string> { "--map-tiles", ids[i], "--out", r }, Log);
            Bar.Value = (i + 1.0) / ids.Count;
        }
        lock (thumbs) thumbs.Clear();
        lock (blankSeen) blankSeen.Clear();
        ProgressText.Text = "Map pictures updated";
        Bar.Visibility = Visibility.Collapsed;
        currentMap = null;
        Reload();
    }

    bool buildingData;

    async void OnBuildData(object sender, RoutedEventArgs e)
    {
        if (buildingData) return;
        buildingData = true; BuildDataButton.IsEnabled = false; UpdatePicturesButton.IsEnabled = false;
        try { await QueuedAsync("Map data", BuildDataAsync); }
        finally { buildingData = false; BuildDataButton.IsEnabled = true; UpdatePicturesButton.IsEnabled = true; Bar.Visibility = Visibility.Collapsed; }
    }

    async Task BuildDataAsync()
    {
        string r = DataRootBox.Text.Trim();
        void Step(string text, double f) { ProgressText.Text = text; Bar.Value = f; Log(text); }
        Bar.Visibility = Visibility.Visible; Bar.IsIndeterminate = false; Bar.Value = 0;
        Step("Building map data: the location list ...", 0);
        await RunCliAsync(new List<string> { "--map-locations", "--out", r }, Log);
        var loc = MapPanelData.Load(MapPanelData.LocationsPath(r));
        var maps = ((JArray)loc?["locations"] ?? new JArray()).OfType<JObject>().Where(l => (string)l["group"] == "open_world_map").ToList();
        for (int i = 0; i < maps.Count; i++)
        {
            if (sideCancel) { ProgressText.Text = "Map data: cancelled"; return; }
            var m = maps[i];
            string name = (string)m["title"] ?? Leaf((string)m["level"]);
            Step($"Building map data: {name} ({i + 1} of {maps.Count}), its world index (large maps take minutes) ...", (i + 0.1) / (maps.Count + 1));
            await RunCliAsync(new List<string> { "--map-index", (string)m["level"], "--out", r }, Log);
            // the region worlds this map places: their own indexes, so a new region shows on the map and older ones stay current
            var parts = (MapPanelData.Load(IndexPathFor(r, (string)m["level"]))?["level_instances"] as JArray ?? new JArray()).OfType<JObject>()
                .Select(li => (string)li["world"]).Where(x => x != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            for (int k = 0; k < parts.Count; k++)
            {
                if (sideCancel) { ProgressText.Text = "Map data: cancelled"; return; }
                Step($"Building map data: {name} ({i + 1} of {maps.Count}), region {Leaf(parts[k])} ({k + 1} of {parts.Count}) ...",
                     (i + 0.1 + 0.7 * (k + 1) / (parts.Count + 1)) / (maps.Count + 1));
                await RunCliAsync(new List<string> { "--map-index", parts[k], "--out", r }, Log);
            }
            Step($"Building map data: {name} ({i + 1} of {maps.Count}), its map pictures ...", (i + 0.8) / (maps.Count + 1));
            foreach (var id in (JArray)m["map_ids"])
                await RunCliAsync(new List<string> { "--map-tiles", (string)id, "--out", r }, Log);
        }
        // the location list again, now that the indexes are there (regions, pictures)
        Step("Building map data: the location list again ...", maps.Count / (maps.Count + 1.0));
        await RunCliAsync(new List<string> { "--map-locations", "--out", r }, Log);
        lock (thumbs) thumbs.Clear();
        lock (blankSeen) blankSeen.Clear();
        ProgressText.Text = "Map data built"; Bar.Value = 1;
        currentMap = null;
        Reload();
    }

    void OnPickDataRoot(object sender, RoutedEventArgs e) { if (PickFolder(DataRootBox.Text) is { } f) { DataRootBox.Text = f; Reload(); } }
    void OnPickOut(object sender, RoutedEventArgs e) { if (PickFolder(OutBox.Text) is { } f) { OutBox.Text = f; RefreshHistory(); } }

    static string PickFolder(string start)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = Directory.Exists(start) ? start : null };
        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }

    void OnCopyCommand(object sender, RoutedEventArgs e) { if (!string.IsNullOrEmpty(CommandBox.Text)) Clipboard.SetText(CommandBox.Text); }

    void Log(string s)
    {
        if (string.IsNullOrEmpty(s)) return;
        LogBox.AppendText(s + Environment.NewLine);
        LogBox.ScrollToEnd();
    }
}
