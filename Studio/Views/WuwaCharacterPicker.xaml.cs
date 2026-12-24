// ---- WuWa character picker (our own code). ----
// Lists the catalog from the game's files and tables (WuwaExtract.Roles.Catalog: characters, skins, monsters, NPCs, NPC looks,
// weapons, props; names in the language of the settings). One tile per body model: the blueprints and skins that share a body mesh
// are the versions of one tile (the Version list on the right). Left: groups and folders; above the tiles: search, the Show strip
// and the Filters menu; right: picture, details, related entries, options and the export through WuwaChainExport.RunCharacterAsync.
// Tile pictures are drawn only for tiles on screen: the game icon (cached PNG), else a flat picture of the entry's mesh through
// the explorer's preview queue and disk cache (MeshThumbnail).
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
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion.Textures;
using ResonanceStudio.Base;
using ResonanceStudio.ViewModels;
using Newtonsoft.Json.Linq;
using SkiaSharp;
using WuwaExtract;

namespace ResonanceStudio.Views;

public partial class WuwaCharacterPicker
{
    // ------------------------------------------------------------------ view items

    public abstract class Notify : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>One catalog entry. A tile is an Item too: the head of its versions (Versions, itself first), or an entry alone.</summary>
    public sealed class Item : Notify, IOnScreen
    {
        public RoleEntry Entry { get; init; }
        public string PartWord { get; init; } = "";   // " + scabbard" / " · pair": the weapon's other half is folded into this tile
        public string Key { get; init; }           // stable id of the entry (favourites, new-in-version)
        public string ExportKey { get; init; }     // the package WW_Exports.json records for it
        public string Label { get; init; }         // folder label on the left
        public string NameText { get; init; }      // search tier 0: the name
        public string OwnerText { get; init; }     // tier 1: owners, category
        public string FolderText { get; init; }    // tier 2: folder, blueprint, setup
        public string IdText { get; init; }        // tier 3: id
        public int Rank;
        public List<Item> Versions;                // the tile's versions, the head first; null for an entry alone
        public Item Head;                          // the tile this entry is a version of (itself when it is the head or alone)
        public Item Chosen;                        // the version picked in the Version list
        public Item Hit;                           // the version the search matched (when it isn't the head)
        public IEnumerable<Item> Members => Versions ?? (IEnumerable<Item>)new[] { this };
        public bool Folded => Head != null && Head != this;
        /// <summary>A weapon's type icon (from its id), else null.</summary>
        public string TypeSlot => Entry.Type == EntryType.Weapon ? WuwaExtract.GameIcons.WeaponTypeSlot(Entry.Id?.ToString()) ?? FolderTypeOf(Entry.Category) : null;
        public Visibility TypeVisibility => TypeSlot == null ? Visibility.Collapsed : Visibility.Visible;
        public string TypeTip => TypeWord(TypeSlot);
        /// <summary>What a tile without a picture shows: the weapon type, else its group's icon.</summary>
        public string MissingSlot => TypeSlot ?? (Entry.Group == Roles.VehiclesGroup ? "group.vehicles" : Entry.Type == EntryType.Prop ? "group.misc" : Entry.Group switch
        {
            Roles.Characters => "group.characters", Roles.Npcs => "group.npcs", Roles.Monsters => "group.monsters",
            Roles.WeaponsAndProps => "group.weapons", _ => "group.misc",
        });
        /// <summary>Our own drawing for a tile without a picture (the game's group icons are thin shapes that read small):
        /// the weapon type, a crate for props, else the group's figure.</summary>
        public string MissingDrawing => TypeSlot is { } ts && ts.StartsWith("weapon.") ? ts.Substring(7) : Entry.Type == EntryType.Prop && Entry.Group == Roles.WeaponsAndProps ? "crate" : Entry.Group switch
        {
            Roles.Characters => "person", Roles.Npcs => "people", Roles.Monsters => "mask", Roles.WeaponsAndProps => "blades",
            Roles.VehiclesGroup => Vehicles.FlatPart(Entry.FolderName) ? "sparkle" : Vehicles.FolderOf(Entry.Folder) switch { Vehicles.Gliders => "glider", Vehicles.Wings => "wings", Vehicles.Boats => "boat", Vehicles.Mechs => "person", Vehicles.MechParts => "crate", _ => "bike" },
            _ => "box",
        };
        /// <summary>A playable character's element (from its role id, or a version's) and rarity (from the role table, set once read).</summary>
        public int Element => Members.Select(v => Roles.ElementOf(v.Entry.Id)).FirstOrDefault(e => e > 0);
        public string ElementSlot => Element > 0 ? "element." + Element : null;
        public System.Windows.Media.Brush ElementBrush => WuwaLook.Element(Element);
        public Visibility ElementVisibility => Element > 0 ? Visibility.Visible : Visibility.Collapsed;
        public string ElementTip => WuwaLook.ElementName(Element);
        private int _stars;
        public int Stars { get => _stars; set { _stars = value; Changed(nameof(RarityBrush)); } }
        public System.Windows.Media.Brush RarityBrush => WuwaLook.Rarity(_stars) ?? System.Windows.Media.Brushes.Transparent;
        public Visibility MissingVisibility => _noPicture && _picture == null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility LetterVisibility => !_noPicture && _picture == null ? Visibility.Visible : Visibility.Collapsed;
        public string VersionLabel { get; set; }
        public string IconPackage;                 // the game icon the tile may show (null when it belongs to another body)
        public override string ToString() => VersionLabel ?? Title ?? Entry.DisplayName;
        public string Title { get; set; }
        public string Initial => _noPicture ? "\uE91B" : Title is { Length: > 0 } t ? t.Substring(0, 1).ToUpperInvariant() : "?";
        public string Kind => Entry.Group == Roles.VehiclesGroup ? VehicleKind : Entry.Type switch
        {
            EntryType.NpcLook => Entry.Unnamed ? "Look (no name)" : "Look",
            EntryType.Prop when Entry.Group is Roles.Npcs or Roles.Monsters => "Model · " + (Pretty(Entry.Category) ?? Entry.Category),
            EntryType.Prop => (Entry.IsAccessory ? "Accessory" : "Prop") + (Entry.Owners is { Count: > 0 } o ? " · " + string.Join(", ", o.Select(x => x.Name).Distinct()) : ""),
            EntryType.Weapon => (TypeTip ?? (IsExile(Entry.Category) ? "Exile weapon" : Pretty(Entry.Category)) ?? "Weapon") + PartWord,   // the player-facing type name, matching its icon
            EntryType.Skin => SkinName(Entry.Name),
            _ => Label,
        };
        /// <summary>A vehicle's second line: what it is, and whose bike where the game says.</summary>
        private string VehicleKind => (Vehicles.FolderOf(Entry.Folder) switch
            {
                Vehicles.Bikes => "Bike", Vehicles.Boats => "Boat", Vehicles.Gliders => "Glider", Vehicles.Wings => "Wings", Vehicles.BikeParts => "Bike part", Vehicles.Mechs => "Mech", Vehicles.MechParts => "Mech part", _ => "Vehicle",
            }) + (Entry.Owners is { Count: > 0 } o ? " · " + string.Join(", ", o.Select(x => x.Name).Distinct())
                  : Entry.Type == EntryType.Blueprint && Vehicles.BikeNote(Entry.BlueprintName) is { } note ? " · " + note : "");
        public string BaseSub;
        private string _sub;
        /// <summary>The tile's second line: the kind and the version count, or what tells it apart from tiles of the same name.</summary>
        public string Sub { get => _sub ?? BaseSub ?? Kind; set { _sub = value; Changed(nameof(Sub)); } }
        public string RelationText { get; set; }
        /// <summary>Points at a mesh or has a game icon (false for spawners, crowd and AI settings, base classes).</summary>
        public bool OwnModel => Entry.Meshes?.Any(Thumbnails.IsModel) == true || Entry.Components?.Any(c => c.Mesh != null) == true || Entry.Icon != null;
        public bool HasModel => Members.Any(v => v.OwnModel);
        public string Badge => Entry.Type switch { EntryType.Skin => "Skin", EntryType.NpcLook => "Look", _ => null };
        public Visibility BadgeVisibility => Badge == null ? Visibility.Collapsed : Visibility.Visible;
        public string Tip => $"{Entry.DisplayName}\n{Entry.Setup ?? Entry.Blueprint ?? Entry.Folder}" + (Entry.Id is { } id ? $"\nid {id}" : "")
                             + (Versions is { Count: > 1 } v ? $"\n{v.Count} versions: " + string.Join(", ", v.Take(8).Select(x => x.VersionLabel)) + (v.Count > 8 ? " …" : "") : "");
        private ImageSource _picture;
        public ImageSource Picture { get => _picture; set { _picture = value; Changed(nameof(Picture)); Changed(nameof(InitialVisibility)); Changed(nameof(MissingVisibility)); Changed(nameof(LetterVisibility)); } }
        public Visibility InitialVisibility => _picture == null ? Visibility.Visible : Visibility.Collapsed;
        public int OnScreenCount;
        public bool OnScreen => Volatile.Read(ref OnScreenCount) > 0;
        public void Shown() => Interlocked.Increment(ref OnScreenCount);
        public void Hidden() { if (Interlocked.Decrement(ref OnScreenCount) < 0) Interlocked.Exchange(ref OnScreenCount, 0); }
        public int Queued;
        bool _noPicture;
        /// <summary>No picture can be made (no mesh, or it would not draw): a picture glyph instead of the loading letter.</summary>
        public bool NoPicture { get => _noPicture; set { _noPicture = value; Changed(nameof(Initial)); Changed(nameof(InitialFont)); Changed(nameof(MissingVisibility)); Changed(nameof(LetterVisibility)); } }
        public FontFamily InitialFont => _noPicture ? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") : new FontFamily("Segoe UI");
        private bool _fav;
        public bool Favourite { get => _fav; set { _fav = value; Changed(nameof(FavouriteVisibility)); } }
        public Visibility FavouriteVisibility => _fav ? Visibility.Visible : Visibility.Collapsed;
        // export marks: each entry's own; a tile counts as exported when any of its versions is
        private string _exportedVersion;
        private DateTime? _exportedAt;
        private bool _old;
        public void SetExported(string version, DateTime? at, string current)
        {
            _exportedVersion = version; _exportedAt = at;
            _old = version != null && current != null && version != current;
        }
        public void RaiseExport() { Changed(nameof(ExportedVisibility)); Changed(nameof(StateGlyph)); Changed(nameof(ExportTip)); }
        public bool OwnExported => _exportedVersion != null;
        public bool OwnOutOfDate => _old;
        public DateTime? OwnExportedAt => _exportedAt;
        public string ExportedVersion => _exportedVersion;
        public bool Exported => Members.Any(v => v.OwnExported);
        public bool OutOfDate => Exported && Members.Where(v => v.OwnExported).All(v => v._old);
        public DateTime? ExportedAt => Members.Max(v => v._exportedAt);
        public Visibility ExportedVisibility => Exported ? Visibility.Visible : Visibility.Collapsed;
        public string StateGlyph => OutOfDate ? "\uE895" : "\uE73E";
        public string ExportTip
        {
            get
            {
                var done = Members.Where(v => v.OwnExported).ToList();
                string which = Versions != null ? " (" + string.Join(", ", done.Take(4).Select(v => v.VersionLabel)) + (done.Count > 4 ? " …" : "") + ")" : "";
                return (OutOfDate ? "Out of date: exported from an older game version" : "Exported") + which;
            }
        }
    }

    public enum NodeKind { All, Group, Folder }
    public enum Show { All, Favourites, Exported, OutOfDate, New }

    /// <summary>A row of the left list: All, a group or a folder of a group.</summary>
    public sealed class Node : Notify
    {
        public string Label { get; init; }
        public string Tip { get; init; }
        public NodeKind Kind { get; init; }
        public string Group { get; init; }
        public string Folder { get; init; }
        /// <summary>A small heading drawn above the row (Weapons / Props inside Weapons &amp; Props).</summary>
        public string Caption { get; init; }
        public Visibility CaptionVisibility => Caption == null ? Visibility.Collapsed : Visibility.Visible;
        public Thickness Indent => new(Kind == NodeKind.Folder ? 18 : 4, 0, 0, 0);
        public FontWeight Weight => Kind == NodeKind.Folder ? FontWeights.Normal : FontWeights.SemiBold;
        public List<Node> Children { get; } = new();
        private int _count;
        public int Count { get => _count; set { _count = value; Changed(nameof(CountText)); Changed(nameof(RowOpacity)); } }
        public string CountText => _count.ToString("N0");
        public double RowOpacity => _count == 0 ? 0.4 : 1;
        public bool Hidden;
        private bool _expanded;
        public bool IsExpanded { get => _expanded; set { _expanded = value; Changed(nameof(Chevron)); } }
        public string Chevron => _expanded ? "\uE70D" : "\uE76C";
        public Visibility ChevronVisibility => Kind == NodeKind.Group && Children.Count > 0 ? Visibility.Visible : Visibility.Hidden;
        /// <summary>The game icon of a group row (our own drawing when the game has none).</summary>
        public string IconSlot => Kind switch
        {
            NodeKind.All => "group.all",
            NodeKind.Group => Group switch
            {
                Roles.Characters => "group.characters", Roles.Npcs => "group.npcs", Roles.Monsters => "group.monsters",
                Roles.WeaponsAndProps => "group.weapons", Roles.VehiclesGroup => "group.vehicles", _ => "group.misc",
            },
            _ => null,
        };
        public Visibility IconVisibility => IconSlot == null ? Visibility.Collapsed : Visibility.Visible;
        public bool Matches(Item i) => Kind switch
        {
            NodeKind.Group => i.Entry.Group == Group,
            NodeKind.Folder => i.Entry.Group == Group && i.Label == Folder,
            _ => true,
        };
    }

    // ------------------------------------------------------------------ state

    public static readonly DependencyProperty TileSizeProperty = DependencyProperty.Register(nameof(TileSize), typeof(double), typeof(WuwaCharacterPicker), new PropertyMetadata(120.0));
    public double TileSize { get => (double)GetValue(TileSizeProperty); set => SetValue(TileSizeProperty, value); }

