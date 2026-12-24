// ---- WuWa World Asset Picker (our own code). ----
// Every scene mesh of the game (WuwaExtract.SceneCatalog: Scene/Assets, sorted by purpose and region from the package paths),
// as a picture grid: region dropdown with the game's country emblems, purpose tree, search, a bigger picture and the details of
// the selected mesh, and the export (WuwaExtract.SceneExport: mesh, materials up to the master, textures, picture, index row).
// Grid pictures are drawn only for tiles on screen, through the explorer's preview queue and disk cache (MeshThumbnail).
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion.Textures;
using ResonanceStudio.Base;
using ResonanceStudio.ViewModels;
using SkiaSharp;
using WuwaExtract;

namespace ResonanceStudio.Views;

public partial class WuwaWorldAssetPicker
{
    // ------------------------------------------------------------------ view items

    public abstract class Notify : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class Item : Notify, IOnScreen
    {
        public SceneCatalog.Entry Entry { get; init; }
        public string SearchText { get; init; }
        public string Short => Entry.Name.StartsWith("SM_", StringComparison.OrdinalIgnoreCase) || Entry.Name.StartsWith("SK_", StringComparison.OrdinalIgnoreCase) ? Entry.Name.Substring(3) : Entry.Name;
        public string Tip => $"{Short}\n{Entry.Subtype} · {Entry.Look ?? "?"}{(Entry.Area != null ? " · " + Entry.Area : "")}";
        public string Kind => Entry.Subtype + (SizeWord(Entry.Size) is { } w ? " · " + w : "");
        public static bool ShowCategory = true;   // set before the grid is filled: inside a category the category would repeat on every tile
        public string Sub => ShowCategory ? Kind : string.Join(" · ", new[] { Entry.Look, SizeWord(Entry.Size) }.Where(t => !string.IsNullOrEmpty(t)));
        public System.Windows.Media.SolidColorBrush CategoryBrush => WuwaLook.Category(Entry.Group);
        public string CategorySlot => WuwaLook.CategorySlot(Entry.Group);
        public string CategoryDrawing => WuwaLook.CategoryDrawing(Entry.Group);
        public string CategoryText => Entry.Subtype == Entry.Group ? Entry.Group : $"{Entry.Group} › {Entry.Subtype}";
        public string NameText { get; init; }   // name, style set and area: a search hit here ranks first
        public int Rank;                         // search rank of the last filter: 0 name, 1 folder, 2 category words only
        private ImageSource _picture;
        public ImageSource Picture { get => _picture; set { _picture = value; Changed(nameof(Picture)); } }
        public int OnScreenCount;               // tiles and kit buttons showing this mesh now (one mesh can be in both)
        public bool OnScreen => Volatile.Read(ref OnScreenCount) > 0;
        public void Shown() => Interlocked.Increment(ref OnScreenCount);
        public void Hidden() { if (Interlocked.Decrement(ref OnScreenCount) < 0) Interlocked.Exchange(ref OnScreenCount, 0); }
        public int Queued;
        public bool NoPicture;
        private bool _fav, _exported;
        public bool Favourite { get => _fav; set { _fav = value; Changed(nameof(FavouriteVisibility)); } }
        public bool Exported { get => _exported; set { _exported = value; Changed(nameof(ExportedVisibility)); } }
        public Visibility FavouriteVisibility => _fav ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ExportedVisibility => _exported ? Visibility.Visible : Visibility.Collapsed;
        public DateTime? ExportedAt;
    }

    public static string SizeWord(string letter) => letter switch { "S" => "small", "M" => "medium", "L" => "large", "H" => "huge", _ => null };

    public enum NodeKind { All, Favourites, Recent, New, Group, Subtype }

