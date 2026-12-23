using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace FModel.Views.Resources.Controls;

/// <summary>
/// Click-and-drag rubber-band multi-select for the Explorer's ListBox, the same way a normal
/// file browser works: drag from empty space and everything the rectangle touches gets selected;
/// hold Ctrl to add to the existing selection instead of replacing it. Clicking directly on an
/// item is left completely alone — that still goes through the ListBox's own normal
/// click/ctrl-click/shift-click handling. Works for both the tiled and list layouts since it
/// hit-tests whatever ListBoxItem containers are actually generated instead of assuming a panel.
/// </summary>
public static class DragSelectionBehavior
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(DragSelectionBehavior), new PropertyMetadata(false, OnIsEnabledChanged));

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);
    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    private static readonly Dictionary<ListBox, State> States = new();

    private sealed class State
    {
        public AdornerLayer Layer;
        public SelectionAdorner Adorner;
        public Point StartPoint;
        public bool IsSelecting;
        public HashSet<object> InitialSelection;
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox listBox) return;

        if ((bool)e.NewValue)
        {
            listBox.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
            listBox.PreviewMouseMove += OnPreviewMouseMove;
            listBox.PreviewMouseLeftButtonUp += OnPreviewMouseLeftButtonUp;
            listBox.LostMouseCapture += OnLostMouseCapture;
        }
        else
        {
            listBox.PreviewMouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
            listBox.PreviewMouseMove -= OnPreviewMouseMove;
            listBox.PreviewMouseLeftButtonUp -= OnPreviewMouseLeftButtonUp;
            listBox.LostMouseCapture -= OnLostMouseCapture;
            States.Remove(listBox);
        }
    }

    private static void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox listBox) return;

        // Only start a rubber-band drag when the click lands on empty space — clicking directly
        // on a tile keeps behaving exactly like a normal ListBox click.
        if (IsOverItem(listBox, e.OriginalSource as DependencyObject)) return;

        // Pressing the scrollbar (thumb, track, arrows) must reach the scrollbar itself — starting a
        // rubber-band here would capture the mouse and make the bar impossible to drag.
        if (IsOverScrollBar(listBox, e.OriginalSource as DependencyObject)) return;

        var layer = AdornerLayer.GetAdornerLayer(listBox);
        if (layer == null) return;

        var additive = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var state = new State
        {
            Layer = layer,
            StartPoint = e.GetPosition(listBox),
            IsSelecting = true,
            InitialSelection = additive ? new HashSet<object>(listBox.SelectedItems.Cast<object>()) : new HashSet<object>()
        };
        States[listBox] = state;

        if (!additive)
            listBox.SelectedItems.Clear();

        state.Adorner = new SelectionAdorner(listBox);
        layer.Add(state.Adorner);

        listBox.CaptureMouse();
        listBox.Focus();
    }

    private static void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not ListBox listBox || !States.TryGetValue(listBox, out var state) || !state.IsSelecting) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndSelecting(listBox, state);
            return;
        }

        var current = e.GetPosition(listBox);
        var rect = new Rect(state.StartPoint, current);
        state.Adorner.Rect = rect;
        state.Adorner.InvalidateVisual();

        UpdateSelection(listBox, state, rect);
    }

    private static void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox listBox || !States.TryGetValue(listBox, out var state)) return;
        EndSelecting(listBox, state);
    }

    private static void OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (sender is not ListBox listBox || !States.TryGetValue(listBox, out var state)) return;
        EndSelecting(listBox, state);
    }

    private static void EndSelecting(ListBox listBox, State state)
    {
        if (!state.IsSelecting) return;
        state.IsSelecting = false;

        if (listBox.IsMouseCaptured) listBox.ReleaseMouseCapture();
        if (state.Adorner != null)
        {
            state.Layer.Remove(state.Adorner);
            state.Adorner = null;
        }
    }

    private static void UpdateSelection(ListBox listBox, State state, Rect rect)
    {
        foreach (var item in listBox.Items)
        {
            if (listBox.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem container) continue;
            if (!container.IsVisible) continue;

            var bounds = GetBoundsRelativeTo(container, listBox);
            var shouldBeSelected = bounds.IntersectsWith(rect) || state.InitialSelection.Contains(item);

            if (shouldBeSelected && !listBox.SelectedItems.Contains(item))
                listBox.SelectedItems.Add(item);
            else if (!shouldBeSelected && listBox.SelectedItems.Contains(item))
                listBox.SelectedItems.Remove(item);
        }
    }

    private static Rect GetBoundsRelativeTo(FrameworkElement element, Visual ancestor)
    {
        var transform = element.TransformToAncestor(ancestor);
        return transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    private static bool IsOverScrollBar(ListBox listBox, DependencyObject source)
    {
        while (source != null && source != listBox)
        {
            if (source is System.Windows.Controls.Primitives.ScrollBar) return true;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private static bool IsOverItem(ListBox listBox, DependencyObject source)
    {
        while (source != null && source != listBox)
        {
            if (source is ListBoxItem) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private sealed class SelectionAdorner : Adorner
    {
        public Rect Rect;

        private static readonly Brush FillBrush = new SolidColorBrush(Color.FromArgb(60, 90, 160, 255));
        private static readonly Pen BorderPen = new(new SolidColorBrush(Color.FromArgb(180, 90, 160, 255)), 1);

        public SelectionAdorner(UIElement adornedElement) : base(adornedElement)
        {
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (Rect.Width > 0 && Rect.Height > 0)
                drawingContext.DrawRectangle(FillBrush, BorderPen, Rect);
        }
    }
}
