// Resonance Toolkit: Studio - the main window.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ResonanceStudio.Base;
using ResonanceStudio.ViewModels;

namespace ResonanceStudio.Views;

/// <summary>One window for everything WuWa: a start page, four modes (the three exporters and essentials), the settings and the log. This window owns
/// the header, the backdrop, the keys and the shared export queue.</summary>
public partial class WuwaStudio
{
    public enum Mode { Home = -1, Characters = 0, WorldAssets = 1, MapExport = 2, Essentials = 3, Settings = 4, Log = 5 }

    private const int Home = -1, Count = 6;
    private static readonly string[] Names = { "Characters", "World assets", "Map export", "Essentials", "Settings", "Log" };
    private static readonly bool Smooth = (RenderCapability.Tier >> 16) >= 2;   // no cross-fade under software rendering

    private readonly UserControl[] _views = new UserControl[Count];
    private readonly IInputElement[] _focus = new IInputElement[Count];
    private readonly ImageSource[] _backdrop = new ImageSource[Count];
    private readonly ImageSource[] _pending = new ImageSource[Count];
    private readonly DispatcherTimer[] _backTimers = new DispatcherTimer[Count];
    private int _mode = int.MinValue;
    private bool _backAOn, _settingMode;

    /// <summary>Whether the game files are open; the modes that read them wait for it.</summary>
    public static bool GameReady { get; private set; }

    private static (string Title, string Text)? _problem;

    /// <summary>Opening the game ended: the modes open and the start page shows its scenery, or it says why the game cannot be read.</summary>
    public static void OnGameLoaded()
    {
        _problem = Game.Problem();
        var w = Application.Current.Windows.OfType<WuwaStudio>().FirstOrDefault();
        if (_problem is { } p)
        {
            Serilog.Log.Warning("{Title}", p.Title);
            w?.UpdateLoading();
            return;
        }
        GameReady = true;
        StudioIcons.OnGameLoaded();
        w?.UpdateLoading();
        w?.ShowHomeArt();
        _ = w?.LookAtShared();
        _ = Task.Run(() => GlMeshRenderer.Shared);   // started now, or the first chosen model would hold the window until it is up
        (w?._views[4] as WuwaSettingsPage)?.Refresh();
    }

    private const string LeadText = "Export characters, scene meshes and parts of the map from the game files, with what the add-on needs to set them up.";

    private void UpdateLoading()
    {
        HomeLead.Text = LeadText;
        LoadingPanel.Visibility = GameReady || _problem != null ? Visibility.Collapsed : Visibility.Visible;
        ProblemPanel.Visibility = !GameReady && _problem != null ? Visibility.Visible : Visibility.Collapsed;
        ProblemTitle.Text = _problem?.Title ?? "";
        ProblemText.Text = _problem?.Text ?? "";
        ProblemRetry.Visibility = Game.Found ? Visibility.Visible : Visibility.Collapsed;
        ShowShared();
        HomeEntries.IsEnabled = GameReady;
        HomeEntries.Opacity = 1;   // the cards stay readable while they wait; the ring and the bar say why
        LoadBar.Visibility = LoadingPanel.Visibility;
        foreach (var r in new[] { ModeCharacters, ModeWorld, ModeMap, ModeEssentials })
        {
            r.IsEnabled = GameReady;
            r.ToolTip = GameReady ? null : "Opens once the game files are loaded";
        }
        if (!GameReady) LoadingStep.Text = StepText(Game.Step);
    }

    /// <summary>Opens the game files, or tries again what failed before, without a restart.</summary>
    public async Task OpenGame()
    {
        if (_opening || GameReady) return;
        _opening = true;
        _problem = null;
        UpdateLoading();
        try { await Game.Open(); }
        finally { _opening = false; }
        OnGameLoaded();
    }

    private bool _opening;

    private void OnRetryKeys(object sender, RoutedEventArgs e) => _ = OpenGame();

    private void OnChooseGameFolder(object sender, RoutedEventArgs e) => WuwaSettingsPage.PickGameFolder(this);

    private void OnStep() => Dispatcher.InvokeAsync(() => { if (!GameReady) LoadingStep.Text = StepText(Game.Step); });