    public sealed class Node : Notify
    {
        public string Label { get; init; }
        public string Tip { get; init; }
        public NodeKind Kind { get; init; }
        public string Group { get; init; }
        public string Subtype { get; init; }
        public FontWeight Weight => Kind is NodeKind.Group or NodeKind.All ? FontWeights.SemiBold : FontWeights.Normal;
        public ObservableCollection<Node> Children { get; } = new();
        private int _count;
        public int Count { get => _count; set { _count = value; Changed(nameof(CountText)); Changed(nameof(RowOpacity)); } }
        public string CountText => _count.ToString("N0");
        public double RowOpacity => _count == 0 && Kind != NodeKind.All ? 0.4 : 1;
        public Thickness Indent => new(Kind == NodeKind.Subtype ? 24 : 6, 0, 10, 0);
        /// <summary>The game icon of a top row; categories the game has no icon for use our own drawing.</summary>
        public string IconSlot => Kind switch
        {
            NodeKind.All => "group.all", NodeKind.Favourites => "ui.favourite",
            NodeKind.Group => WuwaLook.CategorySlot(Group),
            _ => null,
        };
        public string IconFallback => Kind switch
        {
            NodeKind.Recent => "folder", NodeKind.New => "sparkle",
            NodeKind.Group => WuwaLook.CategoryDrawing(Group),
            _ => null,
        };
        public Visibility IconVisibility => IconSlot == null && IconFallback == null ? Visibility.Collapsed : Visibility.Visible;
        /// <summary>Category rows draw their icon in the category colour; the others in the text colour.</summary>
        public System.Windows.Media.Brush IconBrush => Kind == NodeKind.Group ? WuwaLook.Category(Group) : TextBrush;
        private static readonly System.Windows.Media.SolidColorBrush TextBrush = MakeText();
        private static System.Windows.Media.SolidColorBrush MakeText() { var b = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0xEB, 0xE3)); b.Freeze(); return b; }
        private bool _hidden;
        public bool Hidden { get => _hidden; set { if (_hidden == value) return; _hidden = value; Changed(nameof(Visibility)); } }
        public Visibility Visibility => _hidden ? Visibility.Collapsed : Visibility.Visible;
        private bool _expanded, _selected;
        public bool IsExpanded { get => _expanded; set { _expanded = value; Changed(nameof(IsExpanded)); } }
        public bool IsSelected { get => _selected; set { _selected = value; Changed(nameof(IsSelected)); } }
        public bool Matches(Item i) => Kind switch
        {
            NodeKind.Group => i.Entry.Group == Group,
            NodeKind.Subtype => i.Entry.Group == Group && i.Entry.Subtype == Subtype,
            NodeKind.Favourites => i.Favourite,
            NodeKind.Recent => i.Exported,
            NodeKind.New => NewInVersion?.Contains(i.Entry.Package) == true,
            _ => true,
        };
        public HashSet<string> NewInVersion;   // set on the New node: this build's packages the build before did not have
    }

    public sealed class Region : Notify
    {
        public string Label { get; init; }   // null = all regions
        public string Initial => string.IsNullOrEmpty(Label) ? "" : Label.Substring(0, 1);
        private ImageSource _emblem;
        public ImageSource Emblem { get => _emblem; set { _emblem = value; Changed(nameof(Emblem)); Changed(nameof(MarkVisibility)); } }
        /// <summary>Our own mark where the game has no emblem: shared folders and regions without one.</summary>
        public string OwnMark => Label == "Common" ? "grid4" : Label == SceneCatalog.OtherFolders ? "folder" : "regionmark";
        /// <summary>The game's region icon for a region without a country emblem (null: none known; our own mark is drawn).</summary>
        public string MarkSlot => SceneCatalog.RegionKey(Label) switch
        {
            "lahairoi" => "region.lahairoi", "blackshores" => "region.blackshores", "rinascita" => "region.rinascita", "huanglong" => "region.huanglong", _ => null,
        };
        public Visibility MarkVisibility => Label != null && _emblem == null ? Visibility.Visible : Visibility.Collapsed;
        private int _count;
        public int Count { get => _count; set { _count = value; Changed(nameof(CountText)); } }
        public string CountText => _count.ToString("N0");
        public string Name => Label ?? "All regions";
        public Visibility EmblemVisibility => Label == null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility AllVisibility => Label == null ? Visibility.Visible : Visibility.Collapsed;
        public override string ToString() => Name;
    }

    // ------------------------------------------------------------------ state

    public static readonly DependencyProperty TileSizeProperty = DependencyProperty.Register(nameof(TileSize), typeof(double), typeof(WuwaWorldAssetPicker), new PropertyMetadata(160.0));
    public double TileSize { get => (double)GetValue(TileSizeProperty); set => SetValue(TileSizeProperty, value); }

    private const string AllAreas = "All areas", AllSets = "Any style set";
    private NodeKind _show = NodeKind.All;
    private string _catalogNote = "";   // the game build and whether the mesh list came from the cache, kept at the end of the status line   // the Show strip above the grid: All, Favourites, Exported, New
    private List<Item> _all = new();
    private Dictionary<string, Item> _byPackage = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<Node> _tree = new();
    private Node _allNode, _favNode, _recentNode, _newNode;
    private HashSet<string> _favourites = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded, _loading, _closed;
    private CancellationTokenSource _selCts;
    private readonly System.Windows.Threading.DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _restoring, _allMaterials;
    private CancellationTokenSource _wheelCts;
    private SceneExport.MeshInfo _info;
    private CUE4Parse.UE4.Assets.Exports.UObject _mesh;   // the selected mesh, loaded once for the turns of the big picture
    private Node _emptyTarget;
    private bool _suppress;
    private static string ExportRoot => StudioSettings.Now.ExportFolder;
    private static CUE4Parse.FileProvider.Vfs.AbstractVfsFileProvider Provider => Game.Provider;

    public WuwaWorldAssetPicker()
    {
        InitializeComponent();
        WuwaTiles.WatchFrames(TileList, "world asset picker");
        GroupTree.ItemsSource = _tree;
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); ApplyFilter(); };
        // one primary style everywhere: 40 % while there is nothing to export, and the tooltip says why
        var exportTip = ExportButton.ToolTip;
        ToolTipService.SetShowOnDisabled(ExportButton, true);
        void ExportTip() => ExportButton.ToolTip = ExportButton.IsEnabled ? exportTip : "Pick one or more meshes first";
        ExportButton.IsEnabledChanged += (_, _) => ExportTip();
        ExportTip();
        SearchBox.TextChanged += (_, _) => SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        BigHint.Text = "Click a tile to see it here.\nCtrl or Shift + click picks several.";
        DetailButtons.Visibility = FavouriteButton.Visibility = Visibility.Collapsed;
        StudioSettings.ExportFolderChanged += OnExportFolderChanged;
        WuwaExportQueue.Changed += ShowQueue;
        RootText.Text = ExportRoot;
        Loaded += async (_, _) => { if (_loadedOnce) return; _loadedOnce = true; await LoadAsync(false); };   // a mode is loaded again on every switch
    }

    // ------------------------------------------------------------------ loading

    private async Task LoadAsync(bool fresh)
    {
        if (_loading) return;
        _loading = true;
        _failed = false;
        Exception problem = null;
        try
        {
            StatusText.Text = "Reading the mesh list ...";
            string key = await Task.Run(WuwaWorldAssetCache.Key);
            if (fresh) WuwaWorldAssetCache.Clear();
            var index = Task.Run(() => SceneExport.ReadIndex(ExportRoot)["entries"] as Newtonsoft.Json.Linq.JObject);
            var entries = fresh ? null : await Task.Run(() => WuwaWorldAssetCache.TryRead(key));
            bool cached = entries != null;
            if (entries == null)
            {
                ShowBuilding("Building the list of the game's meshes.\nThis happens once for each game version. After that the page opens at once.");
                entries = await Task.Run(() => SceneCatalog.Build(SceneCatalog.MeshPackages(Provider)));
                await Task.Run(() => WuwaWorldAssetCache.Write(key, entries, WuwaCatalogCache.GameVersion()));
            }
            var previous = await Task.Run(WuwaWorldAssetCache.PreviousPackages);   // after the write, which may set it
            _favourites = WuwaWorldAssetCache.ReadFavourites();
            var exported = await index;
            // tens of thousands of items: made beside the window, which only shows them
            (_all, _byPackage) = await Task.Run(() =>
            {
                var one = entries.GroupBy(e => e.Package, StringComparer.OrdinalIgnoreCase).Select(g => g.First());   // older lists held a few twice
                var items = one.Select(e => new Item
                {
                    Entry = e,
                    NameText = string.Join('|', new[] { e.Name, e.Set, e.Area }.Where(s => s != null)),
                    SearchText = string.Join('|', new[] { e.Name, (e.Package.StartsWith(SceneCatalog.Aki, StringComparison.OrdinalIgnoreCase) ? e.Package.Substring(SceneCatalog.Aki.Length) : e.Package), e.Group, e.Subtype, e.Set, e.Area, e.Look }
                                                       .Concat(e.Keywords ?? Array.Empty<string>()).Where(s => s != null)),
                }).ToList();
                foreach (var i in items)
                {
                    i.Favourite = _favourites.Contains(i.Entry.Package);
                    if (exported?[Thumbnails.KeyOf(i.Entry.Package)] is Newtonsoft.Json.Linq.JObject row)
                    {
                        i.Exported = true;
                        i.ExportedAt = DateTime.TryParse((string)row["exported"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t) ? t : null;
                    }
                }
                return (items, items.ToDictionary(i => i.Entry.Package, StringComparer.OrdinalIgnoreCase));
            });
            BuildTree(previous);
            BuildRegions();
            _loaded = true;
            OnRegionChanged(null, null);   // fills the area and style-set boxes, then the grid
            _catalogNote = (WuwaCatalogCache.GameVersion() is { Length: > 0 } gv ? "Game files: " + gv : "") + (cached ? " · catalog cached" : " · catalog read now");
            StatusText.Text += " · " + _catalogNote;
            double other = _all.Count == 0 ? 0 : (double)_all.Count(i => i.Entry.Group == "Other") / _all.Count;
            if (other > 0.05) StatusText.Text += $" · {other:P0} of the meshes are not sorted (Other): the game's naming may have changed";
            _ = LoadEmblemsAsync();
        }
        catch (Exception e) { problem = e; }
        finally { _loading = false; ShowBuilding(null); }
        if (problem != null) ShowFailed(problem);
    }

    /// <summary>The first reading of a game version takes a while: the middle of the page says so until the list is there.</summary>
    private void ShowBuilding(string text)
    {
        BuildBar.Visibility = BuildStep.Visibility = text != null ? Visibility.Visible : Visibility.Collapsed;
        BuildBar.IsIndeterminate = text != null;
        if (text == null) { if (!_loaded) EmptyPanel.Visibility = Visibility.Collapsed; return; }
        EmptyText.Text = text;
        EmptyButton.Visibility = Visibility.Collapsed;
        EmptyGlyph.Slot = "group.all";
        EmptyPanel.Visibility = Visibility.Visible;
    }

    private void BuildTree(HashSet<string> previous)
    {
        _tree.Clear();
        _allNode = new Node { Label = "All meshes", Kind = NodeKind.All, IsSelected = true };
        _favNode = new Node { Label = "Favourites", Kind = NodeKind.Favourites, Tip = "Meshes you starred (on this PC)" };
        _recentNode = new Node { Label = "Exported", Kind = NodeKind.Recent, Tip = "Meshes exported from this window into the current Exports folder, newest first" };
        bool prevHasOutside = previous?.Any(q => !q.StartsWith(SceneCatalog.Root, StringComparison.OrdinalIgnoreCase)) == true;
        _newNode = new Node
        {
            Label = "New in this version", Kind = NodeKind.New,
            Tip = previous == null ? "Shows what a game update added, once this window has seen an earlier game build" : "Meshes this game build added since the build before",
            NewInVersion = previous == null ? new HashSet<string>()
                         : _all.Select(i => i.Entry.Package)
                               // a list from before the outside folders were read holds none of them: those are not new to the game
                               .Where(p => !previous.Contains(p) && (p.StartsWith(SceneCatalog.Root, StringComparison.OrdinalIgnoreCase) || prevHasOutside))
                               .ToHashSet(StringComparer.OrdinalIgnoreCase),
        };
        _tree.Add(_allNode);
        foreach (var g in _all.GroupBy(i => i.Entry.Group).OrderBy(g => g.Key == "Other" ? 1 : 0).ThenByDescending(g => g.Count()))
        {
            var gn = new Node { Label = g.Key, Kind = NodeKind.Group, Group = g.Key };
            foreach (var s in g.GroupBy(i => i.Entry.Subtype).OrderByDescending(s => s.Count()))
                gn.Children.Add(new Node { Label = s.Key == g.Key ? "General" : s.Key, Kind = NodeKind.Subtype, Group = g.Key, Subtype = s.Key });
            _tree.Add(gn);
        }
    }

    private void BuildRegions()
    {
        var regions = new List<Region> { new() { Label = null, Count = _all.Count(i => !i.Entry.Generated && !i.Entry.EffectShape) } };
        foreach (var g in _all.Where(i => !i.Entry.Generated && !i.Entry.EffectShape).GroupBy(i => i.Entry.Look ?? "Other")
                              .OrderBy(g => g.Key == SceneCatalog.OtherFolders ? 2 : g.Key == "Common" ? 1 : 0).ThenByDescending(g => g.Count()))
            regions.Add(new Region { Label = g.Key, Count = g.Count() });
        RegionCombo.ItemsSource = regions;
        RegionCombo.SelectedIndex = 0;
    }

    /// <summary>The game's country emblems for the region dropdown (decoded once, then from the icon cache).</summary>
    private async Task LoadEmblemsAsync()
    {
        var regions = RegionCombo.ItemsSource as List<Region>;
        if (regions == null) return;
        var map = await Task.Run(() => WuwaCatalogCache.Kept("emblems", "en", () => SceneCatalog.RegionEmblems(Provider)));
        var byKey = map.GroupBy(kv => SceneCatalog.RegionKey(kv.Key)).ToDictionary(g => g.Key, g => g.First().Value);
        foreach (var r in regions.Where(r => r.Label != null))
        {
            string rk = SceneCatalog.RegionKey(r.Label);
            string pkg = byKey.TryGetValue(rk, out var p) ? p : byKey.FirstOrDefault(kv => kv.Key.Length > 3 && (kv.Key.Contains(rk) || rk.Contains(kv.Key))).Value;
            if (pkg == null) continue;
            var img = await Task.Run(() => LoadIcon(pkg));
            if (img != null) r.Emblem = img;
        }
        ShowRegionLook();
    }


    /// <summary>The preview takes the free height of the inspector column: 240 px on a short window, up to 560 px on a tall
    /// one, leaving room for the name, the details and the export block below it.</summary>
    private void OnInspectorSize(object sender, SizeChangedEventArgs e)
    {
        if (!e.HeightChanged) return;
        double free = e.NewSize.Height - ExportBlock.ActualHeight - 560;   // room for the name and about ten detail rows
        BigFrame.Height = Math.Clamp(free, 240, 480);
    }

    private static ImageSource LoadIcon(string package)
    {
        try
        {
            byte[] png = WuwaCatalogCache.TryReadIcon(package);
            if (png == null)
            {
                var texture = Provider.LoadPackageObject<UTexture2D>(package, package.Substring(package.LastIndexOf('/') + 1));
                using var bitmap = texture.Decode(StudioSettings.Now.TexturePlatform)?.ToSkBitmap();
                if (bitmap == null) return null;
                using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                png = data.ToArray();
                WuwaCatalogCache.WriteIcon(package, png);
            }
            return Decode(png);
        }
        catch { return null; }
    }

    private static ImageSource Decode(byte[] png)
    {
        using var ms = new MemoryStream(png);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }

    // ------------------------------------------------------------------ filtering

    private Region CurrentRegion => RegionCombo.SelectedItem as Region;
    private Node CurrentNode => GroupTree.SelectedItem as Node ?? _allNode;

    private void OnRegionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || AreaCombo == null) return;
        var r = CurrentRegion;
        var inRegion = _all.Where(i => r?.Label == null || i.Entry.Look == r.Label).ToList();
        var areas = inRegion.Select(i => i.Entry.Area).Where(a => a != null).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList();
        bool was = _suppress;
        _suppress = true;   // each box would filter the whole list again; once, below, is enough
        AreaCombo.ItemsSource = new[] { AllAreas }.Concat(areas).ToList();
        AreaCombo.SelectedIndex = 0;
        AreaCombo.Visibility = r?.Label != null && areas.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var sets = inRegion.Select(i => i.Entry.Set).Where(s => s != null).GroupBy(s => s, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
        SetCombo.ItemsSource = new[] { AllSets }.Concat(sets).ToList();
        SetCombo.SelectedIndex = 0;
        _suppress = was;
        ShowRegionLook();
        ApplyFilter();
    }

    /// <summary>The region's scenery behind the inspector (one of the game's landscape pictures, the same one for a region every
    /// time) and its emblem as the resting picture.</summary>
    private void ShowRegionLook()
    {
        var r = CurrentRegion;
        int pick = r?.Label == null ? 0 : Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(r.Label)) % 3;
        string slot = "backdrop." + (1 + pick);
        void Set(ImageSource img)
        {
            if (CurrentRegion != r) return;
            SceneryImage.Source = img;
            SceneryImage.Opacity = img == null ? 0 : 1;
        }
        var now = StudioIcons.Get(slot, 256, Set);
        if (now != null) Set(now);
        WatermarkEmblem.Source = r?.Emblem;
        WatermarkEmblem.Visibility = r?.Label != null ? Visibility.Visible : Visibility.Collapsed;
        WatermarkCompass.Visibility = r?.Label == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e) => ApplyFilter();

    private static void Strip(RadioButton b, string label, int count)
    {
        var t = new TextBlock();
        t.Inlines.Add(new System.Windows.Documents.Run(label));
        t.Inlines.Add(new System.Windows.Documents.Run($" {count:N0}") { Foreground = new SolidColorBrush(Color.FromArgb(0x8C, 0xE8, 0xE8, 0xEA)) });
        b.Content = t;
    }

    private void OnShowChanged(object sender, RoutedEventArgs e)
    {
        _show = sender == ShowFav ? NodeKind.Favourites : sender == ShowExported ? NodeKind.Recent : sender == ShowNew ? NodeKind.New : NodeKind.All;
        ApplyFilter();
    }
    private void OnComboFilterChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();
    private void OnSearchChanged(object sender, TextChangedEventArgs e) { _searchTimer.Stop(); _searchTimer.Start(); }

    private void OnSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { ApplyFilter(); e.Handled = true; }
        else if (e.Key == Key.Escape && SearchBox.Text.Length > 0) { SearchBox.Text = ""; ApplyFilter(); e.Handled = true; }
    }

    private void OnFiltersToggle(object sender, RoutedEventArgs e)
    {
        // the filters sit in a drop-down; the button names how many are on
        FiltersHeader.Text = "Filters" + (ActiveFilterCount() is > 0 and var n ? $" ({n})" : "");
    }

    private int ActiveFilterCount() =>
        (SetCombo.SelectedIndex > 0 ? 1 : 0) + (SizeCombo.SelectedIndex > 0 ? 1 : 0) +
        new[] { KitOnlyBox, InteractiveBox, NotExportedBox, GeneratedBox, EffectShapesBox }.Count(c => c.IsChecked == true);
    private void OnTreeSelected(object sender, RoutedPropertyChangedEventArgs<object> e) => ApplyFilter();
    private void OnTileSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => TileSize = e.NewValue;

    /// <summary>The meshes that pass the region, area and filter boxes and the search (the tree counts are taken from these).</summary>
    private List<Item> Filtered()
    {
        var r = CurrentRegion;
        string area = AreaCombo.Visibility == Visibility.Visible ? AreaCombo.SelectedItem as string : null;
        string set = SetCombo.SelectedItem as string;
        var words = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string size = (SizeCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        bool fx = EffectShapesBox.IsChecked == true;
        bool gen = GeneratedBox.IsChecked == true, kit = KitOnlyBox.IsChecked == true, inter = InteractiveBox.IsChecked == true, notExp = NotExportedBox.IsChecked == true;
        return _all.Where(i =>
            (r?.Label == null || i.Entry.Look == r.Label) &&
            (area == null || area == AllAreas || string.Equals(i.Entry.Area, area, StringComparison.OrdinalIgnoreCase)) &&
            (set == null || set == AllSets || string.Equals(i.Entry.Set, set, StringComparison.OrdinalIgnoreCase)) &&
            (size == null || i.Entry.Size == size) && (gen || !i.Entry.Generated) && (fx || !i.Entry.EffectShape) && (!kit || i.Entry.Kit != null) && (!inter || i.Entry.Interactive) && (!notExp || !i.Exported) &&
            words.All(w => i.SearchText.Contains(w, StringComparison.OrdinalIgnoreCase))).Select(i =>
        {
            i.Rank = words.Length == 0 || words.All(w => i.NameText.Contains(w, StringComparison.OrdinalIgnoreCase)) ? 0
                   : words.All(w => i.NameText.Contains(w, StringComparison.OrdinalIgnoreCase) || i.Entry.Package.Contains(w, StringComparison.OrdinalIgnoreCase)) ? 1 : 2;
            return i;
        }).ToList();
    }

    private readonly WuwaTiles.ListScroll _scroll = new();

    private void ApplyFilter()
    {
        if (!_loaded || _suppress || TileList == null || SetCombo == null || AreaCombo == null) return;
        _searchTimer.Stop();
        var all = Filtered();
        _favNode.Count = all.Count(i => i.Favourite);
        _recentNode.Count = all.Count(i => i.Exported);
        _newNode.Count = all.Count(i => _newNode.NewInVersion.Contains(i.Entry.Package));
        var showNode = _show switch { NodeKind.Favourites => _favNode, NodeKind.Recent => _recentNode, NodeKind.New => _newNode, _ => _allNode };
        var list = all.Where(showNode.Matches).ToList();
        Strip(ShowAll, "All", all.Count); Strip(ShowFav, "Favourites", _favNode.Count);
        Strip(ShowExported, "Exported", _recentNode.Count); Strip(ShowNew, "New", _newNode.Count);
        bool searching = !string.IsNullOrWhiteSpace(SearchBox.Text);
        bool narrowed = searching || ActiveFilterCount() > 0 || AreaCombo.SelectedIndex > 0;
        if (FiltersToggle != null) OnFiltersToggle(null, null);
        // tree counts from the filtered set
        _allNode.Count = list.Count;
        var byGroup = list.GroupBy(i => i.Entry.Group).ToDictionary(g => g.Key, g => g.ToList());
        // groups the region and the effect / road switches leave empty stay out of the tree, even while searching
        var rgNow = CurrentRegion?.Label; bool fxNow = EffectShapesBox.IsChecked == true, genNow = GeneratedBox.IsChecked == true;
        var possible = _all.Where(i => (rgNow == null || i.Entry.Look == rgNow) && (fxNow || !i.Entry.EffectShape) && (genNow || !i.Entry.Generated))
                           .Select(i => i.Entry.Group).ToHashSet();
        foreach (var gn in _tree.Where(n => n.Kind == NodeKind.Group))
        {
            var gl = byGroup.GetValueOrDefault(gn.Group) ?? new List<Item>();
            gn.Count = gl.Count;
            var bySub = gl.GroupBy(i => i.Entry.Subtype).ToDictionary(g => g.Key, g => g.Count());
            foreach (var sn in gn.Children) { sn.Count = bySub.GetValueOrDefault(sn.Subtype); sn.Hidden = false; }
            gn.Hidden = (!possible.Contains(gn.Group) || !narrowed && gn.Count == 0) && !gn.IsSelected && !gn.Children.Any(c => c.IsSelected);   // empty groups (effect shapes while hidden, other regions' groups) are not shown
        }
        var node = CurrentNode;
        Item.ShowCategory = node == _allNode;
        IEnumerable<Item> shown = list.Where(node.Matches);
        shown = _show == NodeKind.Recent ? shown.OrderByDescending(i => i.ExportedAt ?? DateTime.MinValue)
                                             : shown.OrderBy(i => searching ? i.Rank : 0).ThenBy(i => searching && i.Rank == 2 ? Math.Max(0, "SMLH".IndexOf(i.Entry.Size ?? "M", StringComparison.Ordinal) + 1) is var r && r > 0 ? r : 2 : 0).ThenBy(i => i.Entry.Group).ThenBy(i => i.Entry.Subtype).ThenBy(i => i.Entry.Name, StringComparer.OrdinalIgnoreCase);
        var shownList = shown.ToList();
        var keep = TileList.SelectedItems.OfType<Item>().ToHashSet();
        _restoring = true;
        try
        {
            TileList.ItemsSource = shownList;
            if (keep.Count <= 500) foreach (var i in shownList.Where(keep.Contains)) TileList.SelectedItems.Add(i);
        }
        finally { _restoring = false; }
        if (TileList.SelectedItems.Count > 0) TileList.ScrollIntoView(TileList.SelectedItems[0]);
        else _scroll.Changed(TileList, (node, _show, SearchBox.Text, CurrentRegion?.Label));
        if (keep.Count > 0 && TileList.SelectedItems.Count != keep.Count) OnSelectionChanged(null, null);
        ShowEmpty(shownList.Count == 0, list, node, searching, narrowed);
        if (TileList.SelectedItems.Count == 0) OnSelectionChanged(null, null);   // the empty inspector sums up this list
        string why = "";
        SearchNote.Inlines.Clear();
        if (searching)
        {
            int byName = shownList.Count(i => i.Rank == 0), byFolder = shownList.Count(i => i.Rank == 1), byWord = shownList.Count(i => i.Rank == 2);
            int direct = byName + byFolder;
            var hitGroups = shownList.Select(i => i.Entry.Group).Distinct().ToList();
            SearchNote.Inlines.Clear();
            if (shownList.Count > 0 && direct == 0)
            {
                SearchNote.Inlines.Add(new System.Windows.Documents.Run("\uE946  ") { FontFamily = (FontFamily)FindResource("PickerGlyphFont"), FontSize = 11 });
                SearchNote.Inlines.Add(new System.Windows.Documents.Run($"No names contain “{SearchBox.Text.Trim()}”: showing " +
                                                                         (hitGroups.Count == 1 ? $"everything in {hitGroups[0]}" : "the categories it names") + ", small pieces first"));
            }
            why = $" · found: {shownList.Count:N0} {(shownList.Count == 1 ? "match" : "matches")}" +
                  (shownList.Count == 0 ? "" : direct == 0 ? ", all by category" : byWord == 0 ? "" : $", {direct:N0} by name first, then {byWord:N0} by category");
        }
        var on = new List<string>();
        if (AreaCombo.Visibility == Visibility.Visible && AreaCombo.SelectedIndex > 0) on.Add(AreaCombo.SelectedItem as string);
        if (SetCombo.SelectedIndex > 0) on.Add("set " + SetCombo.SelectedItem);
        if (SizeCombo.SelectedIndex > 0) on.Add(((ComboBoxItem)SizeCombo.SelectedItem).Content.ToString().ToLowerInvariant());
        if (KitOnlyBox.IsChecked == true) on.Add("kit pieces");
        if (InteractiveBox.IsChecked == true) on.Add("interactive");
        if (NotExportedBox.IsChecked == true) on.Add("not exported");
        if (GeneratedBox.IsChecked == true) on.Add("with generated roads");
        if (EffectShapesBox.IsChecked == true) on.Add("with effect shapes");
        var rg = CurrentRegion?.Label;
        bool fxOn = EffectShapesBox.IsChecked == true, genOn = GeneratedBox.IsChecked == true;
        int total = _all.Count(i => (rg == null || i.Entry.Look == rg) && (genOn || !i.Entry.Generated) && (fxOn || !i.Entry.EffectShape));
        StatusText.Text = $"{shownList.Count:N0} of {total:N0} meshes" + (CurrentRegion?.Label is { } rl ? $" in {rl}" : "") + (node.Kind != NodeKind.All ? $" · {node.Label}" : "") + (_show != NodeKind.All ? $" · {showNode.Label}" : "") +
                          (on.Count > 0 ? " · filters: " + string.Join(", ", on) : "") + why +
                          (keep.Count > 500 ? " · selection cleared (it held over 500 meshes)" : "") +
                          (_catalogNote.Length > 0 ? " · " + _catalogNote : "");
    }

    /// <summary>The message over an empty grid, with a button to where the hits are (or to clear the narrowing).</summary>
    private void ShowEmpty(bool empty, List<Item> list, Node node, bool searching, bool narrowed)
    {
        EmptyPanel.Visibility = empty && _loaded ? Visibility.Visible : Visibility.Collapsed;
        if (!empty) return;
        EmptyGlyph.Slot = node.IconSlot; EmptyGlyph.Fallback = node.IconFallback ?? "folder"; EmptyGlyph.Foreground = node.IconBrush;
        string what = searching ? $"No “{SearchBox.Text.Trim()}”" : "No meshes";
        _emptyTarget = null;
        string hint = (_show != NodeKind.All && list.Count == 0 ? _show : NodeKind.All) switch
        {
            NodeKind.Favourites => "Star a mesh (the star beside its name) to list it here.",
            NodeKind.Recent => "Nothing exported into this Exports folder yet.",
            NodeKind.New => _newNode.Tip,
            _ => null,
        };
        if (hint != null && !searching)
        {
            EmptyText.Text = hint;
            EmptyButton.Visibility = Visibility.Collapsed;
        }
        else if (list.Count > 0 && node.Kind != NodeKind.All)
        {
            var best = list.GroupBy(i => i.Entry.Group).OrderByDescending(g => g.Count()).First();
            _emptyTarget = _tree.FirstOrDefault(n => n.Kind == NodeKind.Group && n.Group == best.Key);
            EmptyText.Text = $"{what} in {node.Label}. {list.Count:N0} in other categories, most in {best.Key} ({best.Count():N0}).";
            EmptyButton.Content = $"Show {best.Key}";
            EmptyButton.Visibility = Visibility.Visible;
        }
        else if (narrowed)
        {
            EmptyText.Text = $"{what} with these filters.";
            EmptyButton.Content = "Clear the search and filters";
            EmptyButton.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyText.Text = $"{what} here.";
            EmptyButton.Visibility = Visibility.Collapsed;
        }
    }

    private bool _failed;   // the list could not be read: the button in the middle tries again

    private void ShowFailed(Exception e)
    {
        Serilog.Log.Error(e, "The mesh list could not be read");
        _failed = true;
        StatusText.Text = "";
        EmptyText.Text = "The list could not be read. " + Trouble.WordsOrLog(e);
        EmptyButton.Content = "Try again";
        EmptyButton.Visibility = Visibility.Visible;
        EmptyPanel.Visibility = Visibility.Visible;
    }

    private void OnEmptyButton(object sender, RoutedEventArgs e)
    {
        if (_failed) { _ = LoadAsync(false); return; }
        if (_emptyTarget != null) { _emptyTarget.IsSelected = true; return; }
        _suppress = true;
        try
        {
            SearchBox.Text = "";
            SetCombo.SelectedIndex = 0; SizeCombo.SelectedIndex = 0;
            if (AreaCombo.Items.Count > 0) AreaCombo.SelectedIndex = 0;
            foreach (var c in new[] { KitOnlyBox, InteractiveBox, NotExportedBox, GeneratedBox, EffectShapesBox }) c.IsChecked = false;
        }
        finally { _suppress = false; }
        _searchTimer.Stop();
        ApplyFilter();
    }

    // ------------------------------------------------------------------ grid pictures

    // tiles are reused while scrolling (recycling): WuwaTiles follows which entry each one shows
    private void OnTileLoaded(object sender, RoutedEventArgs e) => WuwaTiles.Loaded(sender as FrameworkElement, o => RequestPicture((Item)o));
    private void OnTileUnloaded(object sender, RoutedEventArgs e) => WuwaTiles.Unloaded(sender as FrameworkElement);

    /// <summary>The tile's picture: the explorer's disk cache, else drawn through its queue while the tile stays on screen.</summary>
    // ---- memory: tile pictures off screen are let go when the mode is left, and once many are held

    private int _gotSinceTrim;

    private void Got()
    {
        if (++_gotSinceTrim < 300) return;
        _gotSinceTrim = 0;
        if (_all.Count(i => i.Picture != null) > 1500) LetGoPictures();
    }

    private int LetGoPictures()
    {
        int n = 0;
        foreach (var i in _all)
            if (i.Picture != null && !i.OnScreen) { i.Picture = null; n++; }
        return n;
    }

    /// <summary>The Studio leaves this mode: keep only what is on screen.</summary>
    public void LetGo()
    {
        LetGoPictures();
        _mesh = null;   // the game's own copy of the selected model; the one on screen stays, so it is there when the page opens again
        GC.Collect(2, GCCollectionMode.Forced, false);   // in the background: a blocking one froze the window on every mode switch
    }

    private void RequestPicture(Item item)
    {
        if (item.Picture != null || item.NoPicture || Interlocked.Exchange(ref item.Queued, 1) == 1) return;
        string pkg = item.Entry.Package;
        Task.Run(() =>
        {
            if (!Provider.TryGetGameFile(pkg + ".uasset", out var gf)) { item.NoPicture = true; Volatile.Write(ref item.Queued, 0); return; }
            if (MeshThumbnail.TryReadCache(gf) is { } png)
            {
                var img = WuwaTiles.Decode(png, WuwaTiles.TilePixels);
                Dispatcher.BeginInvoke(() => { item.Picture = img; Got(); });
                Volatile.Write(ref item.Queued, 0);
                return;
            }
            MeshThumbnail.Enqueue(
                wanted: () => item.OnScreen && !_closed,
                draw: () => MeshThumbnail.Render(() => Provider.LoadPackageObject(pkg + "." + pkg.Substring(pkg.LastIndexOf('/') + 1))),
                done: drawn =>
                {
                    Volatile.Write(ref item.Queued, 0);
                    if (drawn == null) { item.NoPicture = true; return; }
                    MeshThumbnail.WriteCache(gf, drawn);
                    var img = WuwaTiles.Decode(drawn, WuwaTiles.TilePixels);
                    Dispatcher.BeginInvoke(() => { item.Picture = img; Got(); });
                },
                dropped: () => Volatile.Write(ref item.Queued, 0));
        });
    }

    // ------------------------------------------------------------------ the selected mesh

    private Item Selected => TileList.SelectedItems.Count == 1 ? TileList.SelectedItem as Item : null;
    private List<Item> SelectedAll
    {
        get { var set = TileList.SelectedItems.OfType<Item>().ToHashSet(); return TileList.Items.OfType<Item>().Where(set.Contains).ToList(); }
    }

    private async void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_restoring) return;
        int count = TileList.SelectedItems.Count;
        ExportButton.IsEnabled = count > 0;
        ExportButton.Content = count > 1 ? $"Export {count:N0} meshes" : "Export";
        DetailButtons.IsEnabled = FavouriteButton.IsEnabled = count == 1;
        DetailButtons.Visibility = FavouriteButton.Visibility = count == 1 ? Visibility.Visible : Visibility.Collapsed;
        _mesh = null;
        _selCts?.Cancel(); _wheelCts?.Cancel();
        _info = null; _allMaterials = false; MoreMaterialsButton.Visibility = Visibility.Collapsed;
        BigAngle.Text = ""; BigSize.Text = "";
        _exportedText = null; _exportedWords = null;
        ShowSize();
        InfoGrid.Children.Clear(); InfoGrid.RowDefinitions.Clear();
        KitList.ItemsSource = null; KitHeader.Visibility = Visibility.Collapsed;
        BigMosaic.Children.Clear(); BigMosaic.Visibility = Visibility.Collapsed;
        BigView.Clear(); BigView.Visibility = Visibility.Collapsed; BigLarge.Visibility = Visibility.Collapsed; BigAngle.Text = "";
        BigFrame.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Watermark.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PathText.ToolTip = null;
        if (count == 0)
        {
            // nothing picked: say where we are and sum up the list
            BigPicture.Source = null;
            DetailsSection.Header = "This list";
            var place = CurrentNode;
            NameText.Text = (CurrentRegion?.Name ?? "All regions") + (place != null && place != _allNode ? " › " + place.Label : "");
            PathText.Text = "Click a tile to see it here. Ctrl or Shift + click picks several.";
            var shownNow = TileList.Items.OfType<Item>().ToList();
            AddInfo("Meshes", $"{shownNow.Count:N0}");
            AddExported(() => $"{shownNow.Count(i => i.Exported):N0}");
            AddInfo("Favourites", $"{shownNow.Count(i => i.Favourite):N0}");
            InfoText.Text = "";
            return;
        }
        if (count > 1)
        {
            var sel = SelectedAll;
            BigPicture.Source = null; BigHint.Text = "";
            BigMosaic.Visibility = Visibility.Visible;
            int cells = Math.Min(6, sel.Count);
            BigMosaic.Columns = cells is 2 or 4 ? 2 : 3; BigMosaic.Rows = cells <= BigMosaic.Columns ? 1 : 2;
            foreach (var m in sel.Take(6))
                BigMosaic.Children.Add(new Border { Margin = new Thickness(2), Background = (Brush)FindResource("PickerPicturePlate"), ToolTip = m.Short,
                                                    Child = new Image { Source = m.Picture, Stretch = Stretch.Uniform, Margin = new Thickness(3) } });
            DetailsSection.Header = "Selection";
            NameText.Text = $"{count:N0} meshes selected";
            PathText.Text = string.Join(", ", sel.Take(6).Select(i => i.Short)) + (count > 6 ? $" and {count - 6:N0} more" : "");
            var groups = sel.GroupBy(i => i.Entry.Group).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
            AddInfo("From", string.Join(", ", groups.Take(3)) + (groups.Count > 3 ? $" +{groups.Count - 3}" : ""));
            double mb = MeshBytes(sel) / 1048576.0;
            AddInfo("Game files", (mb < 1 ? "under 1 MB" : $"about {mb:N0} MB") + ", plus materials and textures");
            AddExported(() => $"{sel.Count(i => i.Exported):N0} of {count:N0}");
            InfoText.Text = "Textures shared by several meshes are written once; files already in the Exports folder are kept.";
            return;
        }
        DetailsSection.Header = "Details";
        var item = Selected;
        var x = item.Entry;
        NameText.Text = item.Short;
        PathText.Text = item.CategoryText + " · " + (x.Look ?? "no region") + (x.Area != null ? " · " + x.Area : "");   // the subtitle; the path is in Details
        PathText.ToolTip = null;
        FavouriteButton.IsChecked = item.Favourite;
        SetFavouriteGlyph(item.Favourite);
        KitButton.IsEnabled = x.Kit != null;
        KitButton.Visibility = KitDot.Visibility = x.Kit != null ? Visibility.Visible : Visibility.Collapsed;
        OpenExportedButton.Visibility = OpenExportedDot.Visibility = item.Exported ? Visibility.Visible : Visibility.Collapsed;
        BigPicture.Source = null;   // no tile picture while the model loads
        BigHint.Text = "Loading the model ...";
        var kitAll = x.Kit == null ? new List<Item>() : _all.Where(i => i.Entry.Kit == x.Kit && i != item).OrderBy(i => i.Entry.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var kitPieces = kitAll.Take(24).ToList();
        AddInfo("Category", item.CategoryText, item.CategoryBrush);
        AddInfo("Region", (x.Look ?? "?") + (x.Area != null ? " · " + x.Area : ""));
        if (x.Set != null) AddInfo("Style set", x.Set);
        if (SizeWord(x.Size) is { } sw) AddInfo("Size class", sw);
        if (kitAll.Count > 0) AddInfo("Kit", $"{kitAll.Count + 1} variants");
        if (x.Interactive) AddInfo("Use", "interactive");
        AddExported(() => !item.Exported ? "Not yet" : item.ExportedAt is { } t ? $"Yes, {t:g}" : "Yes");
        AddInfo("Folder", Middle(x.Package, 44));
        ((FrameworkElement)InfoGrid.Children[^1]).ToolTip = x.Package;
        InfoText.Text = _run != null || MeshThumbnail.ExportRunning ? "Waiting for the export to finish ..." : "Reading the mesh ...";
        if (kitPieces.Count > 0) { KitList.ItemsSource = kitPieces; KitHeader.Visibility = Visibility.Visible; }
        var cts = _selCts = new CancellationTokenSource();
        try
        {
            var (info, view, mesh) = await Task.Run(() => DescribeAndBuild(x.Package, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            _mesh = mesh;
            if (view != null)
            {
                BigView.Show(view, SceneExport.PictureYaw, SceneExport.PicturePitch);
                BigView.Visibility = Visibility.Visible; BigLarge.Visibility = Visibility.Visible;
                BigHint.Text = ""; BigAngle.Text = "drag: turn · right drag: move · wheel: zoom";
            }
            else if (item.Picture != null) { BigPicture.Source = item.Picture; BigHint.Text = ""; }
            else BigHint.Text = "No picture";
            InfoText.Text = "";
            _info = info;
            ShowInfo(info);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!cts.IsCancellationRequested) InfoText.Text = "Could not read the mesh: " + ex.Message; }
    }

    /// <summary>Reads the mesh and builds it for the model view (waits while an export runs).</summary>
    private static (SceneExport.MeshInfo, Thumbnails.ViewMesh, CUE4Parse.UE4.Assets.Exports.UObject) DescribeAndBuild(string package, CancellationToken ct)
    {
        SceneExport.MeshInfo info = null;
        CUE4Parse.UE4.Assets.Exports.UObject loaded = null;
        Thumbnails.ViewMesh view = null;
        MeshThumbnail.Guarded(() =>
        {
            ct.ThrowIfCancellationRequested();
            info = SceneExport.Describe(Provider, package, out var mesh); loaded = mesh;
            ct.ThrowIfCancellationRequested();
            if (mesh != null) view = Thumbnails.BuildViewMesh(mesh, 1024);
            return Array.Empty<byte>();
        }, ct);
        return (info, view, loaded);
    }

    /// <summary>The model in a large window of its own.</summary>
    private void OnBigLarge(object sender, RoutedEventArgs e) => BigView.OpenLarge(Window.GetWindow(this), NameText.Text, (Brush)FindResource("PickerPicturePlate"));

    private static string Middle(string s, int max)
    {
        if (s == null || s.Length <= max) return s;
        int head = max / 3, tail = max - head - 1;
        return s.Substring(0, head) + "…" + s.Substring(s.Length - tail);
    }

    private void SetFavouriteGlyph(bool on)
    {
        FavouriteButton.Content = on ? "\uE735" : "\uE734";
        FavouriteButton.Foreground = on ? (Brush)FindResource("PickerGold") : (Brush)FindResource(AdonisUI.Brushes.ForegroundBrush);
    }

    private TextBlock _exportedText;
    private Func<string> _exportedWords;

    /// <summary>The "Exported" line, whose words are asked for again when an export or another folder changes them.</summary>
    private void AddExported(Func<string> words)
    {
        _exportedText = AddInfo("Exported", words());
        _exportedWords = words;
    }

    private void RefreshExported()
    {
        if (_exportedText != null) _exportedText.Text = _exportedWords();
        if (TileList.SelectedItems.Count == 1 && Selected is { } item)
            OpenExportedButton.Visibility = OpenExportedDot.Visibility = item.Exported ? Visibility.Visible : Visibility.Collapsed;
    }

    private TextBlock AddInfo(string key, string value, System.Windows.Media.Brush swatch = null)
    {
        int row = InfoGrid.RowDefinitions.Count;
        InfoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var k = new TextBlock { Text = key, FontSize = 13, Opacity = 0.55, Margin = new Thickness(0, 3, 10, 3) };
        var v = new TextBlock { Text = value, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3) };
        // Bahnschrift only for a value that is a number alone (an id, a count), so one row never mixes two fonts
        if (!string.IsNullOrEmpty(value) && value.All(ch => char.IsDigit(ch) || ch is ',' or '.' or ' ' or '×' or '%'))
            k.FontFamily = v.FontFamily = (System.Windows.Media.FontFamily)FindResource("PickerNumberFont");
        FrameworkElement cell = v;
        if (swatch != null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(2), Background = swatch, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(v);
            cell = sp;
        }
        Grid.SetRow(k, row); Grid.SetRow(cell, row); Grid.SetColumn(cell, 1);
        InfoGrid.Children.Add(k); InfoGrid.Children.Add(cell);
        return v;
    }

    private void ShowInfo(SceneExport.MeshInfo i)
    {
        if (i == null) return;
        if (i.Error != null) { InfoText.Text = "Could not read the mesh: " + i.Error; return; }
        if (i.Size != null)
        {
            string sz = $"{i.Size[0]:0.##} × {i.Size[1]:0.##} × {i.Size[2]:0.##} m";
            AddInfo("Real size", sz);
            BigSize.Text = sz;
        }
        if (i.Triangles > 0) AddInfo("Triangles", $"{i.Triangles:N0}" + (i.Lods > 1 ? $" (+{i.Lods - 1} lower-detail levels)" : ""));
        // names as counts, the full list in a tooltip: the details always fit under the preview
        if (i.Masters.Count == 1) AddInfo("Master", i.Masters[0]);
        else if (i.Masters.Count > 1) { AddInfo("Masters", $"{i.Masters.Count:N0}"); ((FrameworkElement)InfoGrid.Children[^1]).ToolTip = string.Join("\n", i.Masters); }
        var names = i.Slots.Select(sm => sm.Item2 == null ? $"{sm.Item1}: none" : sm.Item2.Substring(sm.Item2.LastIndexOf('/') + 1)).Distinct().ToList();
        var lodFree = names.Where(n => !(System.Text.RegularExpressions.Regex.Match(n, "^(.*)_LOD\\d+$") is { Success: true } m && names.Contains(m.Groups[1].Value))).ToList();
        if (lodFree.Count == 1) AddInfo("Material", lodFree[0]);
        else if (lodFree.Count > 1)
        {
            AddInfo("Materials", $"{lodFree.Count:N0}" + (names.Count > lodFree.Count ? $" (+{names.Count - lodFree.Count} lower-detail copies)" : ""));
            ((FrameworkElement)InfoGrid.Children[^1]).ToolTip = string.Join("\n", lodFree);
        }
    }

    private void OnMoreMaterials(object sender, RoutedEventArgs e)
    {
        if (_info == null || Selected is not { } item) return;
        _allMaterials = true;
        InfoGrid.Children.Clear(); InfoGrid.RowDefinitions.Clear();
        var x = item.Entry;
        AddInfo("Category", item.CategoryText, item.CategoryBrush);
        AddInfo("Region", (x.Look ?? "?") + (x.Area != null ? " · " + x.Area : ""));
        if (x.Set != null) AddInfo("Style set", x.Set);
        ShowInfo(_info);
    }

    private void OnKitPiece(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Item piece) return;
        if (!TileList.Items.Contains(piece)) { SearchBox.Text = ""; _searchTimer.Stop(); ApplyFilter(); }
        if (!TileList.Items.Contains(piece)) { StatusText.Text = "That piece is hidden by the filters"; return; }
        TileList.SelectedItems.Clear();
        TileList.SelectedItem = piece;
        TileList.ScrollIntoView(piece);
    }

    /// <summary>The selection's mesh packages on disk in the paks (materials and textures come on top and usually weigh more).</summary>
    private static long MeshBytes(List<Item> sel)
    {
        long bytes = 0;
        foreach (var i in sel)
            foreach (var ext in new[] { ".uasset", ".uexp", ".ubulk" })
                if (Provider.TryGetGameFile(i.Entry.Package + ext, out var gf)) bytes += gf.Size;
        return bytes;
    }

    private static string MeshEstimate(List<Item> sel)
    {
        long bytes = MeshBytes(sel);
        return $"The meshes alone are about {bytes / 1048576.0:N0} MB in the game files; their materials and textures come on top (textures shared by several meshes are written once, files already in the Exports folder are kept).";
    }

    private void OnFavourite(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        item.Favourite = !item.Favourite;
        if (item.Favourite) _favourites.Add(item.Entry.Package); else _favourites.Remove(item.Entry.Package);
        FavouriteButton.IsChecked = item.Favourite;
        SetFavouriteGlyph(item.Favourite);
        WuwaWorldAssetCache.WriteFavourites(_favourites);
        _favNode.Count = Filtered().Count(i => i.Favourite);
    }

    private void OnSelectKit(object sender, RoutedEventArgs e)
    {
        if (Selected?.Entry.Kit is not { } kit) return;
        var pieces = TileList.Items.OfType<Item>().Where(i => i.Entry.Kit == kit).ToList();
        _restoring = true;   // the details follow once, not for every piece
        try
        {
            TileList.SelectedItems.Clear();
            foreach (var p in pieces) TileList.SelectedItems.Add(p);
        }
        finally { _restoring = false; }
        OnSelectionChanged(TileList, null);
        int all = _all.Count(i => i.Entry.Kit == kit);
        StatusText.Text = $"{pieces.Count} kit pieces selected" + (all > pieces.Count ? $" ({all - pieces.Count} more are hidden by the filters)" : "");
    }

    private void OnTileDoubleClick(object sender, MouseButtonEventArgs e) { if (BigLarge.IsVisible) OnBigLarge(sender, e); }

    /// <summary>The mesh's path in the game files, for other programs that read them.</summary>
    private void OnCopyPath(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        StatusText.Text = ClipboardText.Set(item.Entry.Package) ? "Copied: " + item.Entry.Package : "The clipboard is in use by another program; try again.";
    }

    private void OnOpenExported(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        string dir = Path.Combine(ExportRoot, Path.GetDirectoryName(item.Entry.Package.Replace('/', Path.DirectorySeparatorChar)) ?? "");
        while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
        OpenExplorer(string.IsNullOrEmpty(dir) ? ExportRoot : dir);
    }

    private static void OpenExplorer(string dir)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); } catch { }
    }

    // ------------------------------------------------------------------ cache

    private async void OnClearCache(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (_runs.Count > 0) { ProgressPanel.Visibility = Visibility.Visible; ProgressText.Text = "Clear the cache when the exports are done."; return; }
        var listed = TileList.Items.OfType<Item>().ToList();
        if (MessageBox.Show(Window.GetWindow(this), $"Draw the pictures of the {listed.Count:N0} meshes shown again, and read the whole mesh list from the game again (a few seconds)?\n\nFavourites and exported files are kept.",
                            "Clear cache", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await Task.Run(() =>
        {
            foreach (var i in listed)
                if (Provider.TryGetGameFile(i.Entry.Package + ".uasset", out var gf)) MeshThumbnail.DeleteCache(gf);
        });
        _loaded = false;
        TileList.ItemsSource = null;
        await LoadAsync(true);
    }

    // ------------------------------------------------------------------ the size line

    private CancellationTokenSource _sizeCts;

    /// <summary>What the selection would add to the export folder, a moment after it settled.</summary>
    private async void ShowSize()
    {
        _sizeCts?.Cancel();
        var cts = _sizeCts = new CancellationTokenSource();
        string root = ExportRoot;
        WuwaExportSize.Size? size = null;
        var packages = SelectedAll.Select(i => i.Entry.Package).ToList();
        bool lods = AllLodsBox.IsChecked == true;
        if (packages.Count == 0) { SizeText.Visibility = Visibility.Collapsed; return; }
        try
        {
            await Task.Delay(150, cts.Token);
            size = await Task.Run(() => WuwaExportSize.Meshes(packages, lods, root, cts.Token), cts.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { Serilog.Log.Warning(e, "The size of the export could not be worked out"); }
        if (cts.IsCancellationRequested) return;
        SizeText.Text = WuwaExportSize.Line(size, root, out bool tooMuch) ?? "";
        SizeText.Visibility = SizeText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SizeText.SetResourceReference(TextBlock.ForegroundProperty, tooMuch ? "StudioSignal" : "StudioDim");
    }

    private void OnLods(object sender, RoutedEventArgs e) => ShowSize();

    // ------------------------------------------------------------------ export

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        var sel = SelectedAll;
        if (sel.Count == 0) return;
        long meshBytes = MeshBytes(sel);
        if ((sel.Count > 200 || meshBytes > 512L << 20) &&
            MessageBox.Show(Window.GetWindow(this), $"Export {sel.Count:N0} meshes with their materials and textures into\n{ExportRoot}?\nThis can take a while and several GB.\n\n{MeshEstimate(sel)}",
                            "Export", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var opt = new SceneExport.Options(CompanionsBox.IsChecked == true, AllLodsBox.IsChecked == true, PicturesBox.IsChecked == true);
        if (StudioSettings.Now.ExportProblem() is { } gone) { ProgressPanel.Visibility = Visibility.Visible; ProgressText.Text = gone; return; }
        var entries = sel.Select(i => i.Entry).ToList();
        string name = entries.Count > 1 ? $"{entries.Count:N0} meshes" : sel[0].Short;
        string key = $"{opt} " + string.Join("|", entries.Select(x => x.Package));
        ProgressPanel.Visibility = Visibility.Visible;
        if (_run == null) ExportProgress.Visibility = Visibility.Collapsed;
        if (WuwaExportQueue.Has(QueueMode, key)) { ProgressText.Text = $"{name}: already in the queue."; return; }
        var run = new Run();
        if (WuwaExportQueue.Busy && _run == null) ProgressText.Text = "Waiting in the export queue ...";
        run.Job = WuwaExportQueue.Add(QueueMode, name, () => StopRun(run), key);
        _runs.Add(run);
        ShowQueue();
        await run.Job.WaitTurnAsync();
        if (run.Job.State == WuwaJobState.Cancelled)
        {
            _runs.Remove(run); run.Stop.Dispose();
            if (_run == null) ProgressText.Text = $"{name}: taken out of the queue.";
            ShowQueue();
            return;
        }
        _run = run;
        ExportProgress.Visibility = Visibility.Visible;
        ExportProgress.Value = 0;
        ShowQueue();
        long last = 0;
        void Progress(int done, int total, string label)
        {
            long now = Environment.TickCount64;
            if (now - last < 100 && done < total) return;
            last = now;
            Dispatcher.BeginInvoke(() => { if (_run != run) return; ExportProgress.Value = total > 0 ? (double)done / total : 0; ProgressText.Text = $"{done:N0} / {total:N0}  {label}"; run.Job.Report(ExportProgress.Value); });
        }
        SceneExport.Result result = null;
        try
        {
            if (StudioSettings.Now.ExportProblem() is { } lost) { ProgressText.Text = lost; Finish(WuwaJobState.Failed); return; }   // its drive went while this waited
            await Game.LoadVirtualPaths();
            using var pause = await MeshThumbnail.PauseForExportAsync();   // no grid pictures in between (same packages and decoders)
            var ct = run.Stop.Token;
            string root = ExportRoot, version = WuwaChainExport.GameVersionOfInstall();
            StudioLog.Line($"World assets: exporting {entries.Count} mesh(es) -> {root} ...");
            result = await Task.Run(() => SceneExport.Run(Provider, root, entries, opt, StudioLog.Line, ct, Progress, version));
        }
        catch (Exception x) { Serilog.Log.Error(x, "The export of world assets failed"); ProgressText.Text = "The export stopped. " + Trouble.WordsOrLog(x); }
        if (result == null) { Finish(WuwaJobState.Failed); return; }
        bool failed = !result.Cancelled && result.Done.Count == 0 && result.Meshes > 0;
        string summary = (result.Cancelled ? "Cancelled: " : failed ? "Nothing was exported: " : "Done: ") +
                         $"{result.Done.Count:N0} of {result.Meshes:N0} meshes, {result.Packages:N0} packages written, {result.AlreadyPresent:N0} already there" +
                         (result.Missing > 0 ? $", {result.Missing} missing" : "") + (result.Errors > 0 ? $", {result.Errors} errors (see the log)" : "") +
                         (opt.Pictures ? $", {result.Pictures:N0} pictures" : "") + $", {result.Seconds:N0} s" + (result.Errors > 0 && Trouble.Full(ExportRoot) ? ". The drive is full" : "");
        ProgressText.Text = summary;
        var (folder, file) = ExportedPlace(result.Done.Count > 0 ? result.Done : entries.Select(x => x.Package).ToList());
        Finish(result.Cancelled ? WuwaJobState.Cancelled : failed ? WuwaJobState.Failed : WuwaJobState.Done, folder, file, result.Errors > 0);
        StudioLog.Line("World assets: " + summary + " -> " + result.Index);
        var now = DateTime.Now;
        foreach (var pkg in result.Done)
            if (_byPackage.TryGetValue(pkg, out var it)) { it.Exported = true; it.ExportedAt = now; }
        ApplyFilter();
        RefreshExported();

        // the page lets go of this run, then the queue goes on (the next one may start at once)
        void Finish(WuwaJobState state, string where = null, string select = null, bool problems = false)
        {
            _run = null; _runs.Remove(run); run.Stop.Dispose();
            ExportProgress.Visibility = Visibility.Collapsed;   // the summary stays; a full bar would keep the theme's animation running
            WuwaExportQueue.Finish(run.Job, state, ProgressText.Text, where, select, problems);
            ShowSize();
        }
    }

    /// <summary>One press of Export: its place in the queue and its own stop.</summary>
    private sealed class Run
    {
        public WuwaExportJob Job;
        public readonly CancellationTokenSource Stop = new();
    }

    private const string QueueMode = "World assets";
    private readonly List<Run> _runs = new();   // running and waiting, the oldest first
    private Run _run;                           // the one that exports now

    /// <summary>The Cancel button and the line of what waits.</summary>
    private void ShowQueue()
    {
        var stops = _run ?? _runs.LastOrDefault();
        CancelButton.Visibility = stops != null ? Visibility.Visible : Visibility.Collapsed;
        if (stops != null) CancelButton.ToolTip = _run != null ? $"Stop the export of {_run.Job.Name}" : $"Take {stops.Job.Name} out of the queue";
        QueueNote.Text = WuwaExportQueue.WaitingText(QueueMode) ?? "";
        QueueNote.Visibility = QueueNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOpenRoot(object sender, RoutedEventArgs e) => OpenExplorer(ExportRoot);

    /// <summary>Where exported meshes went: the folder they share below the Exports root, and for one mesh its .uemodel file.</summary>
    private static (string Folder, string File) ExportedPlace(IReadOnlyList<string> packages)
    {
        if (packages.Count == 0) return (ExportRoot, null);
        string Dir(string p) => Path.GetDirectoryName(Path.Combine(ExportRoot, p.Replace('/', Path.DirectorySeparatorChar)))!;
        string common = Dir(packages[0]);
        foreach (var p in packages.Skip(1))
        {
            string d = Dir(p);
            while (!d.StartsWith(common + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && !d.Equals(common, StringComparison.OrdinalIgnoreCase))
                common = Path.GetDirectoryName(common) ?? ExportRoot;
        }
        string file = packages.Count == 1 ? Path.Combine(ExportRoot, packages[0].Replace('/', Path.DirectorySeparatorChar) + ".uemodel") : null;
        return (common, file);
    }

    private void OnChangeRoot(object sender, RoutedEventArgs e)
    {
        if (WuwaExportQueue.Busy) { ProgressPanel.Visibility = Visibility.Visible; if (_run == null) ProgressText.Text = "Change the folder when the exports are done."; return; }
        var dlg = new Ookii.Dialogs.Wpf.VistaFolderBrowserDialog { ShowNewFolderButton = true, SelectedPath = ExportRoot };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        StudioSettings.SetExportFolder(dlg.SelectedPath);
    }

    private void OnExportFolderChanged(string old, string now)
    {
        RootText.Text = ExportRoot;
        ShowSize();
        if (_all != null) _ = ReloadExportedAsync();
    }

    /// <summary>The exported marks for the newly picked Exports folder.</summary>
    private async Task ReloadExportedAsync()
    {
        var exported = await Task.Run(() => SceneExport.ReadIndex(ExportRoot)["entries"] as Newtonsoft.Json.Linq.JObject);
        foreach (var i in _all)
        {
            var row = exported?[Thumbnails.KeyOf(i.Entry.Package)] as Newtonsoft.Json.Linq.JObject;
            i.Exported = row != null;
            i.ExportedAt = row != null && DateTime.TryParse((string)row["exported"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t) ? t : null;
        }
        ApplyFilter();
        RefreshExported();
    }

    private bool _loadedOnce;

    /// <summary>The Studio closes: stop timers, reads and a running export.</summary>
    public void Shutdown() { _closed = true; StudioSettings.ExportFolderChanged -= OnExportFolderChanged; WuwaExportQueue.Changed -= ShowQueue; _searchTimer.Stop(); _run?.Stop.Cancel(); _selCts?.Cancel(); _wheelCts?.Cancel(); }

    /// <summary>Stops this page's running export; when all of them still wait, takes the last one out.</summary>
    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_run != null) StopRun(_run);
        else if (_runs.LastOrDefault() is { } last) WuwaExportQueue.Cancel(last.Job);
    }

    private void StopRun(Run run)
    {
        if (run != _run) return;
        run.Stop.Cancel();
        ProgressText.Text = "Cancelling after the mesh being exported ...";
    }
}
