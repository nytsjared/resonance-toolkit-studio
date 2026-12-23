// ---- WuWa pickers: shared tile helpers (our own code, not upstream FModel; see WUWA_INTEGRATION.md). ----
// Which entries are on screen while the tile list reuses its containers (recycling virtualization), pictures decoded at tile
// size, and an optional frame-time log for checking how smooth scrolling is.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FModel.Views;

/// <summary>An entry a tile can show: counts the tiles showing it now.</summary>
public interface IOnScreen
{
    void Shown();
    void Hidden();
}

public static class WuwaTiles
{
    /// <summary>Tile pictures are decoded at this width: enough for the largest tile size, a fraction of a 256 px icon's work.</summary>
    public const int TilePixels = 200;

    private sealed class Holder { public IOnScreen Item; }
    private static readonly ConditionalWeakTable<FrameworkElement, Holder> Shown = new();

    /// <summary>A tile's Loaded handler: from now on its entry counts as on screen, also after the list reuses the tile for another entry.</summary>
    public static void Loaded(FrameworkElement tile, Action<object> request)
    {
        if (tile == null) return;
        var h = Shown.GetValue(tile, t =>
        {
            var nh = new Holder();
            t.DataContextChanged += (_, _) => Swap(t, nh, request);
            return nh;
        });
        Swap(tile, h, request);
    }

    /// <summary>A tile's Unloaded handler.</summary>
    public static void Unloaded(FrameworkElement tile)
    {
        if (tile != null && Shown.TryGetValue(tile, out var h) && h.Item != null) { h.Item.Hidden(); h.Item = null; }
    }

    private static void Swap(FrameworkElement tile, Holder h, Action<object> request)
    {
        var now = tile.IsLoaded ? tile.DataContext as IOnScreen : null;
        if (ReferenceEquals(now, h.Item)) return;
        h.Item?.Hidden();
        h.Item = now;
        if (now == null) return;
        now.Shown();
        request(now);
    }

    /// <summary>Keeps a tile list's scroll position valid when its items are swapped: another place, filter or search starts at the
    /// top; the same view with fewer items is pulled back inside its new length.</summary>
    public sealed class ListScroll
    {
        private object _key;

        public void Changed(ListBox list, object key)
        {
            bool same = Equals(key, _key);
            _key = key;
            if (Find(list) is not { } view) return;
            if (!same) view.ScrollToTop();
            list.Dispatcher.BeginInvoke(() =>
            {
                if (view.VerticalOffset > view.ScrollableHeight) view.ScrollToVerticalOffset(view.ScrollableHeight);
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private static ScrollViewer Find(DependencyObject root)
        {
            if (root is ScrollViewer view) return view;
            for (int k = 0; k < VisualTreeHelper.GetChildrenCount(root); k++)
                if (Find(VisualTreeHelper.GetChild(root, k)) is { } hit) return hit;
            return null;
        }
    }

    /// <summary>A PNG as a frozen image; width > 0 decodes it at that width (keeping its shape).</summary>
    public static ImageSource Decode(byte[] png, int width = 0)
    {
        using var ms = new MemoryStream(png);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (width > 0) image.DecodePixelWidth = width;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>With the environment variable WUWA_FRAMESTATS set: while the list scrolls, writes the average and worst frame
    /// time of each scroll burst to %LOCALAPPDATA%\FModel\wuwa_frames.txt. Otherwise nothing.</summary>
    public static void WatchFrames(ListBox list, string window)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WUWA_FRAMESTATS"))) return;
        var frames = new List<double>();
        var clock = Stopwatch.StartNew();
        double last = -1, lastScroll = -1;
        list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) => { if (e.VerticalChange != 0) lastScroll = clock.Elapsed.TotalMilliseconds; }));
        EventHandler tick = (_, _) =>
        {
            double now = clock.Elapsed.TotalMilliseconds;
            bool scrolling = lastScroll >= 0 && now - lastScroll < 300;
            if (scrolling && last >= 0) frames.Add(now - last);
            if (!scrolling && frames.Count > 10)
            {
                var sorted = frames.OrderBy(f => f).ToList();
                string line = $"{DateTime.Now:HH:mm:ss} {window}: {frames.Count} frames, average {frames.Average():F1} ms, 95% {sorted[(int)(sorted.Count * 0.95)]:F1} ms, worst {sorted[^1]:F1} ms, over 33 ms {frames.Count(f => f > 33)}";
                try { File.AppendAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FModel", "wuwa_frames.txt"), line + Environment.NewLine); } catch { }
                frames.Clear();
            }
            else if (!scrolling) frames.Clear();
            last = now;
        };
        CompositionTarget.Rendering += tick;
        list.Unloaded += (_, _) => CompositionTarget.Rendering -= tick;
    }
}