    private static string StepText(string step) => string.IsNullOrEmpty(step) ? "Starting ..." : step + " ...";

    /// <summary>The start page's scenery, read from the game; the compass mark stands in while it loads or if the game has no such picture.</summary>
    private void ShowHomeArt()
    {
        void Set(ImageSource img)
        {
            HomeArtImage.Source = img;
            HomeArtImage.Opacity = img == null ? 0 : 1;
            HomeMark.Visibility = img == null && HomePage.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        }
        Set(StudioIcons.Get("backdrop.start", 1600, Set));
    }

    private void OnShowLog(object sender, RoutedEventArgs e) => SetMode((int)Mode.Log);

    private UserControl AddView(UserControl v, int m)
    {
        v.Visibility = Visibility.Collapsed;
        Host.Children.Add(v);
        _views[m] = v;   // no window-wide backdrop: the grids keep the plain base (the selected picture blurred read as a stain)
        return v;
    }

    // a tooltip open over a tile stays on screen when another window comes to the front; close it
    private static void CloseOpenToolTips()
    {
        foreach (var src in System.Windows.PresentationSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>().ToList())
        {
            var v = src.RootVisual as DependencyObject;
            for (var depth = 0; v != null && depth < 4; depth++)
            {
                if (v is System.Windows.Controls.ToolTip tip) { tip.IsOpen = false; break; }
                v = System.Windows.Media.VisualTreeHelper.GetChildrenCount(v) > 0 ? System.Windows.Media.VisualTreeHelper.GetChild(v, 0) : null;
            }
        }
    }

