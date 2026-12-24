// ==== WuWa Studio: essentials (our own code) ====
// Three sections: the add-on's shader assets and tables (WuwaExtract.ShaderAssets, ModelNames), the asset-library pictures
// (WuwaExtract.Thumbnails) and the jobs after a game update (WuwaExtract.SelfTest, Rebuild Notifies, Clean Up Old Exports).
// Runs go through the Studio's export queue like every other export. Choices are remembered in WuwaSettings.json
// ("shader_assets", "thumbnails"); the optional shader folders start unticked each time (they are large).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using ResonanceStudio.Base;
using ResonanceStudio.ViewModels;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WuwaExtract;

namespace ResonanceStudio.Views;

public partial class WuwaEssentials
{
    private static string ExportRoot => StudioSettings.Now.ExportFolder;
    private static string ReportsDir => Path.Combine(StudioData.Local, "WuwaSelfTest");

    private static readonly Dictionary<string, string> ShaderHelp = new()
    {
        [ShaderAssets.Blocks.Character] = "Shared character, monster and effect textures, with their matcap, reflection-cube and volume atlases.",
        [ShaderAssets.Blocks.World] = "Sky, water, foliage, landscape and rain textures, with the star atlases.",
        [ShaderAssets.Blocks.Lighting] = "The game's weathers and their index, and every per-region lighting data asset (hour of day, overrides, weathers); no textures.",
        [ShaderAssets.Blocks.Luts] = "The colour grading look-up tables (regional, camera filter and default), as stored, with no colour change.",
        [ShaderAssets.Blocks.Icons] = "The game's icons on the add-on's panels, one small picture each; a few seconds.",
        [ShaderAssets.Blocks.Optional] = "Large folders the list marks as optional.",
    };

    // seconds and KB per picture, measured on a sample (figures: two pictures)
    private static readonly Dictionary<string, (double s, double kb)> ThumbCost = new()
    {
        ["characters"] = (1.4, 95), ["monsters"] = (0.7, 40), ["npcs"] = (0.5, 70), ["weapons"] = (0.4, 30),
        ["character_props"] = (0.4, 20), ["other_props"] = (0.4, 30), ["misc"] = (0.5, 30),
    };

    private sealed class SectionState
    {
        public readonly StringBuilder Log = new();
        public string Status = "";
        public double Progress;
        public bool Running;
    }

    private readonly Dictionary<string, SectionState> _state = new() { ["shader"] = new(), ["thumbs"] = new(), ["update"] = new() };
    private readonly Dictionary<string, CheckBox> _shaderBoxes = new();
    private readonly Dictionary<string, CheckBox> _thumbBoxes = new();
    // null: not counted, because the catalog is not written yet; first every model of the game, then the exported ones
    private (Dictionary<string, ThumbCount> all, Dictionary<string, ThumbCount> exported)? _thumbCounts;
    private Dictionary<string, ThumbCount> ShownCounts => ExportedBox.IsChecked == true ? _thumbCounts?.exported : _thumbCounts?.all;
    private (string root, DateTime catalog, DateTime exports) _thumbSource;   // what the counts were made from
    private bool _thumbsCounted;   // the first count is done

    /// <summary>A group's pictures: all of them and those of entries with a game icon; the second pair is how many of them are there.</summary>
    private readonly record struct ThumbCount(int All, int WithIcon, int There, int ThereWithIcon)
    {
        public int Icons(bool changed) => changed ? WithIcon - ThereWithIcon : WithIcon;
        public int ToDraw(bool icons, bool changed) => (changed ? All - There : All) - (icons ? 0 : Icons(changed));
    }
    private string _section = "shader", _list, _compareWith;
    private bool _shaderLoaded, _thumbsLoaded;
    private CancellationTokenSource _cts;
    private WuwaExportJob _job;

