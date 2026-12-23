// WuWa: changed in 2026 for this version. See CHANGES.md.
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Versions;
using CUE4Parse.UE4.VirtualFileSystem;
using FModel.Extensions;
using FModel.Framework;
using FModel.Services;
using FModel.Settings;

namespace FModel.ViewModels;

public enum ESearchResultMode
{
    /// <summary>Folder tree pruned down to matches, same as plain browsing.</summary>
    Default,
    /// <summary>Flat list of every folder (at any depth under here) whose own name matches —
    /// this is what actually lets you jump straight to e.g. "Role" instead of only seeing an
    /// ancestor folder tagged "match found inside".</summary>
    FoldersOnly,
    /// <summary>Flat list of every file (at any depth under here) that matches, respecting the
    /// category filter.</summary>
    FilesOnly
}

public enum ESearchSortMode
{
    /// <summary>Best/closest match first (exact match, then starts-with, then contains),
    /// ties broken by shortest name then alphabetically.</summary>
    Relevance,
    NameAscending
}

public class TreeItem : ViewModel
{
    private readonly string _header;
    public string Header
    {
        get => _header;
        private init => SetProperty(ref _header, value);
    }

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value) && value)
            {
                SearchText = string.Empty;
                WarmSkeletalMeshHints();
            }
        }
    }

    /// <summary>Kicks off type resolution for every direct subfolder's files as soon as you
    /// browse into this folder, so the skeletal-mesh badge (and anything else keyed off asset
    /// type) is accurate by the time those tiles are on screen instead of staying blank until
    /// you'd otherwise have opened each one individually.</summary>
    private void WarmSkeletalMeshHints()
    {
        foreach (var child in Folders)
        {
            _ = Task.Run(async () =>
            {
                await child.AssetsList.EnsureCategoriesResolvedAsync();
                Application.Current?.Dispatcher.Invoke(() => child.RaisePropertyChanged(nameof(HasSkeletalMeshHint)));
            });
        }
    }

    private string _archive;
    public string Archive
    {
        get => _archive;
        private set => SetProperty(ref _archive, value);
    }

    private string _mountPoint;
    public string MountPoint
    {
        get => _mountPoint;
        private set => SetProperty(ref _mountPoint, value);
    }

    private FPackageFileVersion _version;
    public FPackageFileVersion Version
    {
        get => _version;
        private set => SetProperty(ref _version, value);
    }

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                InvalidateCategoryResolve();
                _combinedEntries = null;
                RaisePropertyChanged(nameof(CombinedEntries));
                RaisePropertyChanged(nameof(HasSearchText));
                if (_filteredFoldersView is ListCollectionView lcv)
                    lcv.CustomSort = BuildFolderSort();
                RefreshFilters();
            }
        }
    }

    /// <summary>Whether this folder (the one currently being browsed) itself has an active
    /// search term typed into it — used to show/hide the folders-vs-files toggle.</summary>
    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);

    private ESearchResultMode _searchResultMode = ESearchResultMode.Default;
    /// <summary>Controls what CombinedEntries shows while there's an active search on this
    /// folder — see ESearchResultMode for what each mode does.</summary>
    public ESearchResultMode SearchResultMode
    {
        get => _searchResultMode;
        set
        {
            if (SetProperty(ref _searchResultMode, value))
            {
                InvalidateCategoryResolve();
                _combinedEntries = null;
                RaisePropertyChanged(nameof(CombinedEntries));
            }
        }
    }

    /// <summary>Search results follow the single explorer sort dropdown: "Default" keeps best-match-first,
    /// anything else sorts the matching folders by name (files use the chosen sort directly).</summary>
    public ESearchSortMode SearchSortMode =>
        UserSettings.Default.ExplorerSortMode == EExplorerSortMode.Default ? ESearchSortMode.Relevance : ESearchSortMode.NameAscending;
    /// <summary>True while there's an active search on this folder AND it's the parent's search
    /// term that pulled this folder in (i.e. it did NOT match by its own name) — so the UI can
    /// show something like "match inside" instead of implying the folder's own name matched.</summary>
    public bool IsDeepMatchOnly => HasActiveParentSearch && !MatchesOwnName;

    public bool HasActiveParentSearch => !string.IsNullOrWhiteSpace(Parent?.SearchText);

    public bool MatchesOwnName
    {
        get
        {
            var search = Parent?.SearchText;
            if (string.IsNullOrWhiteSpace(search)) return true;
            var terms = search.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return terms.Length == 0 || terms.All(x => Header.Contains(x, StringComparison.OrdinalIgnoreCase));
        }
    }

    private EAssetCategory _selectedCategory = EAssetCategory.All;
    public EAssetCategory SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (SetProperty(ref _selectedCategory, value))
            {
                if (value == EAssetCategory.All)
                {
                    RefreshFilters();
                }
                else
                {
                    _ = OnSelectedCategoryChanged();
                }
            }
        }
    }

    /// <summary>True when a category other than "All" is picked and the search box is empty — in that
    /// case the explorer lists every file of that category under this folder, subfolders included.</summary>
    /// <summary>The texture size slider is only offered while the Texture category is picked.</summary>
    public bool IsTextureMode => SelectedCategory == EAssetCategory.Texture;

    /// <summary>Any of the Mesh categories is picked: the 3D previews toggle is offered.</summary>
    public bool IsMeshMode => SelectedCategory.IsOfCategory(EAssetCategory.Mesh);

    /// <summary>The tile size slider is offered in Texture and Mesh mode.</summary>
    public bool IsSizeSliderMode => IsTextureMode || IsMeshMode;

    // ---- 3D mesh previews: rendered up front behind a progress screen so the grid shows finished pictures instead of popping in one by one
    private bool _isRenderingPreviews;
    public bool IsRenderingPreviews
    {
        get => _isRenderingPreviews;
        private set => SetProperty(ref _isRenderingPreviews, value);
    }

    private int _previewProgressTotal;
    public int PreviewProgressTotal
    {
        get => _previewProgressTotal;
        private set => SetProperty(ref _previewProgressTotal, value);
    }

    private int _previewProgressDone;
    public int PreviewProgressDone
    {
        get => _previewProgressDone;
        private set
        {
            if (SetProperty(ref _previewProgressDone, value))
                RaisePropertyChanged(nameof(PreviewProgressText));
        }
    }

    public string PreviewProgressText => $"Rendering 3D previews… {PreviewProgressDone:N0} / {PreviewProgressTotal:N0}";

    private CancellationTokenSource _previewPassCts;
    private bool _previewPassDismissed;     // the user pressed "Show now": don't pop the progress screen up again by itself
    private int _appliedPreviewSettings = -1; // MeshThumbnail.SettingsVersion the pictures of this folder were drawn with

    private static bool IsMeshFile(GameFileViewModel f) => f.AssetCategory is EAssetCategory.StaticMesh or EAssetCategory.SkeletalMesh;

    /// <summary>"Show now": stop rendering and show what is finished; the rest keep the normal icon.</summary>
    public void CancelMeshPreviewPass()
    {
        _previewPassDismissed = true;
        _previewPassCts?.Cancel();
    }

    /// <summary>Quality or angle changed since this folder's pictures were drawn: throw them away so they are drawn again.</summary>
    private void ApplyPreviewSettingsVersion()
    {
        if (_appliedPreviewSettings == MeshThumbnail.SettingsVersion) return;
        _appliedPreviewSettings = MeshThumbnail.SettingsVersion;

        foreach (var file in AssetsList.Assets)
            if (IsMeshFile(file)) file.ResetPreview();
        if (_lastFlatFiles != null)
            foreach (var file in _lastFlatFiles)
                if (IsMeshFile(file)) file.ResetPreview();
    }

    /// <summary>3D previews are drawn only for the tiles on screen (GameFileViewModel + MeshThumbnail's queue), never for the whole
    /// list up front. This only throws away pictures drawn with older quality / angle settings and asks the tiles on screen again.
    /// Safe to call from anywhere, any number of times.</summary>
    public async Task RunMeshPreviewPassAsync(bool restart = false)
    {
        if (!IsMeshMode || !UserSettings.Default.MeshPreviewEnabled) return;

        await Application.Current.Dispatcher.InvokeAsync(ApplyPreviewSettingsVersion);
        MeshThumbnail.RequestVisibleRefresh();
    }

    /// <summary>The "3D previews" toggle was switched: draw them (on) or go back to the normal icons (off).</summary>
    public void RestartMeshPreviews()
    {
        _previewPassDismissed = false;
        _previewPassCts?.Cancel();

        _appliedPreviewSettings = MeshThumbnail.SettingsVersion;
        foreach (var file in AssetsList.Assets)
            if (IsMeshFile(file)) file.ResetPreview();
        if (_lastFlatFiles != null)
            foreach (var file in _lastFlatFiles)
                if (IsMeshFile(file)) file.ResetPreview();

        if (UserSettings.Default.MeshPreviewEnabled)
            _ = RunMeshPreviewPassAsync(restart: true);
    }

    private List<GameFileViewModel> _lastFlatFiles;

    /// <summary>Throw away the small previews of this folder so they decode again at the bigger size.</summary>
    public void ReloadPreviews()
    {
        foreach (var file in AssetsList.Assets)
            file.ResetPreview();
        if (_lastFlatFiles != null)
            foreach (var file in _lastFlatFiles) file.ResetPreview();
        RebuildCombinedEntries();
    }

    public bool IsBrowsingCategory => !HasSearchText && SelectedCategory != EAssetCategory.All;

    public string PathAtThisPoint { get; }
    public AssetsListViewModel AssetsList { get; } = new();

    /// <summary>True when this folder directly contains an asset actually resolved as a
    /// SkeletalMesh — a Skeleton asset is a different thing and doesn't count here. This relies
    /// on each file's type having already been resolved (happens as thumbnails/details load for
    /// that file), so it may take a moment to light up rather than being instant.</summary>
    public bool HasSkeletalMeshHint => AssetsList.Assets.Any(a => a.AssetCategory == EAssetCategory.SkeletalMesh);
    public RangeObservableCollection<TreeItem> Folders { get; } = [];

    private ICollectionView? _filteredFoldersView;
    public ICollectionView? FilteredFoldersView
    {
        get
        {
            if (_filteredFoldersView == null)
            {
                var lcv = new ListCollectionView(Folders)
                {
                    Filter = e => ItemFilter(e, SearchText.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
                };
                lcv.CustomSort = BuildFolderSort();
                _filteredFoldersView = lcv;
            }
            return _filteredFoldersView;
        }
    }

    /// <summary>Sort used everywhere the folder tree/CombinedEntries is shown. Always returns a
    /// real comparer (never null) so we're never depending on ListCollectionView's SortDescriptions
    /// fallback — that fallback is what silently stopped applying to plain browsing after the
    /// search-sort feature was added, since assigning CustomSort at all (even null) changes how
    /// the view resolves ordering going forward.</summary>
    private IComparer BuildFolderSort()
    {
        return Comparer<object>.Create((x, y) =>
        {
            if (x is not TreeItem a || y is not TreeItem b) return 0;
            if (HasSearchText && SearchSortMode == ESearchSortMode.Relevance)
                return CompareByRelevance(a.Header, b.Header);
            return string.Compare(a.Header, b.Header, StringComparison.OrdinalIgnoreCase);
        });
    }

    /// <summary>Lower is "better" — exact match, then starts-with, then contains, then
    /// (for AND-of-multiple-terms matches that aren't a literal substring) everything else.</summary>
    private int RelevanceScore(string name)
    {
        var search = SearchText.Trim();
        if (search.Length == 0) return 3;

        var idx = name.IndexOf(search, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return 3; // matched only via multi-word AND, not as one literal substring
        if (idx == 0 && name.Length == search.Length) return 0; // exact
        if (idx == 0) return 1; // starts with
        return 2; // contains it somewhere in the middle/end
    }

    private int CompareByRelevance(string aName, string bName)
    {
        var aScore = RelevanceScore(aName);
        var bScore = RelevanceScore(bName);
        if (aScore != bScore) return aScore.CompareTo(bScore);
        if (aName.Length != bName.Length) return aName.Length.CompareTo(bName.Length);
        return string.Compare(aName, bName, StringComparison.OrdinalIgnoreCase);
    }

    private CompositeCollection _combinedEntries;
    private int _combinedSortVersion;

    /// <summary>Re-sorts this folder's listing after the explorer sort mode changed.</summary>
    public void RefreshSort()
    {
        AssetsList.RefreshSort();
        _combinedSortVersion = ExplorerSort.Version;
        if (_filteredFoldersView is ListCollectionView lcv)
            lcv.CustomSort = BuildFolderSort();
        RebuildCombinedEntries();
    }

    public CompositeCollection CombinedEntries
    {
        get
        {
            if (_combinedSortVersion != ExplorerSort.Version)
            {
                _combinedSortVersion = ExplorerSort.Version;
                _combinedEntries = null;
            }

            if (_combinedEntries == null)
            {
                void CreateCombinedEntries()
                {
                    // Category picked (Texture, Animation, ...) with nothing typed in the search box:
                    // show every matching file from this folder AND all its subfolders as one flat list,
                    // exactly like the "Files" search mode does, instead of only this folder's direct files.
                    var browsingCategory = IsBrowsingCategory;

                    if ((HasSearchText && SearchResultMode == ESearchResultMode.FilesOnly) || browsingCategory)
                    {
                        // Flat list of the actual matching files, recursively from this folder
                        // down — never reaching outside this folder into the rest of the loaded
                        // archive. Respects the category filter (Mesh/Texture/etc), unlike the
                        // old version of this mode which ignored it entirely.
                        var terms = HasSearchText ? SearchText.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
                        var candidates = new List<GameFileViewModel>();
                        CollectMatchingFiles(this, terms, candidates);

                        List<GameFileViewModel> visible;
                        if (SelectedCategory == EAssetCategory.All)
                        {
                            visible = candidates;
                        }
                        else
                        {
                            // Category isn't resolved for most files until something actually
                            // looks at them, so kick off resolution for the whole candidate set
                            // and refresh once it lands — meanwhile only show what's already
                            // known to match so unresolved items don't flash in as false hits.
                            BeginCategoryResolve(candidates);
                            visible = candidates
                                .Where(c => c.Resolved.HasFlag(EResolveCompute.Category) && c.AssetCategory.IsOfCategory(SelectedCategory))
                                .ToList();
                        }

                        _lastFlatFiles = visible;
                        if (IsMeshMode && UserSettings.Default.MeshPreviewEnabled)
                            _ = Application.Current.Dispatcher.BeginInvoke(() => { _ = RunMeshPreviewPassAsync(); });
                        if (ExplorerSort.IsActive)
                            visible.Sort(ExplorerSort.Compare);
                        else if (browsingCategory)
                            visible.Sort((a, b) => string.Compare(a.Asset.Path, b.Asset.Path, StringComparison.OrdinalIgnoreCase)); // keeps files grouped by folder
                        else
                            SortSearchResults(visible, f => f.Asset.Name);
                        _combinedEntries = new CompositeCollection { new CollectionContainer { Collection = visible } };
                        return;
                    }

                    if (HasSearchText && SearchResultMode == ESearchResultMode.FoldersOnly)
                    {
                        // Flat list of every folder (at any depth under here) whose OWN name
                        // matches — this is the actual fix for "I searched Role and it's buried
                        // three levels down": you get the Role folder itself in the list, not
                        // just a top-level ancestor saying "match found inside".
                        var terms = SearchText.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        var matches = new List<TreeItem>();
                        CollectMatchingFolders(this, terms, matches);
                        SortSearchResults(matches, f => f.Header);
                        _combinedEntries = new CompositeCollection { new CollectionContainer { Collection = matches } };
                        return;
                    }

                    // Scoped mode (used whether searching or just browsing): only ever shows
                    // this folder's own direct children, plus subfolders that contain a match
                    // within UserSettings.Default.SearchSubfolderDepth levels down. Never reaches
                    // outside this folder into the rest of the loaded archive.
                    _combinedEntries = new CompositeCollection
                    {
                        new CollectionContainer { Collection = FilteredFoldersView },
                        new CollectionContainer { Collection = AssetsList.AssetsView }
                    };
                }

                if (!Application.Current.Dispatcher.CheckAccess())
                {
                    Application.Current.Dispatcher.Invoke(CreateCombinedEntries);
                }
                else
                {
                    CreateCombinedEntries();
                }
            }
            return _combinedEntries;
        }
    }

    public TreeItem Parent { get; init; }
    public int Depth => Parent?.Depth + 1 ?? 0;
    public Thickness Indent => new(Depth * 16, 0, 0, 0); // For folder tree indentation

    /// <summary>The top-level ancestor of this folder (walks up until there's no more parent).</summary>
    public TreeItem Root
    {
        get
        {
            var current = this;
            while (current.Parent != null) current = current.Parent;
            return current;
        }
    }

    public TreeItem(string header, GameFile entry, string pathHere)
    {
        Header = header;
        if (entry is VfsEntry vfsEntry)
        {
            Archive = vfsEntry.Vfs.Name;
            MountPoint = vfsEntry.Vfs.MountPoint;
            Version = vfsEntry.Vfs.Ver;
        }
        PathAtThisPoint = pathHere;

        AssetsList.AssetsView.Filter = o => ItemFilter(o, SearchText.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private void RefreshFilters()
    {
        AssetsList.AssetsView.Refresh();
        FilteredFoldersView?.Refresh();

        // Children don't observe our SearchText directly, so nudge them to re-evaluate the
        // match-state properties the folder tiles/rows bind to for highlighting.
        foreach (var child in Folders)
        {
            child.RaisePropertyChanged(nameof(MatchesOwnName));
            child.RaisePropertyChanged(nameof(HasActiveParentSearch));
            child.RaisePropertyChanged(nameof(IsDeepMatchOnly));
        }
    }

    private void SortSearchResults<T>(List<T> items, Func<T, string> nameSelector)
    {
        if (SearchSortMode == ESearchSortMode.NameAscending)
        {
            items.Sort((a, b) => string.Compare(nameSelector(a), nameSelector(b), StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            items.Sort((a, b) => CompareByRelevance(nameSelector(a), nameSelector(b)));
        }
    }

    private static void CollectMatchingFiles(TreeItem folder, string[] terms, List<GameFileViewModel> results)
    {
        foreach (var asset in folder.AssetsList.Assets)
        {
            if (terms.Length == 0 || terms.All(x => asset.Asset.Name.Contains(x, StringComparison.OrdinalIgnoreCase)))
                results.Add(asset);
        }

        foreach (var subFolder in folder.Folders)
            CollectMatchingFiles(subFolder, terms, results);
    }

    private bool _isResolvingCategory;
    /// <summary>True while category info for the flat category view is still being loaded (drives the progress bar).</summary>
    public bool IsResolvingCategory
    {
        get => _isResolvingCategory;
        private set => SetProperty(ref _isResolvingCategory, value);
    }

    private int _categoryProgressTotal;
    public int CategoryProgressTotal
    {
        get => _categoryProgressTotal;
        private set => SetProperty(ref _categoryProgressTotal, value);
    }

    private int _categoryProgressDone;
    public int CategoryProgressDone
    {
        get => _categoryProgressDone;
        private set
        {
            if (SetProperty(ref _categoryProgressDone, value))
                RaisePropertyChanged(nameof(CategoryProgressText));
        }
    }

    public string CategoryProgressText => $"Loading {SelectedCategory}… {CategoryProgressDone:N0} / {CategoryProgressTotal:N0}";

    private readonly object _resolveLock = new();
    private int _resolveVersion;           // bumped whenever what we're resolving for (category/search) changes
    private int _runningResolveVersion = -1; // version of the resolve run in flight, -1 when idle

    private void InvalidateCategoryResolve()
    {
        lock (_resolveLock) _resolveVersion++;
    }

    private void RebuildCombinedEntries()
    {
        _combinedEntries = null;
        RaisePropertyChanged(nameof(CombinedEntries));
    }

    private void BeginCategoryResolve(List<GameFileViewModel> candidates)
    {
        int version;
        lock (_resolveLock)
        {
            version = _resolveVersion;
            if (_runningResolveVersion == version) return; // this request is already being resolved
            _runningResolveVersion = version;
        }

        _ = ResolveCategoriesAsync(candidates, version);
    }

    /// <summary>Resolving a file's category means loading its package, so over a big folder tree this is
    /// throttled and the list is refreshed progressively — results show up as they're found instead of
    /// the UI waiting for (or choking on) the whole archive at once.</summary>
    private async Task ResolveCategoriesAsync(List<GameFileViewModel> candidates, int version)
    {
        var newlyResolved = 0;
        try
        {
            var unresolved = candidates.Where(c => !c.Resolved.HasFlag(EResolveCompute.Category)).ToArray();
            if (unresolved.Length == 0) return;

            // show a progress bar while loading; the list itself is only rebuilt once at the end so it doesn't flicker
            Application.Current.Dispatcher.Invoke(() =>
            {
                CategoryProgressDone = 0;
                CategoryProgressTotal = unresolved.Length;
                RaisePropertyChanged(nameof(CategoryProgressText));
                IsResolvingCategory = true;
            });

            using var gate = new SemaphoreSlim(Math.Max(2, Environment.ProcessorCount));
            var done = 0;

            await Task.WhenAll(unresolved.Select(async c =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    lock (_resolveLock)
                    {
                        if (_resolveVersion != version) return; // user changed category/search meanwhile
                    }

                    await c.ResolveAsync(EResolveCompute.Category).ConfigureAwait(false);
                    if (c.Resolved.HasFlag(EResolveCompute.Category))
                        Interlocked.Increment(ref newlyResolved);
                }
                catch
                {
                    // a file that can't be resolved just never matches a category
                }
                finally
                {
                    gate.Release();
                }

                var d = Interlocked.Increment(ref done);
                if (d % 25 == 0 || d == unresolved.Length)
                {
                    bool current;
                    lock (_resolveLock) current = _resolveVersion == version;
                    if (current) Application.Current.Dispatcher.BeginInvoke(() => CategoryProgressDone = d);
                }
            }));
        }
        finally
        {
            bool current;
            lock (_resolveLock)
            {
                if (_runningResolveVersion == version) _runningResolveVersion = -1;
                current = _resolveVersion == version;
            }

            Application.Current.Dispatcher.Invoke(() =>
            {
                lock (_resolveLock)
                {
                    // a newer request owns the progress bar now
                    if (_runningResolveVersion == -1 || _resolveVersion == version) IsResolvingCategory = false;
                }

                // only refresh if something actually changed, otherwise a file that never resolves would loop forever
                if (current && newlyResolved > 0) RebuildCombinedEntries();

                if (current && IsMeshMode && UserSettings.Default.MeshPreviewEnabled)
                    _ = RunMeshPreviewPassAsync(); // all categories are known now: draw the 3D previews
            });
        }
    }

    private static void CollectMatchingFolders(TreeItem folder, string[] terms, List<TreeItem> results)
    {
        foreach (var subFolder in folder.Folders)
        {
            if (terms.Length == 0 || terms.All(x => subFolder.Header.Contains(x, StringComparison.OrdinalIgnoreCase)))
                results.Add(subFolder);

            CollectMatchingFolders(subFolder, terms, results);
        }
    }

    private bool ItemFilter(object item, IEnumerable<string> filters)
    {
        var f = filters.ToArray();
        switch (item)
        {
            case GameFileViewModel entry:
            {
                bool matchesSearch = f.Length == 0 || f.All(x => entry.Asset.Name.Contains(x, StringComparison.OrdinalIgnoreCase));
                bool matchesCategory = SelectedCategory == EAssetCategory.All || entry.AssetCategory.IsOfCategory(SelectedCategory);

                return matchesSearch && matchesCategory;
            }
            case TreeItem folder:
            {
                bool matchesSearch = f.Length == 0 || f.All(x => folder.Header.Contains(x, StringComparison.OrdinalIgnoreCase));
                bool matchesCategory = SelectedCategory == EAssetCategory.All;

                if (!matchesSearch && f.Length > 0 && UserSettings.Default.SearchSubfolderDepth > 0)
                {
                    // A match deeper inside this folder should still keep it visible,
                    // instead of forcing manual navigation into each subfolder.
                    matchesSearch = FolderMatchesWithinDepth(folder, f, UserSettings.Default.SearchSubfolderDepth);
                }

                return matchesSearch && matchesCategory;
            }
        }
        return false;
    }

    private static bool FolderMatchesWithinDepth(TreeItem folder, string[] filters, int depthRemaining)
    {
        if (depthRemaining <= 0) return false;

        foreach (var asset in folder.AssetsList.Assets)
        {
            if (filters.All(x => asset.Asset.Name.Contains(x, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        foreach (var subFolder in folder.Folders)
        {
            if (filters.All(x => subFolder.Header.Contains(x, StringComparison.OrdinalIgnoreCase)))
                return true;

            if (FolderMatchesWithinDepth(subFolder, filters, depthRemaining - 1))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Expands/selects this folder in the left navigation tree — same "walk into the first
    /// single-child chain" behavior as pressing Enter always had. If this tile was only shown
    /// because it's a deep match (i.e. IsDeepMatchOnly — it didn't match the search by its own
    /// name), jump straight to the actual matching descendant instead of just entering this
    /// folder and leaving you to keep digging.
    /// </summary>
    public void NavigateInto()
    {
        var target = IsDeepMatchOnly ? ResolveDeepMatchTarget() : this;

        // the folder tree is upstream's flat FolderTree now: expand through AssetsFolderViewModel, select through MainWindow
        var folders = ApplicationService.ApplicationView.CUE4Parse.AssetsFolder;
        folders.Reveal(target);

        var childFolder = target;
        while (childFolder.Folders.Count == 1 && childFolder.AssetsList.Assets.Count == 0)
        {
            folders.Expand(childFolder);
            childFolder = childFolder.Folders[0];
        }

        folders.Expand(childFolder);
        MainWindow.Instance.SelectFolder(childFolder);
    }

    /// <summary>Closest (shallowest) descendant that the search actually matched — either a
    /// folder whose own name matches, or the folder directly containing a matching asset. This
    /// is the spot "match found inside" was pointing at.</summary>
    private TreeItem ResolveDeepMatchTarget()
    {
        var terms = Parent?.SearchText?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (terms.Length == 0) return this;

        var queue = new Queue<TreeItem>();
        queue.Enqueue(this);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();

            // an asset directly in this folder matching by name means this folder itself
            // is as close as we can get to the actual hit
            if (current.AssetsList.Assets.Any(a => terms.All(x => a.Asset.Name.Contains(x, StringComparison.OrdinalIgnoreCase))))
                return current;

            foreach (var child in current.Folders)
            {
                if (terms.All(x => child.Header.Contains(x, StringComparison.OrdinalIgnoreCase)))
                    return child;
                queue.Enqueue(child);
            }
        }

        return this; // nothing matched anywhere — shouldn't normally happen for a tile that was shown as a deep match
    }

    private async Task OnSelectedCategoryChanged()
    {
        InvalidateCategoryResolve();
        RaisePropertyChanged(nameof(IsBrowsingCategory));
        RaisePropertyChanged(nameof(IsTextureMode));
        RaisePropertyChanged(nameof(IsMeshMode));
        RaisePropertyChanged(nameof(IsSizeSliderMode));
        if (IsSelected) ExplorerTile.Instance.SetModes(IsSizeSliderMode, IsTextureMode);

        _previewPassDismissed = false;
        IsResolvingCategory = false;
        RaisePropertyChanged(nameof(CategoryProgressText));
        RebuildCombinedEntries();
        RefreshFilters();

        if (IsBrowsingCategory)
        {
            // the flat view resolves its own candidates; if they are all known already, go straight to the 3D previews
            if (IsMeshMode && UserSettings.Default.MeshPreviewEnabled) _ = RunMeshPreviewPassAsync();
            return;
        }

        await Task.WhenAll(AssetsList.Assets.Select(asset => asset.ResolveAsync(EResolveCompute.Category)));
        RebuildCombinedEntries();
        RefreshFilters();
    }

    public override string ToString() => $"{Header} | {Folders.Count} Folders | {AssetsList.Assets.Count} Files";
}

public class AssetsFolderViewModel : ViewModel
{
    public RangeObservableCollection<TreeItem> Folders { get; } = [];
    public RangeObservableCollection<TreeItem> VisibleFolders { get; } = [];

    private TreeItem? _selectedFolder;
    public TreeItem? SelectedFolder
    {
        get => _selectedFolder;
        set
        {
            var previous = _selectedFolder;
            if (!SetProperty(ref _selectedFolder, value))
                return;

            previous?.IsSelected = false;
            value?.IsSelected = true;
        }
    }

    public void Clear()
    {
        SelectedFolder = null;
        VisibleFolders.Clear();
        Folders.Clear();
    }

    public void CollapseAll()
    {
        static void CollapseChildren(TreeItem folder)
        {
            folder.IsExpanded = false;
            foreach (var child in folder.Folders)
            {
                CollapseChildren(child);
            }
        }

        var selected = SelectedFolder;
        while (selected?.Parent != null)
            selected = selected.Parent;

        foreach (var folder in Folders)
        {
            CollapseChildren(folder);
        }

        SelectedFolder = selected;
        for (var i = VisibleFolders.Count - 1; i >= 0; i--)
        {
            if (VisibleFolders[i].Parent != null)
            {
                VisibleFolders.RemoveAt(i);
            }
        }
    }

    public void Expand(TreeItem folder)
    {
        if (folder.Folders.Count == 0)
            return;

        var index = VisibleFolders.IndexOf(folder);
        if (index < 0)
            return;

        if (index + 1 < VisibleFolders.Count && ReferenceEquals(VisibleFolders[index + 1].Parent, folder))
        {
            folder.IsExpanded = true;
            return;
        }

        foreach (var child in EnumerateVisibleChildren(folder))
        {
            VisibleFolders.Insert(++index, child);
        }

        folder.IsExpanded = true;
    }

    public void Collapse(TreeItem folder)
    {
        if (!folder.IsExpanded)
            return;

        var index = VisibleFolders.IndexOf(folder);
        if (index < 0)
            return;

        var selected = SelectedFolder;
        var start = index + 1;
        var count = 0;
        while (start + count < VisibleFolders.Count && VisibleFolders[start + count].Depth > folder.Depth)
            count++;

        if (selected != null && IsDescendantOf(selected, folder))
        {
            SelectedFolder = folder;
        }

        for (var i = start + count - 1; i >= start; i--)
        {
            VisibleFolders.RemoveAt(i);
        }

        folder.IsExpanded = false;
    }

    public void Toggle(TreeItem folder)
    {
        if (folder.IsExpanded)
        {
            Collapse(folder);
        }
        else
        {
            Expand(folder);
        }
    }

    public void Reveal(TreeItem folder)
    {
        var parents = new Stack<TreeItem>();

        for (var parent = folder.Parent; parent != null; parent = parent.Parent)
            parents.Push(parent);

        while (parents.Count > 0)
            Expand(parents.Pop());

        SelectedFolder = folder;
    }

    private static bool IsDescendantOf(TreeItem item, TreeItem parent)
    {
        for (var current = item.Parent; current != null; current = current.Parent)
        {
            if (ReferenceEquals(current, parent))
                return true;
        }

        return false;
    }

    private static IEnumerable<TreeItem> EnumerateVisibleChildren(TreeItem folder)
    {
        foreach (var child in folder.Folders)
        {
            yield return child;

            if (!child.IsExpanded)
                continue;

            foreach (var descendant in EnumerateVisibleChildren(child))
            {
                yield return descendant;
            }
        }
    }

    private static void SortFolders(RangeObservableCollection<TreeItem> folders)
    {
        if (folders.Count > 1)
        {
            folders.ReplaceRange([.. folders.OrderBy(x => x.Header, StringComparer.OrdinalIgnoreCase)]);
        }

        foreach (var folder in folders)
        {
            SortFolders(folder.Folders);
        }
    }

    public void BulkPopulate(IReadOnlyCollection<GameFile> entries)
    {
        if (entries == null || entries.Count == 0)
            return;

        Application.Current.Dispatcher.Invoke(() =>
        {
            var treeItems = new RangeObservableCollection<TreeItem>();
            treeItems.SetSuppressionState(true);

            static TreeItem FindByHeaderOrNull(IReadOnlyList<TreeItem> list, string header)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i].Header == header)
                        return list[i];
                }

                return null;
            }

            foreach (var entry in entries)
            {
                TreeItem lastNode = null;
                TreeItem parentItem = null;

                var folders = entry.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var builder = new StringBuilder(64);
                var parentNode = treeItems;

                if (folders.Length <= 1)
                {
                    var rootNode = FindByHeaderOrNull(treeItems, "Content");
                    if (rootNode == null)
                    {
                        rootNode = new TreeItem("Content", entry, "Content")
                        {
                            Parent = null
                        };

                        rootNode.Folders.SetSuppressionState(true);
                        rootNode.AssetsList.Assets.SetSuppressionState(true);
                        treeItems.Add(rootNode);
                    }

                    rootNode.AssetsList.Add(entry);
                    continue;
                }

                for (var i = 0; i < folders.Length - 1; i++)
                {
                    var folder = folders[i];
                    builder.Append(folder).Append('/');
                    lastNode = FindByHeaderOrNull(parentNode, folder);

                    if (lastNode == null)
                    {
                        var nodePath = builder.ToString();
                        lastNode = new TreeItem(folder, entry, nodePath[..^1])
                        {
                            Parent = parentItem
                        };
                        lastNode.Folders.SetSuppressionState(true);
                        lastNode.AssetsList.Assets.SetSuppressionState(true);
                        parentNode.Add(lastNode);
                    }

                    parentItem = lastNode;
                    parentNode = lastNode.Folders;
                }

                lastNode?.AssetsList.Add(entry);
            }

            SortFolders(treeItems);

            Folders.AddRange(treeItems);
            VisibleFolders.AddRange(treeItems);

            if (treeItems.Count > 0)
            {
                var projectName = ApplicationService.ApplicationView.CUE4Parse.Provider.ProjectName;
                SelectedFolder = treeItems.FirstOrDefault(x => x.Header.Equals(projectName, StringComparison.OrdinalIgnoreCase)) ?? treeItems[0];
            }

            ApplicationService.ApplicationView.CUE4Parse.SearchVm.ChangeCollection(entries);

            foreach (var folder in Folders)
                InvokeOnCollectionChanged(folder);

            static void InvokeOnCollectionChanged(TreeItem item)
            {
                item.Folders.SetSuppressionState(false);
                item.AssetsList.Assets.SetSuppressionState(false);

                if (item.Folders.Count != 0)
                {
                    item.Folders.InvokeOnCollectionChanged();

                    foreach (var folderItem in item.Folders)
                        InvokeOnCollectionChanged(folderItem);
                }

                if (item.AssetsList.Assets.Count != 0)
                    item.AssetsList.Assets.InvokeOnCollectionChanged();
            }
        });
    }
}