    public WuwaStudio()
    {
        InitializeComponent();
        QueueList.ItemsSource = WuwaExportQueue.Jobs;
        _firstSteps = FirstSteps.Wanted(StudioSettings.Now.ExportFolder);
        WuwaExportQueue.Changed += UpdateQueue;
        WuwaEssentials.StateChanged += OnSharedChanged;
        UpdateQueue();
        Updates.Changed += ShowUpdate;
        UpdatePanel.Done += () => UpdateButton.IsChecked = false;
        TellLastUpdate();
        ShowUpdate();
        OnExportFolderChanged(null, StudioSettings.Now.ExportFolder);
        StudioSettings.ExportFolderChanged += OnExportFolderChanged;
        Game.StepChanged += OnStep;
        PreviewKeyDown += OnKey;
        Deactivated += (_, _) => { CloseOpenToolTips(); ToolTipService.SetIsEnabled(this, false); };
        Activated += (_, _) => ToolTipService.SetIsEnabled(this, true);
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            WuwaExportQueue.Changed -= UpdateQueue;
            Updates.Changed -= ShowUpdate;
            UpdatePanel.Shutdown();
            WuwaEssentials.StateChanged -= OnSharedChanged;
            foreach (var t in _backTimers) t?.Stop();
            (_views[0] as WuwaCharacterPicker)?.Shutdown();
            (_views[1] as WuwaWorldAssetPicker)?.Shutdown();
            (_views[2] as WuwaMapExport)?.Shutdown();
            (_views[3] as WuwaEssentials)?.Shutdown();
            (_views[4] as WuwaSettingsPage)?.Shutdown();
            Game.StepChanged -= OnStep;
            StudioSettings.ExportFolderChanged -= OnExportFolderChanged;
        };
        SetMode(Home);
        UpdateLoading();
        HomePage.SizeChanged += (_, _) => PlaceHome();
        Header.SizeChanged += (_, _) => FitHeader();
    }

    private void OnExportFolderChanged(string old, string now)
    {
        ExportsButton.ToolTip = "Open the folder every mode exports into: " + now;
        HomeRoot.Text = now;
        _shared = null;
        ShowShared();
        _ = LookAtShared();
    }

    // ---------------------------------------------------------------- the first steps and the files every model needs

    private bool _firstSteps, _sharedLater;
    private WuwaEssentialsState.Summary _shared;   // what the export folder holds of them; null until it was looked at

    private void OnSharedChanged() => _ = LookAtShared();

    private async Task LookAtShared()
    {
        if (!GameReady) return;
        string root = StudioSettings.Now.ExportFolder;
        var provider = Game.Provider;
        WuwaEssentialsState.Summary found;
        try { found = await Task.Run(() => WuwaEssentialsState.Look(provider, root, WuwaChainExport.GameVersionOfInstall())); }
        catch (Exception e)
        {
            Serilog.Log.Warning(e, "The shared files in the export folder could not be checked");
            found = new WuwaEssentialsState.Summary(1, 1, false, null);
        }
        if (root != StudioSettings.Now.ExportFolder) return;
        _shared = found;
        ShowShared();
    }

    /// <summary>The first steps on the start page, and the line on the export pages while something is missing.</summary>
    private void ShowShared()
    {
        if (_mode == Home && _firstSteps) Setup.Refresh(_shared, GameReady ? null : _problem);
        var job = WuwaExportQueue.Jobs.FirstOrDefault(j => j.Mode == WuwaEssentials.SharedJob && j.Active);
        // a folder on a drive that is not connected comes first: no export can work
        _folderGone = StudioSettings.Now.ExportProblem();
        SharedNow.Content = _folderGone != null ? "Choose a folder" : "Export them now";
        if (_folderGone != null)
        {
            SharedLine.Visibility = SharedNow.Visibility = Visibility.Visible;
            SharedLater.Visibility = Visibility.Collapsed;
            SharedLineText.Text = _folderGone;
            return;
        }
        bool page = _mode is >= 0 and <= 2 && GameReady && _shared is { Needed: > 0 };
        SharedLine.Visibility = page && (job != null || !_sharedLater) ? Visibility.Visible : Visibility.Collapsed;
        if (!page) return;
        SharedNow.Visibility = SharedLater.Visibility = job == null ? Visibility.Visible : Visibility.Collapsed;
        SharedLineText.Text = job != null ? $"Exporting the files every model needs, {job.Progress * 100:0} %. You can keep browsing."
            : _shared.Old ? "The game was updated, and the files every model needs are still from the version before. Export them again; it takes about 5 minutes."
            : "Blender also needs the files every model shares: shader textures, lighting and names. They are not in your export folder yet. It takes about 5 minutes, once.";
    }

    /// <summary>Exports what is missing of the files every model needs, on whatever page the user is.</summary>
    public async Task ExportShared()
    {
        if (!GameReady) return;
        var page = (WuwaEssentials)(_views[3] ?? AddView(new WuwaEssentials(), 3));
        await page.ExportNeededAsync();
    }

    private string _folderGone;   // why the export folder cannot be used now, or null

    private void OnSharedNow(object sender, RoutedEventArgs e)
    {
        if (_folderGone != null) WuwaSettingsPage.PickExportFolder(this);
        else _ = ExportShared();
        ShowShared();
    }

    /// <summary>Back in front: the drive may be connected by now.</summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_folderGone != null && StudioSettings.Now.ExportProblem() == null) { ShowShared(); _ = LookAtShared(); }
    }

    private void OnSharedLater(object sender, RoutedEventArgs e) { _sharedLater = true; ShowShared(); }

    private void OnFirstSteps(object sender, RoutedEventArgs e) { _firstSteps = true; UpdateHome(); HomePage.ScrollToTop(); }

    public void CloseFirstSteps() { FirstSteps.Closed = true; _firstSteps = false; UpdateHome(); }

    public void Open(Mode m) => SetMode((int)m);

    /// <summary>The start page's title sits lower when only the four pages follow it.</summary>
    private void PlaceHome() => HomeTop.Margin = new Thickness(0, Math.Max(24, HomePage.ActualHeight * (_firstSteps ? 0.04 : 0.2)), 14, _firstSteps ? 18 : 30);

    /// <summary>In a narrow window the tools at the right keep their icons and lose their words, so the queue stays readable.</summary>
    private void FitHeader()
    {
        bool wide = Header.ActualWidth >= 1480, middle = Header.ActualWidth >= 1290;
        HintsWord.Visibility = ExportsWord.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        SettingsWord.Visibility = LogWord.Visibility = middle ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- the tour of a page

    private DispatcherTimer _tourWait;

    /// <summary>Shows a page around, once by itself, a moment after it opened.</summary>
    private void TourOnce(int m)
    {
        _tourWait?.Stop();
        if (!PageHints.Pages.ContainsKey((Mode)m) || FirstSteps.NoHints || FirstSteps.Seen(Names[m])) return;
        _tourWait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _tourWait.Tick += (_, _) => { _tourWait.Stop(); if (_mode == m) Tour(); };
        _tourWait.Start();
    }

    private void Tour()
    {
        if (_mode < 0 || !PageHints.Pages.TryGetValue((Mode)_mode, out var hints)) return;
        int m = _mode;
        Hints.Open(_views[m], this, hints, never =>
        {
            FirstSteps.SetSeen(Names[m]);
            if (never) FirstSteps.NoHints = true;
        });
    }

    private void OnShowAround(object sender, RoutedEventArgs e) => Tour();

    // ---------------------------------------------------------------- modes

    private void OnModeWord(object sender, RoutedEventArgs e)
    {
        if (_settingMode || sender is not RadioButton { Tag: string t }) return;
        SetMode(int.Parse(t));
    }

    private void SetMode(int m)
    {
        if (m == _mode) return;
        if (!GameReady && m != Home && m < (int)Mode.Settings)
        {   // the modes read the game files: they wait until those are open
            if (_mode == Home) { _settingMode = true; ModeHome.IsChecked = true; _settingMode = false; return; }
            m = Home;
        }
        if (_mode >= 0 && _views[_mode] != null)
        {
            if (Keyboard.FocusedElement is DependencyObject f && _views[_mode].IsAncestorOf(f)) _focus[_mode] = (IInputElement)f;
            _views[_mode].Visibility = Visibility.Collapsed;
            // what a hidden mode holds is let go: the map's read-ahead indexes, the pickers' off-screen tile pictures
            long before = Environment.WorkingSet;
            switch (_views[_mode]) { case WuwaMapExport x: x.LetGo(); break; case WuwaWorldAssetPicker x: x.LetGo(); break; case WuwaCharacterPicker x: x.LetGo(); break; }
            WuwaMapExport.Mem($"left {Names[_mode]}: {before / 1048576.0:0} MB before letting go");
        }
        Hints.Close(false);
        _mode = m;
        HintsButton.Visibility = PageHints.Pages.ContainsKey((Mode)m) ? Visibility.Visible : Visibility.Collapsed;
        _settingMode = true;
        (m switch { Home => ModeHome, 0 => ModeCharacters, 1 => ModeWorld, 2 => ModeMap, 3 => ModeEssentials, 4 => ModeSettings, _ => ModeLog }).IsChecked = true;
        _settingMode = false;
        Header.Height = 58;   // one height in every mode, so switching does not move the header
        if (m == Home)
        {
            HomePage.Visibility = HomeArt.Visibility = Visibility.Visible;
            ShowHomeArt();
            Title = "Resonance Toolkit: Studio";
            UpdateHome();
            ShowShared();
            ShowBackdrop(null);
            return;
        }
        HomePage.Visibility = HomeMark.Visibility = HomeArt.Visibility = Visibility.Collapsed;
        if (_views[m] == null)
        {
            AddView(m switch { 0 => new WuwaCharacterPicker(), 1 => new WuwaWorldAssetPicker(), 2 => new WuwaMapExport(), 3 => new WuwaEssentials(), 4 => new WuwaSettingsPage(), _ => new WuwaLogPage() }, m);
        }
        bool fresh = !_views[m].IsVisible && _views[m].IsLoaded;
        _views[m].Visibility = Visibility.Visible;
        if (fresh) (_views[m] as WuwaMapExport)?.Resume();
        Title = "Resonance Toolkit: Studio · " + Names[m];
        ShowBackdrop(_backdrop[m]);
        ShowShared();
        TourOnce(m);
        if (_focus[m] is { } back) Dispatcher.BeginInvoke(DispatcherPriority.Input, () => back.Focus());
    }

    private TextBox SearchBoxOf(int m) => m < 0 ? null : _views[m] switch
    {
        WuwaCharacterPicker c => c.SearchBox,
        WuwaWorldAssetPicker w => w.SearchBox,
        WuwaMapExport x => x.SearchBox.IsVisible ? x.SearchBox : null,
        WuwaLogPage l => l.SearchBox,
        _ => null
    };

    private ListBox TileListOf(int m) => m < 0 ? null : _views[m] switch
    {
        WuwaCharacterPicker c => c.TileList,
        WuwaWorldAssetPicker w => w.TileList,
        _ => null
    };

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Hints.IsOpen && Keyboard.Modifiers == ModifierKeys.None && Hints.Press(e.Key)) { e.Handled = true; return; }
        if (e.Key == Key.F1) { Tour(); e.Handled = true; return; }
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            int m = e.Key switch
            {
                Key.D0 or Key.NumPad0 => Home, Key.D1 or Key.NumPad1 => 0, Key.D2 or Key.NumPad2 => 1, Key.D3 or Key.NumPad3 => 2,
                Key.D4 or Key.NumPad4 => 3, Key.D5 or Key.NumPad5 => 4, Key.D6 or Key.NumPad6 => 5, _ => int.MinValue
            };
            if (m != int.MinValue) { SetMode(m); e.Handled = true; return; }
            if (e.Key == Key.F && SearchBoxOf(_mode) is { } box) { box.Focus(); box.SelectAll(); e.Handled = true; }
        }
        else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && Keyboard.FocusedElement is not TextBox
                 && TileListOf(_mode) is { SelectedItems.Count: > 0 } list)
        {
            list.UnselectAll();
            e.Handled = true;
        }
    }

    // ---------------------------------------------------------------- backdrop

    /// <summary>The picker modes' large preview drives their backdrop; the map keeps the plain gradient.</summary>
    private void HookBackdrop(int m)
    {
        Image img = _views[m] switch { WuwaCharacterPicker c => c.BigPicture, WuwaWorldAssetPicker w => w.BigPicture, _ => null };
        if (img == null) return;
        var t = _backTimers[m] = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        t.Tick += async (_, _) =>
        {
            t.Stop();
            var src = _pending[m];   // world assets keeps its region scenery in its own inspector column
            var blurred = src == null ? null : await BlurAsync(src);
            if (!ReferenceEquals(src, _pending[m])) return;   // a newer picture came meanwhile
            _backdrop[m] = blurred;
            if (m == _mode) ShowBackdrop(blurred);
        };
        void Changed() { _pending[m] = img.IsVisible ? img.Source : null; t.Stop(); t.Start(); }
        DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(Image)).AddValueChanged(img, (_, _) => Changed());
        img.IsVisibleChanged += (_, _) => Changed();
        Changed();   // the first picture (or, in world assets, the scenery) without waiting for a change
    }

    private ImageSource _scenery;
    private bool _sceneryAsked;

    /// <summary>One of the game's scenery pictures (no characters in them), read once; until it arrives, the plain gradient.</summary>
    private ImageSource Scenery(int m)
    {
        if (_scenery != null || _sceneryAsked) return _scenery;
        _sceneryAsked = true;
        string slot = "backdrop." + (1 + (Environment.TickCount & int.MaxValue) % 3);
        var now = StudioIcons.Get(slot, 256, img =>
        {
            _scenery = img;
            if (_pending[m] == null && _backTimers[m] is { } t) { t.Stop(); t.Start(); }
        });
        return _scenery = now;
    }

    private void ShowBackdrop(ImageSource s)
    {
        var on = _backAOn ? BackA : BackB;
        var off = _backAOn ? BackB : BackA;
        if (ReferenceEquals(on.Source, s) && on.Opacity > 0) return;
        off.Source = s;
        double to = s == null ? 0 : 1;
        if (Smooth)
        {
            var d = new Duration(TimeSpan.FromMilliseconds(250));
            off.BeginAnimation(OpacityProperty, new DoubleAnimation(to, d));
            on.BeginAnimation(OpacityProperty, new DoubleAnimation(0, d));
        }
        else
        {
            off.BeginAnimation(OpacityProperty, null); off.Opacity = to;
            on.BeginAnimation(OpacityProperty, null); on.Opacity = 0;
        }
        _backAOn = !_backAOn;
    }

    /// <summary>The picture scaled to 80 px and box-blurred (3 passes) off the UI thread; drawn stretched it reads as a soft glow.</summary>
    private static async Task<BitmapSource> BlurAsync(ImageSource src)
    {
        try
        {
            if (src is not BitmapSource b || b.PixelWidth < 2 || b.PixelHeight < 2) return null;
            double s = 80.0 / b.PixelWidth;
            var small = new FormatConvertedBitmap(new TransformedBitmap(b, new ScaleTransform(s, s)), PixelFormats.Pbgra32, null, 0);
            int w = small.PixelWidth, h = small.PixelHeight;
            if (w < 2 || h < 2) return null;
            var px = new byte[w * h * 4];
            small.CopyPixels(px, w * 4, 0);
            await Task.Run(() => { for (int i = 0; i < 3; i++) { Box(px, w, h, 4, true); Box(px, w, h, 4, false); } });
            var r = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, px, w * 4);
            r.Freeze();
            return r;
        }
        catch (Exception) { return null; }
    }

    private static void Box(byte[] px, int w, int h, int r, bool horizontal)
    {
        int n = horizontal ? w : h, lines = horizontal ? h : w;
        var line = new int[n * 4];
        for (int l = 0; l < lines; l++)
        {
            int Index(int i) => horizontal ? (l * w + i) * 4 : (i * w + l) * 4;
            for (int i = 0; i < n; i++) { int k = Index(i); for (int c = 0; c < 4; c++) line[i * 4 + c] = px[k + c]; }
            for (int c = 0; c < 4; c++)
            {
                int sum = 0;
                for (int i = -r; i <= r; i++) sum += line[Math.Clamp(i, 0, n - 1) * 4 + c];
                for (int i = 0; i < n; i++)
                {
                    px[Index(i) + c] = (byte)(sum / (2 * r + 1));
                    sum += line[Math.Min(i + r + 1, n - 1) * 4 + c] - line[Math.Max(i - r, 0) * 4 + c];
                }
            }
        }
    }

    // ---------------------------------------------------------------- queue and header buttons

    private void UpdateQueue()
    {
        var run = WuwaExportQueue.Running;
        int waiting = WuwaExportQueue.Waiting;
        QueueText.Text = run != null
            ? $"Exporting {run.Name} · {run.Progress * 100:0} %" + (waiting > 0 ? $" · {waiting} waiting" : "")
            : waiting > 0 ? $"Queue · {waiting} waiting"
            : WuwaExportQueue.Jobs.FirstOrDefault() is { } last ? $"Queue · last export {last.StateText}"
            : "Queue · empty";
        QueueBar.Width = run != null ? Math.Max(2, run.Progress * Math.Max(0, QueueButton.ActualWidth - 24)) : 0;
        QueueCancelAll.Visibility = waiting + (run != null ? 1 : 0) > 1 ? Visibility.Visible : Visibility.Collapsed;
        QueueEmpty.Visibility = WuwaExportQueue.Jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowShared();
    }

    private void OnCancelJob(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is WuwaExportJob j) WuwaExportQueue.Cancel(j);
    }

    private void OnOpenJob(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not WuwaExportJob j) return;
        if (j.SelectFile != null && File.Exists(j.SelectFile))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{j.SelectFile}\"") { UseShellExecute = true });
            return;
        }
        string dir = j.Folder;   // the nearest folder that exists (a cancelled export may not have made the deepest one)
        while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
        OpenFolder(string.IsNullOrEmpty(dir) ? StudioSettings.Now.ExportFolder : dir);
    }

    private void OnCancelAll(object sender, RoutedEventArgs e) => WuwaExportQueue.CancelAll();

    private void OnClearFinished(object sender, RoutedEventArgs e) => WuwaExportQueue.ClearFinished();

    private void OnOpenExports(object sender, RoutedEventArgs e) => OpenFolder(StudioSettings.Now.ExportFolder);

    // ---------------------------------------------------------------- a newer version

    private string _toldUpdate;   // what the last update did, for this run of the Studio

    private void TellLastUpdate()
    {
        var s = StudioSettings.Now;
        if (s.UpdatedFrom == null && s.UpdateFailed == null) return;
        _toldUpdate = s.UpdateFailed != null ? $"Version {s.UpdateFailed} could not be put in place, so you still have {Updates.Current}. Close other programs that use the Studio's folder and try again."
            : $"The Studio is now version {Updates.Current}.";
        s.UpdatedFrom = s.UpdateFailed = null;
        s.Save();
    }

    private void ShowUpdate()
    {
        var r = Updates.Newest;
        bool tell = r != null && (!Updates.Skipped || Updates.Step is UpdateStep.Loading or UpdateStep.Ready);
        UpdateButton.Visibility = tell ? Visibility.Visible : Visibility.Collapsed;
        if (tell) UpdateWord.Text = Updates.Step switch
        {
            UpdateStep.Loading => $"Update · {Updates.Progress * 100:0} %",
            UpdateStep.Ready => "Restart to update",
            _ => "Update to " + r.Version,
        };
        string line = _toldUpdate ?? (tell ? $"Version {r.Version} of the Studio is out." : null);
        UpdateLineText.Text = line ?? "";
        UpdateLine.Visibility = line != null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Opens the panel of the newer version; without one, the page of the one in use.</summary>
    public void OpenUpdate()
    {
        if (Updates.Newest == null) { WuwaUpdate.Open(null); return; }
        UpdateButton.Visibility = Visibility.Visible;
        UpdateButton.IsChecked = true;
    }

    private void OnUpdateLine(object sender, RoutedEventArgs e) => OpenUpdate();

    // ---------------------------------------------------------------- start page

    private const string BugPage = "https://github.com/nytsjared/resonance-toolkit-studio/issues";

    private void OnReportBug(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo { FileName = BugPage, UseShellExecute = true });

    private void OnHomeEntry(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string t }) SetMode(int.Parse(t));
    }

    /// <summary>The start page's small lines: what each mode last did on this PC, and where exports go.</summary>
    private void UpdateHome()
    {
        string root = StudioSettings.Now.ExportFolder;
        Setup.Visibility = _firstSteps ? Visibility.Visible : Visibility.Collapsed;
        HomeEntries.Visibility = HomeWhere.Visibility = SetupLink.Visibility = _firstSteps ? Visibility.Collapsed : Visibility.Visible;
        PlaceHome();
        if (_firstSteps) { Setup.LookForAddon(); Setup.Refresh(_shared, GameReady ? null : _problem); }
        string Last(string mode)
        {
            var j = WuwaExportQueue.Jobs.FirstOrDefault(x => x.Mode == mode && x.State == WuwaJobState.Done);
            return j == null ? null : $"last export: {j.Name}";
        }
        HomeCharactersNote.Text = "Ctrl+1" + (Last("Characters") is { } c ? " · " + c : "");
        HomeWorldNote.Text = "Ctrl+2" + (Last("World assets") is { } w ? " · " + w : "");
        HomeMapNote.Text = "Ctrl+3" + (Last("Map export") is { } m ? " · " + m : "");
        string checks = Path.Combine(StudioData.Local, "WuwaSelfTest");
        var newest = Directory.Exists(checks) ? Directory.EnumerateFiles(checks, "selftest_*.json").OrderByDescending(File.GetLastWriteTime).FirstOrDefault() : null;
        HomeEssentialsNote.Text = "Ctrl+4" + (WuwaEssentialsState.Nothing(root) ? " · not exported yet" : newest != null ? " · last update check " + File.GetLastWriteTime(newest).ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture) : " · no update check yet");
        HomeRoot.Text = root;
    }

    private static void OpenFolder(string path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private void OnClosing(object sender, CancelEventArgs e)
    {
        if (!WuwaExportQueue.Busy) return;
        if (MessageBox.Show(this, "An export is running or waiting in the queue. Stop it and close the Studio?", "Resonance Toolkit: Studio",
                            MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) { e.Cancel = true; return; }
        WuwaExportQueue.CancelAll();
    }
}
