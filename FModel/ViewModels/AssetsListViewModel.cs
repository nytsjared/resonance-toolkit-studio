using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Data;
using CUE4Parse.FileProvider.Objects;
using FModel.Framework;
using FModel.Settings;

namespace FModel.ViewModels;

public class AssetsListViewModel
{
    public RangeObservableCollection<GameFileViewModel> Assets { get; } = [];

    private ICollectionView _assetsView;
    private int _sortVersion;
    public ICollectionView AssetsView
    {
        get
        {
            if (_assetsView == null)
            {
                _assetsView = new ListCollectionView(Assets)
                {
                    CustomSort = new AssetTypePriorityComparer()
                };
                _sortVersion = ExplorerSort.Version;
                _ = EnsureCategoriesResolvedAsync();
            }
            else if (_sortVersion != ExplorerSort.Version)
            {
                RefreshSort(); // sort mode changed while this folder wasn't on screen
            }
            return _assetsView;
        }
    }

    public void RefreshSort()
    {
        _sortVersion = ExplorerSort.Version;
        _assetsView?.Refresh();
    }

    private Task _categoryResolveTask;

    /// <summary>Textures and Meshes get resolved eagerly (once, on first display) so the
    /// "always on top" sort has real category data instead of the "All" default. Also used to
    /// pre-warm a folder's file types before the folder itself is opened (e.g. for the
    /// skeletal-mesh badge on its tile) — safe to call repeatedly, it only actually resolves
    /// once and every caller gets the same awaitable.</summary>
    public Task EnsureCategoriesResolvedAsync() => _categoryResolveTask ??= ResolvePriorityCategoriesAsync();

    private async Task ResolvePriorityCategoriesAsync()
    {
        await Task.WhenAll(Assets.Select(static a => a.ResolveAsync(EResolveCompute.Category)));
        _assetsView?.Refresh();
    }

    public void Add(GameFile gameFile) => Assets.Add(new GameFileViewModel(gameFile));
}

file sealed class AssetTypePriorityComparer : System.Collections.IComparer
{
    private static int PriorityOf(EAssetCategory category)
    {
        if (category == EAssetCategory.Texture) return 0;
        if (category >= EAssetCategory.Mesh && category < EAssetCategory.Texture) return 0; // Mesh + StaticMesh/SkeletalMesh/etc.
        return 1;
    }

    public int Compare(object x, object y)
    {
        if (x is not GameFileViewModel a || y is not GameFileViewModel b) return 0;

        if (ExplorerSort.IsActive) return ExplorerSort.Compare(a, b);

        var priorityCompare = PriorityOf(a.AssetCategory).CompareTo(PriorityOf(b.AssetCategory));
        return priorityCompare != 0 ? priorityCompare : string.Compare(a.Asset.Path, b.Asset.Path, System.StringComparison.OrdinalIgnoreCase);
    }
}
