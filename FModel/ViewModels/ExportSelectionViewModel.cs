using FModel.Framework;

namespace FModel.ViewModels;

/// <summary>
/// Backs the tick marks shown directly in the right-click "Export" panel (folders and files).
/// The user ticks whichever types they want, then hits the single "Export" item at the bottom
/// of the same panel — no separate submenu navigation, no confirmation window.
/// Selections persist between menu openings so repeat exports don't need re-ticking.
/// </summary>
public class ExportSelectionViewModel : ViewModel
{
    public static ExportSelectionViewModel Instance { get; } = new();

    private ExportSelectionViewModel() { }

    public bool Data
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            RaisePropertyChanged(nameof(HasAnySelected));
        }
    }

    public bool EmbeddedFiles
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            RaisePropertyChanged(nameof(HasAnySelected));
        }
    }

    public bool Properties
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            RaisePropertyChanged(nameof(HasAnySelected));
        }
    }

    public bool Textures
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            RaisePropertyChanged(nameof(HasAnySelected));
        }
    }

    public bool Models
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            RaisePropertyChanged(nameof(HasAnySelected));
        }
    }

    public bool Worlds
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            RaisePropertyChanged(nameof(HasAnySelected));
        }
    }

    public bool Animations
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            RaisePropertyChanged(nameof(HasAnySelected));
        }
    }

    public bool Audio
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            RaisePropertyChanged(nameof(HasAnySelected));
        }
    }

    public bool Code
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            RaisePropertyChanged(nameof(HasAnySelected));
        }
    }

    /// <summary>WuWa: also run the chain export (the package and everything it references, WuwaChainExport.cs).</summary>
    public bool Chain
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            RaisePropertyChanged(nameof(HasAnySelected));
        }
    }

    public bool HasAnySelected => Data || EmbeddedFiles || Properties || Textures || Models || Worlds || Animations || Audio || Code || Chain;
}
