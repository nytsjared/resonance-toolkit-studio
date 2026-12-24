// Resonance Toolkit: Studio - the short tour of a page: the page is dimmed, one part of it stays bright, and a card beside it says what it is for.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ResonanceStudio.Views;

/// <summary>One stop of the tour. <paramref name="At"/>: names of the parts it points at; the first one on show counts.</summary>
public sealed record Hint(string Title, string Text, params string[] At);

public sealed class PageHints : Grid
{
    private const double Gap = 14, CardWidth = 380, Edge = 12;

    /// <summary>What every page tells a user who opens it for the first time.</summary>
    public static readonly IReadOnlyDictionary<WuwaStudio.Mode, Hint[]> Pages = new Dictionary<WuwaStudio.Mode, Hint[]>
    {
        [WuwaStudio.Mode.Characters] = new[]
        {
            new Hint("Pick a group", "Characters, monsters, NPCs, weapons, vehicles and more. The very first time, the list is built from the game files: give it a minute.", "SourceList"),
            new Hint("Pick what to export", "Click a picture. Hold Ctrl or Shift to pick several. Know the name? Type it in the search box above.", "TileList", "EmptyPanel"),
            new Hint("Have a look at it", "Drag to turn the model, use the wheel to zoom. If it has skins, you choose one under Version, below the name.", "BigFrame"),
            new Hint("Press Export", "The options show up here once something is picked. They are fine as they are for a first try. All animations is the slow one: tick it only if you want to animate.", "ExportBlock"),
            new Hint("Keep going meanwhile", "Pick the next one and press Export again: exports wait in this queue and run one after another. Open it to see the progress, to stop one, or to open its folder.", "QueueButton"),
        },
        [WuwaStudio.Mode.WorldAssets] = new[]
        {
            new Hint("Pick a region", "Stay on All regions, or see only what belongs to one part of the world. Common is used everywhere.", "RegionCombo"),
            new Hint("Pick a kind", "Buildings, props, plants, rocks and more, sorted by what they are for.", "GroupTree"),
            new Hint("Pick the objects", "Click a picture. Hold Ctrl or Shift to pick several. The search box above finds them by name.", "TileList", "EmptyPanel"),
            new Hint("Press Export", "Every object comes with its materials and textures. For a whole area with everything in its place, use Map export instead.", "ExportBlock"),
        },
        [WuwaStudio.Mode.MapExport] = new[]
        {
            new Hint("Build the map data first", "Press Build map data once: the Studio then knows every map, place and region of the game. It takes a few minutes. Do it again after a game update.", "DataBar"),
            new Hint("Pick a map or a place", "Open world shows the big maps by region. Locations are single places, such as interiors.", "SourceTabs"),
            new Hint("Mark the area", "Drag a box over the part you want. Start small, about 250 by 250 metres: that is already thousands of objects.", "MapArea"),
            new Hint("Check the size, then export", "This says how much the area holds before you start. If it is too much, make the box smaller.", "EstimateBox"),
        },
        [WuwaStudio.Mode.Essentials] = new[]
        {
            new Hint("The files Blender needs", "Shader assets and tables: needed once, and again after a game update. Thumbnails are pictures for the add-on's model library and can wait.", "Sections"),
            new Hint("Already ticked for you", "What is missing in your export folder, or older than the game's last update, has a tick. You don't have to choose anything.", "ShaderPage", "ThumbPage", "UpdatePage"),
            new Hint("Press Export", "It takes about 5 minutes. You can go on with the other pages meanwhile.", "RunButton"),
        },
    };

