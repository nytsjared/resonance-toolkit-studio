using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FModel.Extensions;
using FModel.Services;
using FModel.Settings;
using FModel.ViewModels;
using FModel.Views;
using FModel.Views.Resources.Controls;
using ICSharpCode.AvalonEdit.Editing;

namespace FModel;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow
{
    public static MainWindow Instance => (MainWindow) Application.Current.MainWindow;
    private bool _isPreviewSiblingSelectionInProgress;
    private ThreadWorkerViewModel _threadWorkerView => ApplicationService.ThreadWorkerView;
    private ApplicationViewModel _applicationView => ApplicationService.ApplicationView;
    private DiscordHandler _discordHandler => DiscordService.DiscordHandler;

    // Explorer folder history. Back/forward (mouse back/forward buttons, Alt+Left / Alt+Right) walk through the
    // folders you actually visited instead of only jumping to the parent, and forward works again after going back.
    private readonly Stack<TreeItem> _navBack = new();
    private readonly Stack<TreeItem> _navForward = new();
    private bool _isNavigating;

    private void NavigateTo(TreeItem target)
    {
        _isNavigating = true;
        try
        {
            AssetsFolderName.Focus();
            SelectFolder(target);
        }
        finally
        {
            _isNavigating = false;
        }
    }

    private double _savedLeftWidth = double.NaN;
    private bool _applyingLayout;

    /// <summary>Shows / hides the left column by resizing it (fully to 0 when hidden, back to where it was when shown).
    /// The splitter stays visible either way so the panel can always be dragged back out.</summary>
    private void ApplyLeftPanelLayout()
    {
        if (_applyingLayout || RootGrid == null) return;
        _applyingLayout = true;
        try
        {
            var column = RootGrid.ColumnDefinitions[0];
            if (UserSettings.Default.ShowLeftPanel)
            {
                column.Width = double.IsNaN(_savedLeftWidth) ? GridLength.Auto : new GridLength(_savedLeftWidth);
            }
            else
            {
                if (column.ActualWidth > 20) _savedLeftWidth = column.ActualWidth;
                column.Width = new GridLength(0);
            }
        }
        finally
        {
            _applyingLayout = false;
        }
    }

    private void SetLeftPanelShown(bool show)
    {
        // keep the Layout menu check in sync without re-running the layout code
        _applyingLayout = true;
        try { UserSettings.Default.ShowLeftPanel = show; }
        finally { _applyingLayout = false; }
    }

    private void OnGridSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        var column = RootGrid.ColumnDefinitions[0];
        var show = column.ActualWidth > 20;
        if (show) _savedLeftWidth = column.ActualWidth;
        else column.Width = new GridLength(0); // dragged (almost) all the way: snap fully closed