    public WuwaEssentials()
    {
        InitializeComponent();
        var (savedBlocks, savedNames) = ReadShaderSettings();
        NamesBox.IsChecked = savedNames;
        _savedBlocks = savedBlocks;
        var t = ReadThumbSettings();
        foreach (var (key, label) in Thumbnails.Groups)
        {
            var box = new CheckBox { Style = (Style)FindResource("EssCheck"), IsChecked = t.groups.Contains(key), Tag = key, Content = label };
            box.Checked += OnThumbOption; box.Unchecked += OnThumbOption;
            _thumbBoxes[key] = box;
            ThumbGroups.Children.Add(box);
        }
        ChangedBox.IsChecked = t.changed;
        IconsBox.IsChecked = t.icons;
        ExportedBox.IsChecked = t.exported;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _stateRoot != null && _stateRoot != ExportRoot) _ = RefreshStatesAsync(true);   // another export folder was picked meanwhile
            if (IsVisible && _thumbsLoaded && _thumbSource != ThumbSource()) LoadThumbCounts();   // something was exported meanwhile
        };
        Unloaded += (_, _) => WuwaExportQueue.Changed -= OnQueueChanged;
        Loaded += (_, _) =>
        {
            WuwaExportQueue.Changed -= OnQueueChanged;
            WuwaExportQueue.Changed += OnQueueChanged;
            if (Sections.SelectedIndex < 0) Sections.SelectedIndex = 0;
            if (!_thumbsLoaded) { _thumbsLoaded = true; LoadThumbCounts(); }   // the left list shows each section's state
            ShowCompareTarget();
            var art = StudioIcons.Get("backdrop.3", 256, img => { RunArt.Source = img; RunArt.Opacity = img == null ? 0 : 1; });
            if (art != null) { RunArt.Source = art; RunArt.Opacity = 1; }
        };
    }

    private HashSet<string> _savedBlocks;
    private int _shaderTotal;
    private Dictionary<string, int> _shaderCounts = new();
    private Dictionary<string, WuwaEssentialsState.Part> _states = new();   // what the export folder already holds, by part
    private WuwaEssentialsState.Part _names;
    private string _stateRoot;
    private readonly Dictionary<string, string> _shaderLabels = new();

    /// <summary>Opens a section ("shader", "thumbs" or "update").</summary>
    public void ShowSection(string tag)
    {
        foreach (ListBoxItem it in Sections.Items) if ((string)it.Tag == tag) { Sections.SelectedItem = it; return; }
    }

    // ---------------------------------------------------------------- sections

    private void OnSection(object sender, SelectionChangedEventArgs e)
    {
        if (Sections.SelectedItem is not ListBoxItem { Tag: string tag }) return;
        _section = tag;
        ShaderPage.Visibility = tag == "shader" ? Visibility.Visible : Visibility.Collapsed;
        ThumbPage.Visibility = tag == "thumbs" ? Visibility.Visible : Visibility.Collapsed;
        UpdatePage.Visibility = tag == "update" ? Visibility.Visible : Visibility.Collapsed;
        RunTitle.Text = tag == "update" ? "Check report" : "This run";
        RunButton.Content = tag switch { "thumbs" => "Draw pictures", "update" => "Check now", _ => "Export" };
        if (tag == "shader" && !_state["shader"].Running && (!_shaderLoaded || _list == null || WuwaEssentialsState.IsOwn(_list) && ShaderAssets.FindAddonList() != null))   // the add-on may have been installed meanwhile
        {
            _shaderLoaded = true;
            _loading = LoadShaderAsync(WuwaEssentialsState.ListFor(ExportRoot));
        }
        if (tag == "thumbs" && !_thumbsLoaded) { _thumbsLoaded = true; LoadThumbCounts(); }
        if (tag == "update") ShowCompareTarget();
        ShowState();
    }

    private void ShowState()
    {
        var s = _state[_section];
        LogBox.Text = s.Log.ToString();
        LogBox.Opacity = s.Log.Length > 0 ? 1 : 0;
        LogEmpty.Visibility = s.Log.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        LogHint.Text = s.Log.Length > 0 ? "" : _section switch
        {
            "update" => "The result of the check shows here: what changed since the last check, and whether exports may be affected.",
            _ => "Each run's own lines show here (block starts, counts, problems). The full log is on the Log page.",
        };
        LogBox.ScrollToEnd();
        StatusText.Text = s.Status;
        bool anyRunning = _state.Values.Any(x => x.Running);
        Bar.Visibility = s.Running ? Visibility.Visible : Visibility.Collapsed;
        Bar.Value = s.Progress;
        bool update = _section == "update";
        RunButton.Visibility = s.Running ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Visibility = s.Running && !update ? Visibility.Visible : Visibility.Collapsed;
        RunButton.IsEnabled = !anyRunning;
        StaleButton.IsEnabled = !anyRunning;
        CheckInline.IsEnabled = !anyRunning;
        FolderButton.Content = update ? "Open reports folder" : "Open folder";
        StripReports.Visibility = update ? Visibility.Collapsed : Visibility.Visible;   // one reports button per page
        Summarize();
    }

    private void Summarize()
    {
        switch (_section)
        {
            case "shader":
            {
                int parts = _shaderBoxes.Count(b => b.Value.IsChecked == true);
                int tick = parts + (NamesBox.IsChecked == true ? 1 : 0);
                int needed = _shaderBoxes.Keys.Count(b => b != ShaderAssets.Blocks.Optional && _states.TryGetValue(b, out var st) && st.Needed) + (_names?.Needed == true ? 1 : 0);
                ShaderSub.Text = _list == null ? "pick the add-on's list" : needed > 0 ? $"{needed} part{(needed == 1 ? "" : "s")} to export" : _states.Count > 0 ? "all parts are there" : $"{tick} of {_shaderBoxes.Count + 1} ticked";
                SummaryText.Text = _list == null ? "Pick the add-on's list first" : parts == 0 && NamesBox.IsChecked != true ? "Nothing ticked" : $"{parts} part{(parts == 1 ? "" : "s")} ticked" + (NamesBox.IsChecked == true ? ", with the model names" : "");
                int pk = _shaderBoxes.Where(b => b.Value.IsChecked == true).Sum(b => _shaderCounts.GetValueOrDefault(b.Key));
                SummaryNote.Text = pk > 0 ? $"{pk:N0} packages; unchanged files are written again" : NamesBox.IsChecked == true ? "Only the name lists, from the game's tables" : "";
                break;
            }
            case "thumbs":
            {
                bool icons = IconsBox.IsChecked == true;
                double s = 0, kb = 0; int n = 0;
                foreach (var (key, _) in Thumbnails.Groups)
                {
                    if (_thumbBoxes[key].IsChecked != true) continue;
                    int c = ShownCounts?.GetValueOrDefault(key).ToDraw(icons, ChangedBox.IsChecked == true) ?? 0;
                    n += c; s += c * ThumbCost[key].s; kb += c * ThumbCost[key].kb;
                }
                if (!_thumbsCounted) { SummaryText.Text = "Counting…"; SummaryNote.Text = ""; break; }
                if (_thumbCounts == null) { SummaryText.Text = "Not counted yet"; SummaryNote.Text = "The list of the game's models is written first. That takes a few minutes, once."; break; }
                SummaryText.Text = n == 0 ? "Nothing to draw" : $"{n:N0} pictures";
                SummaryNote.Text = n == 0 ? !_thumbBoxes.Values.Any(b => b.IsChecked == true) ? "Tick a group."
                    : NoneExported ? "You have not exported a model of the ticked groups yet." : "The ticked groups have all their pictures. A run draws only what changed." : $"Up to about {Duration(s)} and {Size(kb)}" + (ChangedBox.IsChecked == true ? "; unchanged ones are skipped quickly." : ".");
                break;
            }
            default:
                if (_state["update"].Log.Length > 0) { SummaryText.Text = "This check"; SummaryNote.Text = _state["update"].Status; break; }
                var last = Directory.Exists(ReportsDir) ? Directory.EnumerateFiles(ReportsDir, "selftest_*.json").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
                if (last == null) { SummaryText.Text = "No check run yet"; SummaryNote.Text = "Each check is saved as a report on this PC, so the next one can say what changed."; break; }
                var r = ReadJson(last);
                int e = (r?["errors"] as JArray)?.Count ?? 0, w = (r?["warnings"] as JArray)?.Count ?? 0;
                SummaryText.Text = "Last check " + File.GetLastWriteTime(last).ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                SummaryNote.Text = $"{(string)r?["game_version"] ?? "unknown version"}: {e} problem{(e == 1 ? "" : "s")}, {w} warning{(w == 1 ? "" : "s")}. Run a new check after an update.";
                break;
        }
    }

    private void Append(string section, string line) => Dispatcher.BeginInvoke(() =>
    {
        _state[section].Log.AppendLine(line);
        if (_section == section) { LogBox.Text = _state[section].Log.ToString(); LogBox.Opacity = 1; LogEmpty.Visibility = Visibility.Collapsed; LogBox.ScrollToEnd(); }
    });

    private void SetStatus(string section, string text, double? progress = null) => Dispatcher.BeginInvoke(() =>
    {
        var s = _state[section];
        s.Status = text;
        if (progress is { } p) s.Progress = p;
        if (_section == section) { StatusText.Text = text; Bar.Value = s.Progress; }
        _job?.Report(s.Progress);
    });

    // ---------------------------------------------------------------- shader assets and tables

    private async Task LoadShaderAsync(string list)
    {
        ShaderChoices.Children.Clear(); _shaderBoxes.Clear();
        if (list == null || !File.Exists(list))
        {
            _list = null;
            ListText.Text = "The add-on was not found in Blender's folders. Install it in Blender, or press Change and pick its data/shader_assets.json.";
            ShaderSub.Text = "pick the add-on's list";
            Summarize();
            return;
        }
        _list = list;
        ListText.Text = WuwaEssentialsState.IsOwn(list) ? "The Studio's own copy. Once the add-on is installed in Blender, its list is used." : list;
        ListText.ToolTip = list;
        ShaderChoices.Children.Add(new TextBlock { Text = "Counting the packages ...", Style = (Style)FindResource("PickerSecondary"), Margin = new Thickness(0, 6, 0, 0) });
        Dictionary<string, int> counts; List<(string folder, string note)> optional;
        string root = ExportRoot, version = WuwaChainExport.GameVersionOfInstall();
        try
        {
            var provider = Game.Provider;
            (counts, optional, _states, _names) = await Task.Run(() => (ShaderAssets.BlockCounts(provider, list), ShaderAssets.OptionalFoldersOf(list),
                                                                          WuwaEssentialsState.Read(provider, list, root, version), WuwaEssentialsState.Names(root, version)));
            _stateRoot = root;
        }
        catch (Exception x)
        {
            ShaderChoices.Children.Clear();
            ShaderChoices.Children.Add(new TextBlock { Text = $"The list could not be read: {x.Message}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
            return;
        }
        ShaderChoices.Children.Clear();
        foreach (var b in ShaderAssets.Blocks.All)
        {
            if (b == ShaderAssets.Blocks.Optional && optional.Count == 0) continue;
            string help = b == ShaderAssets.Blocks.Optional
                ? string.Join("; ", optional.Select(o => o.folder.Substring(o.folder.LastIndexOf('/') + 1) + (string.IsNullOrEmpty(o.note) ? "" : ": " + o.note)))
                : ShaderHelp[b];
            var box = new CheckBox
            {
                Style = (Style)FindResource("EssCheck"), Margin = new Thickness(0, 10, 0, 0), Tag = b,
                IsChecked = b != ShaderAssets.Blocks.Optional && (_savedBlocks.Contains(b) || _states[b].Needed),   // what is not there is always proposed
            };
            _shaderLabels[b] = $"{ShaderAssets.Blocks.Labels[b]} · {counts.GetValueOrDefault(b):N0} {(b == ShaderAssets.Blocks.Icons ? "pictures" : "packages")}" + (b == ShaderAssets.Blocks.Lighting ? " plus the weathers" : "");
            box.Checked += (_, _) => Summarize(); box.Unchecked += (_, _) => Summarize();
            _shaderBoxes[b] = box;
            ShaderChoices.Children.Add(box);
            ShaderChoices.Children.Add(new TextBlock { Text = help, Style = (Style)FindResource("PickerSecondary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(22, 0, 0, 0) });
        }
        _shaderTotal = counts.Values.Sum();
        _shaderCounts = counts;
        if (!_namesHooked) { _namesHooked = true; NamesBox.Checked += (_, _) => Summarize(); NamesBox.Unchecked += (_, _) => Summarize(); }
        if (_names.Needed) NamesBox.IsChecked = true;
        ShowStates();
        Summarize();
    }

    private bool _namesHooked;

    /// <summary>Each part's label with what the export folder holds of it.</summary>
    private void ShowStates()
    {
        foreach (var (b, box) in _shaderBoxes) box.Content = _shaderLabels[b] + (_states.TryGetValue(b, out var s) ? " · " + s.Text : "");
        NamesBox.Content = "Model names · model, monster and weapon lists" + (_names != null ? " · " + _names.Text : "");
    }

    /// <summary>Looks into the export folder again: after a run, and when another folder was picked (then what is not there is ticked).</summary>
    private async Task RefreshStatesAsync(bool tick)
    {
        string list = _list, root = ExportRoot, version = WuwaChainExport.GameVersionOfInstall();
        if (list == null) return;
        try
        {
            var provider = Game.Provider;
            (_states, _names) = await Task.Run(() => (WuwaEssentialsState.Read(provider, list, root, version), WuwaEssentialsState.Names(root, version)));
            _stateRoot = root;
        }
        catch (Exception x) { StudioLog.Line("essentials: the export folder could not be read: " + x.Message); return; }
        if (tick)
        {
            foreach (var (b, box) in _shaderBoxes) if (b != ShaderAssets.Blocks.Optional && _states[b].Needed) box.IsChecked = true;
            if (_names.Needed) NamesBox.IsChecked = true;
        }
        ShowStates();
        Summarize();
    }

    private async void OnPickList(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "The add-on's shader asset list (ww_setup/data/shader_assets.json)",
            Filter = "shader_assets.json|shader_assets.json|JSON files (*.json)|*.json",
        };
        if (_list != null && Directory.Exists(Path.GetDirectoryName(_list))) dlg.InitialDirectory = Path.GetDirectoryName(_list);
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        await LoadShaderAsync(dlg.FileName);
    }

    private Task _loading = Task.CompletedTask;

    /// <summary>What the export folder holds changed: a run ended.</summary>
    public static event Action StateChanged;

    /// <summary>Exports what the add-on needs and the export folder does not hold yet (the start page's button and the reminder bar).</summary>
    public async Task ExportNeededAsync()
    {
        if (_state["shader"].Running) return;
        if (_list == null) { _shaderLoaded = true; _loading = LoadShaderAsync(WuwaEssentialsState.ListFor(ExportRoot)); }
        await _loading;
        if (_stateRoot != ExportRoot) await RefreshStatesAsync(true);
        if (_list == null || _states.Count == 0) return;
        await RunShaderAsync(_states.Where(s => s.Key != ShaderAssets.Blocks.Optional && s.Value.Needed).Select(s => s.Key).ToList(), _names?.Needed != false);
    }

    private async Task RunTickedAsync()
    {
        var blocks = _shaderBoxes.Where(x => x.Value.IsChecked == true).Select(x => x.Key).ToList();
        bool names = NamesBox.IsChecked == true;
        if (_list == null && blocks.Count == 0 && !names) { SetStatus("shader", "Pick the add-on's list first."); return; }
        if (blocks.Count == 0 && !names) { SetStatus("shader", "Tick at least one part."); return; }
        WriteShaderSettings(blocks.Where(b => b != ShaderAssets.Blocks.Optional).ToList(), names);
        await RunShaderAsync(blocks, names);
    }

    /// <summary>The names' run says what it is at with these words, in this order.</summary>
    private static readonly string[] NameSteps = { "model names: reading", "model names: ", "weapons: ", "catalog: ", "vehicle DIY: ", "mech: ", "character accessories: " };

    /// <summary>The mode name of the shared files' run in the export queue.</summary>
    public const string SharedJob = "Essentials";

    private async Task RunShaderAsync(List<string> blocks, bool names)
    {
        if (blocks.Count == 0 && !names) return;
        string list = _list, root = ExportRoot;
        double share = names && blocks.Count > 0 ? 0.35 : 1;   // of the whole run; the names take about twice as long
        await RunQueuedAsync("shader", SharedJob, blocks.Count > 0 ? "the shared files" : "the model names", async ct =>
        {
            long last = 0;
            void Overall(int done, int total, string what)
            {
                long now = Environment.TickCount64;
                if (now - last < 100 && done < total) return;
                last = now;
                SetStatus("shader", $"{done:N0} / {total:N0}  {what}", total > 0 ? share * done / total : 0);
            }
            void Log(string msg)
            {
                StudioLog.Line(msg);
                if (msg.StartsWith("shader assets: ") || msg.StartsWith("weathers: ") || msg.StartsWith("atlas: ") || msg.StartsWith("error") || msg.StartsWith("missing: ") || msg.StartsWith("model names") || msg.StartsWith("weapons"))
                    Append("shader", msg);
            }
            string gameVersion = WuwaChainExport.GameVersionOfInstall();
            var provider = Game.Provider;
            var parts = new List<string>();
            if (blocks.Count > 0)
            {
                Append("shader", $"Export shader assets: {string.Join(", ", blocks.Select(b => ShaderAssets.Blocks.Labels[b]))}");
                var result = await Task.Run(() => ShaderAssets.Run(provider, root, list, Log, ct, null, gameVersion, false, blocks, Overall), ct);
                WuwaChainExport.LogShaderAssets(result);
                string line = $"{result.Exported:N0} exported, {result.Missing.Count} missing, {result.Atlases.Count} atlases, {result.AtlasProblems.Count} atlas problems, {result.Errors} errors";
                Append("shader", "Done: " + line + ".");
                parts.Add(line);
            }
            if (names && !ct.IsCancellationRequested)
            {
                SetStatus("shader", "Model names: reading the game's tables (a few minutes)…", blocks.Count > 0 ? share : 0);
                Append("shader", "Export model names…");
                var nr = await Task.Run(() => ModelNames.Run(provider, root, m =>
                {
                    StudioLog.Line(m);
                    // the run ends each of its lists with a line of its own
                    int done = Array.FindIndex(NameSteps, m.StartsWith);
                    SetStatus("shader", "Model names: " + m, done < 0 ? null : (blocks.Count > 0 ? share : 0) + (blocks.Count > 0 ? 1 - share : 1) * done / NameSteps.Length);
                }, gameVersion, "en", ct), ct);
                WuwaChainExport.LogModelNamesResult(nr);
                Append("shader", $"Done: {nr.Models:N0} model keys, {nr.Monsters:N0} monster folders.");
                parts.Add($"{nr.Models:N0} model names");
            }
            return (string.Join("; ", parts), root, (string)null);
        });
        await RefreshStatesAsync(false);
        if (_thumbsLoaded) LoadThumbCounts();   // the model names bring the catalog along
        StateChanged?.Invoke();
    }

    // ---------------------------------------------------------------- thumbnails

    private async void LoadThumbCounts()
    {
        // the catalog is a large file, and the exported models are looked up on disk
        string root = ExportRoot;
        var source = _thumbSource = ThumbSource();
        (Dictionary<string, ThumbCount>, Dictionary<string, ThumbCount>)? counts;
        try { counts = await Task.Run(() => CountThumbs(root)); }
        catch (Exception e) { StudioLog.Line("thumbnails: the catalog could not be read: " + e.Message); counts = null; }
        if (source != _thumbSource) return;   // a later count is on its way
        _thumbCounts = counts;
        _thumbsCounted = true;
        if (counts == null) SetStatus("thumbs", NotCounted);
        else if (_state["thumbs"].Status == NotCounted) SetStatus("thumbs", "");
        RefreshThumbs();
    }

    private const string NotCounted = "No WW_Catalog.json in the Exports folder yet: the run writes it first (a few minutes).";

    /// <summary>The ticked groups have no exported model at all, so there is nothing to draw with "Only models you have exported".</summary>
    private bool NoneExported => ExportedBox.IsChecked == true && ShownCounts is { } c && _thumbBoxes.Where(b => b.Value.IsChecked == true).All(b => c.GetValueOrDefault(b.Key).All == 0);

    private static (string, DateTime, DateTime) ThumbSource()
    {
        DateTime Written(string file) => File.GetLastWriteTimeUtc(Path.Combine(ExportRoot, file.Replace('/', Path.DirectorySeparatorChar)));
        return (ExportRoot, Written(Catalog.CatalogFile), Written(Catalog.ExportsFile));
    }

    private void OnQueueChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (IsVisible && _thumbsLoaded && !WuwaExportQueue.Busy && _thumbSource != ThumbSource()) LoadThumbCounts();
    });

    private static (Dictionary<string, ThumbCount>, Dictionary<string, ThumbCount>)? CountThumbs(string root)
    {
        if (Thumbnails.ReadCatalog(root) is not { } catalog) return null;
        var drawn = Thumbnails.ReadIndex(root)["entries"] as Newtonsoft.Json.Linq.JObject;
        bool There(Thumbnails.Job j) => (string)drawn?[j.Key]?["file"] is { } f && File.Exists(Path.Combine(root, f.Replace('/', Path.DirectorySeparatorChar)));
        Dictionary<string, ThumbCount> Count(bool onlyExported)
        {
            var jobs = Thumbnails.Plan(catalog, root, onlyExported).Select(j => (j.Group, j.HasIcon, There: There(j))).ToLookup(j => j.Group);
            return Thumbnails.Groups.ToDictionary(g => g.Key, g => new ThumbCount(jobs[g.Key].Count(), jobs[g.Key].Count(j => j.HasIcon),
                                                                                 jobs[g.Key].Count(j => j.There), jobs[g.Key].Count(j => j.There && j.HasIcon)));
        }
        return (Count(false), Count(true));
    }

    private void OnThumbOption(object sender, RoutedEventArgs e) => RefreshThumbs();

    private void OnThumbAll(object sender, RoutedEventArgs e) { foreach (var b in _thumbBoxes.Values) b.IsChecked = true; }
    private void OnThumbNone(object sender, RoutedEventArgs e) { foreach (var b in _thumbBoxes.Values) b.IsChecked = false; }

    private void RefreshThumbs()
    {
        if (_thumbBoxes.Count == 0 || IconsBox == null || ExportedBox == null) return;
        bool icons = IconsBox.IsChecked == true, changed = ChangedBox.IsChecked == true;
        if (ShownCounts is not { } counts)
        {
            foreach (var (key, label) in Thumbnails.Groups) { _thumbBoxes[key].Content = label; _thumbBoxes[key].ToolTip = null; }
            ThumbSub.Text = _thumbsCounted ? "not counted yet" : "counting…";
            Summarize();
            return;
        }
        foreach (var (key, label) in Thumbnails.Groups)
        {
            var count = counts.GetValueOrDefault(key);
            int n = count.ToDraw(icons, changed), withIcon = count.Icons(changed);
            _thumbBoxes[key].Content = $"{label} · {n:N0} to draw" + (withIcon > 0 && !icons ? $" · {withIcon:N0} use their game icon" : "");
            _thumbBoxes[key].ToolTip = withIcon > 0 && !icons
                ? $"{withIcon:N0} of these have an icon in the game, which the asset library uses instead; tick \"Also entries that have a game icon\" to draw them too"
                : null;
        }
        int ticked = 0;
        foreach (var (key, _) in Thumbnails.Groups)
            if (_thumbBoxes[key].IsChecked == true) ticked += counts.GetValueOrDefault(key).ToDraw(icons, changed);
        ThumbSub.Text = ticked > 0 ? $"{ticked:N0} pictures to draw" : !_thumbBoxes.Values.Any(b => b.IsChecked == true) ? "nothing ticked" : NoneExported ? "no exported models" : "all pictures are there";
        Summarize();
    }

    private async Task RunThumbsAsync()
    {
        var groups = _thumbBoxes.Where(b => b.Value.IsChecked == true).Select(b => b.Key).ToHashSet();
        if (groups.Count == 0) { SetStatus("thumbs", "Tick at least one group."); return; }
        bool exported = ExportedBox.IsChecked == true;
        WriteThumbSettings(groups, ChangedBox.IsChecked == true, IconsBox.IsChecked == true, exported);
        var opt = new Thumbnails.Options(groups, ChangedBox.IsChecked == true, IconsBox.IsChecked == true, OnlyExported: exported);
        string root = ExportRoot;
        await RunQueuedAsync("thumbs", "Thumbnails", $"{groups.Count} group(s)", async ct =>
        {
            void Log(string msg) { Serilog.Log.Information(msg); if (msg.StartsWith("thumbnails: ")) Append("thumbs", msg.Substring(12)); }
            long last = 0;
            void Progress(int done, int total, string label)
            {
                long now = Environment.TickCount64;
                if (now - last < 100 && done < total) return;
                last = now;
                SetStatus("thumbs", $"{done:N0} / {total:N0}  {label}", total > 0 ? (double)done / total : 0);
            }
            var provider = Game.Provider;
            var result = await Task.Run(() => Thumbnails.Run(provider, root, opt, Log, Progress, ct));
            int r = result.Groups.Sum(g => g.Rendered), u = result.Groups.Sum(g => g.Unchanged), f = result.Groups.Sum(g => g.Failed);
            string summary = $"{r:N0} drawn, {u:N0} unchanged, {f:N0} failed, {Size(result.Groups.Sum(g => g.Bytes) / 1024.0)} in {Duration(result.Seconds)}";
            await Dispatcher.InvokeAsync(LoadThumbCounts);
            if (result.Cancelled) throw new OperationCanceledException(summary);
            return (summary, Path.Combine(root, Thumbnails.Folder.Replace('/', Path.DirectorySeparatorChar)), (string)null);
        });
    }

    // ---------------------------------------------------------------- the run (both exports)

    private async void OnRun(object sender, RoutedEventArgs e)
    {
        if (_section == "shader") await RunTickedAsync();
        else if (_section == "thumbs") await RunThumbsAsync();
        else OnCheck(sender, e);
    }

    /// <summary>Waits in the Studio's export queue, then runs: progress, cancel and the result in this section and in the queue.</summary>
    private async Task RunQueuedAsync(string section, string mode, string name, Func<CancellationToken, Task<(string summary, string folder, string file)>> body)
    {
        var s = _state[section];
        s.Log.Clear(); s.Progress = 0; s.Running = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        ShowState();
        SetStatus(section, WuwaExportQueue.Busy ? "Waiting in the export queue…" : "Starting ...", 0);
        _job = WuwaExportQueue.Add(mode, name, () => _cts?.Cancel());
        var state = WuwaJobState.Failed; string result = null, folder = null, file = null;
        try
        {
            await _job.WaitTurnAsync();
            if (_job.State == WuwaJobState.Cancelled) { SetStatus(section, "Taken out of the export queue."); return; }
            await Game.LoadVirtualPaths();
            using var pause = await MeshThumbnail.PauseForExportAsync();   // no browsing previews in between (same packages and decoders)
            (result, folder, file) = await body(ct);
            state = WuwaJobState.Done;
            SetStatus(section, "Done: " + result, 1);
        }
        catch (OperationCanceledException x)
        {
            state = WuwaJobState.Cancelled;
            result = "Cancelled: what was written stays written." + (x.Message.Contains(',') ? " " + x.Message : "");
            SetStatus(section, result);
            Append(section, "Cancelled.");
        }
        catch (Exception x)
        {
            result = "The export stopped. " + Trouble.WordsOrLog(x);
            SetStatus(section, result);
            Append(section, result);
            StudioLog.Line($"error: {mode} failed: {x.GetType().Name}: {x.Message}");
        }
        finally
        {
            if (_job?.Active == true) WuwaExportQueue.Finish(_job, state, result, folder, file);
            _job = null;
            _cts?.Dispose(); _cts = null;
            s.Running = false;
            await Dispatcher.InvokeAsync(ShowState);
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_job?.State == WuwaJobState.Waiting) { WuwaExportQueue.Cancel(_job); return; }
        _cts?.Cancel();
        CancelButton.IsEnabled = false;
        SetStatus(_section, "Cancelling after the item being written…");
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        string dir = _section switch
        {
            "thumbs" => Path.Combine(ExportRoot, Thumbnails.Folder.Replace('/', Path.DirectorySeparatorChar)),
            "update" => ReportsDir,
            _ => ExportRoot,
        };
        if (_section == "update") Directory.CreateDirectory(dir);
        while (!Directory.Exists(dir) && Path.GetDirectoryName(dir) is { } up) dir = up;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); } catch { }
    }

    /// <summary>The Studio closes: stop a run of this mode.</summary>
    public void Shutdown() => _cts?.Cancel();

    // ---------------------------------------------------------------- after a game update

    private static JObject ReadJson(string path)
    {
        try { return JObject.Parse(File.ReadAllText(path)); } catch (Exception) { return null; }
    }

    /// <summary>The report to compare with: the hand-picked one, else the newest from another game version, else the newest.</summary>
    private (string path, JObject report) Previous(string gameVersion)
    {
        if (_compareWith != null) return (_compareWith, ReadJson(_compareWith));
        if (!Directory.Exists(ReportsDir)) return (null, null);
        var all = Directory.EnumerateFiles(ReportsDir, "selftest_*.json").OrderByDescending(File.GetLastWriteTimeUtc)
                           .Select(p => (p, r: ReadJson(p))).Where(x => x.r != null).ToList();
        var other = all.FirstOrDefault(x => gameVersion == null || (string)x.r["game_version"] != gameVersion);
        return other.p != null ? other : all.FirstOrDefault();
    }

    private void ShowCompareTarget()
    {
        var (p, r) = Previous(WuwaChainExport.GameVersionOfInstall());
        CompareText.Text = p == null
            ? "No earlier check on this computer: the first check becomes the one later checks compare with."
            : $"Compares with {Path.GetFileName(p)} ({(string)r?["game_version"] ?? "unknown version"}){(_compareWith != null ? ", chosen by hand" : "")}.";
        int reports = Directory.Exists(ReportsDir) ? Directory.EnumerateFiles(ReportsDir, "selftest_*.json").Count() : 0;
        StripText.Text = $"Game files: {WuwaChainExport.GameVersionOfInstall() ?? "unknown version"} · {reports} check report{(reports == 1 ? "" : "s")} on this PC";
        UpdateSub.Text = p == null ? "no check yet" : "last check " + File.GetLastWriteTime(p).ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        if (_section == "update") Summarize();
    }

    private async void OnCheck(object sender, RoutedEventArgs e)
    {
        if (!Work.Idle) { SetStatus("update", "Another job is still running; try again when it is done."); return; }
        string version = WuwaChainExport.GameVersionOfInstall();
        var (prevPath, prev) = Previous(version);
        var sw = Stopwatch.StartNew();
        SelfTest.Result result = null;
        await RunQueuedAsync("update", "Update check", "game files", async ct =>
        {
            Append("update", "Checking the game files…");
            var provider = Game.Provider;
            result = await Task.Run(() => SelfTest.Run(provider, prev, m => { if (!m.StartsWith("  ", StringComparison.Ordinal)) { Append("update", "  " + m); SetStatus("update", m.Trim()); } }), ct);
            return ($"{result.Errors.Count} problem(s), {result.Warnings.Count} warning(s)", ReportsDir, (string)null);
        });
        if (result == null) return;

        string saved = null;
        try
        {
            Directory.CreateDirectory(ReportsDir);
            string safeVersion = string.Concat(((string)result.Report["game_version"] ?? "unknown").Select(c => char.IsLetterOrDigit(c) ? c : '_'));
            saved = Path.Combine(ReportsDir, $"selftest_{safeVersion}_{DateTime.Now:yyyy-MM-dd_HHmm}.json");
            File.WriteAllText(saved, result.Report.ToString(Formatting.Indented));
        }
        catch (Exception ex) { Append("update", "Could not save the report: " + ex.Message); }

        var sb = new StringBuilder();
        sb.AppendLine(result.Errors.Count > 0 ? "Something this tool needs has changed. Exports may fail until the fork is updated."
                    : result.Warnings.Count > 0 ? "Mostly fine, with things worth a look before exporting."
                    : "Nothing this tool relies on has changed.");
        sb.AppendLine($"{result.Errors.Count} problem(s), {result.Warnings.Count} warning(s), {result.Notes.Count} note(s), {sw.Elapsed.TotalSeconds:F0} s.");
        if (prevPath != null) sb.AppendLine("Compared with " + Path.GetFileName(prevPath));
        sb.AppendLine();
        foreach (var x in result.Errors) sb.AppendLine("PROBLEM  " + x);
        foreach (var x in result.Warnings) sb.AppendLine("warning  " + x);
        foreach (var x in result.Notes) sb.AppendLine("note     " + x);
        if (saved != null) sb.AppendLine().AppendLine("Report: " + saved);
        var st = _state["update"];
        st.Log.Clear(); st.Log.Append(sb);
        st.Status = result.Errors.Count > 0 ? "Problems found: see the report." : result.Warnings.Count > 0 ? "Done, with warnings." : "Done: nothing changed that matters.";
        _compareWith = null;
        ShowCompareTarget();
        ShowState();
    }

    private void OnCompareWith(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "An earlier check report", Filter = "Check reports (*.json)|*.json",
            InitialDirectory = Directory.Exists(ReportsDir) ? ReportsDir : null,
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        var r = ReadJson(dlg.FileName);
        if (r == null || (string)r["format"] != SelfTest.Format) { CompareText.Text = "That file is not a check report."; return; }
        _compareWith = dlg.FileName;
        ShowCompareTarget();
    }

    private void OnOpenReports(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(ReportsDir);
        Process.Start(new ProcessStartInfo { FileName = ReportsDir, UseShellExecute = true });
    }

    private void OnNotifies(object sender, RoutedEventArgs e) => new WuwaNotifies { Owner = Window.GetWindow(this) }.Show();

    private async void OnStale(object sender, RoutedEventArgs e)
    {
        StaleButton.IsEnabled = false;
        try { await WuwaChainExport.RunStaleExportsAsync(); }
        finally { StaleButton.IsEnabled = true; }
    }

    // ---------------------------------------------------------------- settings and formatting

    private static string Duration(double s) => s < 90 ? $"{s:F0} s" : s < 5400 ? $"{s / 60:F0} min" : $"{s / 3600:F1} h";
    private static string Size(double kb) => kb < 1024 ? $"{kb:F0} KB" : $"{kb / 1024:F0} MB";

    private static string OldShaderFile => Path.Combine(StudioData.Local, "WuwaShaderAssets.json");
    private static string OldThumbFile => Path.Combine(StudioData.Local, "WuwaThumbnails.json");

    private static (HashSet<string> blocks, bool names) ReadShaderSettings()
    {
        try
        {
            if (WuwaSettings.Get("shader_assets", OldShaderFile) is { } o)
            {
                var saved = (o["blocks"] as JArray)?.Select(t => (string)t).ToHashSet() ?? new HashSet<string>(ShaderAssets.Blocks.Default);
                if (((int?)o["version"] ?? 1) < 2) saved.Add(ShaderAssets.Blocks.Icons);   // saved before the icons were a part of their own
                return (saved, (bool?)o["model_names"] ?? true);
            }
        }
        catch (Exception) { }
        return (new HashSet<string>(ShaderAssets.Blocks.Default), true);
    }

    private static void WriteShaderSettings(List<string> blocks, bool names)
    {
        try { WuwaSettings.Set("shader_assets", new JObject { ["version"] = 2, ["blocks"] = new JArray(blocks), ["model_names"] = names }); } catch (Exception) { }
    }

    private static (HashSet<string> groups, bool changed, bool icons, bool exported) ReadThumbSettings()
    {
        try
        {
            if (WuwaSettings.Get("thumbnails", OldThumbFile) is { } o)
                return ((o["groups"] as JArray)?.Select(t => (string)t).ToHashSet() ?? new HashSet<string>(), (bool?)o["only_changed"] ?? true, (bool?)o["with_icons"] ?? false, (bool?)o["only_exported"] ?? true);
        }
        catch (Exception) { }
        return (new HashSet<string> { "characters", "monsters", "npcs" }, true, false, true);
    }

    private static void WriteThumbSettings(HashSet<string> groups, bool changed, bool icons, bool exported)
    {
        try { WuwaSettings.Set("thumbnails", new JObject { ["groups"] = new JArray(groups), ["only_changed"] = changed, ["with_icons"] = icons, ["only_exported"] = exported }); } catch (Exception) { }
    }
}
