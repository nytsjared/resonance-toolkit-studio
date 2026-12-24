// ==== WuWa Studio (our own window, not upstream FModel; see WUWA_INTEGRATION.md) ====
using FModel.Services;
using System;
using FModel.Services;
using System.ComponentModel;
using FModel.Services;
using System.Diagnostics;
using FModel.Services;
using System.IO;
using FModel.Services;
using System.Linq;
using FModel.Services;
using System.Threading.Tasks;
using FModel.Services;
using System.Windows;
using FModel.Services;
using System.Windows.Controls;
using FModel.Services;
using System.Windows.Controls.Primitives;
using FModel.Services;
using System.Windows.Input;
using FModel.Services;
using System.Windows.Media;
using FModel.Services;
using System.Windows.Media.Animation;
using FModel.Services;
using System.Windows.Media.Imaging;
using FModel.Services;
using System.Windows.Threading;
using FModel.Settings;
using FModel.ViewModels;

namespace FModel.Views;

/// <summary>One window for everything WuWa: a start page and four modes (the three exporters and essentials). This window owns
/// the header, the backdrop, the keys and the shared export queue.</summary>
public partial class WuwaStudio
{
    public enum Mode { Home = -1, Characters = 0, WorldAssets = 1, MapExport = 2, Essentials = 3 }

    private const int Home = -1, Count = 4;
    private static readonly string[] Names = { "Characters", "World assets", "Map export", "Essentials" };
    private static readonly bool Smooth = (RenderCapability.Tier >> 16) >= 2;   // no cross-fade under software rendering

    private readonly UserControl[] _views = new UserControl[Count];
    private readonly IInputElement[] _focus = new IInputElement[Count];
    private readonly ImageSource[] _backdrop = new ImageSource[Count];
    private readonly ImageSource[] _pending = new ImageSource[Count];
    private readonly DispatcherTimer[] _backTimers = new DispatcherTimer[Count];
    private int _mode = int.MinValue;
    private bool _backAOn, _settingMode;

    /// <summary>Whether the game files are loaded (set by FModel's window when its loading ends); the modes wait for it.</summary>
    public static bool GameReady { get; private set; }

    private static (string Title, string Text)? _problem;

    /// <summary>FModel finished loading: the modes open and the start page shows its scenery, or it says why the game cannot be read.</summary>
    public static void OnGameLoaded()
    {
        _problem = WuwaKeys.Problem(ApplicationService.ApplicationView);
        if (_problem is { } p)
        {
            Serilog.Log.Warning("Studio: {Title}", p.Title);
            Application.Current.Windows.OfType<WuwaStudio>().FirstOrDefault()?.UpdateLoading();
            return;
        }
        GameReady = true;
        StudioIcons.OnGameLoaded();
        if (Application.Current.Windows.OfType<WuwaStudio>().FirstOrDefault() is { } w) { w.UpdateLoading(); w.ShowHomeArt(); }
    }

    private const string LeadText = "Export characters, scene meshes and parts of the map from the game files, with what the add-on needs to set them up.";

    private void UpdateLoading()
    {
        HomeLead.Text = LeadText;
        LoadingPanel.Visibility = GameReady || _problem != null ? Visibility.Collapsed : Visibility.Visible;
        ProblemPanel.Visibility = !GameReady && _problem != null ? Visibility.Visible : Visibility.Collapsed;
        ProblemTitle.Text = _problem?.Title ?? "";
        ProblemText.Text = _problem?.Text ?? "";
        ProblemRetry.Visibility = WuwaKeys.IsGame ? Visibility.Visible : Visibility.Collapsed;
        HomeEntries.IsEnabled = GameReady;
        HomeEntries.Opacity = 1;   // the cards stay readable while they wait; the ring and the bar say why
        LoadBar.Visibility = LoadingPanel.Visibility;
        foreach (var r in new[] { ModeCharacters, ModeWorld, ModeMap, ModeEssentials })
        {
            r.IsEnabled = GameReady;
            r.ToolTip = GameReady ? null : "Opens once the game files are loaded";
        }
        var status = ApplicationService.ApplicationView.Status;
        if (!GameReady && !_watchingStatus)
        {   // FModel's own loading steps, shown under the ring
            _watchingStatus = true;
            status.PropertyChanged += OnLoadStatus;
        }
        else if (GameReady && _watchingStatus) { status.PropertyChanged -= OnLoadStatus; _watchingStatus = false; }
        if (!GameReady) LoadingStep.Text = StepText(status.Label);
    }