        SetLeftPanelShown(show);
    }

    public MainWindow()
    {
        // The layout toggles (left panel, information blocks, explorer toolbar) always start shown;
        // hide them from the Layout menu / splitter when you want more room. Done before anything listens for changes.
        UserSettings.Default.ShowLeftPanel = true;
        UserSettings.Default.ShowInfoPanels = true;
        UserSettings.Default.ShowExplorerToolbar = true;

        // WuWa fork: started in the Studio, this window loads the game files unseen (shown off screen, hidden once loaded)
        _studioOnly = WuwaStudio.OpenOnStart;

        ExplorerTile.Instance.PreviewQualityChanged += () => Dispatcher.InvokeAsync(() =>
        {
            if (AssetsFolderName?.SelectedItem is TreeItem folder) folder.ReloadPreviews();
        });

        UserSettings.Default.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UserSettings.ShowLeftPanel)) ApplyLeftPanelLayout();

            // other folders notice the change by themselves (MeshThumbnail.SettingsVersion) when they are opened
            if (e.PropertyName == nameof(UserSettings.MeshPreviewOnHover))
                MeshThumbnail.RequestVisibleRefresh();
            if (e.PropertyName is nameof(UserSettings.MeshPreviewQuality) or nameof(UserSettings.MeshPreviewAngle))
                Dispatcher.InvokeAsync(() =>
                {
                    if (AssetsFolderName?.SelectedItem is TreeItem folder) folder.RestartMeshPreviews();
                });
        };

        CommandBindings.Add(new CommandBinding(new RoutedCommand("ToggleLeftPanel", typeof(MainWindow), new InputGestureCollection { new KeyGesture(Key.D1, ModifierKeys.Control) }),
            (_, _) => UserSettings.Default.ShowLeftPanel = !UserSettings.Default.ShowLeftPanel));
        CommandBindings.Add(new CommandBinding(new RoutedCommand("ToggleInfoPanels", typeof(MainWindow), new InputGestureCollection { new KeyGesture(Key.D2, ModifierKeys.Control) }),
            (_, _) => UserSettings.Default.ShowInfoPanels = !UserSettings.Default.ShowInfoPanels));
        CommandBindings.Add(new CommandBinding(new RoutedCommand("ToggleExplorerToolbar", typeof(MainWindow), new InputGestureCollection { new KeyGesture(Key.D3, ModifierKeys.Control) }),
            (_, _) => UserSettings.Default.ShowExplorerToolbar = !UserSettings.Default.ShowExplorerToolbar));
        ExplorerSort.Changed += () => Dispatcher.InvokeAsync(() =>
        {
            if (AssetsFolderName?.SelectedItem is TreeItem selected) selected.RefreshSort();
        });

        CommandBindings.Add(new CommandBinding(new RoutedCommand("ReloadMappings", typeof(MainWindow), new InputGestureCollection { new KeyGesture(Key.F12) }), OnMappingsReload));
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Find, (_, _) => OnOpenAvalonFinder()));
        CommandBindings.Add(new CommandBinding(NavigationCommands.BrowseBack, (_, _) =>
        {
            if (UserSettings.Default.FeaturePreviewNewAssetExplorer && !_applicationView.IsAssetsExplorerVisible)
            {
                // back browsing the json view will reopen the assets explorer
                _applicationView.IsAssetsExplorerVisible = true;
                return;
            }

            if (LeftTabControl.SelectedIndex == 2)
            {
                LeftTabControl.SelectedIndex = 1;
            }
            else if (LeftTabControl.SelectedIndex == 1)
            {
                if (_navBack.Count > 0 && AssetsFolderName.SelectedItem is TreeItem current)
                {
                    var previous = _navBack.Pop();
                    _navForward.Push(current);
                    NavigateTo(previous);
                }
                else if (AssetsFolderName.SelectedItem is TreeItem { Parent: TreeItem parent })
                {
                    AssetsFolderName.Focus();
                    SelectFolder(parent);
                }
            }
        }));
        CommandBindings.Add(new CommandBinding(NavigationCommands.BrowseForward, (_, _) =>
        {
            if (LeftTabControl.SelectedIndex == 1 && _navForward.Count > 0 && AssetsFolderName.SelectedItem is TreeItem current)
            {
                var next = _navForward.Pop();
                _navBack.Push(current);
                NavigateTo(next);
            }
        }, (_, e) => e.CanExecute = _navForward.Count > 0));

        DataContext = _applicationView;
        InitializeComponent();
        if (_studioOnly)
        {   // after the layout file, whose centring would otherwise win: off screen and see-through until hidden
            ShowInTaskbar = false; ShowActivated = false; Opacity = 0;
            WindowStartupLocation = WindowStartupLocation.Manual; Left = -32000; Top = -32000;
        }
        ApplyLeftPanelLayout();

        AssetsExplorer.ItemContainerGenerator.StatusChanged += ItemContainerGenerator_StatusChanged;
        AssetsListExplorer.ItemContainerGenerator.StatusChanged += ItemContainerGenerator_StatusChanged;
        AssetsListName.ItemContainerGenerator.StatusChanged += ItemContainerGenerator_StatusChanged;

        // 3D previews: only the tiles on screen are drawn, so follow scrolling and the mouse (on-hover mode)
        _visibleTilesTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (_, _) =>
        {
            _visibleTilesTimer.Stop();
            RefreshVisibleTiles();
        }, Dispatcher);
        _visibleTilesTimer.Stop();
        foreach (var list in new ListBox[] { AssetsExplorer, AssetsListExplorer, AssetsListName })
        {
            list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => { _visibleTilesTimer.Stop(); _visibleTilesTimer.Start(); }));
            list.PreviewMouseMove += OnExplorerMouseMove;
            list.MouseLeave += (_, _) => SetHoveredTile(null);
        }
        MeshThumbnail.VisibleRefreshRequested += () => Dispatcher.InvokeAsync(RefreshVisibleTiles, DispatcherPriority.Background);
        AssetsExplorer.SelectionChanged += (_, e) => SyncSelection(AssetsListName, e);
        AssetsListExplorer.SelectionChanged += (_, e) => SyncSelection(AssetsListName, e);
        AssetsListName.SelectionChanged += (_, e) => SyncSelection(AssetsExplorer, e);

        FLogger.Logger = LogRtbName;
    }

    // Hack to sync selection between packages tab and explorer
    private void SyncSelection(ListBox target, SelectionChangedEventArgs e)
    {
        foreach (var added in e.AddedItems.OfType<GameFileViewModel>())
        {
            if (!target.SelectedItems.Contains(added))
                target.SelectedItems.Add(added);
        }

        foreach (var removed in e.RemovedItems.OfType<GameFileViewModel>())
        {
            if (target.SelectedItems.Contains(removed))
                target.SelectedItems.Remove(removed);
        }
    }

    private void OnClosing(object sender, CancelEventArgs e)
    {
        // started in the Studio: closing this window while the Studio is open only hides it again
        if (_studioOnly && !_closingApp && Application.Current.Windows.OfType<WuwaStudio>().Any()) { e.Cancel = true; Hide(); return; }
        _discordHandler.Dispose();
    }

    // ---- WuWa fork: starting in the Studio ----
    private bool _studioOnly, _closingApp;

    /// <summary>Shows this window (file explorer, log, settings), centred on the screen the first time it comes out of hiding.</summary>
    public void ShowExplorer()
    {
        if (!IsVisible || Left <= -30000)
        {
            ShowInTaskbar = true; Opacity = 1;
            if (Left <= -30000)
            {
                var area = SystemParameters.WorkArea;
                Left = area.Left + Math.Max(0, (area.Width - ActualWidth) / 2);
                Top = area.Top + Math.Max(0, (area.Height - ActualHeight) / 2);
            }
            Show();
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>The Studio closed: started in it with this window hidden, the app ends; with this window shown, it carries on as usual.</summary>
    public void StudioClosed()
    {
        if (!_studioOnly) return;
        if (IsVisible && Left > -30000) { _studioOnly = false; return; }
        _closingApp = true;
        Close();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_studioOnly) { Hide(); WuwaStudio.Open(); }   // the Studio is the app's window; it waits on the start page while this loads

        // WuWa fork: no check against FModel's update server, whatever the saved settings say: its update would replace this app

        bool newKeys = false;   // WuWa fork: whether this start received the keys; a day counts as done only when it did
        Task<bool> earlyKeys = null;   // WuWa fork: the keys are asked for while the archives are opened, which needs none
        switch (UserSettings.Default.AesReload)
        {
            case EAesReload.Always or EAesReload.OncePerDay when WuwaKeys.IsGame:
                if (UserSettings.Default.AesReload == EAesReload.Always || UserSettings.Default.CurrentDir.LastAesReload != DateTime.Today)
                    earlyKeys = WuwaKeys.FetchEarly();
                break;
            case EAesReload.Always:
                newKeys = await _applicationView.CUE4Parse.RefreshAes();
                break;
            case EAesReload.OncePerDay when UserSettings.Default.CurrentDir.LastAesReload != DateTime.Today:
                newKeys = await _applicationView.CUE4Parse.RefreshAes();
                UserSettings.Default.CurrentDir.LastAesReload = DateTime.Today;
                break;
        }

        await Task.WhenAll(
            ApplicationViewModel.InitOodle(),
            ApplicationViewModel.InitZlib()
        );

        await _applicationView.CUE4Parse.Initialize();
        if (earlyKeys != null && await earlyKeys)
        {
            newKeys = true;
            UserSettings.Default.CurrentDir.LastAesReload = DateTime.Today;
        }
        await _applicationView.AesManager.InitAes();
        await _applicationView.UpdateProvider(true);
        if (WuwaKeys.IsGame && !newKeys) await WuwaKeys.OpenLocked(_applicationView, false);
        await Task.WhenAll(
            _applicationView.CUE4Parse.VerifyConsoleVariables(),
            _applicationView.CUE4Parse.VerifyOnDemandArchives(),
            _applicationView.CUE4Parse.InitMappings(),
            // WuWa fork: plugin paths (/ACLPlugin/...) at startup, not only after LoadCommand. Without them an ACL animation's
            // bone codec settings do not load and the clip exports with no tracks (picker / chain exports without "Load").
            _applicationView.CUE4Parse.LoadVirtualPaths(),
            ApplicationViewModel.InitDetex(),
            ApplicationViewModel.InitVgmStream(),
            Task.Run(() =>
            {
                if (UserSettings.Default.DiscordRpc == EDiscordRpc.Always)
                    _discordHandler.Initialize(_applicationView.GameDisplayName);
            }),
            UserSettings.Default.DecompileLua ? ApplicationViewModel.InitUnluac() : Task.CompletedTask
        ).ConfigureAwait(false);

        // WuWa fork: the Studio's modes open once the game's tables can be read; otherwise its start page says what is wrong
        await Application.Current.Dispatcher.InvokeAsync(() => WuwaStudio.OnGameLoaded());
#if !DEBUG
        await _applicationView.CUE4Parse.InitInformation();   // WuWa fork: FModel's news come last, nothing waits for them
#endif

#if DEBUG
        // await _threadWorkerView.Begin(cancellationToken =>
        //     _applicationView.CUE4Parse.Extract(cancellationToken,
        //         _applicationView.CUE4Parse.Provider["Marvel/Content/Marvel/Wwise/Assets/Events/Music/music_new/event/Entry.uasset"]));
#endif
    }

    private void OnGridSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var column = RootGrid.ColumnDefinitions[0];
        if (column.ActualWidth <= 20 && !double.IsNaN(_savedLeftWidth))
            column.Width = new GridLength(_savedLeftWidth); // hidden: bring it back where it was
        else
            column.Width = GridLength.Auto;

        SetLeftPanelShown(true);
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox || e.OriginalSource is TextArea && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            return;

        if (_threadWorkerView.CanBeCanceled && e.Key == Key.Escape)
        {
            _applicationView.Status.SetStatus(EStatusKind.Stopping);
            _threadWorkerView.Cancel();
        }
        else if (_applicationView.Status.IsReady && e.Key == Key.F && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            OnSearchViewClick(null, null);
        else if (_applicationView.Status.IsReady && e.Key == Key.W && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            OnWuwaStudioClick(null, null);
        else if (_applicationView.Status.IsReady && e.Key == Key.R && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            OnRefViewClick(null, null);
        else if (e.Key == Key.F3)
            OnOpenAvalonFinder();
        else if (e.Key == Key.Left && !_applicationView.IsAssetsExplorerVisible && _applicationView.CUE4Parse.TabControl.SelectedTab is { HasImage: true })
            _applicationView.CUE4Parse.TabControl.SelectedTab.GoPreviousImage();
        else if (e.Key == Key.Right && !_applicationView.IsAssetsExplorerVisible && _applicationView.CUE4Parse.TabControl.SelectedTab is { HasImage: true })
            _applicationView.CUE4Parse.TabControl.SelectedTab.GoNextImage();
        else if (_applicationView.Status.IsReady && _applicationView.IsAssetsExplorerVisible && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            var categoryIndex = e.SystemKey switch
            {
                Key.D0 or Key.NumPad0 => 0,
                Key.D1 or Key.NumPad1 => 1,
                Key.D2 or Key.NumPad2 => 2,
                Key.D3 or Key.NumPad3 => 3,
                Key.D4 or Key.NumPad4 => 4,
                Key.D5 or Key.NumPad5 => 5,
                Key.D6 or Key.NumPad6 => 6,
                Key.D7 or Key.NumPad7 => 7,
                Key.D8 or Key.NumPad8 => 8,
                Key.D9 or Key.NumPad9 => 9,
                _ => -1
            };

            if (categoryIndex < 0)
                return;

            CategoriesSelector.SelectedIndex = categoryIndex;
        }
        else if (_applicationView.Status.IsReady && UserSettings.Default.ExportData.IsTriggered(e.Key))
            OnExportHotkey("Save_Data");
        else if (_applicationView.Status.IsReady && UserSettings.Default.ExportEmbeddedFiles.IsTriggered(e.Key))
            OnExportHotkey("Save_EmbeddedFiles");
        else if (_applicationView.Status.IsReady && UserSettings.Default.ExportProperties.IsTriggered(e.Key))
            OnExportHotkey("Save_Properties");
        else if (_applicationView.Status.IsReady && UserSettings.Default.ExportTextures.IsTriggered(e.Key))
            OnExportHotkey("Save_Textures");
        else if (_applicationView.Status.IsReady && UserSettings.Default.ExportModels.IsTriggered(e.Key))
            OnExportHotkey("Save_Models");
        else if (_applicationView.Status.IsReady && UserSettings.Default.ExportWorlds.IsTriggered(e.Key))
            OnExportHotkey("Save_Worlds");
        else if (_applicationView.Status.IsReady && UserSettings.Default.ExportAnimations.IsTriggered(e.Key))
            OnExportHotkey("Save_Animations");
        else if (_applicationView.Status.IsReady && UserSettings.Default.ExportAudio.IsTriggered(e.Key))
            OnExportHotkey("Save_Audio");
        else if (_applicationView.Status.IsReady && UserSettings.Default.ExportCode.IsTriggered(e.Key))
            OnExportHotkey("Save_Code");
        else if (_applicationView.Status.IsReady && UserSettings.Default.FeaturePreviewNewAssetExplorer && UserSettings.Default.SwitchAssetExplorer.IsTriggered(e.Key))
            _applicationView.IsAssetsExplorerVisible = !_applicationView.IsAssetsExplorerVisible;
        else if (UserSettings.Default.AssetAddTab.IsTriggered(e.Key))
            _applicationView.CUE4Parse.TabControl.AddTab();
        else if (UserSettings.Default.AssetRemoveTab.IsTriggered(e.Key))
            _applicationView.CUE4Parse.TabControl.RemoveTab();
        else if (UserSettings.Default.AssetLeftTab.IsTriggered(e.Key))
            _applicationView.CUE4Parse.TabControl.GoLeftTab();
        else if (UserSettings.Default.AssetRightTab.IsTriggered(e.Key))
            _applicationView.CUE4Parse.TabControl.GoRightTab();
        else if (UserSettings.Default.DirLeftTab.IsTriggered(e.Key) && _applicationView.SelectedLeftTabIndex > 0)
            _applicationView.SelectedLeftTabIndex--;
        else if (UserSettings.Default.DirRightTab.IsTriggered(e.Key) && _applicationView.SelectedLeftTabIndex < LeftTabControl.Items.Count - 1)
            _applicationView.SelectedLeftTabIndex++;
        else
            return;

        e.Handled = true;
    }

    private void OnSearchViewClick(object sender, RoutedEventArgs e)
    {
        var searchView = Helper.GetWindow<SearchView>("Search For Packages", () => new SearchView().Show());
        searchView.FocusTab(ESearchViewTab.SearchView);
    }

    // WuWa Studio (Views/WuwaStudio.xaml, our own window): the start page, then characters, world assets, map export and essentials
    private void OnWuwaStudioClick(object sender, RoutedEventArgs e) => WuwaStudio.Open();

    private void OnRefViewClick(object sender, RoutedEventArgs e)
    {
        var searchView = Helper.GetWindow<SearchView>("Search For Packages", () => new SearchView().Show());
        searchView.FocusTab(ESearchViewTab.RefView);
    }

    private void OnTabItemChange(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource is not TabControl tabControl)
            return;

        switch (tabControl.SelectedIndex)
        {
            case 0:
                DirectoryFilesListBox.Focus();
                break;
            case 1:
                AssetsFolderName.FocusSelection();
                break;
            case 2:
                AssetsListName.Focus();
                break;
        }
    }

    private async void OnMappingsReload(object sender, ExecutedRoutedEventArgs e)
    {
        await _applicationView.CUE4Parse.InitMappings(true);
    }

    private void OnOpenAvalonFinder()
    {
        if (_applicationView.IsAssetsExplorerVisible)
        {
            AssetsExplorerSearch.TextBox.Focus();
            AssetsExplorerSearch.TextBox.SelectAll();
        }
        else if (_applicationView.CUE4Parse.TabControl.SelectedTab is { } tab)
        {
            tab.HasSearchOpen = true;
            AvalonEditor.YesWeSearch.Focus();
            AvalonEditor.YesWeSearch.SelectAll();
        }
    }

    private void OnFolderOpenAssets(object sender, EventArgs e) => _applicationView.SelectedLeftTabIndex = 2;

    private void OnPreviewTexturesToggled(object sender, RoutedEventArgs e) => ItemContainerGenerator_StatusChanged(AssetsExplorer.ItemContainerGenerator, EventArgs.Empty);
    private void ItemContainerGenerator_StatusChanged(object sender, EventArgs e)
    {
        if (sender is not ItemContainerGenerator { Status: GeneratorStatus.ContainersGenerated } generator)
            return;

        var list = ReferenceEquals(generator, AssetsExplorer.ItemContainerGenerator) ? AssetsExplorer
            : ReferenceEquals(generator, AssetsListExplorer.ItemContainerGenerator) ? AssetsListExplorer
            : AssetsListName;

        UpdateVisibleTiles(list);
    }

    private readonly DispatcherTimer _visibleTilesTimer;
    private HashSet<GameFileViewModel> _onScreenTiles = new();
    private GameFileViewModel _hoveredTile;

    private void RefreshVisibleTiles()
    {
        foreach (var list in new ListBox[] { AssetsExplorer, AssetsListExplorer, AssetsListName })
            if (list.IsVisible) UpdateVisibleTiles(list);
    }

    /// <summary>Marks the realized tiles of the visible list as on screen (the rest as not) and asks them for their pictures.</summary>
    private void UpdateVisibleTiles(ListBox list)
    {
        if (!list.IsVisible || list.FindVisualChild<VirtualizingPanel>() is not { } panel)
            return;

        var now = new HashSet<GameFileViewModel>();
        foreach (var container in panel.Children.OfType<ListBoxItem>())
            if (container is FrameworkElement { IsVisible: true, DataContext: GameFileViewModel file })
                now.Add(file);

        foreach (var file in _onScreenTiles)
            if (!now.Contains(file)) file.IsOnScreen = false;
        foreach (var file in now)
            file.IsOnScreen = true;
        _onScreenTiles = now;

        foreach (var file in now)
            file.OnIsVisible();
    }

    private void OnExplorerMouseMove(object sender, MouseEventArgs e)
    {
        var d = e.OriginalSource as DependencyObject;
        while (d is not null and not ListBoxItem)
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        SetHoveredTile((d as ListBoxItem)?.DataContext as GameFileViewModel);
    }

    private void SetHoveredTile(GameFileViewModel file)
    {
        if (ReferenceEquals(file, _hoveredTile)) return;
        if (_hoveredTile != null) _hoveredTile.IsHovered = false;
        _hoveredTile = file;
        if (file == null) return;

        file.IsHovered = true;
        if (UserSettings.Default.MeshPreviewOnHover) file.OnHovered();
    }

    private void OnMeshPreviewToggleClick(object sender, RoutedEventArgs e)
    {
        if (AssetsFolderName.SelectedItem is TreeItem folder)
            folder.RestartMeshPreviews();
    }

    private void OnMeshPreviewShowNowClick(object sender, RoutedEventArgs e)
    {
        if (AssetsFolderName.SelectedItem is TreeItem folder)
            folder.CancelMeshPreviewPass();
    }

    private void OnAssetsTreeSelectedItemChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: TreeItem })
            return;

        var selectedFolder = (TreeItem) ((ListBox) sender).SelectedItem;

        // a normal click/selection starts a new branch of history, so "forward" is cleared
        if (!_isNavigating && e.RemovedItems.Count > 0 && e.RemovedItems[0] is TreeItem previousFolder && !ReferenceEquals(previousFolder, selectedFolder))
        {
            _navBack.Push(previousFolder);
            _navForward.Clear();
        }

        ExplorerTile.Instance.SetModes(selectedFolder.IsSizeSliderMode, selectedFolder.IsTextureMode);

        _applicationView.IsAssetsExplorerVisible = true;
        _applicationView.SelectedLeftTabIndex = 1;
    }

    public void SelectFolder(TreeItem folder)
    {
        _applicationView.SelectedLeftTabIndex = 1;
        AssetsFolderName.SelectFolder(folder);
        AssetsFolderName.FocusSelection();
    }

    public void SelectAsset(GameFileViewModel asset)
    {
        var useExplorer = UserSettings.Default.FeaturePreviewNewAssetExplorer;

        _applicationView.SelectedLeftTabIndex = useExplorer ? 1 : 2;
        if (useExplorer)
        {
            _applicationView.IsAssetsExplorerVisible = true;
        }

        var list = useExplorer ? UserSettings.Default.ExplorerViewMode == EExplorerViewMode.List ? AssetsListExplorer : AssetsExplorer : AssetsListName;
        list.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.UpdateTarget();
        list.UnselectAll();
        list.SelectedItem = asset;
        UpdateLayout();
        var container = list.RevealItem(asset);
        Activate();
        container?.Focus();
    }

    private async void OnAssetsListMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox listBox) return;

        var selectedItems = listBox.SelectedItems.OfType<GameFileViewModel>().Select(gvm => gvm.Asset).ToArray();
        if (selectedItems.Length == 0) return;

        await _threadWorkerView.Begin(cancellationToken => { _applicationView.CUE4Parse.ExtractSelected(cancellationToken, selectedItems); });
    }

    public async void OnPreviewSiblingSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_isPreviewSiblingSelectionInProgress || !_applicationView.Status.IsReady || sender is not ListBox { SelectedItem: GameFileViewModel file }) return;

        _isPreviewSiblingSelectionInProgress = true;
        try
        {
            await _threadWorkerView.Begin(cancellationToken => _applicationView.CUE4Parse.ExtractSelected(cancellationToken, [file.Asset]));
        }
        finally
        {
            _isPreviewSiblingSelectionInProgress = false;
        }
    }

    private void OnClearFilterClick(object sender, RoutedEventArgs e)
    {
        if (AssetsFolderName.SelectedItem is TreeItem folder)
        {
            folder.SearchText = string.Empty;
            folder.SelectedCategory = EAssetCategory.All;
        }
    }

    private void OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_applicationView.Status.IsReady || sender is not ListBox listBox) return;

        // Folder tiles in the Explorer used to fall through to the branch below, which casts
        // the selection to FileItem — that's only valid for the package-picker dialog's list,
        // so double-clicking a folder here would throw. Handle folders explicitly instead.
        if (listBox.SelectedItem is TreeItem folder)
        {
            folder.NavigateInto();
            return;
        }

        UserSettings.Default.LoadingMode = ELoadingMode.Multiple;
        _applicationView.LoadingModes.LoadCommand.Execute(listBox.SelectedItems);
    }

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_applicationView.Status.IsReady || sender is not ListBox listBox)
            return;
        if (e.Key != Key.Enter)
            return;
        if (listBox.SelectedItem == null)
            return;

        switch (listBox.SelectedItem)
        {
            case GameFileViewModel file:
                _applicationView.IsAssetsExplorerVisible = false;
                ApplicationService.ApplicationView.SelectedLeftTabIndex = 2;
                await _threadWorkerView.Begin(cancellationToken => _applicationView.CUE4Parse.ExtractSelected(cancellationToken, [file.Asset]));
                break;
            case TreeItem folder:
                e.Handled = true;
                ApplicationService.ApplicationView.SelectedLeftTabIndex = 1;
                folder.NavigateInto();
                break;
        }
    }

    private void FeaturePreviewOnUnchecked(object sender, RoutedEventArgs e)
    {
        _applicationView.IsAssetsExplorerVisible = false;
    }

    private void OnExportHotkey(string trigger)
    {
        if (!_applicationView.Status.IsReady || Keyboard.FocusedElement is not DependencyObject focused)
            return;

        IList selection = focused.FindAncestor<ListBox>() == AssetsFolderName
            ? new[] { AssetsFolderName.SelectedItem }
            : focused.FindAncestor<ListBox>()?.SelectedItems;

        var exportable = selection?.OfType<object>().Where(static item => item is TreeItem or GameFileViewModel).ToArray() ?? [];
        if (exportable.Length == 0)
            return;

        _applicationView.RightClickMenuCommand.Execute(new object[] { trigger, exportable });
    }
}
