using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ResonanceStudio.Base;
using ResonanceStudio.ViewModels;
using WuwaExtract;

namespace ResonanceStudio.Views;

/// <summary>
/// One icon of the Studio window: the game's own picture when the user's install has it (read once, cached per game
/// build), otherwise our own drawing. Tinted icons take the colour of the surrounding text, so hover and selection
/// states follow the control they sit in; "own colours" icons are shown as they are.
/// </summary>
public sealed class GameGlyph : FrameworkElement
{
    public static readonly DependencyProperty SlotProperty = DependencyProperty.Register(nameof(Slot), typeof(string), typeof(GameGlyph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((GameGlyph)d).Load()));
    public string Slot { get => (string)GetValue(SlotProperty); set => SetValue(SlotProperty, value); }

    /// <summary>Our own drawing (a key of <see cref="Drawings"/>); defaults to the slot's own fallback.</summary>
    public static readonly DependencyProperty FallbackProperty = DependencyProperty.Register(nameof(Fallback), typeof(string), typeof(GameGlyph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public string Fallback { get => (string)GetValue(FallbackProperty); set => SetValue(FallbackProperty, value); }

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(GameGlyph),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    private ImageSource _picture;
    private bool _own;

    // 16 x 16 unless told otherwise; a default rather than a value set in the constructor, which would outrank sizes set by templates and styles
    static GameGlyph()
    {
        WidthProperty.OverrideMetadata(typeof(GameGlyph), new FrameworkPropertyMetadata(16.0));
        HeightProperty.OverrideMetadata(typeof(GameGlyph), new FrameworkPropertyMetadata(16.0));
    }

    public GameGlyph()
    {
        SnapsToDevicePixels = true;
        IsHitTestVisible = false;
        Loaded += (_, _) => { Load(); StudioIcons.GameReady += Retry; };
        Unloaded += (_, _) => StudioIcons.GameReady -= Retry;
    }

    private void Retry() { if (_picture == null) Load(); }

    private void Load()
    {
        _picture = null;
        string slot = Slot;
        if (slot == null || !IsLoaded) return;
        _own = GameIcons.Slots.TryGetValue(slot, out var s) && s.Look == GameIcons.Look.Own;
        int side = StudioIcons.Bucket(Math.Max(double.IsNaN(Width) ? 16 : Width, double.IsNaN(Height) ? 16 : Height) * 2);
        var cached = StudioIcons.Get(slot, side, img =>
        {
            if (Slot != slot) return;
            _picture = img;
            InvalidateVisual();
        });
        if (cached != null) _picture = cached;
        InvalidateVisual();
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BitmapSource, object> Bounds = new();

    /// <summary>The pixel rectangle holding the picture's visible part (alpha above a faint threshold); the whole picture if empty.</summary>
    private static Rect VisibleBounds(BitmapSource b)
    {
        if (Bounds.TryGetValue(b, out var o)) return (Rect)o;
        var full = new Rect(0, 0, b.PixelWidth, b.PixelHeight);
        Rect result = full;
        try
        {
            var c = new FormatConvertedBitmap(b, PixelFormats.Bgra32, null, 0);
            int w = c.PixelWidth, h = c.PixelHeight, stride = w * 4;
            var px = new byte[stride * h];
            c.CopyPixels(px, stride, 0);
            int x0 = w, y0 = h, x1 = -1, y1 = -1;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (px[y * stride + x * 4 + 3] > 24) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y; }
            if (x1 >= x0 && y1 >= y0) result = new Rect(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
        }
        catch { result = full; }
        Bounds.AddOrUpdate(b, result);
        return result;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        if (_picture is BitmapSource b)
        {
            if (_own)
            {
                double s0 = Math.Min(w / b.PixelWidth, h / b.PixelHeight);
                dc.DrawImage(b, new Rect((w - b.PixelWidth * s0) / 2, (h - b.PixelHeight * s0) / 2, b.PixelWidth * s0, b.PixelHeight * s0));
            }
            else
            {
                // only the visible shape, scaled to fit: game pictures carry different empty margins, which made some icons look smaller
                var vb = VisibleBounds(b);
                double s = Math.Min(w / vb.Width, h / vb.Height);
                var r = new Rect((w - vb.Width * s) / 2, (h - vb.Height * s) / 2, vb.Width * s, vb.Height * s);
                var vbn = new Rect(vb.X / b.PixelWidth, vb.Y / b.PixelHeight, vb.Width / b.PixelWidth, vb.Height / b.PixelHeight);
                dc.PushOpacityMask(new ImageBrush(b) { Viewbox = vbn, ViewboxUnits = BrushMappingMode.RelativeToBoundingBox, Viewport = r, ViewportUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill });
                dc.DrawRectangle(Foreground, null, r);
                dc.Pop();
            }
            return;
        }
        // the given drawing, else the slot's own fallback, else a drawing named like the slot (house), else the box
        var g = Drawings.Get(Fallback) ?? Drawings.Get(StudioIcons.FallbackOf(Slot)) ?? Drawings.Get(Slot) ?? Drawings.Get("box");
        if (g == null) return;
        // scaled to the drawing's own bounds, not its 16-unit box, so every drawing fills the size it is given
        var bb = g.Bounds;
        double side = Math.Max(1e-3, Math.Max(bb.Width, bb.Height));
        double k = Math.Min(w, h) / side;
        dc.PushTransform(new TranslateTransform((w - bb.Width * k) / 2 - bb.X * k, (h - bb.Height * k) / 2 - bb.Y * k));
        dc.PushTransform(new ScaleTransform(k, k));
        dc.DrawGeometry(Foreground, null, g);
        dc.Pop(); dc.Pop();
    }

    /// <summary>Our own small drawings (16 x 16 units), used where the game has no icon or a slot cannot be read.</summary>
    public static class Drawings
    {
        private static readonly Dictionary<string, string> Data = new()
        {
            ["person"] = "F0 M5,5 A3,3 0 1 0 11,5 A3,3 0 1 0 5,5 Z M2,15 C2.5,10.5 13.5,10.5 14,15 Z",
            ["people"] = "F0 M2,6 A2.5,2.5 0 1 0 7,6 A2.5,2.5 0 1 0 2,6 Z M0.5,14 C1,10 8,10 8.5,14 Z M9,5 A2.5,2.5 0 1 0 14,5 A2.5,2.5 0 1 0 9,5 Z M9.5,10 C11,9 15,9.5 15.5,13 L10,13 Z",
            ["mask"] = "F0 M2,2 L5.5,5 L10.5,5 L14,2 L13.5,10 L8,14.5 L2.5,10 Z M4.5,7.5 L7,8.5 L5,9.5 Z M11.5,7.5 L9,8.5 L11,9.5 Z",
            ["blades"] = "F0 M2,3 L3,2 L14,13 L13,14 Z M13,2 L14,3 L3,14 L2,13 Z",
            ["box"] = "F0 M2,5 L8,2 L14,5 L14,12 L8,15 L2,12 Z M3.5,6 L8,8 L12.5,6 L8,3.7 Z",
            ["grid4"] = "F0 M2,2 h5 v5 h-5 Z M9,2 h5 v5 h-5 Z M2,9 h5 v5 h-5 Z M9,9 h5 v5 h-5 Z",
            ["house"] = "F0 M8,1.5 L15,7.5 L13,7.5 L13,14.5 L3,14.5 L3,7.5 L1,7.5 Z M6.5,14.5 L6.5,10 L9.5,10 L9.5,14.5 Z",
            ["waves"] = "F0 M1,6 C3,4 5,4 7,6 C9,8 11,8 15,6 L15,8 C11,10 9,10 7,8 C5,6 3,6 1,8 Z M1,10.5 C3,8.5 5,8.5 7,10.5 C9,12.5 11,12.5 15,10.5 L15,12.5 C11,14.5 9,14.5 7,12.5 C5,10.5 3,10.5 1,12.5 Z",
            ["leaf"] = "F0 M3,13 C3,6 8,2 14,2 C14,8 10,13 3,13 Z M2,15 L3,13 L4,13.5 L2.8,15.3 Z",
            ["rock"] = "F0 M1.5,13.5 L3.5,7.5 L7.5,4 L11.5,5.5 L14.5,13.5 Z",
            ["lamp"] = "F0 M6,1 h4 v2 h-4 Z M4,3 h8 l-1,6 h-6 Z M7.25,9 h1.5 v5 h-1.5 Z M5,14 h6 v1.5 h-6 Z",
            ["bike"] = "F0 M0.5,11.5 A3,3 0 1 0 6.5,11.5 A3,3 0 1 0 0.5,11.5 Z M2,11.5 A1.5,1.5 0 1 1 5,11.5 A1.5,1.5 0 1 1 2,11.5 Z M9.5,11.5 A3,3 0 1 0 15.5,11.5 A3,3 0 1 0 9.5,11.5 Z M11,11.5 A1.5,1.5 0 1 1 14,11.5 A1.5,1.5 0 1 1 11,11.5 Z M4,8 L7,5.5 L10,5.5 L12.8,9.8 L11.6,10.6 L9.6,7.6 L7.4,10 L4.6,10 Z M9,3.5 h3 v1.5 h-3 Z",
            ["glider"] = "F0 M1,7 C4,2.5 12,2.5 15,7 C12,5.8 4,5.8 1,7 Z M3,6.8 L7.5,13 L8.5,13 L13,6.8 L12,6.6 L8,12 L4,6.6 Z M7,12.5 h2 v2.5 h-2 Z",
            ["wings"] = "F0 M7.5,6 C5,2 1.5,2 0.5,3 C1.5,6 3,9.5 7.5,11 Z M8.5,6 C11,2 14.5,2 15.5,3 C14.5,6 13,9.5 8.5,11 Z M7.25,5 h1.5 v8 h-1.5 Z",
            ["boat"] = "F0 M1,9 h14 l-2.5,4 h-9 Z M7.25,2 h1.5 v7 h-1.5 Z M8.75,2.5 L13,7.5 L8.75,7.5 Z",
            ["wrench"] = "F0 M10.5,1 A4,4 0 0 0 7,6.2 L1.5,11.7 A1.9,1.9 0 0 0 4.3,14.5 L9.8,9 A4,4 0 0 0 15,5.5 L12.5,8 L10,7.5 L9.5,5 L12,2.5 A4,4 0 0 0 10.5,1 Z",
            ["crate"] = "F0 M2,3 h12 v11 h-12 Z M3.5,4.5 v8 h9 v-8 Z M3.5,4.5 L12.5,12.5 L12.5,11 L5,4.5 Z",
            ["girder"] = "F0 M1.5,2 h13 v2 h-13 Z M3,4 h2 v10 h-2 Z M11,4 h2 v10 h-2 Z M1,13.5 h14 v1.5 h-14 Z",
            ["sparkle"] = "F0 M8,1 L9.5,6.5 L15,8 L9.5,9.5 L8,15 L6.5,9.5 L1,8 L6.5,6.5 Z",
            ["cloud"] = "F0 M4.5,12.5 A3,3 0 0 1 4,6.5 A4,4 0 0 1 11.5,5.5 A3.5,3.5 0 0 1 12,12.5 Z",
            ["road"] = "F0 M6,1 L10,1 L14,15 L2,15 Z M7.5,3 L8.5,3 L8.7,6 L7.3,6 Z M7.2,8 L8.8,8 L9,11.5 L7,11.5 Z",
            ["film"] = "F0 M1,3 h14 v10 h-14 Z M2.5,4.5 v7 h11 v-7 Z M6,6 L11,8 L6,10 Z",
            ["folder"] = "F0 M1,3 h5 l1.5,1.5 h7.5 v9.5 h-14 Z M2.5,6 v6.5 h11 v-6.5 Z",
            ["compass"] = "F0 M8,1 A7,7 0 1 0 8.01,1 Z M8,2.5 A5.5,5.5 0 1 1 7.99,2.5 Z M8,3.5 L10,8 L8,12.5 L6,8 Z",
            ["globe"] = "F0 M8,1 A7,7 0 1 0 8.01,1 Z M8,2.5 A5.5,5.5 0 1 1 7.99,2.5 Z M8,2 A3,6 0 1 0 8.01,2 Z M8,3.2 A1.8,4.8 0 1 1 7.99,3.2 Z M2,7.4 L14,7.4 L14,8.6 L2,8.6 Z",
            ["pin"] = "F0 M8,1 C11,1 13,3 13,6 C13,10 8,15 8,15 C8,15 3,10 3,6 C3,3 5,1 8,1 Z M6,6 A2,2 0 1 0 10,6 A2,2 0 1 0 6,6 Z",
            ["diamond"] = "F0 M8,1 L15,8 L8,15 L1,8 Z M8,4 L12,8 L8,12 L4,8 Z",
            ["disc"] = "F0 M8,1 A7,7 0 1 1 7.99,1 Z",
            // a region the game gives no emblem: a plain hexagon ring with a centre dot (ours, not modelled on any game emblem)
            ["regionmark"] = "F0 M8,1 L14,4.5 L14,11.5 L8,15 L2,11.5 L2,4.5 Z M8,2.9 L12.4,5.45 L12.4,10.55 L8,13.1 L3.6,10.55 L3.6,5.45 Z M8,6.4 A1.6,1.6 0 1 1 7.99,6.4 Z",
            ["list"] = "F0 M1,2.5 h2 v2 h-2 Z M5,2.8 h10 v1.4 h-10 Z M1,7 h2 v2 h-2 Z M5,7.3 h10 v1.4 h-10 Z M1,11.5 h2 v2 h-2 Z M5,11.8 h10 v1.4 h-10 Z",
            ["star"] = "F0 M8,1 L10,6 L15,6 L11,9.5 L12.5,15 L8,11.5 L3.5,15 L5,9.5 L1,6 L6,6 Z",
            ["sliders"] = "F0 M2,4 h12 v1.2 h-12 Z M2,8 h12 v1.2 h-12 Z M2,12 h12 v1.2 h-12 Z M4,2.6 h2 v4 h-2 Z M9,6.6 h2 v4 h-2 Z M6,10.6 h2 v4 h-2 Z",
            ["gear"] = "F0 M8,1 L9.5,3 L12,2.5 L12.5,5 L15,6.5 L13.5,8 L15,9.5 L12.5,11 L12,13.5 L9.5,13 L8,15 L6.5,13 L4,13.5 L3.5,11 L1,9.5 L2.5,8 L1,6.5 L3.5,5 L4,2.5 L6.5,3 Z M5.5,8 A2.5,2.5 0 1 0 10.5,8 A2.5,2.5 0 1 0 5.5,8 Z",
            ["broom"] = "F0 M9,1 h1.5 v7 h-1.5 Z M5,8 h9 l1,7 h-11 Z",
            ["bin"] = "F0 M3,3 h10 v1.5 h-10 Z M6,1.5 h4 v1.5 h-4 Z M4,5 h8 l-0.8,10 h-6.4 Z",
            ["broadblade"] = "F0 M2.5,12.5 L11,1.5 L14.5,5 L4.5,14.5 Z M1,15 L2.5,12.5 L4.5,14.5 Z",
            ["sword"] = "F0 M3,13 L13,1.5 L14.5,3 L4,14 Z M2,12 L5,15 L4,16 L1,13 Z",
            ["pistols"] = "F0 M1.5,4 h13 v3 h-7.5 l-1,6.5 h-3 l1,-6.5 h-2.5 Z",
            ["gauntlets"] = "F0 M4,6.5 h8 v8 h-8 Z M4,2 h2 v4 h-2 Z M7,1.5 h2 v4.5 h-2 Z M10,2 h2 v4 h-2 Z",
            ["rectifier"] = "F0 M8,1 A7,7 0 1 0 8.01,1 Z M8,4 A4,4 0 1 1 7.99,4 Z M7,6.5 h2 v3 h-2 Z",
        };
        private static readonly ConcurrentDictionary<string, Geometry> Built = new();

        public static Geometry Get(string key)
        {
            if (key == null || !Data.TryGetValue(key, out var d)) return null;
            return Built.GetOrAdd(key, _ => { var g = Geometry.Parse(d); g.Freeze(); return g; });
        }
    }
}

/// <summary>Reads, caches and hands out the game icons of <see cref="GameIcons"/>: memory first, then the per-build disk
/// cache, then the game files on a background thread (two at a time). A slot that cannot be read is not tried again
/// until the next start.</summary>
public static class StudioIcons
{
    private static readonly Dictionary<string, ImageSource> Memory = new();
    private static readonly Dictionary<string, List<Action<ImageSource>>> Waiting = new();
    private static readonly HashSet<string> Failed = new();
    private static readonly SemaphoreSlim Readers = new(2);
    private static readonly object Gate = new();

    private static readonly Dictionary<string, string> Fallbacks = new()
    {
        ["ui.queue"] = "box", ["ui.star"] = "star",
        ["element.1"] = "disc", ["element.2"] = "disc", ["element.3"] = "disc", ["element.4"] = "disc", ["element.5"] = "disc", ["element.6"] = "disc",
        ["group.characters"] = "person", ["group.npcs"] = "people", ["group.monsters"] = "mask", ["group.weapons"] = "blades",
        ["group.misc"] = "box", ["group.all"] = "grid4", ["group.vehicles"] = "wrench",
        ["weapon.broadblade"] = "broadblade", ["weapon.sword"] = "sword", ["weapon.pistols"] = "pistols", ["weapon.gauntlets"] = "gauntlets", ["weapon.rectifier"] = "rectifier",
        ["scene.plants"] = "leaf", ["scene.rocks"] = "rock", ["scene.props"] = "crate",
        ["world.globe"] = "globe", ["map.compass"] = "compass", ["map.compass.small"] = "compass", ["map.pin"] = "pin", ["map.waypoint"] = "diamond",
        ["ui.filter"] = "sliders", ["ui.favourite"] = "star", ["ui.settings"] = "gear", ["ui.clean"] = "broom", ["ui.delete"] = "bin",
    };

    /// <summary>Raised once the game files are loaded: icons asked for before then could not be read and try again.</summary>
    public static event Action GameReady;

    /// <summary>Forgets the reads that failed while the game files were still loading, and asks every icon to try again.</summary>
    public static void OnGameLoaded()
    {
        lock (Gate) Failed.Clear();
        GameReady?.Invoke();
    }

    public static string FallbackOf(string slot) => slot != null && Fallbacks.TryGetValue(slot, out var f) ? f : null;

    /// <summary>The icon size read from the game for a wanted size in pixels (a few sizes only, so the cache stays small).</summary>
    public static int Bucket(double px) => px <= 32 ? 32 : px <= 64 ? 64 : px <= 128 ? 128 : 256;

    /// <summary>The picture if it is already in memory; else null, and <paramref name="ready"/> is called on the UI thread
    /// once it has been read (never, when the game has no such icon).</summary>
    public static ImageSource Get(string slot, int side, Action<ImageSource> ready)
    {
        string key = slot + "@" + side;
        lock (Gate)
        {
            if (Memory.TryGetValue(key, out var img)) return img;
            if (Failed.Contains(key)) return null;
            if (Waiting.TryGetValue(key, out var list)) { list.Add(ready); return null; }
            Waiting[key] = new List<Action<ImageSource>> { ready };
        }
        var dispatcher = Application.Current.Dispatcher;
        Task.Run(async () =>
        {
            ImageSource result = null;
            await Readers.WaitAsync();
            try { result = Read(slot, side); }
            catch (Exception) { result = null; }
            finally { Readers.Release(); }
            List<Action<ImageSource>> callbacks;
            lock (Gate)
            {
                if (result != null) Memory[key] = result; else Failed.Add(key);
                callbacks = Waiting[key];
                Waiting.Remove(key);
            }
            if (result != null)
                dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => { foreach (var c in callbacks) c(result); });
        });
        return null;
    }

    /// <summary>Cuts the empty border off a game icon (many sprites sit small in a large transparent square), keeping it
    /// square around its content with a thin margin, so an icon drawn at N pixels fills about N pixels.</summary>
    private static (int w, int h, byte[] rgba) Trim(int w, int h, byte[] rgba)
    {
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (rgba[(y * w + x) * 4 + 3] > 24) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y; }
        if (x1 < 0) return (w, h, rgba);
        int side = Math.Max(x1 - x0 + 1, y1 - y0 + 1);
        side += Math.Max(2, side / 16) * 2;
        if (side >= Math.Min(w, h)) return (w, h, rgba);
        int cx = (x0 + x1 + 1) / 2, cy = (y0 + y1 + 1) / 2, ox = cx - side / 2, oy = cy - side / 2;
        var o = new byte[side * side * 4];
        for (int y = 0; y < side; y++)
        {
            int sy = oy + y; if (sy < 0 || sy >= h) continue;
            for (int x = 0; x < side; x++)
            {
                int sx = ox + x; if (sx < 0 || sx >= w) continue;
                Buffer.BlockCopy(rgba, (sy * w + sx) * 4, o, (y * side + x) * 4, 4);
            }
        }
        return (side, side, o);
    }

    private static ImageSource Read(string slot, int side)
    {
        string cacheKey = $"gameicon2:{WuwaCatalogCache.GameVersion()}:{slot}@{side}";
        byte[] png = WuwaCatalogCache.TryReadIcon(cacheKey);
        if (png == null)
        {
            var provider = Game.Provider;
            var pic = GameIcons.Read(provider, slot, side);
            if (pic == null) return null;
            var (tw, th, trgba) = Trim(pic.Width, pic.Height, pic.Rgba);
            png = Png.Encode8(tw, th, 4, trgba);
            WuwaCatalogCache.WriteIcon(cacheKey, png);
        }
        using var ms = new MemoryStream(png);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