    /// <summary>Asks for the keys once more and opens the game files with them, without a restart.</summary>
    private async void OnRetryKeys(object sender, RoutedEventArgs e)
    {
        var app = ApplicationService.ApplicationView;
        if (!app.Status.IsReady) return;
        _problem = null;
        UpdateLoading();
        try
        {
            await WuwaKeys.OpenLocked(app, true);
            await app.CUE4Parse.LoadVirtualPaths();
        }
        catch (Exception ex) { Serilog.Log.Error(ex, "Studio: keys"); }
        OnGameLoaded();
    }

    private void OnChooseGameFolder(object sender, RoutedEventArgs e) => ApplicationService.ApplicationView.AvoidEmptyGameDirectory(true);

    private bool _watchingStatus;

    private void OnLoadStatus(object sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FModel.Framework.FStatus.Label)) return;
        Dispatcher.InvokeAsync(() => { if (!GameReady) LoadingStep.Text = StepText(ApplicationService.ApplicationView.Status.Label); });
    }

    private static string StepText(string label) => string.IsNullOrWhiteSpace(label) || label == "Loading" ? "Starting ..."
        : label.StartsWith("Completed", StringComparison.OrdinalIgnoreCase) || label.StartsWith("Ready", StringComparison.OrdinalIgnoreCase) ? "Reading the game's tables ..."
        : label + " ...";

    /// <summary>Whether FModel starts in the Studio, its own window kept hidden (the start page's checkbox; on unless turned off).</summary>
    public static bool OpenOnStart
    {
        get { try { return (bool?)WuwaSettings.Get("studio")?["open_on_start"] ?? true; } catch (Exception) { return true; } }
        set { try { var o = WuwaSettings.Get("studio") ?? new Newtonsoft.Json.Linq.JObject(); o["open_on_start"] = value; WuwaSettings.Set("studio", o); } catch (Exception) { } }
    }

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

    private void OnOpenOnStart(object sender, RoutedEventArgs e) => OpenOnStart = OpenOnStartBox.IsChecked == true;

    /// <summary>FModel's own window (file explorer, log, settings), hidden while FModel starts in the Studio.</summary>
    private void OnOpenExplorer(object sender, RoutedEventArgs e) => MainWindow.Instance?.ShowExplorer();

    /// <summary>Opens the Studio (one per FModel): on the start page from FModel's menu, on a mode from a link elsewhere.
    /// An open Studio is brought forward where it is, unless a mode is asked for.</summary>
    public static void Open(Mode mode = Mode.Home, string mapLevel = null)
    {
        var w = Application.Current.Windows.OfType<WuwaStudio>().FirstOrDefault();
        bool opened = w == null;
        if (w == null) { w = new WuwaStudio(); w.Show(); }
        else
        {
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Maximized;
            w.Activate();
        }
        if (mapLevel != null && w._views[2] is WuwaMapExport map) map.OpenLevel(mapLevel);
        else if (mapLevel != null) w._views[2] = w.AddView(new WuwaMapExport { StartLevel = mapLevel }, 2);
        if (opened || mode != Mode.Home || mapLevel != null) w.SetMode(mapLevel != null ? (int)Mode.MapExport : (int)mode);
    }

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
        WuwaExportQueue.Changed += UpdateQueue;
        UpdateQueue();
        ExportsButton.ToolTip = "Open the folder every mode exports into: " + UserSettings.Default.PropertiesDirectory;
        PreviewKeyDown += OnKey;
        Deactivated += (_, _) => { CloseOpenToolTips(); ToolTipService.SetIsEnabled(this, false); };
        Activated += (_, _) => ToolTipService.SetIsEnabled(this, true);
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            WuwaExportQueue.Changed -= UpdateQueue;
            foreach (var t in _backTimers) t?.Stop();
            (_views[0] as WuwaCharacterPicker)?.Shutdown();
            (_views[1] as WuwaWorldAssetPicker)?.Shutdown();
            (_views[2] as WuwaMapExport)?.Shutdown();
            (_views[3] as WuwaEssentials)?.Shutdown();
            if (_watchingStatus) ApplicationService.ApplicationView.Status.PropertyChanged -= OnLoadStatus;
            MainWindow.Instance?.StudioClosed();   // started in the Studio with FModel's window hidden: the app ends with it
        };
        UpdateHome();
        UpdateLoading();
        HomePage.SizeChanged += (_, _) => HomeTop.Margin = new Thickness(0, Math.Max(24, HomePage.ActualHeight * 0.2), 14, 30);
    }

    // ---------------------------------------------------------------- modes

    private void OnModeWord(object sender, RoutedEventArgs e)
    {
        if (_settingMode || sender is not RadioButton { Tag: string t }) return;
        SetMode(int.Parse(t));
    }

    private void SetMode(int m)
    {
        if (m == _mode) return;
        if (!GameReady && m != Home)
        {   // the modes read the game files: they wait until FModel has loaded them
            _settingMode = true; if (_mode == Home) ModeHome.IsChecked = true; _settingMode = false;
            if (_mode != Home) { m = Home; } else return;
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
        _mode = m;
        _settingMode = true;
        (m switch { Home => ModeHome, 0 => ModeCharacters, 1 => ModeWorld, 2 => ModeMap, _ => ModeEssentials }).IsChecked = true;
        _settingMode = false;
        Header.Height = 58;   // one height in every mode, so switching does not move the header
        if (m == Home)
        {
            HomePage.Visibility = HomeArt.Visibility = Visibility.Visible;
            ShowHomeArt();
            Title = "Resonance Toolkit: Studio";
            UpdateHome();
            ShowBackdrop(null);
            return;
        }
        HomePage.Visibility = HomeMark.Visibility = HomeArt.Visibility = Visibility.Collapsed;
        if (_views[m] == null)
        {
            AddView(m switch { 0 => new WuwaCharacterPicker(), 1 => new WuwaWorldAssetPicker(), 2 => new WuwaMapExport(), _ => new WuwaEssentials() }, m);
        }
        bool fresh = !_views[m].IsVisible && _views[m].IsLoaded;
        _views[m].Visibility = Visibility.Visible;
        if (fresh) (_views[m] as WuwaMapExport)?.Resume();
        Title = "Resonance Toolkit: Studio · " + Names[m];
        ShowBackdrop(_backdrop[m]);
        if (_focus[m] is { } back) Dispatcher.BeginInvoke(DispatcherPriority.Input, () => back.Focus());
    }

    private TextBox SearchBoxOf(int m) => m < 0 ? null : _views[m] switch
    {
        WuwaCharacterPicker c => c.SearchBox,
        WuwaWorldAssetPicker w => w.SearchBox,
        WuwaMapExport x => x.SearchBox.IsVisible ? x.SearchBox : null,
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
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            int m = e.Key switch
            {
                Key.D0 or Key.NumPad0 => Home, Key.D1 or Key.NumPad1 => 0, Key.D2 or Key.NumPad2 => 1, Key.D3 or Key.NumPad3 => 2,
                Key.D4 or Key.NumPad4 => 3, _ => int.MinValue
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
        QueueEmpty.Visibility = WuwaExportQueue.Jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
        OpenFolder(string.IsNullOrEmpty(dir) ? UserSettings.Default.PropertiesDirectory : dir);
    }

    private void OnClearFinished(object sender, RoutedEventArgs e) => WuwaExportQueue.ClearFinished();

    private void OnOpenExports(object sender, RoutedEventArgs e) => OpenFolder(UserSettings.Default.PropertiesDirectory);

    // ---------------------------------------------------------------- start page

    /// <summary>Our own issues page, the same as in FModel's Help menu.</summary>
    private void OnReportBug(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo { FileName = Constants.ISSUE_LINK, UseShellExecute = true });

    private void OnHomeEntry(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string t }) SetMode(int.Parse(t));
    }

    /// <summary>The start page's small lines: what each mode last did on this PC, and where exports go.</summary>
    private void UpdateHome()
    {
        string root = UserSettings.Default.PropertiesDirectory;
        string Last(string mode)
        {
            var j = WuwaExportQueue.Jobs.FirstOrDefault(x => x.Mode == mode && x.State == WuwaJobState.Done);
            return j == null ? null : $"last export: {j.Name}";
        }
        HomeCharactersNote.Text = "Ctrl+1" + (Last("Characters") is { } c ? " · " + c : "");
        HomeWorldNote.Text = "Ctrl+2" + (Last("World assets") is { } w ? " · " + w : "");
        HomeMapNote.Text = "Ctrl+3" + (Last("Map export") is { } m ? " · " + m : "");
        string checks = Path.Combine(WuwaData.Local, "WuwaSelfTest");
        var newest = Directory.Exists(checks) ? Directory.EnumerateFiles(checks, "selftest_*.json").OrderByDescending(File.GetLastWriteTime).FirstOrDefault() : null;
        HomeEssentialsNote.Text = "Ctrl+4" + (WuwaEssentialsState.Nothing(root) ? " · not exported yet, start here" : newest != null ? " · last update check " + File.GetLastWriteTime(newest).ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture) : " · no update check yet");
        HomeRoot.Text = root;
        OpenOnStartBox.IsChecked = OpenOnStart;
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
