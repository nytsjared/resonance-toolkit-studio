using System.ComponentModel;
using FModel.Framework;
using FModel.Settings;

namespace FModel.ViewModels;

/// <summary>Size of the file tiles in the grid explorer. Normally 128px; in texture mode, with the size
/// slider turned on, it follows the slider so textures can be inspected bigger.</summary>
public sealed class ExplorerTile : ViewModel
{
    public const double DefaultSize = 128;
    public const double MinSize = 96;
    public const double MaxSize = 512;

    public static ExplorerTile Instance { get; } = new();

    private bool _textureMode;
    private bool _sliderMode;

    private ExplorerTile()
    {
        UserSettings.Default.PropertyChanged += OnSettingsChanged;
    }

    private void OnSettingsChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UserSettings.TextureTileSize))
            Refresh();
    }

    /// <summary>Called when the explorer switches category. <paramref name="sliderMode"/>: the size slider applies (Texture or Mesh);
    /// <paramref name="textureMode"/>: previews are decoded textures, so they get decoded sharper for bigger tiles.</summary>
    public void SetModes(bool sliderMode, bool textureMode)
    {
        var before = PreviewDecodeSize;
        _sliderMode = sliderMode;
        _textureMode = textureMode;
        Refresh(before);
    }

    private double _size = DefaultSize;
    public double Size
    {
        get => _size;
        private set
        {
            if (!SetProperty(ref _size, value)) return;
            RaisePropertyChanged(nameof(TileHeight));
            RaisePropertyChanged(nameof(ItemSize));
        }
    }

    /// <summary>Cell size handed to the wrap panel: the tile plus the item margin (5+5) and border (1.5+1.5). Without an explicit
    /// size the panel keeps the size of the first tile it measured, so enlarged tiles were cut off.</summary>
    public System.Windows.Size ItemSize => new(Size + 13, TileHeight + 13);

    /// <summary>Preview area is square, the name/details area below it keeps its 64px.</summary>
    public double TileHeight => Size + 64;

    /// <summary>Previews are decoded sharper once tiles get clearly bigger than normal (256px, then 512px), otherwise enlarged tiles
    /// would be blurry. Normal-size tiles stay at 128px so big folders don't eat memory.</summary>
    public int PreviewDecodeSize => !_textureMode || Size <= 160 ? 128 : Size <= 256 ? 256 : 512;

    /// <summary>Raised when <see cref="PreviewDecodeSize"/> changes, so already decoded previews can be decoded again.</summary>
    public event System.Action PreviewQualityChanged;

    private void Refresh(int? decodeSizeBefore = null)
    {
        var before = decodeSizeBefore ?? PreviewDecodeSize;
        Size = _sliderMode
            ? System.Math.Clamp(UserSettings.Default.TextureTileSize, MinSize, MaxSize)
            : DefaultSize;
        if (before != PreviewDecodeSize) PreviewQualityChanged?.Invoke();
    }
}