    private List<Item> _all = new();               // every entry
    private List<Item> _tiles = new();             // tile heads and entries alone
    private readonly ObservableCollection<Node> _rows = new();
    private readonly List<Node> _groups = new();
    private Node _allNode, _place;
    private Show _show = Show.All;
    private HashSet<string> _newKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasPrevious;
    private HashSet<string> _favourites = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Anims, int Faces, int Dialogue)> _animCounts = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded, _loading, _closed, _cached, _restoring, _rowsRestoring, _suppress, _versionsFilling;
    private Node _emptyTarget;
    private bool _emptyShowAll;
    private string _gameVersion;
    private CancellationTokenSource _selCts, _wheelCts;
    private CUE4Parse.UE4.Assets.Exports.UObject _mesh;
    private readonly System.Windows.Threading.DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private static readonly SemaphoreSlim IconGate = new(2);
    private static string ExportRoot => StudioSettings.Now.ExportFolder;
    private static CUE4Parse.FileProvider.Vfs.AbstractVfsFileProvider Provider => Game.Provider;

    public WuwaCharacterPicker()
    {
        InitializeComponent();
        SourceList.ItemsSource = _rows;
        WuwaTiles.WatchFrames(TileList, "character picker");
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); ApplyFilter(); };
        SearchBox.TextChanged += (_, _) => SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        // one primary style everywhere: 40 % while there is nothing to export, and the tooltip says why
        var exportTip = ExportButton.ToolTip;
        // the Version list: the same edge as the Filters menu, so it stands off the Details behind it
        VersionBox.DropDownOpened += (_, _) =>
        {
            if (VersionBox.Template?.FindName("PART_Popup", VersionBox) is not System.Windows.Controls.Primitives.Popup pop || pop.Child == null) return;
            var b = pop.Child as Border ?? FirstBorder(pop.Child);
            if (b == null) return;
            b.BorderBrush = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
            b.BorderThickness = new Thickness(1);
        };
        ToolTipService.SetShowOnDisabled(ExportButton, true);
        void ExportTip() => ExportButton.ToolTip = ExportButton.IsEnabled ? exportTip : "Pick one or more entries first";
        ExportButton.IsEnabledChanged += (_, _) => ExportTip();
        ExportTip();
        RootText.Text = Middle(ExportRoot, 44);
        RootText.ToolTip = ExportRoot;
        StudioSettings.ExportFolderChanged += OnExportFolderChanged;
        WuwaExportQueue.Changed += OnQueueChanged;
        IsVisibleChanged += (_, _) => ShowWaitingModel();
        Loaded += async (_, _) => { if (_loadedOnce) return; _loadedOnce = true; await LoadAsync(false); };   // a mode is loaded again on every switch
    }

    // ------------------------------------------------------------------ loading

    private Dictionary<string, Vehicles.Bike> _bikes = new();

    /// <summary>A bike blueprint with its game name, owner and frame picture from the bike table; any other entry as it is.</summary>
    private static RoleEntry AsBike(RoleEntry r, Dictionary<string, Vehicles.Bike> bikes)
    {
        if (Vehicles.FolderOf(r.Folder) == null) return r;
        if (r.Type != EntryType.Blueprint || r.Blueprint == null || !bikes.ContainsKey(Rules.Normalize(r.Blueprint, out _) ?? r.Blueprint.Trim('/')))
            return (Vehicles.PlainName(r.FolderName) ?? (r.Type == EntryType.Blueprint ? Vehicles.PlainName(r.BlueprintName.Replace("BP_", "")) : null)) is { } plain
                   ? (plain.IndexOf(" · ", StringComparison.Ordinal) is var cut and > 0
                      ? r with { Name = plain.Substring(0, cut), Variant = null, Unnamed = false, Owners = new[] { new Owner(null, plain.Substring(cut + 3)) } }
                      : r with { Name = plain, Variant = null, Unnamed = false }) : r;
        if (!bikes.TryGetValue(Rules.Normalize(r.Blueprint, out _) ?? r.Blueprint.Trim('/'), out var b)) return r;
        return r with { Name = b.Name, Variant = null, Icon = b.Icon ?? r.Icon, Unnamed = false,
                        Owners = b.Owner != null ? new[] { new Owner(null, b.Owner) } : r.Owners };
    }

    private static string EntryKey(RoleEntry e) => $"{e.Type}|{e.Setup ?? e.Blueprint ?? e.Folder}|{e.Name}";

    /// <summary>The package WW_Exports.json records for an export of this entry (ChainExport.RunCharacter's root).</summary>
    private static string ExportKeyOf(RoleEntry e)
    {
        if (e.Setup != null) return e.Setup;
        if (e.Blueprint != null) return Rules.Normalize(e.Blueprint, out _) ?? e.Blueprint.Trim('/');
        string first = e.Meshes?.FirstOrDefault();
        int model = first?.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase) ?? -1;
        return model > 0 ? first.Substring(0, model) : first ?? e.Folder;
    }

    /// <summary>The weapon folder of the Exiles.</summary>
    private static bool IsExile(string category) => string.Equals(category, "Liufangzhe", StringComparison.OrdinalIgnoreCase);

    /// <summary>A game folder or category word as a label: capitalised, "NoMesh" (enemies that borrow another's mesh) in plain words.</summary>
    public static string Pretty(string s) => string.IsNullOrEmpty(s) ? s
        : s.Equals("NoMesh", StringComparison.OrdinalIgnoreCase) ? "No own mesh"
        : IsExile(s) ? "Exile Weapons"
        : char.ToUpperInvariant(s[0]) + s.Substring(1);

    private static Border FirstBorder(DependencyObject root)
    {
        for (int k = 0; k < VisualTreeHelper.GetChildrenCount(root); k++)
        {
            var c = VisualTreeHelper.GetChild(root, k);
            if (c is Border b) return b;
            if (FirstBorder(c) is { } f) return f;
        }
        return null;
    }

    private static string Matches(int n, string what) => $"{n:N0} {what} match" + (n == 1 ? "" : "es");

    /// <summary>A long path with its middle cut out, so its start and its end (the entry's own folder) stay readable.</summary>
    private static string Middle(string s, int max)
    {
        if (s == null || s.Length <= max) return s;
        int head = max / 3, tail = max - head - 1;
        return s.Substring(0, head) + "…" + s.Substring(s.Length - tail);
    }

    /// <summary>"Rover: Spectro – Perpetual Spark" -> "Perpetual Spark".</summary>
    private static string SkinName(string name)
    {
        int dash = name.LastIndexOf('–');
        if (dash < 0) dash = name.LastIndexOf(" - ", StringComparison.Ordinal);
        return dash >= 0 ? name.Substring(dash + 1).Trim(' ', '-') : name;
    }

    /// <summary>Weapon folder word (Knuckles, Device ...) -> the weapon type icon most of its entries with an id have;
    /// so the folder, and its entries without an id (right-hand halves, scabbards), use the player-facing type name.</summary>
    private static Dictionary<string, string> _folderType = new(StringComparer.OrdinalIgnoreCase);
    private static string FolderTypeOf(string category) => category != null && _folderType.TryGetValue(category, out var s) ? s : null;
    private static string TypeWord(string slot) => slot == null ? null : char.ToUpperInvariant(slot[7]) + slot[8..];

    /// <summary>A sword's scabbard and a gauntlet's right hand are their own folders in the game, listed as entries without an id.
    /// Each is folded into the weapon it belongs to (same weapon name, the one with an id): one tile, and its export walks both
    /// folders. A half with no main weapon found stays its own entry.</summary>
    private static List<RoleEntry> FoldWeaponParts(List<RoleEntry> roles, Dictionary<RoleEntry, string> partWords)
    {
        static string PartOf(RoleEntry r) => r.Type != EntryType.Weapon || r.Id != null || r.WeaponName == null || r.Name == null ? null
            : r.Name.EndsWith(" (scabbard)", StringComparison.Ordinal) ? "scabbard" : r.Name.EndsWith(" (right)", StringComparison.Ordinal) ? "right" : null;
        var mains = roles.Where(r => r.Type == EntryType.Weapon && r.Id != null && r.WeaponName != null)
                         .GroupBy(r => r.WeaponName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var extra = new Dictionary<RoleEntry, (List<string> meshes, string word)>();
        var folded = new HashSet<RoleEntry>();
        foreach (var r in roles)
        {
            string part = PartOf(r);
            if (part == null || !mains.TryGetValue(r.WeaponName, out var main)) continue;
            if (!extra.TryGetValue(main, out var x)) extra[main] = x = (new List<string>(), null);
            x.meshes.AddRange(r.Meshes ?? Array.Empty<string>());
            extra[main] = (x.meshes, part == "scabbard" ? " + scabbard" : " · pair");
            folded.Add(r);
        }
        var list = new List<RoleEntry>(roles.Count);
        foreach (var r in roles)
        {
            if (folded.Contains(r)) continue;
            if (extra.TryGetValue(r, out var x))
            {
                var merged = r with { Meshes = (r.Meshes ?? Array.Empty<string>()).Concat(x.meshes).Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
                partWords[merged] = x.word;
                list.Add(merged);
            }
            else list.Add(r);
        }
        return list;
    }

    private static void LearnFolderTypes(IEnumerable<RoleEntry> roles)
    {
        _folderType = roles.Where(r => r.Type == EntryType.Weapon && r.Category != null)
            .Select(r => (r.Category, slot: WuwaExtract.GameIcons.WeaponTypeSlot(r.Id?.ToString())))
            .Where(x => x.slot != null)
            .GroupBy(x => x.Category, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.GroupBy(x => x.slot).OrderByDescending(s => s.Count()).First().Key, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The folder label of an entry inside its group (FemaleM, Boss, Sword, Character props ...).</summary>
    private static string LabelOf(RoleEntry e) => e.Group switch
    {
        Roles.WeaponsAndProps when e.IsAccessory => "Props · Accessories",   // wherever the game keeps them
        Roles.WeaponsAndProps => e.Kind.Equals("Prop", StringComparison.OrdinalIgnoreCase) ? "Props" + (e.Category != null ? " · " + Pretty(e.Category) : "") : TypeWord(FolderTypeOf(e.Category)) ?? Pretty(e.Category) ?? "Weapons",
        Roles.VehiclesGroup => Vehicles.FolderOf(e.Folder),
        Roles.Misc => Pretty(e.CategoryPath),
        _ => Pretty(e.Category ?? e.Kind),
    };

    private async Task LoadAsync(bool fresh)
    {
        if (_loading) return;
        _loading = true;
        _failed = false;
        Exception problem = null;
        string lang = Roles.LanguageFolder(StudioSettings.Now.Language.ToString());
        try
        {
            StatusText.Text = "Reading the catalog ...";
            // everything the list is made of is read beside the window and at the same time
            if (fresh) await Task.Run(WuwaCatalogCache.Clear);
            string key = await Task.Run(() => WuwaCatalogCache.Key(lang));
            var before = Task.Run(() => WuwaCatalogCache.PreviousEntries(key, lang));
            var bikeTable = Task.Run(() => WuwaCatalogCache.Kept("bikes", lang, () => Vehicles.Read(Provider, lang)));
            var roles = await Task.Run(() => WuwaCatalogCache.TryRead(key));
            _cached = roles != null;
            if (roles == null)
            {
                var took = System.Diagnostics.Stopwatch.StartNew();
                ShowBuilding("Building the list of characters, weapons and vehicles from the game files.\nThis happens once for each game version. After that the page opens at once.");
                roles = await Task.Run(() => Roles.Catalog(Provider, lang, s => Dispatcher.BeginInvoke(() => StatusText.Text = s)));
                Serilog.Log.Information("Character list built: {Count} entries in {Seconds:0} s, memory {Gb:0.00} GB", roles.Count, took.Elapsed.TotalSeconds,
                                        System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1e9);
                await Task.Run(() => WuwaCatalogCache.Write(key, lang, roles));
                // the build reads large tables once: hand that memory back now instead of whenever the collector gets round to it
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            }
            var previous = await before;
            _gameVersion = WuwaCatalogCache.GameVersion();
            _favourites = ReadFavourites();
            var bikes = _bikes = await bikeTable;
            // thousands of entries: sorted, named and folded beside the window, which only shows them
            await Task.Run(() =>
            {
                var shown = roles.Where(r => !(Vehicles.FolderOf(r.Folder) != null && Vehicles.IsHelper(r.Folder))).ToList();
                var parts = new Dictionary<RoleEntry, string>();
                shown = FoldWeaponParts(shown, parts);
                LearnFolderTypes(shown);
                var all = shown.Select(r => (r, e: AsBike(r, bikes))).Select(x => new Item
                {
                    PartWord = parts.TryGetValue(x.r, out var pw) ? pw : "",
                    Entry = x.e, Key = EntryKey(x.r), ExportKey = ExportKeyOf(x.r), Label = LabelOf(x.e),   // keys from the catalog's own entry: favourites and "new" stay put
                    NameText = x.e.DisplayName + (ReferenceEquals(x.e, x.r) ? "" : "|" + x.r.DisplayName),
                    OwnerText = string.Join('|', (x.e.Owners ?? Array.Empty<Owner>()).Select(o => o.Name).Append(x.r.CategoryPath).Append(x.r.IsAccessory ? "Accessories" : "")),
                    FolderText = string.Join('|', new[] { x.r.Folder, x.r.Blueprint, x.r.Setup }.Where(s => s != null)),
                    IdText = x.r.Id?.ToString() ?? "",
                }).ToList();
                TrustIcons(all);
                _tiles = Fold(all);
                _all = all;
                _hasPrevious = previous != null;
                _newKeys = previous == null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : _all.Select(i => i.Key).Where(k => !previous.Contains(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            });
            ShowNew.ToolTip = previous == null ? "Shows what a game update added, once this window has seen an earlier game build" : "Entries this game build added since the build before";
            foreach (var t in _tiles) t.Favourite = t.Members.Any(v => _favourites.Contains(v.Key));
            foreach (var i in _all.Where(i => i.Folded)) i.Favourite = _favourites.Contains(i.Key);
            await ReadExportsAsync(false);
            BuildRows();
            CatalogText.Text = (_gameVersion != null ? "Game files: " + _gameVersion : "") + (_cached ? " · catalog cached" : " · catalog read now");
            _loaded = true;
            ApplyFilter();
            _ = ReadRaritiesAsync();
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

    private bool _failed;   // the list could not be read: the button in the middle tries again

    private void ShowFailed(Exception e)
    {
        Serilog.Log.Error(e, "The character list could not be read");
        _failed = true;
        StatusText.Text = "";
        EmptyText.Text = "The list could not be read. " + Trouble.WordsOrLog(e);
        EmptyButton.Content = "Try again";
        EmptyButton.Visibility = Visibility.Visible;
        EmptyGlyph.Slot = "group.all";
        EmptyPanel.Visibility = Visibility.Visible;
    }

    /// <summary>The playable characters' rarity, read once from the role table (it is small); the tiles take its colour.</summary>
    private async Task ReadRaritiesAsync()
    {
        Dictionary<long, int> q;
        try { q = await Task.Run(() => Roles.Qualities(Provider)); }
        catch (Exception) { return; }
        foreach (var t in _tiles)
            if (t.Element > 0 && t.Members.Select(v => v.Entry.Id).FirstOrDefault(id => id is >= 1000 and < 2000) is { } id && q.TryGetValue(id, out var s))
                t.Stars = s;
        if (Selected != null) ShowDetails();
    }

    /// <summary>The line under the name: element disc and name, rarity stars; the picture frame's lower edge in the element colour.</summary>
    private void ShowMarks(Item tile)
    {
        int e = tile?.Element ?? 0, s = tile?.Stars ?? 0;
        MarksRow.Visibility = e > 0 || s > 0 ? Visibility.Visible : Visibility.Collapsed;
        MarkElement.Slot = e > 0 ? "element." + e : null;
        MarkElement.Foreground = WuwaLook.Element(e);
        MarkElement.Visibility = e > 0 ? Visibility.Visible : Visibility.Collapsed;
        MarkElementText.Text = WuwaLook.ElementName(e) ?? "";
        MarkStars.Children.Clear();
        for (int i = 0; i < s; i++)
            MarkStars.Children.Add(new GameGlyph { Slot = "ui.star", Width = 12, Height = 12, Margin = new Thickness(0, 0, 2, 0), Foreground = WuwaLook.Rarity(s) });
        BigFrame.BorderBrush = e > 0 ? WuwaLook.Element(e) : System.Windows.Media.Brushes.Transparent;
    }

    // ------------------------------------------------------------------ one tile per body model

    /// <summary>The body model a blueprint or skin is drawn with: the folder above the Model folder of its first mesh that is
    /// not a weapon or prop (the skin's own folder for a skin); null when it has none.</summary>
    private static string BodyKey(RoleEntry e)
    {
        if (e.Type == EntryType.Skin) return e.Folder;
        if (e.Type != EntryType.Blueprint) return null;
        var meshes = (e.Components?.Select(c => c.Mesh) ?? Enumerable.Empty<string>()).Concat(e.Meshes ?? Array.Empty<string>());
        foreach (var m in meshes)
        {
            if (m == null || !m.Contains("/Character/", StringComparison.OrdinalIgnoreCase)
                || m.Contains("/Weapon/", StringComparison.OrdinalIgnoreCase) || m.Contains("/Prop/", StringComparison.OrdinalIgnoreCase)) continue;
            int model = m.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase);
            if (model > 0) return m.Substring(0, model);
        }
        return null;
    }

    /// <summary>The catalog gives a copy of a character the character's icon by name; a copy with another body (an NPC Aemeath of
    /// another body type) keeps the icon only when its body is the body of an entry with an id that uses the icon.</summary>
    private static void TrustIcons(List<Item> all)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        // the icon's owner: the playable character (a blueprint under Character/Role) where there is one, else any entry with an id
        static bool Playable(Item i) => i.Entry.Folder?.Contains("/Character/Role/", StringComparison.OrdinalIgnoreCase) == true;
        var owners = all.Where(i => i.Entry.Icon != null && i.Entry.Id != null && BodyKey(i.Entry) != null)
                        .GroupBy(i => i.Entry.Icon, cmp)
                        .ToDictionary(g => g.Key, g => (g.Any(Playable) ? g.Where(Playable) : g).Select(i => BodyKey(i.Entry)).ToHashSet(cmp), cmp);
        foreach (var i in all)
        {
            i.IconPackage = i.Entry.Icon;
            if (i.Entry.Icon == null || i.Entry.Type != EntryType.Blueprint || !owners.TryGetValue(i.Entry.Icon, out var bodies)) continue;
            string body = BodyKey(i.Entry);
            if (body != null && !bodies.Contains(body)) i.IconPackage = null;
        }
    }

    /// <summary>Folds the blueprints and skins of each group that share a body mesh into one tile; returns the tiles.</summary>
    private static List<Item> Fold(List<Item> all)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        var foldable = all.Where(i => i.Entry.Type is EntryType.Blueprint or EntryType.Skin && i.Entry.Group is Roles.Characters or Roles.Monsters or Roles.Npcs).ToList();
        var body = foldable.ToDictionary(i => i, i => BodyKey(i.Entry));
        // no body of its own (Base_ blueprints, a copy whose body comes from its parent): the body most playable entries of the
        // same name and body-type folder use, else the body of the same folder's blueprints (the lowest model number first)
        static string NameBase(string n) { int c = n.IndexOfAny(new[] { ':', '(' }); return (c > 0 ? n.Substring(0, c) : n).Trim(); }
        foreach (var i in foldable.Where(i => body[i] == null && i.Entry.Type == EntryType.Blueprint).ToList())
            body[i] = foldable.Where(o => o != i && body[o] != null && o.Entry.Type == EntryType.Blueprint && o.Entry.Id != null && o.Entry.Group == i.Entry.Group
                                          && o.Entry.Category == i.Entry.Category && o.Entry.Variant == i.Entry.Variant && cmp.Equals(NameBase(o.Entry.Name), NameBase(i.Entry.Name)))
                              .GroupBy(o => body[o], cmp).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, cmp).Select(g => g.Key).FirstOrDefault()
                      ?? foldable.Where(o => o != i && body[o] != null && o.Entry.Type == EntryType.Blueprint && o.Entry.Group == i.Entry.Group && cmp.Equals(o.Entry.Folder, i.Entry.Folder))
                                 .Select(o => body[o]).OrderBy(b => b, cmp).FirstOrDefault();
        var groups = foldable.Where(i => body[i] != null).GroupBy(i => i.Entry.Group + "|" + body[i], cmp).Select(g => g.ToList()).ToList();
        // a skin whose body no blueprint uses goes under its character (the blueprint of the folder above the skin's)
        foreach (var g in groups.Where(g => g.All(i => i.Entry.Type == EntryType.Skin)).ToList())
        {
            string parent = Parent(g[0].Entry.Folder);
            var owner = groups.Where(o => o != g && o.Any(i => i.Entry.Type == EntryType.Blueprint && i.Entry.Group == g[0].Entry.Group && cmp.Equals(i.Entry.Folder, parent)))
                              .OrderByDescending(o => o.Any(i => i.Entry.Id != null)).FirstOrDefault();
            if (owner == null) continue;
            owner.AddRange(g);
            groups.Remove(g);
        }
        var heads = new HashSet<Item>();
        foreach (var g in groups.Where(g => g.Count > 1))
        {
            // the tile shows: a skin of this body, else the playable blueprint in the character's own folder, else the shortest name
            var head = g.FirstOrDefault(i => i.Entry.Type == EntryType.Skin && cmp.Equals(body[i], i.Entry.Folder) && g.Any(o => o.Entry.Type == EntryType.Blueprint && cmp.Equals(body[o], body[i])))
                       ?? g.Where(i => i.Entry.Id != null && i.Entry.Type == EntryType.Blueprint).OrderBy(i => i.Entry.Folder.Length).ThenBy(i => i.Entry.Id).FirstOrDefault()
                       ?? g.Where(i => i.Entry.Type == EntryType.Blueprint).OrderBy(i => i.Entry.Name.Length).ThenBy(i => i.Entry.Folder.Length).FirstOrDefault()
                       ?? g[0];
            string plain = TitleBase(head, g);
            var rest = g.Where(i => i != head).OrderBy(i => VersionRank(i, plain)).ThenBy(i => i.Entry.Id == null).ThenBy(i => i.Entry.Id).ThenBy(i => VersionText(i, plain), StringComparer.CurrentCultureIgnoreCase);
            var versions = new List<Item> { head };
            versions.AddRange(rest);
            foreach (var v in versions) { v.Head = head; v.Title = v.Entry.DisplayName; v.VersionLabel = VersionText(v, plain); }
            foreach (var same in versions.GroupBy(v => v.VersionLabel, StringComparer.CurrentCultureIgnoreCase).Where(s => s.Count() > 1).ToList())
            {
                // same name: what their blueprint names don't share ("Story NPC"), in words
                var list = same.ToList();
                var diff = Differing(list.Select(Telling).ToList(), 24);
                for (int k = 0; k < list.Count; k++) list[k].VersionLabel += " · " + diff[k].Replace('_', ' ');
            }
            head.Versions = versions;
            head.Chosen = head;
            head.Title = TileTitle(head, g);
            head.BaseSub = (head.Entry.Type == EntryType.Skin ? SkinName(head.Entry.Name) : head.Label) + $" · {versions.Count}";
            heads.Add(head);
        }
        var tiles = new List<Item>();
        foreach (var i in all)
        {
            if (i.Head == null) { i.Head = i; i.Title ??= i.Entry.DisplayName; i.VersionLabel ??= i.Entry.DisplayName; tiles.Add(i); }
            else if (heads.Contains(i)) tiles.Add(i);
        }
        // inside the NPCs group the "(NPC)" tag says nothing
        foreach (var t in tiles.Where(t => t.Entry.Group == Roles.Npcs && t.Title.EndsWith(" (NPC)", StringComparison.Ordinal)))
            t.Title = t.Title.Substring(0, t.Title.Length - 6);
        // "Green Rabbit (1)", "Gondola Market (2)": copy numbers the game added; the tile subtitle numbers same-name tiles itself
        foreach (var t in tiles)
            t.Title = System.Text.RegularExpressions.Regex.Replace(t.Title, @" \(\d+\)$", "");
        return tiles;
    }

    /// <summary>The tile's plain name: the head's name without the element after ":" and without a bracket tag.</summary>
    private static string TitleBase(Item head, List<Item> g)
    {
        string n = head.Entry.Name;
        if (head.Entry.Type == EntryType.Skin) n = g.FirstOrDefault(i => i.Entry.Type == EntryType.Blueprint && i.Entry.Id != null)?.Entry.Name
                                                    ?? g.FirstOrDefault(i => i.Entry.Type == EntryType.Blueprint)?.Entry.Name ?? n;
        int colon = n.IndexOf(':');
        if (colon > 0 && g.Count(i => i.Entry.Name.StartsWith(n.Substring(0, colon + 1), StringComparison.OrdinalIgnoreCase)) > 1) n = n.Substring(0, colon);
        int dash = n.IndexOf(" –", StringComparison.Ordinal);
        if (dash > 0) n = n.Substring(0, dash);
        int bracket = n.IndexOf(" (", StringComparison.Ordinal);
        if (bracket > 0 && n.EndsWith(')')) n = n.Substring(0, bracket);
        return n.Trim();
    }

    private static string TileTitle(Item head, List<Item> g)
    {
        string variant = head.Entry.Variant ?? g.Select(i => i.Entry.Variant).FirstOrDefault(v => v != null);
        return TitleBase(head, g) + (variant != null ? $" ({variant})" : "");
    }

    /// <summary>A version's name in the Version list: the entry's name without the tile's name.</summary>
    private static string VersionText(Item v, string plain)
    {
        var e = v.Entry;
        if (e.Type == EntryType.Skin) return "Skin: " + SkinName(e.Name);
        string n = e.Name;
        if (n.StartsWith(plain + ":", StringComparison.OrdinalIgnoreCase)) n = n.Substring(plain.Length + 1);
        else if (n.Equals(plain, StringComparison.OrdinalIgnoreCase)) n = "";
        else if (n.StartsWith(plain + " ", StringComparison.OrdinalIgnoreCase)) n = n.Substring(plain.Length);
        n = n.Trim();
        if (n.StartsWith('(') && n.EndsWith(')')) n = n.Substring(1, n.Length - 2);
        if (n.Length == 0) n = e.Id != null ? "Playable" : "Default";
        // the blueprint's name says what kind of version it is; say that in words instead of the file name
        string leaf = Telling(v);
        var m = System.Text.RegularExpressions.Regex.Match(n, @"^(.+?) \((.+)\)$");
        string bare = m.Success ? m.Groups[1].Value : n, inner = m.Success ? m.Groups[2].Value : null;
        if (leaf.StartsWith("Base_", StringComparison.OrdinalIgnoreCase)) return bare + " · base blueprint";
        var story = System.Text.RegularExpressions.Regex.Match(leaf, @"(\d*)story", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (story.Success)
        {
            string d = story.Groups[1].Value;
            string chapter = d.Length >= 2 ? $" {d[0]}.{d.Substring(1)}" : d.Length == 1 ? " " + d : "";
            return "Story" + chapter + (bare is "Playable" or "Default" ? "" : " · " + bare) + (leaf.Contains("Md2", StringComparison.OrdinalIgnoreCase) ? " · skin body" : "");
        }
        if (inner != null && System.Text.RegularExpressions.Regex.IsMatch(inner, @"^Md\d+$")) return bare + " · skin body";
        if (inner != null) return bare + " · " + System.Text.RegularExpressions.Regex.Replace(inner, "(?<=[a-z])(?=[A-Z])", " ").Replace('_', ' ');
        return n;
    }

    /// <summary>Order in the Version list: the plain versions (one per element) first, then story chapters, then the rest,
    /// base blueprints last.</summary>
    private static int VersionRank(Item v, string plain)
    {
        string t = VersionText(v, plain);
        if (t.Contains(" · base blueprint")) return 3;
        if (t.StartsWith("Story")) return 1;
        return t.Contains(" · ") || t.StartsWith("Skin:") ? 2 : 0;
    }

    /// <summary>The exported / out-of-date marks from the Exports folder's WW_Exports.json.</summary>
    private async Task ReadExportsAsync(bool apply)
    {
        string root = ExportRoot;
        var map = await Task.Run(() =>
        {
            try
            {
                string path = Path.Combine(root, Catalog.ExportsFile.Replace('/', Path.DirectorySeparatorChar));
                return File.Exists(path) ? JObject.Parse(File.ReadAllText(path))["exports"] as JObject : null;
            }
            catch (Exception) { return null; }
        });
        foreach (var i in _all)
        {
            var row = map?[i.ExportKey] as JObject;
            i.SetExported(row == null ? null : (string)row["game_version"] ?? "unknown version",
                          row != null && DateTime.TryParse((string)row["exported"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t) ? t : null, _gameVersion);
        }
        foreach (var i in _all) i.RaiseExport();
        if (apply) ApplyFilter();
        RefreshExported();
        ShowExportedButtons();
    }

    private void BuildRows()
    {
        _groups.Clear();
        _allNode = new Node { Label = "All", Kind = NodeKind.All, Tip = "Every group" };
        foreach (var g in Roles.Groups)
        {
            var items = _tiles.Where(i => i.Entry.Group == g).ToList();
            if (items.Count == 0) continue;
            var gn = new Node { Label = g, Kind = NodeKind.Group, Group = g, IsExpanded = g == Roles.Characters };
            var folders = items.GroupBy(i => i.Label).OrderByDescending(f => f.Count()).ThenBy(f => f.Key, StringComparer.OrdinalIgnoreCase).ToList();
            if (g == Roles.WeaponsAndProps)
            {
                // two headed blocks: the weapon types, then the prop folders (without the repeated "Props · ")
                static bool IsProps(string k) => k.StartsWith("Props", StringComparison.Ordinal);
                bool firstW = true, firstP = true;
                foreach (var f in folders.Where(f => !IsProps(f.Key)))
                { gn.Children.Add(new Node { Label = f.Key, Kind = NodeKind.Folder, Group = g, Folder = f.Key, Caption = firstW ? "Weapons" : null }); firstW = false; }
                foreach (var f in folders.Where(f => IsProps(f.Key)))
                {
                    string label = f.Key.StartsWith("Props · ", StringComparison.Ordinal) ? f.Key.Substring(8) : "Other props";
                    gn.Children.Add(new Node { Label = label, Kind = NodeKind.Folder, Group = g, Folder = f.Key, Caption = firstP ? "Props" : null, Tip = f.Key });
                    firstP = false;
                }
            }
            else if (g == Roles.VehiclesGroup)
                foreach (var f in folders.OrderBy(f => Array.IndexOf(Vehicles.Folders, f.Key)))
                    gn.Children.Add(new Node { Label = f.Key, Kind = NodeKind.Folder, Group = g, Folder = f.Key });
            else
                foreach (var f in folders)
                    gn.Children.Add(new Node { Label = f.Key, Kind = NodeKind.Folder, Group = g, Folder = f.Key });
            _groups.Add(gn);
        }
        _place = _groups.FirstOrDefault(n => n.Group == Roles.Characters) ?? _allNode;
        RefreshRows();
    }

    /// <summary>The rows of the left list: All, every group, the folders of the open groups (empty ones left out).</summary>
    private void RefreshRows()
    {
        _rowsRestoring = true;
        try
        {
            var rows = new List<Node> { _allNode };
            foreach (var g in _groups)
            {
                rows.Add(g);
                if (g.IsExpanded) rows.AddRange(g.Children.Where(f => !f.Hidden || f == _place));
            }
            if (!rows.SequenceEqual(_rows))
            {
                _rows.Clear();
                foreach (var r in rows) _rows.Add(r);
            }
            SourceList.SelectedItem = _place;
        }
        finally { _rowsRestoring = false; }
    }

    private static HashSet<string> ReadFavourites() =>
        (WuwaSettings.Get("character_picker")?["favourites"] as JArray)?.Select(t => (string)t).ToHashSet(StringComparer.OrdinalIgnoreCase)
        ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private void WriteFavourites()
    {
        var o = WuwaSettings.Get("character_picker") ?? new JObject();
        o["favourites"] = new JArray(_favourites.OrderBy(x => x));
        WuwaSettings.Set("character_picker", o);
    }

    // ------------------------------------------------------------------ filtering

    private void OnFilterChanged(object sender, RoutedEventArgs e) => ApplyFilter();
    private void OnSearchChanged(object sender, TextChangedEventArgs e) { _searchTimer.Stop(); _searchTimer.Start(); }
    private void OnTileSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => TileSize = Math.Round(e.NewValue / 10) * 10;

    private void OnShowChanged(object sender, RoutedEventArgs e)
    {
        _show = sender == ShowFav ? Show.Favourites : sender == ShowExported ? Show.Exported : sender == ShowOld ? Show.OutOfDate : sender == ShowNew ? Show.New : Show.All;
        ApplyFilter();
    }

    private void OnSourceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_rowsRestoring || SourceList.SelectedItem is not Node picked) return;
        _place = picked;
        // keep the list short: a picked group opens, the other groups close
        if (picked.Kind is NodeKind.Group or NodeKind.Folder)
            foreach (var g in _groups) g.IsExpanded = g.Group == picked.Group;
        ApplyFilter();
    }

    private void OnNodeToggle(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not Node n || n.Kind != NodeKind.Group) return;
        n.IsExpanded = !n.IsExpanded;
        bool moved = !n.IsExpanded && _place.Kind == NodeKind.Folder && _place.Group == n.Group;
        if (moved) _place = n;
        RefreshRows();
        if (moved) ApplyFilter();
    }

    private void OnSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { ApplyFilter(); e.Handled = true; }
        else if (e.Key == Key.Escape && SearchBox.Text.Length > 0) { SearchBox.Text = ""; ApplyFilter(); e.Handled = true; }
    }

    private int ActiveFilterCount() => (UnnamedBox.IsChecked == true ? 1 : 0) + (SkinsBox.IsChecked == true ? 1 : 0) + (NotExportedBox.IsChecked == true ? 1 : 0) + (NoModelBox.IsChecked == true ? 1 : 0);

    /// <summary>Passes the Filters menu (not the search, not the place, not the Show strip).</summary>
    private bool PassesBoxes(Item i) =>
        (UnnamedBox.IsChecked == true || !(i.Entry.Type == EntryType.NpcLook && i.Entry.Unnamed)) &&
        (NotExportedBox.IsChecked != true || !i.Exported) &&
        (NoModelBox.IsChecked == true || i.HasModel);

    private bool Passes(Item i, Show show) => show switch
    {
        Show.Favourites => i.Favourite,
        Show.Exported => i.Exported,
        Show.OutOfDate => i.OutOfDate,
        Show.New => i.Members.Any(v => _newKeys.Contains(v.Key)),
        _ => true,
    };

    /// <summary>The tiles a list can show: the tile heads and entries alone, plus folded skins when skins are their own tiles.</summary>
    private IEnumerable<Item> Candidates() => SkinsBox.IsChecked == true ? _tiles.Concat(_all.Where(i => i.Folded && i.Entry.Type == EntryType.Skin)) : _tiles;

    private static int RankOf(Item i, string[] words)
    {
        bool Has(string text, string w) => text.Contains(w, StringComparison.OrdinalIgnoreCase);
        int rank = 0;
        foreach (var w in words)
        {
            int r = Has(i.NameText, w) ? 0 : Has(i.OwnerText, w) ? 1 : Has(i.FolderText, w) ? 2 : Has(i.IdText, w) ? 3 : -1;
            if (r < 0) return -1;
            rank = Math.Max(rank, r);
        }
        return rank;
    }

    /// <summary>The tiles that pass the Filters menu and the search (a tile matches when any of its versions does).</summary>
    private List<Item> Filtered()
    {
        var words = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var list = new List<Item>();
        foreach (var t in Candidates())
        {
            if (!PassesBoxes(t)) continue;
            t.Hit = null;
            if (words.Length == 0) { t.Rank = 0; list.Add(t); continue; }
            int best = -1;
            foreach (var v in t.Folded ? new[] { t } : t.Members)
            {
                int r = RankOf(v, words);
                if (r >= 0 && (best < 0 || r < best)) { best = r; t.Hit = v == t ? null : v; }
            }
            if (best < 0) continue;
            t.Rank = best;
            list.Add(t);
        }
        return list;
    }

    private readonly WuwaTiles.ListScroll _scroll = new();

    private void ApplyFilter()
    {
        if (!_loaded || _suppress || TileList == null) return;
        _searchTimer.Stop();
        var list = Filtered();
        bool searching = !string.IsNullOrWhiteSpace(SearchBox.Text);
        int changedFilters = ActiveFilterCount();
        FiltersText.Text = changedFilters > 0 ? $"Filters ({changedFilters})" : "Filters";
        // counts: the left list counts what the Show strip lets through, the strip counts what the place holds
        var shownState = list.Where(i => Passes(i, _show)).ToList();
        _allNode.Count = shownState.Count;
        var byGroup = shownState.GroupBy(i => i.Entry.Group).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var gn in _groups)
        {
            var gl = byGroup.GetValueOrDefault(gn.Group) ?? new List<Item>();
            gn.Count = gl.Count;
            var byFolder = gl.GroupBy(i => i.Label).ToDictionary(g => g.Key, g => g.Count());
            foreach (var fn in gn.Children) { fn.Count = byFolder.GetValueOrDefault(fn.Folder); fn.Hidden = fn.Count == 0; }
        }
        RefreshRows();
        var inPlace = list.Where(_place.Matches).ToList();
        SetStrip(ShowAll, "All", inPlace.Count);
        SetStrip(ShowFav, "Favourites", inPlace.Count(i => i.Favourite));
        SetStrip(ShowExported, "Exported", inPlace.Count(i => i.Exported));
        SetStrip(ShowOld, "Out of date", inPlace.Count(i => i.OutOfDate));
        SetStrip(ShowNew, "New", inPlace.Count(i => Passes(i, Show.New)));
        var byName = StringComparer.CurrentCultureIgnoreCase;
        IEnumerable<Item> shown = inPlace.Where(i => Passes(i, _show));
        shown = _show is Show.Exported or Show.OutOfDate
            ? shown.OrderByDescending(i => i.ExportedAt ?? DateTime.MinValue)
            : shown.OrderBy(i => searching ? i.Rank : 0).ThenBy(i => i.Entry.Type == EntryType.NpcLook ? 1 : 0).ThenBy(i => i.Title.TrimStart('"', '“', '\'', '「'), byName).ThenBy(i => i.Entry.Folder, StringComparer.OrdinalIgnoreCase);
        var shownList = shown.ToList();
        foreach (var same in shownList.GroupBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            if (same.Count() == 1) { same.First().Sub = null; continue; }
            var group = same.ToList();
            // the folder or skin name and version count tell them apart when they differ; else the differing part of the file names
            var plain = group.Select(i => i.BaseSub ?? i.Kind).ToList();
            if (plain.Distinct(StringComparer.CurrentCultureIgnoreCase).Count() == group.Count)
            {
                for (int k = 0; k < group.Count; k++) group[k].Sub = null;
                continue;
            }
            // same folder too: number them in the order shown
            for (int k = 0; k < group.Count; k++)
            {
                string count = group[k].Versions is { Count: > 1 } v ? $" · {v.Count}" : "";
                bool clash = plain.Count(x => string.Equals(x, plain[k], StringComparison.CurrentCultureIgnoreCase)) > 1;
                group[k].Sub = clash ? $"{(group[k].Entry.IsAccessory ? "Accessory" : group[k].Label)} · variant {plain.Take(k + 1).Count(x => string.Equals(x, plain[k], StringComparison.CurrentCultureIgnoreCase))}{count}" : plain[k];
            }
        }
        var keep = TileList.SelectedItems.OfType<Item>().ToHashSet();
        _restoring = true;
        try
        {
            TileList.ItemsSource = shownList;
            if (keep.Count <= 500) foreach (var i in shownList.Where(keep.Contains)) TileList.SelectedItems.Add(i);
        }
        finally { _restoring = false; }
        if (TileList.SelectedItems.Count > 0) TileList.ScrollIntoView(TileList.SelectedItems[0]);
        else _scroll.Changed(TileList, (_place, _show, SearchBox.Text));
        if (keep.Count > 0 && TileList.SelectedItems.Count != keep.Count) OnSelectionChanged(null, null);
        ShowEmpty(shownList.Count == 0, list, searching);
        if (TileList.SelectedItems.Count == 0) OnSelectionChanged(null, null);
        string why = "";
        if (searching)
        {
            int[] tiers = Enumerable.Range(0, 4).Select(t => shownList.Count(i => i.Rank == t)).ToArray();
            var parts = new List<string>();
            if (tiers[0] > 0) parts.Add(Matches(tiers[0], "name"));
            if (tiers[1] > 0) parts.Add(Matches(tiers[1], "owner or category"));
            if (tiers[2] > 0) parts.Add(Matches(tiers[2], "folder"));
            if (tiers[3] > 0) parts.Add(Matches(tiers[3], "id"));
            int versions = shownList.Count(i => i.Hit != null);
            if (versions > 0) parts.Add($"{versions:N0} through a version");
            if (parts.Count > 0) parts[0] = "found: " + parts[0];
            why = parts.Count > 0 ? " · " + string.Join(", ", parts) : "";
        }
        int total = Candidates().Count(PassesBoxes);
        string where = _place.Kind == NodeKind.Folder ? $"{_place.Group} › {_place.Label}" : _place.Label;
        string state = _show switch { Show.Favourites => " · favourites", Show.Exported => " · exported", Show.OutOfDate => " · out of date", Show.New => " · new", _ => "" };
        StatusText.Text = $"{shownList.Count:N0} of {total:N0}" + (_place.Kind != NodeKind.All ? $" · {where}" : "") + state + why +
                          (keep.Count > 500 ? " · selection cleared (it held over 500 entries)" : "");
    }

    /// <summary>A Show toggle with its count, the count dimmed.</summary>
    private static void SetStrip(RadioButton b, string label, int count)
    {
        var t = new TextBlock();
        t.Inlines.Add(new System.Windows.Documents.Run(label));
        t.Inlines.Add(new System.Windows.Documents.Run($"  {count:N0}") { Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)) });
        b.Content = t;
    }

    /// <summary>What tells an entry apart from others of the same name: its blueprint, look or folder name.</summary>
    private static string Telling(Item i)
    {
        var x = i.Entry;
        string p = x.Setup ?? x.Blueprint ?? x.Meshes?.FirstOrDefault() ?? x.Folder ?? "";
        string leaf = p.Substring(p.LastIndexOf('/') + 1);
        int dot = leaf.IndexOf('.');
        if (dot > 0) leaf = leaf.Substring(0, dot);
        foreach (var pre in new[] { "BP_", "SK_", "SM_", "DA_", "MI_" })
            if (leaf.StartsWith(pre, StringComparison.OrdinalIgnoreCase)) { leaf = leaf.Substring(pre.Length); break; }
        return leaf.Length > 0 ? leaf : x.Id?.ToString() ?? "?";
    }

    /// <summary>The part of each name the others don't share (common start and end cut at a separator), else a number.</summary>
    private static List<string> Differing(List<string> names, int width)
    {
        static bool Sep(char c) => c is '_' or '-' or ' ' or '.';
        int pre = 0, shortest = names.Min(n => n.Length);
        while (pre < shortest && names.All(n => char.ToLowerInvariant(n[pre]) == char.ToLowerInvariant(names[0][pre]))) pre++;
        if (pre < shortest) while (pre > 0 && !Sep(names[0][pre - 1])) pre--;
        int suf = 0;
        while (suf < shortest - pre && names.All(n => char.ToLowerInvariant(n[n.Length - 1 - suf]) == char.ToLowerInvariant(names[0][names[0].Length - 1 - suf]))) suf++;
        if (suf < shortest - pre) while (suf > 0 && !Sep(names[0][names[0].Length - suf])) suf--;
        var r = new List<string>();
        for (int k = 0; k < names.Count; k++)
        {
            string d = names[k].Substring(pre, names[k].Length - pre - suf).Trim('_', '-', ' ', '.');
            if (d.Length > width) d = "…" + d.Substring(d.Length - (width - 1));   // these names differ at the end (look and model numbers)
            r.Add(d.Length > 0 ? d : names.Count(n => n.Equals(names[k], StringComparison.OrdinalIgnoreCase)) > 1 ? $"#{k + 1}" : "base");
        }
        return r;
    }

    private void ShowEmpty(bool empty, List<Item> list, bool searching)
    {
        EmptyPanel.Visibility = empty && _loaded ? Visibility.Visible : Visibility.Collapsed;
        if (!empty) return;
        EmptyGlyph.Slot = (SourceList.SelectedItem as Node)?.IconSlot ?? "group.all";
        string what = searching ? $"No “{SearchBox.Text.Trim()}”" : "Nothing";
        _emptyTarget = null; _emptyShowAll = false;
        string hint = _show switch
        {
            Show.Favourites => "Star an entry (the star beside its name on the right) to list it here.",
            Show.Exported => "Nothing from this window in this Exports folder yet.",
            Show.OutOfDate => "Every export in this folder is from the current game version.",
            Show.New => _hasPrevious ? "This game build added nothing here." : "Shows what a game update added, once this window has seen an earlier game build.",
            _ => null,
        };
        var elsewhere = list.Where(i => Passes(i, _show)).ToList();
        if (hint != null && !searching && elsewhere.Count == 0) { EmptyText.Text = hint; EmptyButton.Content = "Show all"; _emptyShowAll = true; EmptyButton.Visibility = Visibility.Visible; }
        else if (elsewhere.Count > 0 && _place.Kind != NodeKind.All)
        {
            var best = elsewhere.GroupBy(i => i.Entry.Group).OrderByDescending(g => g.Count()).First();
            _emptyTarget = _groups.FirstOrDefault(n => n.Group == best.Key);
            string where = _place.Kind == NodeKind.Folder ? _place.Group + " › " + _place.Label : _place.Label;
            EmptyText.Text = $"{what} in {where}. {elsewhere.Count:N0} elsewhere, most in {best.Key} ({best.Count():N0}).";
            EmptyButton.Content = $"Show {best.Key}";
            EmptyButton.Visibility = Visibility.Visible;
        }
        else if (searching || ActiveFilterCount() > 0)
        {
            var words = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool hiddenMatch = searching && _all.Any(i => !PassesBoxes(i.Head ?? i) && words.All(w => i.NameText.Contains(w, StringComparison.OrdinalIgnoreCase) || i.FolderText.Contains(w, StringComparison.OrdinalIgnoreCase)));
            bool filtered = ActiveFilterCount() > 0;
            EmptyText.Text = (filtered ? $"{what} with these filters." : $"Nothing matches “{SearchBox.Text.Trim()}”.")
                             + (hiddenMatch ? " Some entries the filters hide would match (Filters)." : "");
            EmptyButton.Content = filtered ? "Clear the search and filters" : "Clear the search";
            EmptyButton.Visibility = Visibility.Visible;
        }
        else { EmptyText.Text = hint ?? $"{what} here."; EmptyButton.Visibility = Visibility.Collapsed; }
    }

    private void OnEmptyButton(object sender, RoutedEventArgs e)
    {
        if (_failed) { _ = LoadAsync(false); return; }
        if (_emptyShowAll) { ShowAll.IsChecked = true; return; }
        if (_emptyTarget != null)
        {
            _place = _emptyTarget;
            foreach (var g in _groups) g.IsExpanded = g == _emptyTarget;
            ApplyFilter();
            return;
        }
        _suppress = true;
        try { SearchBox.Text = ""; UnnamedBox.IsChecked = false; SkinsBox.IsChecked = false; NotExportedBox.IsChecked = false; NoModelBox.IsChecked = false; }
        finally { _suppress = false; }
        _searchTimer.Stop();
        ApplyFilter();
    }

    // ------------------------------------------------------------------ pictures

    // tiles are reused while scrolling (recycling): WuwaTiles follows which entry each one shows
    private void OnTileLoaded(object sender, RoutedEventArgs e) => WuwaTiles.Loaded(sender as FrameworkElement, o => RequestPicture((Item)o));
    private void OnTileUnloaded(object sender, RoutedEventArgs e) => WuwaTiles.Unloaded(sender as FrameworkElement);

    /// <summary>The mesh a flat picture is drawn from (no blueprint read: the first mesh component, else the Model folder's mesh).</summary>
    /// <summary>The cache name of the tiles' head shots (apart from the explorer's whole-mesh pictures of the same package).</summary>
    private const string PortraitCache = "portrait v3";

    private static string PictureMesh(RoleEntry e)
    {
        bool vehicle = Vehicles.FolderOf(e.Folder) != null;
        if (vehicle && Vehicles.FlatPart(e.FolderName)) return null;   // a flat glowing strip: drawn instead
        if (e.Type == EntryType.Blueprint) return e.Components?.FirstOrDefault(c => c.Mesh != null)?.Mesh ?? e.Meshes?.FirstOrDefault();
        if (e.Type == EntryType.NpcLook) return e.Meshes?.FirstOrDefault();
        return Thumbnails.Models(e.Meshes, e.FolderName).FirstOrDefault();
    }

    /// <summary>The tile's picture while it is on screen: the game icon (of the tile or, for a tile without one, of a version that
    /// has one), else a flat picture of its mesh (explorer cache / queue).</summary>
    private void RequestPicture(Item item)
    {
        if (item.Picture != null || item.NoPicture || Interlocked.Exchange(ref item.Queued, 1) == 1) return;
        var x = item.Entry;
        string icon = item.IconPackage ?? item.Members.Select(v => v.IconPackage).FirstOrDefault(i => i != null);
        if (icon != null)
        {
            Task.Run(async () =>
            {
                await IconGate.WaitAsync();
                bool retry = false;
                try
                {
                    if (!item.OnScreen || _closed) return;
                    var img = LoadIcon(icon);
                    if (img != null) await Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => { item.Picture = img; Got(); });
                    else if (Vehicles.FolderOf(x.Folder) != null && PictureMesh(x) != null)
                    {   // an icon the game names but does not hold: draw the mesh instead
                        foreach (var v in item.Members) v.IconPackage = null;
                        item.IconPackage = null;
                        retry = true;
                    }
                    else item.NoPicture = PictureMesh(x) == null;
                }
                finally
                {
                    IconGate.Release(); Volatile.Write(ref item.Queued, 0);
                    if (retry) _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => RequestPicture(item));
                }
            });
            return;
        }
        string pkg = PictureMesh(x) ?? item.Members.Select(v => PictureMesh(v.Entry)).FirstOrDefault(m => m != null);
        if (pkg == null) { item.NoPicture = true; Volatile.Write(ref item.Queued, 0); return; }
        // drawn like Export Thumbnails: a head shot where the model has a head bone, else the upper body or the whole object
        var (kind, source, figureType) = x.Type switch
        {
            EntryType.NpcLook when x.Setup != null => ("look", x.Setup, true),
            // a character, NPC or monster blueprint is a figure: head shot when it stands upright with a head bone
            EntryType.Blueprint when x.Blueprint != null => ("blueprint", x.Blueprint, x.Group is Roles.Characters or Roles.Npcs or Roles.Monsters),
            _ => ("single", pkg, x.Type is EntryType.NpcLook || x.Type == EntryType.Prop && x.Group is Roles.Npcs or Roles.Monsters)
        };
        // looks and blueprints share meshes (one hair or suit in many looks): the picture is cached per look / blueprint
        string variant = kind == "single" ? PortraitCache : PortraitCache + "|" + kind + "|" + source;
        if (MechDiy.IsMech(pkg)) variant += "|with materials";
        Task.Run(() =>
        {
            if (!Provider.TryGetGameFile(pkg + ".uasset", out var gf)) { item.NoPicture = true; Volatile.Write(ref item.Queued, 0); return; }
            if (MeshThumbnail.TryReadCache(gf, variant) is { } png)
            {
                var img = WuwaTiles.Decode(png, WuwaTiles.TilePixels);
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => { item.Picture = img; Got(); });
                Volatile.Write(ref item.Queued, 0);
                return;
            }
            MeshThumbnail.Enqueue(
                wanted: () => item.OnScreen && !_closed,
                draw: () => MeshThumbnail.Guarded(() =>
                {
                    var rgba = WuwaExtract.Thumbnails.RenderPortrait(Provider, kind, source, figureType, WuwaTiles.TilePixels, 3);
                    return rgba == null ? null : WuwaExtract.Png.Encode8(WuwaTiles.TilePixels, WuwaTiles.TilePixels, 4, rgba);
                }),
                done: drawn =>
                {
                    Volatile.Write(ref item.Queued, 0);
                    if (drawn == null) { item.NoPicture = true; return; }
                    MeshThumbnail.WriteCache(gf, drawn, variant);
                    var img = WuwaTiles.Decode(drawn, WuwaTiles.TilePixels);
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => { item.Picture = img; Got(); });
                },
                dropped: () => Volatile.Write(ref item.Queued, 0));
        });
    }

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
            return WuwaTiles.Decode(png, WuwaTiles.TilePixels);
        }
        catch { return null; }   // a missing icon only leaves the tile with its initial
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

    // ------------------------------------------------------------------ the selected entry

    private Item SelectedTile => TileList.SelectedItems.Count == 1 ? TileList.SelectedItem as Item : null;
    /// <summary>The entry the panel on the right shows: the selected tile's chosen version.</summary>
    private Item Selected => SelectedTile is { } t ? t.Chosen ?? t : null;
    private List<Item> SelectedAll
    {
        get { var set = TileList.SelectedItems.OfType<Item>().ToHashSet(); return TileList.Items.OfType<Item>().Where(set.Contains).Select(t => t.Chosen ?? t).ToList(); }
    }

    private TextBlock _exportedText;
    private Func<string> _exportedWords;
    private bool _modelWaits;

    /// <summary>The "Exported" line, whose words are asked for again when an export or another folder changes them.</summary>
    private void AddExported(Func<string> words)
    {
        _exportedText = AddInfo("Exported", words());
        _exportedWords = words;
    }

    private void RefreshExported()
    {
        if (_exportedText != null) _exportedText.Text = _exportedWords();
    }

    /// <summary>A model picked while an export ran is shown once the export is over; the export's own message stays.</summary>
    private void ShowWaitingModel()
    {
        if (!_modelWaits || _run != null || MeshThumbnail.ExportRunning || !IsVisible || Selected == null) return;
        string said = MessageText.Text;
        var result = ResultButton.Visibility;
        ShowDetails();
        MessageText.Text = said; ResultButton.Visibility = result;
    }

    private void OnQueueChanged() { ShowQueue(); Dispatcher.BeginInvoke(ShowWaitingModel); }

    private TextBlock AddInfo(string key, string value, Grid grid = null, string tip = null)
    {
        grid ??= InfoGrid;
        int row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var k = new TextBlock { Text = key, FontSize = 13, Opacity = 0.55, Margin = new Thickness(0, 3, 10, 3) };
        var v = new TextBlock { Text = value, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3), ToolTip = tip };
        // Bahnschrift only for a value that is a number alone (an id, a count), so one row never mixes two fonts
        if (!string.IsNullOrEmpty(value) && value.All(ch => char.IsDigit(ch) || ch is ',' or '.' or ' ' or '×' or '%'))
            k.FontFamily = v.FontFamily = (System.Windows.Media.FontFamily)FindResource("PickerNumberFont");
        Grid.SetRow(k, row); Grid.SetRow(v, row); Grid.SetColumn(v, 1);
        grid.Children.Add(k); grid.Children.Add(v);
        return v;
    }

    private static string Parent(string path) => path == null || path.LastIndexOf('/') < 0 ? null : path.Substring(0, path.LastIndexOf('/'));

    /// <summary>Skins and props of a character (its versions are in the Version list); the character of a skin; the owners of a prop.</summary>
    private List<Item> Related(Item tile, Item item)
    {
        var x = item.Entry;
        var mine = tile.Members.ToHashSet();
        var r = new List<Item>();
        if (x.Type == EntryType.Blueprint)
        {
            var folders = tile.Members.Select(v => v.Entry.Folder).Where(f => f != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
            r.AddRange(_all.Where(i => i.Entry.Type == EntryType.Skin && !mine.Contains(i) && folders.Contains(Parent(i.Entry.Folder) ?? "")));
            var ids = tile.Members.Select(v => v.Entry.Id).Where(i => i != null).ToHashSet();
            if (ids.Count > 0) r.AddRange(_all.Where(i => i.Entry.Type == EntryType.Prop && i.Entry.Owners?.Any(o => ids.Contains(o.Id)) == true));
        }
        else if (x.Type == EntryType.Skin)
        {
            string p = Parent(x.Folder);
            r.AddRange(_all.Where(i => i.Entry.Type == EntryType.Blueprint && i.Entry.Folder == p && i.Entry.Id != null && !mine.Contains(i)).Select(i => i.Head ?? i));
            r.AddRange(_all.Where(i => i != item && i.Entry.Type == EntryType.Skin && Parent(i.Entry.Folder) == p && !mine.Contains(i)));
        }
        else if (x.Type == EntryType.Prop && x.Owners != null)
        {
            var ids = x.Owners.Select(o => o.Id).Where(i => i != null).ToHashSet();
            r.AddRange(_all.Where(i => i.Entry.Type == EntryType.Blueprint && i.Entry.Group == Roles.Characters && ids.Contains(i.Entry.Id)).Select(i => i.Head ?? i));
        }
        return r.Distinct().Take(40).ToList();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_restoring) return;
        int count = TileList.SelectedItems.Count;
        Options.IsEnabled = count > 0;
        ExportButton.IsEnabled = count > 0;
        ExportButton.Content = count > 1 ? $"Export {count:N0} entries" : "Export";
        DetailButtons.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OptionsSection.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BigFrame.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // several picked: only what works on all of them shows
        GoToButton.Visibility = count == 1 ? Visibility.Visible : Visibility.Collapsed;
        FavouriteButton.Visibility = count == 1 ? Visibility.Visible : Visibility.Collapsed;
        _versionsFilling = true;
        try
        {
            var tile = SelectedTile;
            if (tile?.Versions is { Count: > 1 } versions)
            {
                // a search that matched a version picks it
                if (tile.Hit != null && versions.Contains(tile.Hit)) tile.Chosen = tile.Hit;
                VersionBox.ItemsSource = versions;
                VersionBox.SelectedItem = tile.Chosen ?? tile;
                VersionRow.Visibility = Visibility.Visible;
            }
            else { VersionBox.ItemsSource = null; VersionRow.Visibility = Visibility.Collapsed; }
        }
        finally { _versionsFilling = false; }
        ShowExportedButtons();
        ShowDetails();
    }

    private void OnVersionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_versionsFilling || SelectedTile is not { } tile || VersionBox.SelectedItem is not Item v) return;
        tile.Chosen = v;
        ShowExportedButtons();
        ShowDetails();
    }

    /// <summary>What can be done with the exported files of the selected models shows once there are some.</summary>
    private void ShowExportedButtons()
    {
        bool any = SelectedAll.Any(i => i.OwnExported);
        OpenExportedButton.Visibility = DeleteExportedButton.Visibility = DeleteExportedDot.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        OpenExportedDot.Visibility = any && TileList.SelectedItems.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetFavouriteGlyph(bool on)
    {
        FavouriteButton.IsChecked = on;
        FavouriteGlyph.Text = on ? "\uE735" : "\uE734";
        if (on) FavouriteGlyph.Foreground = (Brush)FindResource("PickerGold");
        else FavouriteGlyph.ClearValue(TextBlock.ForegroundProperty);
    }

    private async void ShowDetails()
    {
        int count = TileList.SelectedItems.Count;
        _selCts?.Cancel(); _wheelCts?.Cancel();
        _mesh = null; BigAngle.Text = "";
        _exportedText = null; _exportedWords = null; _modelWaits = false;
        BigView.Clear(); BigView.Visibility = Visibility.Collapsed; BigLarge.Visibility = Visibility.Collapsed;
        PartBox.Visibility = Visibility.Collapsed;
        InfoGrid.Children.Clear(); InfoGrid.RowDefinitions.Clear();
        ContentsGrid.Children.Clear(); ContentsGrid.RowDefinitions.Clear(); ContentsSection.Visibility = Visibility.Collapsed;
        RelatedList.ItemsSource = null; RelatedSection.Visibility = Visibility.Collapsed;
        DetailsSection.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BigMosaic.Children.Clear(); BigMosaic.Visibility = Visibility.Collapsed;
        if (_run == null) { MessageText.Text = ""; ResultButton.Visibility = Visibility.Collapsed; }
        if (count != 1)
        {
            var sel = count > 1 ? SelectedAll : new List<Item>();
            var tiles = TileList.SelectedItems.OfType<Item>().ToList();
            BigPicture.Source = null;
            BigHint.Text = count == 0 ? "Pick an entry" : "";
            DetailsSection.Header = "Selection";
            if (count > 1)
            {
                // up to six of the selected tiles, their initial where the picture is still missing
                foreach (var i in tiles.Take(6))
                {
                    // one square cell each, the picture centred on its own plate, so the selection reads as a sheet
                    var cell = new Border { Margin = new Thickness(3), Width = 96, Height = 96, Background = (Brush)FindResource("PickerPicturePlate"),
                                            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = new Grid() };
                    var inner = (Grid)cell.Child;
                    if (i.Picture != null) inner.Children.Add(new Image { Source = i.Picture, Stretch = Stretch.Uniform, Margin = new Thickness(4) });
                    else inner.Children.Add(new TextBlock { Text = i.Initial, FontSize = 24, Opacity = 0.25, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                    BigMosaic.Children.Add(cell);
                }
                BigMosaic.Visibility = Visibility.Visible;
                BigAngle.Text = count > 6 ? $"+{count - 6:N0} more" : "";
            }
            else
            {
                // nothing picked: the options back to their plain labels
                BodyBox.Content = "Body model, materials and textures";
                EffectsBox.Content = "Attachments, weapon and buff effects";
                EffectsBox.Visibility = Visibility.Visible;
                AnimsBox.Content = "All animations";
                DialogueBox.Content = "Dialogue animations";
            }
            ShowMarks(null);
            NameText.Text = count > 1 ? $"{count:N0} entries selected" : _loaded ? (_place.Kind == NodeKind.Folder ? $"{_place.Group} › {_place.Label}" : _place.Label) : "";
            PathText.Text = count > 1 ? string.Join(", ", tiles.Take(6).Select(i => i.Title)) + (count > 6 ? $" and {count - 6:N0} more" : "") : "";
            PathText.ToolTip = null;
            if (count == 0 && _loaded)
            {
                // nothing picked: what the list holds, and how to pick
                var shown = TileList.Items.OfType<Item>().ToList();
                DetailsSection.Header = "This list";
                DetailsSection.Visibility = Visibility.Visible;
                AddInfo("Entries", shown.Count.ToString("N0"));
                AddExported(() => $"{shown.Count(i => i.Exported):N0}" + (shown.Any(i => i.OutOfDate) ? $" · {shown.Count(i => i.OutOfDate):N0} out of date" : ""));
                int folded = shown.Count(i => i.Versions is { Count: > 1 });
                if (folded > 0) AddInfo("Versions", $"{folded:N0} entries have more than one");
                PathText.Text = "Click a tile to see it here; Ctrl or Shift + click picks several.";
            }
            if (count > 1)
            {
                var groups = sel.GroupBy(i => i.Entry.Group).ToList();
                AddInfo("From", string.Join(", ", groups.Select(g => $"{g.Count()} {g.Key}")));
                int folded = tiles.Count(t => t.Versions is { Count: > 1 });
                if (folded > 0) AddInfo("Versions", folded == 1 ? "1 has several versions; it exports the one picked" : $"{folded:N0} have several versions; each exports the one picked");
                AddExported(() => sel.Count(i => i.OwnExported) is > 0 and var exported ? $"{exported:N0}" + (sel.Any(i => i.OwnOutOfDate) ? $" · {sel.Count(i => i.OwnOutOfDate):N0} out of date" : "") : "None yet");
                BodyBox.Content = "Body model, materials and textures";
                EffectsBox.Content = "Attachments, weapon and buff effects (where present)";
                EffectsBox.IsEnabled = true;
                EffectsBox.Visibility = sel.Any(i => i.Entry.Type is EntryType.Blueprint or EntryType.Weapon or EntryType.Skin) ? Visibility.Visible : Visibility.Collapsed;
                AnimsBox.IsEnabled = DialogueBox.IsEnabled = true;
                AnimsBox.Content = "All animations (of each that has them, slow)";
                DialogueBox.Content = "Dialogue animations (of each that has them, slow)";
                MessageText.Text = _run != null ? MessageText.Text : "They are exported one after another with the same options, each into its own folder.";
            }
            ShowSize();
            return;
        }
        var tile = SelectedTile;
        var item = Selected;
        var x = item.Entry;
        DetailsSection.Header = "Details";
        NameText.Text = tile.Versions != null ? tile.Title : x.DisplayName;
        ShowMarks(tile);
        string kind = x.Type switch
        {
            EntryType.Blueprint => x.Group switch
            {
                Roles.Characters => x.Id != null ? "Playable character" : "Character variant",
                Roles.Monsters => $"Enemy ({item.Label})", Roles.Npcs => "NPC", _ => "Object",
            },
            EntryType.Skin => "Skin",
            EntryType.Weapon => item.PartWord == " · pair" ? "Weapon, both hands" : item.PartWord == " + scabbard" ? "Weapon with its scabbard" : "Weapon",
            EntryType.Prop => x.Group is Roles.Npcs or Roles.Monsters ? "Model (no blueprint of its own)" : x.IsAccessory ? "Accessory" : "Prop",
            EntryType.NpcLook => x.Unnamed ? "NPC look (no name in the game's tables)" : "NPC look", _ => x.Type.ToString(),
        };
        // the subtitle: where it sits and what it is (the package path moved into Details)
        PathText.Text = (item.Label == x.Group ? x.Group : $"{x.Group} › {item.Label}") + (x.Group == Roles.VehiclesGroup ? "" : " · " + kind);
        PathText.ToolTip = null;
        SetFavouriteGlyph(tile.Favourite);
        BigPicture.Source = null;   // no tile picture while the model loads: the model replaces the hint
        BigHint.Text = "Loading the model ...";
        string where = x.Setup ?? x.Blueprint ?? x.Folder;
        if (where != null) AddInfo("Folder", Middle(where, 44), null, where);
        if (tile.Versions != null) AddInfo("Version", $"{item.VersionLabel} ({tile.Versions.IndexOf(item) + 1} of {tile.Versions.Count})");
        if (x.Id is { } id) AddInfo("Id", id.ToString());
        if (x.Owners is { Count: > 0 }) AddInfo("Belongs to", string.Join(", ", x.Owners.Select(o => o.Name).Distinct()));
        if (x.Blueprint != null && _bikes.TryGetValue(Rules.Normalize(x.Blueprint, out _) ?? x.Blueprint.Trim('/'), out var bike))
        {
            if (bike.Skins.Count > 0) AddInfo("Preset skins", string.Join(", ", bike.Skins), null, "Presets of wraps and accessories on this frame, picked in the add-on");
            AddInfo("Includes", "the bike table, every wrap and accessory with their icons", null, "What the add-on's Import Vehicle needs to build the bike and offer its wraps");
        }
        AddExported(() => item.OwnExported
            ? item.OwnOutOfDate ? $"Yes, out of date (built on {item.ExportedVersion})" : item.OwnExportedAt is { } t ? $"Yes, {t:g}" : "Yes"
            : tile.Exported ? "Not this version (" + string.Join(", ", tile.Members.Where(v => v.OwnExported).Take(3).Select(v => v.VersionLabel)) + " is)" : "Not yet");
        // what an export of it holds
        if (x.Meshes is { Count: > 0 } meshes)
        {
            string Leaf(string p) => p.Substring(p.LastIndexOf('/') + 1);
            AddInfo("Meshes", meshes.Count.ToString("N0"), ContentsGrid, string.Join("\n", meshes.Select(Leaf)));   // the names in the tooltip
        }
        if (x.Components is { Count: > 1 } comps) AddInfo("Mesh parts", comps.Count.ToString("N0"), ContentsGrid);
        if (tile.Versions is { Count: > 1 }) AddInfo("Versions", tile.Versions.Count.ToString("N0"), ContentsGrid, "Each version is exported on its own");
        ContentsSection.Visibility = ContentsGrid.RowDefinitions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var related = Related(tile, item);
        if (related.Count > 0)
        {
            int skins = related.Count(i => i.Entry.Type == EntryType.Skin), props = related.Count(i => i.Entry.Type == EntryType.Prop), others = related.Count - skins - props;
            var parts = new List<string>();
            if (x.Type == EntryType.Prop) parts.Add("Belongs to");
            else
            {
                if (others > 0) parts.Add(x.Type == EntryType.Skin ? "Character" : $"{others} more");
                if (skins > 0) parts.Add($"{skins} {(x.Type == EntryType.Skin ? "other " : "")}skin{(skins > 1 ? "s" : "")}");
                if (props > 0) parts.Add($"{props} prop{(props > 1 ? "s" : "")}");
            }
            string head = string.Join(", ", parts);
            RelatedSection.Header = char.ToUpper(head[0]) + head.Substring(1);
            foreach (var r in related)
                r.RelationText = r.Entry.Type switch
                {
                    EntryType.Skin => SkinName(r.Entry.Name), EntryType.Prop => r.Entry.Name,
                    _ => r.Title ?? r.Entry.DisplayName,
                };
            RelatedList.ItemsSource = related;
            RelatedSection.Visibility = Visibility.Visible;
        }
        // options for this kind of entry
        BodyBox.Content = x.Type == EntryType.Blueprint ? "Body model, materials and textures" : x.Type == EntryType.NpcLook ? "The look: meshes, materials and textures" : "Model, materials and textures";
        bool vehicle = x.Group == Roles.VehiclesGroup;
        if (vehicle) BodyBox.Content = "Model, materials and textures";
        EffectsBox.Content = vehicle ? "Effects and attachments" : x.Type == EntryType.Weapon ? "Weapon effects" : x.Type == EntryType.Skin ? "Skin effects (those it plays instead of the character's)" : "Attachments, weapon and buff effects";
        EffectsBox.IsEnabled = true;
        EffectsBox.Visibility = x.Type is EntryType.Blueprint or EntryType.Weapon or EntryType.Skin ? Visibility.Visible : Visibility.Collapsed;
        AnimsBox.IsEnabled = DialogueBox.IsEnabled = false;
        AnimsBox.Content = "All animations (counting ...)";
        DialogueBox.Content = "Dialogue animations (counting ...)";
        ShowSize();
        var cts = _selCts = new CancellationTokenSource();
        // animation counts, then the bigger picture
        string key = x.Type + "|" + x.Folder + "|" + x.Name + "|" + x.Blueprint;
        try
        {
            if (!_animCounts.TryGetValue(key, out var c))
                _animCounts[key] = c = await Task.Run(() => (Roles.AnimationPackages(Provider, x).Count, FaceAnims.Expressions(Provider, x).Count, FaceAnims.Dialogue(Provider, x).Count), cts.Token);
            if (cts.IsCancellationRequested || Selected != item) return;
            var (n, faces, dialogue) = c;
            AnimsBox.IsEnabled = n + faces > 0;
            AnimsBox.Content = n + faces > 0 ? $"All animations ({n + faces:N0}{(faces > 0 ? $", {faces:N0} of them expressions" : "")}{(n > 20 ? ", slow" : "")})" : "All animations (none found)";
            DialogueBox.IsEnabled = dialogue > 0;
            DialogueBox.Content = dialogue > 0 ? $"Dialogue animations ({dialogue:N0}{(dialogue > 100 ? ", slow" : "")})" : "Dialogue animations (none found)";
            DialogueBox.Visibility = vehicle && dialogue == 0 ? Visibility.Collapsed : Visibility.Visible;   // a bike or glider never talks
            if (AnimsBox.IsChecked == true || DialogueBox.IsChecked == true) ShowSize();   // their boxes work only now
            if (n + faces > 0)
            {
                AddInfo("Animations", n.ToString("N0"), ContentsGrid);
                if (faces > 0) AddInfo("Expressions", faces.ToString("N0"), ContentsGrid);
                if (dialogue > 0) AddInfo("Dialogue", dialogue.ToString("N0"), ContentsGrid);
                ContentsSection.Visibility = Visibility.Visible;
            }
            if (_run != null || MeshThumbnail.ExportRunning) { _modelWaits = true; BigPicture.Source = tile.Picture; BigHint.Text = tile.Picture == null ? "The model shows after the export" : ""; return; }
            var (view, mesh, yaw, pitch, parts, shown) = await Task.Run(() => DrawBig(x, null, cts.Token), cts.Token);
            if (cts.IsCancellationRequested || Selected != item) return;
            _mesh = mesh;
            _partsFilling = true;
            PartBox.ItemsSource = parts.Count > 0 ? parts : null;
            PartBox.SelectedItem = parts.FirstOrDefault(pc => pc.Package == shown);
            PartBox.Visibility = parts.Count > 0 && view != null ? Visibility.Visible : Visibility.Collapsed;
            _partsFilling = false;
            if (view != null)
            {
                BigView.Show(view, yaw, pitch);
                BigView.Visibility = Visibility.Visible; BigLarge.Visibility = Visibility.Visible;
                BigHint.Text = ""; BigAngle.Text = "drag: turn · right drag: move · wheel: zoom";
            }
            else if (tile.Picture != null) { BigPicture.Source = tile.Picture; BigHint.Text = ""; }   // no model to show: the tile's picture
            else BigHint.Text = "No picture";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!cts.IsCancellationRequested) { MessageText.Text = "Could not read it: " + ex.Message; if (BigPicture.Source == null) BigHint.Text = "No picture"; } }
    }


    /// <summary>The preview takes the free height of the inspector column: 240 px on a short window, up to 560 px on a tall
    /// one, leaving room for the name, the details and the export block below it.</summary>
    private void OnInspectorSize(object sender, SizeChangedEventArgs e)
    {
        if (!e.HeightChanged) return;
        double free = e.NewSize.Height - ExportBlock.ActualHeight - 470;
        BigFrame.Height = Math.Clamp(free, 240, 560);
    }

    /// <summary>The entry's body mesh drawn at 512 px, front view for characters and looks, turned by `yaw` degrees.</summary>
    /// <summary>One choice of the part switch over the model view.</summary>
    public sealed record PartChoice(string Label, string Package);

    /// <summary>The entry's model for the view: a character kept whole and in parts shows whole (the blueprint names a part);
    /// `pick` = a package chosen in the part switch. Also returns the switch's choices (empty when there are no parts).</summary>
    private static (Thumbnails.ViewMesh view, CUE4Parse.UE4.Assets.Exports.UObject mesh, float yaw, float pitch, List<PartChoice> parts, string shown)
        DrawBig(RoleEntry e, string pick, CancellationToken ct)
    {
        CUE4Parse.UE4.Assets.Exports.UObject loaded = null;
        Thumbnails.ViewMesh view = null;
        float yaw = 0, pitch = 0;
        var choices = new List<PartChoice>();
        string shown = null;
        bool figure = e.Type is EntryType.Blueprint or EntryType.Skin or EntryType.NpcLook || e.Type == EntryType.Prop && e.Group is Roles.Npcs or Roles.Monsters;
        MeshThumbnail.Guarded(() =>
        {
            ct.ThrowIfCancellationRequested();
            string pkg = pick ?? Roles.PreviewMesh(Provider, e) ?? PictureMesh(e);
            if (pkg == null) return null;
            string whole = null;
            var pieces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (figure)
            {
                var (full, parts) = Roles.ModelParts(Provider, pkg);
                if (parts.Count > 0)
                {
                    if (full != null) choices.Add(new PartChoice("Whole model", full));
                    choices.AddRange(parts.Select(x => new PartChoice("Part: " + x.Label, x.Package)));
                    if (pick == null && full != null) { pkg = whole = full; pieces.UnionWith(parts.Select(x => x.Package)); }
                }
            }
            shown = pkg;
            var mesh = Provider.LoadPackageObject(pkg + "." + pkg.Substring(pkg.LastIndexOf('/') + 1));
            loaded = mesh;
            ct.ThrowIfCancellationRequested();
            if (mesh == null) return null;
            (yaw, pitch) = MeshThumbnail.AngleFor(mesh, figure ? 90 : SceneExport.PictureYaw, figure ? 6 : SceneExport.PicturePitch);
            // an NPC look is put together from its parts with its own materials, as the tile picture is; a part picked in the switch shows alone
            view = pick == null && e.Type == EntryType.NpcLook && e.Setup != null
                ? Thumbnails.BuildViewLook(Provider, e.Setup, 1024) ?? Thumbnails.BuildViewMesh(mesh, 1024)
                : (MechDiy.IsMech(pkg) ? Thumbnails.BuildViewMech(Provider, pick == null && e.Blueprint != null ? e.Blueprint : pkg)
                    // head, hair and the like may be meshes of their own that the blueprint hangs on the body
                    : pick == null && Thumbnails.ViewSkips(e, whole, pieces) is { } skip ? Thumbnails.BuildViewBlueprint(Provider, e.Blueprint, whole, skip) : null)
                  ?? Thumbnails.BuildViewMesh(mesh, 1024);
            return Array.Empty<byte>();
        }, ct);
        return (view, loaded, yaw, pitch, choices, shown);
    }

    private bool _partsFilling;

    /// <summary>The part switch: shows the whole model or one part.</summary>
    private async void OnPartChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_partsFilling || PartBox.SelectedItem is not PartChoice c || Selected is not { } item) return;
        _wheelCts?.Cancel();
        var cts = _wheelCts = new CancellationTokenSource();
        BigHint.Text = "Loading the model ...";
        try
        {
            var r = await Task.Run(() => DrawBig(item.Entry, c.Package, cts.Token), cts.Token);
            if (cts.IsCancellationRequested || Selected != item) return;
            BigHint.Text = "";
            if (r.view != null) { _mesh = r.mesh; BigView.Show(r.view, r.yaw, r.pitch); }
            else BigHint.Text = "This part has nothing to show";
        }
        catch (OperationCanceledException) { }
        catch { BigHint.Text = "Could not read this part"; }
    }

    /// <summary>The model in a large window of its own.</summary>
    private void OnBigLarge(object sender, RoutedEventArgs e) => BigView.OpenLarge(Window.GetWindow(this), NameText.Text, (Brush)FindResource("PickerPicturePlate"));

    private void OnRelated(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Item target) return;
        // a folded skin is picked as a version of its tile, unless skins are their own tiles
        Item tile = target.Folded && !(SkinsBox.IsChecked == true && target.Entry.Type == EntryType.Skin) ? target.Head : target;
        if (!TileList.Items.Contains(tile))
        {
            // show it: its group, no search, every state, and the filters that hide it opened
            _suppress = true;
            try
            {
                SearchBox.Text = "";
                ShowAll.IsChecked = true;
                _show = Show.All;
                if (tile.Exported) NotExportedBox.IsChecked = false;
                if (!tile.HasModel) NoModelBox.IsChecked = true;
                var gn = _groups.FirstOrDefault(n => n.Group == tile.Entry.Group);
                if (gn != null) { _place = gn; foreach (var g in _groups) g.IsExpanded = g == gn; }
            }
            finally { _suppress = false; }
            _searchTimer.Stop();
            ApplyFilter();
        }
        if (!TileList.Items.Contains(tile)) { StatusText.Text = "That entry is hidden by the filters"; return; }
        if (tile != target) tile.Chosen = target;
        TileList.SelectedItems.Clear();
        TileList.SelectedItem = tile;
        TileList.ScrollIntoView(tile);
    }

    private void OnFavourite(object sender, RoutedEventArgs e)
    {
        if (SelectedTile is not { } tile) return;
        tile.Favourite = !tile.Favourite;
        if (tile.Favourite) _favourites.Add(tile.Key);
        else foreach (var v in tile.Members) _favourites.Remove(v.Key);
        SetFavouriteGlyph(tile.Favourite);
        WriteFavourites();
        SetStrip(ShowFav, "Favourites", Filtered().Where(_place.Matches).Count(i => i.Favourite));
    }

    private void OnTileDoubleClick(object sender, MouseButtonEventArgs e) { if (BigLarge.IsVisible) OnBigLarge(sender, e); }

    /// <summary>The entry's folder in the game files, for other programs that read them.</summary>
    private void OnCopyPath(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        MessageText.Text = ClipboardText.Set(item.Entry.Folder) ? "Copied: " + item.Entry.Folder : "The clipboard is in use by another program; try again.";
    }

    /// <summary>The entry's folder below the Exports folder on disk.</summary>
    private static string ExportedFolder(RoleEntry x)
    {
        string pkgFolder = x.Folder ?? Path.GetDirectoryName((x.Setup ?? x.Blueprint ?? "").Replace('/', Path.DirectorySeparatorChar));
        return Path.Combine(ExportRoot, (pkgFolder ?? "").Replace('/', Path.DirectorySeparatorChar));
    }

    private void OnOpenExported(object sender, RoutedEventArgs e)
    {
        var sel = SelectedAll;
        if (sel.Count == 0) return;
        var missing = new List<string>();
        foreach (var item in sel.Take(10))
        {
            string dir = ExportedFolder(item.Entry), open = dir;
            while (!string.IsNullOrEmpty(open) && !Directory.Exists(open)) open = Path.GetDirectoryName(open);
            if (string.IsNullOrEmpty(open)) open = ExportRoot;
            if (open != dir) missing.Add(item.Entry.DisplayName);
            OpenExplorer(open);
        }
        MessageText.Text = (missing.Count > 0 ? $"Not exported yet: {string.Join(", ", missing)} (opened the nearest folder above). " : "")
                           + (sel.Count > 10 ? $"Opened the first 10 of {sel.Count}." : "");
    }

    private void OnTileKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        OnDeleteExported(sender, e);
    }

    private bool _deleting;
    /// <summary>The question before files are deleted, and what deletes them.</summary>
    internal Func<string, string, bool> AskDelete;
    internal Action<IReadOnlyList<string>> DeleteFiles = ExportRemoval.Recycle;

    /// <summary>Deletes the exported files that only the selected models need, after a question that says what goes and what stays.</summary>
    private async void OnDeleteExported(object sender, RoutedEventArgs e)
    {
        var sel = SelectedAll.Where(i => i.OwnExported).ToList();
        if (sel.Count == 0 || _deleting) return;
        if (WuwaExportQueue.Busy) { MessageText.Text = "Delete exported files when the exports are done."; return; }
        string root = ExportRoot, name = sel.Count == 1 ? sel[0].Entry.DisplayName : $"{sel.Count:N0} models";
        _deleting = true;
        DeleteExportedButton.IsEnabled = false;
        ResultButton.Visibility = Visibility.Collapsed;
        MessageText.Text = $"{name}: looking for the files nothing else needs…";
        try
        {
            var targets = sel.Select(i => new ExportRemoval.Target(i.ExportKey, i.Entry.Setup == null ? i.Entry.Folder : null,
                (i.Entry.Meshes ?? Array.Empty<string>()).Append(i.Entry.Blueprint).Append(i.Entry.Setup).Where(p => p != null)
                    .Select(p => Rules.Normalize(p, out _) ?? p.Trim('/')).ToList(), i.Entry.WeaponName)).ToList();
            var others = _all.Where(i => i.OwnExported && !sel.Contains(i)).Select(i => i.Entry.Folder).ToList();
            var (plan, bin) = await Task.Run(() => (ExportRemoval.Find(root, targets, others, new[] { ShaderAssets.FindAddonList(), WuwaEssentialsState.ListFor(root), WuwaEssentialsState.OwnList }),
                                                    ExportRemoval.HasRecycleBin(root)));
            string size = AmountText(plan.Bytes);
            string text = (plan.Files.Count == 0 ? "No file is needed by " + (sel.Count == 1 ? "this model" : "these models") + " alone, so only the \"Exported\" mark goes."
                              : $"{plan.Files.Count:N0} files ({size}) " + (bin ? "go to the Recycle Bin." : "are deleted for good: this drive has no Recycle Bin."))
                          + (plan.Kept > 0 ? $"\n{plan.Kept:N0} files stay, because other models may need them." : "")
                          + $"\n\nBlender scenes that use {(sel.Count == 1 ? "this model" : "these models")} will miss the textures, unless they are packed into the .blend file."
                          + $"\n\n{(sel.Count == 1 ? "Its name and icon stay" : "Their names and icons stay")} in this list, and you can export {(sel.Count == 1 ? "it" : "them")} again.";
            string title = $"Delete the exported files of {name}?";
            bool yes = AskDelete != null ? AskDelete(title, text)
                : MessageBox.Show(Window.GetWindow(this), title + "\n\n" + text, "Delete exported files", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
            if (!yes) { MessageText.Text = "Nothing was deleted."; return; }
            if (!WuwaExportQueue.Pause()) { MessageText.Text = "An export has started meanwhile, so nothing was deleted. Try again when it is done."; return; }
            ExportRemoval.Result done;
            try
            {
                MessageText.Text = $"{name}: deleting {plan.Files.Count:N0} files…";
                done = await Task.Run(() => ExportRemoval.Apply(plan, DeleteFiles, StudioLog.Line));
            }
            finally { WuwaExportQueue.Resume(); }
            await ReadExportsAsync(true);
            ShowSize();
            MessageText.Text = !done.Done ? $"{name}: {done.Left:N0} files are still there. Another program may be using them: close it and delete again."
                : plan.Files.Count == 0 ? $"{name}: no longer marked as exported."
                : bin ? $"{name}: {plan.Files.Count:N0} files ({size}) are in the Recycle Bin." : $"{name}: {plan.Files.Count:N0} files ({size}) are deleted.";
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            StudioLog.Line("remove: " + x);
            MessageText.Text = $"{name}: could not delete everything. {x.Message}";
            await ReadExportsAsync(true);
        }
        finally { _deleting = false; DeleteExportedButton.IsEnabled = true; }
    }

    private static string AmountText(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{Math.Max(1, bytes >> 20):N0} MB";

    private static void OpenExplorer(string dir)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); } catch { }
    }

    // ------------------------------------------------------------------ cache, destination

    private async void OnClearCache(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (_runs.Count > 0) { MessageText.Text = "Clear the cache when the exports are done."; return; }
        if (MessageBox.Show(Window.GetWindow(this), "Read the catalog and the game icons again? The first open after this takes a few minutes.\n\nFavourites and exported files are kept.",
                            "Clear cache", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _loaded = false;
        TileList.ItemsSource = null;
        await LoadAsync(true);
    }

    private void OnOpenRoot(object sender, RoutedEventArgs e) => OpenExplorer(ExportRoot);

    private void OnChangeRoot(object sender, RoutedEventArgs e)
    {
        if (WuwaExportQueue.Busy) { MessageText.Text = "Change the folder when the exports are done."; return; }
        var dlg = new Ookii.Dialogs.Wpf.VistaFolderBrowserDialog { ShowNewFolderButton = true, SelectedPath = ExportRoot };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        StudioSettings.SetExportFolder(dlg.SelectedPath);
    }

    private async void OnExportFolderChanged(string old, string now)
    {
        RootText.Text = Middle(ExportRoot, 44); RootText.ToolTip = ExportRoot;
        ShowSize();
        if (_all != null) await ReadExportsAsync(true);
    }

    // ------------------------------------------------------------------ export

    /// <summary>One press of Export: its place in the queue and its own stop. What was picked and ticked is taken at the press, so
    /// the page can be used for the next one at once.</summary>
    private sealed class Run
    {
        public WuwaExportJob Job;
        public readonly CancellationTokenSource Stop = new();
        public bool Cancelled;
    }

    private const string QueueMode = "Characters";
    private readonly List<Run> _runs = new();   // running and waiting, the oldest first
    private Run _run;                           // the one that exports now
    private string _resultFolder;

    private void SetProgress(double v)
    {
        ProgressLine.Width = Math.Clamp(v, 0, 1) * ExportBlock.ActualWidth;
        if (v > 0 && _run?.Job.State == WuwaJobState.Exporting) _run.Job.Report(v);
    }

    /// <summary>The Cancel button and the line of what waits.</summary>
    private void ShowQueue()
    {
        var stops = _run ?? _runs.LastOrDefault();
        CancelButton.Visibility = stops != null ? Visibility.Visible : Visibility.Collapsed;
        if (stops != null) CancelButton.ToolTip = _run != null ? $"Stop the export of {_run.Job.Name}" : $"Take {stops.Job.Name} out of the queue";
        QueueNote.Text = WuwaExportQueue.WaitingText(QueueMode) ?? "";
        QueueNote.Visibility = QueueNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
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
        var entries = SelectedAll.Select(i => i.Entry).ToList();
        var want = new WuwaExportSize.Wanted(BodyBox.IsChecked == true, EffectsBox.Visibility == Visibility.Visible && EffectsBox.IsChecked == true, AnimsBox.IsEnabled && AnimsBox.IsChecked == true,
                                             DialogueBox.IsEnabled && DialogueBox.IsChecked == true);
        if (entries.Count == 0 || want == default) { SizeText.Visibility = Visibility.Collapsed; return; }
        try
        {
            await Task.Delay(150, cts.Token);
            size = await Task.Run(() => WuwaExportSize.Characters(entries, want, root, cts.Token), cts.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { Serilog.Log.Warning(e, "The size of the export could not be worked out"); }
        if (cts.IsCancellationRequested) return;
        SizeText.Text = WuwaExportSize.Line(size, root, out bool tooMuch) ?? "";
        SizeText.Visibility = SizeText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SizeText.SetResourceReference(TextBlock.ForegroundProperty, tooMuch ? "StudioSignal" : "StudioDim");
    }

    private void OnOption(object sender, RoutedEventArgs e) { if (_loaded) ShowSize(); }

    /// <summary>Progress of entry `index` of `count` for the bar (roots walked one after another; never moves back).</summary>
    private Action<ExtractProgress> Progress(Run run, string label, int index, int count)
    {
        const double walk = 0.7;   // the bar's part for reading the files; the rest is for the steps after it
        double best = 0; long last = 0; int step = -1, stepStart = 0; string stage = null;
        var gate = new object();
        return p =>
        {   // the steps after the walk report from several threads
            lock (gate) Show(p);
        };

        void Show(ExtractProgress p)
        {
            if (p.Step != step) { step = p.Step; stepStart = p.Done - 1; }
            int inStep = p.Done - stepStart;
            double share = inStep + p.Queued > 0 ? (double)inStep / (inStep + p.Queued) : 0;
            double f = p.Steps > 0 ? (Math.Max(p.Step - 1, 0) + share) / p.Steps : share;
            f = p.Stage == null ? walk * Math.Min(f, 1) : walk + (1 - walk) * Math.Min(p.Finished, 1);
            best = Math.Max(best, f);
            long now = Environment.TickCount64;
            if (now - last < 100 && p.Stage == stage) return;
            last = now; stage = p.Stage;
            double v = (index + best) / count;
            string text = p.Stage == null ? $"{label}: {p.Done:N0} files read" : p.Queued > 0 ? $"{label}: {p.Stage}, {p.Queued:N0} to go" : $"{label}: {p.Stage}";
            Dispatcher.BeginInvoke(() => { if (_run != run) return; SetProgress(v); MessageText.Text = text; });
        }
    }

    /// <summary>"; failed: A, B and 3 more" for the message after a selection, or nothing.</summary>
    private static string FailedNames(List<string> failed) =>
        failed.Count == 0 ? "" : "; failed: " + string.Join(", ", failed.Take(5)) + (failed.Count > 5 ? $" and {failed.Count - 5} more" : "");

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        var sel = SelectedAll;
        if (sel.Count == 0) return;
        if (StudioSettings.Now.ExportProblem() is { } gone) { MessageText.Text = gone; return; }
        bool body = BodyBox.IsChecked == true, effects = EffectsBox.IsVisible && EffectsBox.IsChecked == true, anims = AnimsBox.IsEnabled && AnimsBox.IsChecked == true,
             dialogue = DialogueBox.IsEnabled && DialogueBox.IsChecked == true;
        if (!body && !effects && !anims && !dialogue) { MessageText.Text = "Tick at least one thing to export."; return; }
        if (sel.Count > 20 && MessageBox.Show(Window.GetWindow(this), $"Export {sel.Count:N0} entries one after another into\n{ExportRoot}?\nThis can take a long time.",
                                              "Export", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        string name = sel.Count > 1 ? $"{sel.Count:N0} characters" : sel[0].Entry.DisplayName;
        string key = $"{body} {effects} {anims} {dialogue} " + string.Join("|", sel.Select(i => i.Key));
        if (WuwaExportQueue.Has(QueueMode, key)) { MessageText.Text = $"{name}: already in the queue."; return; }
        var run = new Run();
        int done = 0;
        var failed = new List<string>();   // one entry that fails does not stop the rest of the selection
        bool finished = false;
        int problems = 0;
        string reason = null;
        if (WuwaExportQueue.Busy && _run == null) MessageText.Text = "Waiting in the export queue ...";
        run.Job = WuwaExportQueue.Add(QueueMode, name, () => CancelRun(run), key);
        _runs.Add(run);
        ShowQueue();
        await run.Job.WaitTurnAsync();
        if (run.Job.State == WuwaJobState.Cancelled)
        {
            _runs.Remove(run); run.Stop.Dispose();
            if (_run == null) MessageText.Text = $"{name}: taken out of the queue.";
            ShowQueue();
            return;
        }
        _run = run;
        ResultButton.Visibility = Visibility.Collapsed;
        SetProgress(0);
        ShowQueue();
        try
        {
            if (StudioSettings.Now.ExportProblem() is { } lost) { reason = lost; sel.Clear(); }   // its drive went while this waited
            foreach (var item in sel)
            {
                if (run.Cancelled) break;
                var x = item.Entry;
                bool fx = effects && x.Type is (EntryType.Blueprint or EntryType.Weapon or EntryType.Skin);
                if (!body && !fx && !anims && !dialogue) { done++; continue; }
                var animations = await Task.Run(() => (anims ? Roles.AnimationPackages(Provider, x).Concat(FaceAnims.Expressions(Provider, x)) : Enumerable.Empty<string>())
                    .Concat(dialogue ? FaceAnims.Dialogue(Provider, x) : Enumerable.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
                string of = sel.Count > 1 ? $" ({done + 1} of {sel.Count})" : "";
                MessageText.Text = $"Exporting {x.DisplayName}{of} ...";
                var (ok, errors, why) = await WuwaChainExport.RunCharacterAsync(new ChainExport.CharacterRequest(x.Blueprint, body, fx, animations, x.Meshes, x.WeaponName, x.Setup, x.Icon), x.DisplayName + of,
                                                                  Progress(run, x.DisplayName + of, done, sel.Count), run.Stop.Token);
                SetProgress((double)(done + 1) / sel.Count);
                if (run.Cancelled)
                {
                    MessageText.Text = $"Cancelled at {x.DisplayName}{of}. {done - failed.Count} of {sel.Count} exported{FailedNames(failed)}.";
                    return;
                }
                if (!ok) failed.Add(x.DisplayName);
                problems += errors;
                reason ??= why;
                done++;
                if (Trouble.Full(ExportRoot)) { reason = "The drive is full."; break; }   // the rest would fail one by one
            }
            // a bike: the bike table with its icons, effects, accessories and every wrap, for the add-on's Import Vehicle
            if (!run.Cancelled && body && sel.Any(i => i.Entry.Type == EntryType.Blueprint && Vehicles.FolderOf(i.Entry.Folder) == Vehicles.Bikes))
            {
                MessageText.Text = "Exporting the bike table, wraps and accessories ...";
                string version = WuwaChainExport.GameVersionOfInstall();
                var token = run.Stop.Token;
                await Task.Run(() => VehicleDiy.Run(Provider, ExportRoot, StudioLog.Line, version, "en", token, withWraps: true));
                if (run.Cancelled) { MessageText.Text = "Cancelled while writing the bike table and wraps."; return; }
            }
            // the mech: its table with icons, and every part with its materials, for the add-on
            if (!run.Cancelled && body && sel.Any(i => i.Entry.Type == EntryType.Blueprint && Vehicles.FolderOf(i.Entry.Folder) == Vehicles.Mechs))
            {
                MessageText.Text = "Exporting the mech's table and parts ...";
                string version = WuwaChainExport.GameVersionOfInstall();
                var token = run.Stop.Token;
                await Task.Run(() => MechDiy.Run(Provider, ExportRoot, StudioLog.Line, version, token, withParts: true));
                if (run.Cancelled) { MessageText.Text = "Cancelled while writing the mech's table and parts."; return; }
            }
            finished = done > failed.Count;
            MessageText.Text = (finished ? sel.Count > 1 ? $"Exported {done - failed.Count} of {sel.Count} entries{FailedNames(failed)}" : $"Exported {sel[0].Entry.DisplayName}"
                                         : sel.Count > 1 ? "None of the entries could be exported" : $"{name} could not be exported")
                               + (problems > 0 ? $", but {problems:N0} {(problems == 1 ? "file" : "files")} could not be written" : "") + ". "
                               + (reason ?? (problems > 0 || failed.Count > 0 ? "The log says which and why." : "The details are in the log."));
        }
        catch (OperationCanceledException) { run.Cancelled = true; MessageText.Text = "Cancelled. What was written stays."; }
        catch (Exception x)
        {
            finished = false;
            Serilog.Log.Error(x, "The export failed");
            MessageText.Text = "The export stopped. " + Trouble.WordsOrLog(x);
        }
        finally
        {
            // one entry: its own folder; several: the Exports root
            string folder = sel.Count == 1 ? ExportedFolder(sel[0].Entry) : ExportRoot;
            _run = null; _runs.Remove(run); run.Stop.Dispose();   // before the queue goes on: the next one may start at once
            SetProgress(0);
            _resultFolder = folder;
            ResultButton.Visibility = finished ? Visibility.Visible : Visibility.Collapsed;
            WuwaExportQueue.Finish(run.Job, finished ? WuwaJobState.Done : run.Cancelled ? WuwaJobState.Cancelled : WuwaJobState.Failed, MessageText.Text,
                                   folder, problems: problems > 0 || failed.Count > 0);
            await ReadExportsAsync(true);
            ShowWaitingModel();
            ShowSize();
        }
    }

    private bool _loadedOnce;

    /// <summary>The Studio closes: stop timers and reads.</summary>
    public void Shutdown() { _closed = true; StudioSettings.ExportFolderChanged -= OnExportFolderChanged; WuwaExportQueue.Changed -= OnQueueChanged; _searchTimer.Stop(); _selCts?.Cancel(); _wheelCts?.Cancel(); }

    /// <summary>Stops this page's running export; when all of them still wait, takes the last one out.</summary>
    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_run != null) CancelRun(_run);
        else if (_runs.LastOrDefault() is { } last) WuwaExportQueue.Cancel(last.Job);
    }

    private void CancelRun(Run run)
    {
        if (run != _run || run.Cancelled) return;
        run.Cancelled = true;
        run.Stop.Cancel();
        MessageText.Text = "Cancelling ...";
    }

    /// <summary>The folder of the export that ended last; the selection may be another one by now.</summary>
    private void OnOpenResult(object sender, RoutedEventArgs e)
    {
        string dir = _resultFolder;
        while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
        OpenExplorer(string.IsNullOrEmpty(dir) ? ExportRoot : dir);
    }
}
