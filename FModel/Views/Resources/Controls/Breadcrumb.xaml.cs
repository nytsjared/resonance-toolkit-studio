using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using FModel.Services;

namespace FModel.Views.Resources.Controls;

public partial class Breadcrumb
{
    private const string NavigateNext = "M9.31 6.71c-.39.39-.39 1.02 0 1.41L13.19 12l-3.88 3.88c-.39.39-.39 1.02 0 1.41.39.39 1.02.39 1.41 0l4.59-4.59c.39-.39.39-1.02 0-1.41L10.72 6.7c-.38-.38-1.02-.38-1.41.01z";

    private string _currentPath;

    public Breadcrumb()
    {
        InitializeComponent();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not string pathAtThisPoint) return;
        _currentPath = pathAtThisPoint;

        // Navigating elsewhere (via the tree, a bookmark, etc.) while the address box was
        // open should snap back to the normal segmented view instead of leaving a stale path
        // sitting in an open textbox.
        CancelEdit();

        InMeDaddy.Children.Clear();

        var folders = pathAtThisPoint.Split('/');
        for (var i = 0; i < folders.Length; i++)
        {
            var border = new Border
            {
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Padding = new Thickness(6, 3, 6, 3),
                Cursor = Cursors.Hand,
                Tag = i + 1,
                IsEnabled = i < folders.Length - 1,
                Child = new TextBlock
                {
                    Text = folders[i],
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            border.MouseEnter += OnMouseEnter;
            border.MouseLeave += OnMouseLeave;
            border.MouseUp += OnMouseClick;

            InMeDaddy.Children.Add(border);
            if (i >= folders.Length - 1) continue;

            InMeDaddy.Children.Add(new Viewbox
            {
                Width = 16,
                Height = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new Canvas
                {
                    Width = 24,
                    Height = 24,
                    Children =
                    {
                        new Path
                        {
                            Fill = Brushes.White,
                            Data = Geometry.Parse(NavigateNext),
                            Opacity = 0.6
                        }
                    }
                }
            });
        }
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Border border)
        {
            border.BorderBrush = new SolidColorBrush(Color.FromRgb(127, 127, 144));
            border.Background = new SolidColorBrush(Color.FromRgb(72, 73, 92));
        }
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Border border)
        {
            border.BorderBrush = Brushes.Transparent;
            border.Background = Brushes.Transparent;
        }
    }

    private void OnMouseClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { DataContext: string pathAtThisPoint, Tag: int index }) return;

        // A single click still navigates to that segment. A double click on a segment (or on
        // the empty space next to the segments, handled below) opens the editable address box
        // instead, same as double-clicking a normal file browser's breadcrumb.
        if (e.ClickCount >= 2)
        {
            BeginEdit();
            return;
        }

        var directory = string.Join('/', pathAtThisPoint.Split('/').Take(index));
        if (pathAtThisPoint.Equals(directory)) return;

        ApplicationService.ApplicationView.CustomDirectories.GoToCommand.Execute(directory);
    }

    private void OnBreadcrumbMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Fires for clicks on the StackPanel's own transparent background, i.e. anywhere that
        // isn't already one of the segment Borders (those handle themselves in OnMouseClick).
        if (e.ClickCount >= 2)
            BeginEdit();
    }

    private void BeginEdit()
    {
        if (string.IsNullOrEmpty(_currentPath)) return;

        PathEditBox.Text = _currentPath;
        InMeDaddy.Visibility = Visibility.Collapsed;
        PathEditBox.Visibility = Visibility.Visible;
        PathEditBox.Focus();
        PathEditBox.SelectAll();
    }

    private void CancelEdit()
    {
        PathEditBox.Visibility = Visibility.Collapsed;
        InMeDaddy.Visibility = Visibility.Visible;
    }

    private void OnPathEditBoxKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
            {
                var typed = NormalizeTypedPath(PathEditBox.Text);
                if (!string.IsNullOrEmpty(typed))
                {
                    var jumped = ApplicationService.ApplicationView.CustomDirectories.GoToCommand.JumpTo(typed);
                    if (jumped == null)
                    {
                        // Path doesn't exist in the loaded tree — keep the box open with what
                        // they typed instead of silently discarding it, same as a real address
                        // bar rejecting a bad path.
                        return;
                    }
                }
                CancelEdit();
                e.Handled = true;
                break;
            }
            case Key.Escape:
                CancelEdit();
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Makes pasting work the way it does in a real file browser: you copy a path from Windows
    /// Explorer — backslashes, a drive letter, everything above the archive root (e.g.
    /// "D:\Projects\DA VINCHI\Client\Content\...") — and paste it straight in. The tree only
    /// knows the forward-slash virtual path starting at the root folder (e.g. "Client"), so this
    /// strips everything before that root segment and flips the slashes, instead of failing to
    /// match anything.
    /// </summary>
    private string NormalizeTypedPath(string typed)
    {
        if (string.IsNullOrWhiteSpace(typed)) return typed;

        var cleaned = typed.Trim().Trim('"').Replace('\\', '/').Trim('/');
        var rootHeader = _currentPath?.Split('/', System.StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrEmpty(rootHeader)) return cleaned;

        var segments = cleaned.Split('/');
        var rootIndex = -1;
        for (var i = 0; i < segments.Length; i++)
        {
            if (!segments[i].Equals(rootHeader, System.StringComparison.OrdinalIgnoreCase)) continue;
            rootIndex = i;
            break;
        }

        return rootIndex < 0 ? cleaned : string.Join('/', segments.Skip(rootIndex));
    }

    private void OnPathEditBoxLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        CancelEdit();
    }
}