    private readonly Path _veil = new() { Fill = new SolidColorBrush(Color.FromArgb(0xC4, 0x0B, 0x0A, 0x08)) };
    private readonly Rectangle _frame = new() { StrokeThickness = 2, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Border _card;
    private readonly TextBlock _title, _text, _count;
    private readonly Button _back, _next;
    private FrameworkElement _view, _window;
    private List<Hint> _hints = new();
    private Action<bool> _closed;
    private Rect _shown;
    private int _at;

    public bool IsOpen => Visibility == Visibility.Visible;

    public PageHints()
    {
        Visibility = Visibility.Collapsed;
        _title = new TextBlock { FontSize = 17, TextWrapping = TextWrapping.Wrap };
        _text = new TextBlock { FontSize = 13.5, LineHeight = 19, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 16) };
        _count = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        _back = new Button { Content = "Back", Height = 30, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(0, 0, 8, 0) };
        _next = new Button { Height = 30, Padding = new Thickness(18, 0, 18, 0), MinWidth = 84 };
        var skip = new Hyperlink(new Run("Skip")) { ToolTip = "Close this tour (Esc)" };
        var never = new Hyperlink(new Run("No more tours")) { ToolTip = "Never open one by itself; Show me around, at the top right, still does" };
        _back.Click += (_, _) => Go(-1);
        _next.Click += (_, _) => Go(1);
        skip.Click += (_, _) => Close(false);
        never.Click += (_, _) => Close(true);
        var links = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        links.Inlines.Add(skip);
        links.Inlines.Add(new Run("     "));
        links.Inlines.Add(never);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { _back, _next } };
        var row = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(buttons, Dock.Right);
        row.Children.Add(buttons);
        row.Children.Add(_count);
        row.Children.Add(links);
        _card = new Border
        {
            Width = CardWidth, Padding = new Thickness(20, 16, 20, 16), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Child = new StackPanel { Children = { _title, _text, row } },
        };
        _card.SetResourceReference(Border.BackgroundProperty, "StudioBandSolid");
        _card.SetResourceReference(Border.BorderBrushProperty, "StudioSignal");
        _frame.SetResourceReference(Shape.StrokeProperty, "StudioSignal");
        _count.SetResourceReference(TextBlock.ForegroundProperty, "StudioDim");
        skip.SetResourceReference(TextElement.ForegroundProperty, "StudioDim");
        never.SetResourceReference(TextElement.ForegroundProperty, "StudioDim");
        _next.SetResourceReference(StyleProperty, "WuwaPrimaryButton");
        Children.Add(_veil);
        Children.Add(_frame);
        Children.Add(_card);
        _veil.MouseLeftButtonUp += (_, _) => Go(1);   // a click anywhere goes on
        SizeChanged += (_, _) => Place(true);
        LayoutUpdated += (_, _) => { if (IsOpen) Place(false); };
    }

    /// <summary>Opens the tour of a page. <paramref name="closed"/> is told whether the user wants no more of them.</summary>
    public void Open(FrameworkElement view, FrameworkElement window, IEnumerable<Hint> hints, Action<bool> closed)
    {
        _view = view; _window = window; _closed = closed;
        _hints = hints.Where(h => Target(h) != null).ToList();   // a part that is not on show has no stop
        if (_hints.Count == 0) return;
        _at = 0;
        Visibility = Visibility.Visible;
        Show();
    }

    public void Close(bool never)
    {
        if (!IsOpen) return;
        Visibility = Visibility.Collapsed;
        var closed = _closed;
        _closed = null; _view = _window = null;
        closed?.Invoke(never);
    }

    /// <summary>Keys while the tour is open: on, back, close. True when the key was one of them.</summary>
    public bool Press(Key key)
    {
        switch (key)
        {
            case Key.Escape: Close(false); return true;
            case Key.Enter or Key.Right or Key.Space: Go(1); return true;
            case Key.Left or Key.Back: Go(-1); return true;
            default: return false;
        }
    }

    private void Go(int by)
    {
        if (_at + by >= _hints.Count) { Close(false); return; }
        _at = Math.Max(0, _at + by);
        Show();
    }

    private void Show()
    {
        var h = _hints[_at];
        _title.Text = h.Title;
        _text.Text = h.Text;
        _count.Text = $"{_at + 1} of {_hints.Count}";
        _back.Visibility = _at > 0 ? Visibility.Visible : Visibility.Hidden;   // its place stays, so the row never moves
        _next.Content = _at == _hints.Count - 1 ? "Got it" : "Next";
        Place(true);
    }

    /// <summary>The part a hint points at, when it is on show.</summary>
    private FrameworkElement Target(Hint h) =>
        h.At.Select(n => (_view?.FindName(n) ?? _window?.FindName(n)) as FrameworkElement).FirstOrDefault(e => e != null && OnShow(e) && e.ActualWidth > 20 && e.ActualHeight > 10);

    private static bool OnShow(FrameworkElement e)
    {
        for (DependencyObject d = e; d != null; d = VisualTreeHelper.GetParent(d)) if (d is UIElement { Visibility: not Visibility.Visible }) return false;
        return true;
    }

    /// <summary>Puts the bright part and the card where they belong. Runs again when the page moves; does nothing while it stands still.</summary>
    private void Place(bool always)
    {
        if (!IsOpen || _at >= _hints.Count || ActualWidth < 50) return;
        var all = new Rect(0, 0, ActualWidth, ActualHeight);
        var spot = Rect.Empty;
        if (Target(_hints[_at]) is { } t && FindCommonVisualAncestor(t) != null)
        {
            spot = t.TransformToVisual(this).TransformBounds(new Rect(0, 0, t.ActualWidth, t.ActualHeight));
            spot.Inflate(4, 4);
            spot.Intersect(all);
        }
        if (!always && spot == _shown) return;
        _shown = spot;
        Geometry veil = new RectangleGeometry(all);
        if (!spot.IsEmpty) veil = new CombinedGeometry(GeometryCombineMode.Exclude, veil, new RectangleGeometry(spot));
        veil.Freeze();
        _veil.Data = veil;
        _frame.Visibility = spot.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        if (!spot.IsEmpty)
        {
            _frame.Margin = new Thickness(spot.X, spot.Y, 0, 0);
            _frame.Width = spot.Width; _frame.Height = spot.Height;
        }
        (_card.Child as UIElement)?.InvalidateMeasure();   // a new text changes the height; measured anew, not taken from the last one
        _card.InvalidateMeasure();
        _card.Measure(new Size(CardWidth, double.PositiveInfinity));
        double w = CardWidth, h = _card.DesiredSize.Height;
        double X(double x) => Math.Clamp(x, Edge, Math.Max(Edge, all.Width - w - Edge));
        double Y(double y) => Math.Clamp(y, Edge, Math.Max(Edge, all.Height - h - Edge));
        // beside the part if there is room, then under or over it, else inside it
        var at = spot.IsEmpty ? new Point(X((all.Width - w) / 2), Y((all.Height - h) / 2))
            : spot.Right + Gap + w + Edge <= all.Width ? new Point(spot.Right + Gap, Y(spot.Top + Math.Min(60, spot.Height / 2 - h / 2)))
            : spot.Left - Gap - w - Edge >= 0 ? new Point(spot.Left - Gap - w, Y(spot.Top + Math.Min(60, spot.Height / 2 - h / 2)))
            : spot.Bottom + Gap + h + Edge <= all.Height ? new Point(X(spot.Left + spot.Width / 2 - w / 2), spot.Bottom + Gap)
            : spot.Top - Gap - h - Edge >= 0 ? new Point(X(spot.Left + spot.Width / 2 - w / 2), spot.Top - Gap - h)
            : new Point(X(spot.Left + spot.Width / 2 - w / 2), Y(spot.Top + spot.Height / 2 - h / 2));
        _card.Margin = new Thickness(at.X, at.Y, 0, 0);
    }
}
