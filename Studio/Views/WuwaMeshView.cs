using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using WuwaExtract;

namespace ResonanceStudio.Views;

/// <summary>An interactive model view drawn by the graphics card: flat, unlit colours (the same colours as the pictures),
/// left drag turns, right or middle drag moves, the wheel zooms, a double click goes back to the first view.
/// The model is built once per selection; turning it costs nothing.</summary>
public sealed class WuwaMeshView : Grid
{
    private readonly Viewport3D _viewport = new() { ClipToBounds = true, IsHitTestVisible = false };
    private readonly PerspectiveCamera _camera = new() { FieldOfView = 30, NearPlaneDistance = 1, FarPlaneDistance = 1e6, UpDirection = new Vector3D(0, 1, 0) };
    private readonly ModelVisual3D _model = new();
    private Thumbnails.ViewMesh _mesh;
    private Point3D _center, _target;
    private double _radius, _distance, _yaw, _pitch, _yaw0, _pitch0;
    private Point? _drag;
    private bool _panning;
    // parts with see-through pixels: the 3D view hides what lies behind a see-through pixel when that is drawn later, so
    // their triangles are drawn far to near, sorted again a moment after the camera moves
    private readonly System.Collections.Generic.List<(MeshGeometry3D Geo, float[] Centers)> _cutouts = new();
    private DateTime _lastSort;
    // OpenGL drawing (cut-out pixels thrown away, as in the game); the 3D view above is the fallback when OpenGL cannot start
    private readonly Image _image = new() { IsHitTestVisible = false, Stretch = Stretch.Fill };
    private bool _gl;
    private int _handle, _generation;
    private bool _rendering, _again;
    private WriteableBitmap _frame;
    private readonly System.Windows.Threading.DispatcherTimer _sortTimer = new() { Interval = TimeSpan.FromMilliseconds(90) };

    public WuwaMeshView()
    {
        Background = Brushes.Transparent;   // takes the mouse everywhere in the frame
        _viewport.Camera = _camera;
        _viewport.Children.Add(new ModelVisual3D { Content = new AmbientLight(Colors.White) });
        _viewport.Children.Add(_model);
        Children.Add(_viewport);
        Children.Add(_image);
        SizeChanged += (_, _) => RequestFrame();
        Cursor = Cursors.SizeAll;
        MouseLeftButtonDown += (_, e) => Begin(e, false);
        MouseRightButtonDown += (_, e) => Begin(e, true);
        MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle) Begin(e, true); };
        MouseMove += OnMove;
        MouseUp += (_, _) => { _drag = null; ReleaseMouseCapture(); };
        MouseWheel += OnWheel;
        _sortTimer.Tick += (_, _) => { _sortTimer.Stop(); SortCutouts(); };
    }

    private static bool HasSeeThrough(byte[] bgra)
    {
        if (bgra == null) return false;
        for (int i = 3; i < bgra.Length; i += 4) if (bgra[i] < 255) return true;
        return false;
    }

    /// <summary>Puts each see-through part's triangles in far-to-near order for the current camera.</summary>
    private void SortCutouts()
    {
        if (_cutouts.Count == 0) return;
        _lastSort = DateTime.UtcNow;
        var eye = _camera.Position; var look = _camera.LookDirection;
        foreach (var (geo, centers) in _cutouts)
        {
            int n = centers.Length / 3;
            var depth = new float[n]; var order = new int[n];
            for (int t = 0; t < n; t++)
            {
                depth[t] = -(float)((centers[t * 3] - eye.X) * look.X + (centers[t * 3 + 1] - eye.Y) * look.Y + (centers[t * 3 + 2] - eye.Z) * look.Z);
                order[t] = t;
            }
            Array.Sort(depth, order);   // the most distant first
            var idx = new Int32Collection(n * 3);
            foreach (int t in order) { idx.Add(t * 3); idx.Add(t * 3 + 1); idx.Add(t * 3 + 2); }
            idx.Freeze();
            geo.TriangleIndices = idx;
        }
    }

    public Thumbnails.ViewMesh Mesh => _mesh;
    public bool HasModel => _mesh != null;

    /// <summary>Shows a mesh from the given direction (degrees, game convention: yaw around the up axis, pitch above the horizon).</summary>
    public void Show(Thumbnails.ViewMesh mesh, double yaw, double pitch)
    {
        Clear();
        if (mesh == null || mesh.Parts.Count == 0) return;
        _mesh = mesh;
        _gl = GlMeshRenderer.Shared.Ready;
        _viewport.Visibility = _gl ? Visibility.Collapsed : Visibility.Visible;
        _image.Visibility = _gl ? Visibility.Visible : Visibility.Collapsed;
        if (_gl) Upload(mesh);
        else BuildWpf(mesh);
        _center = new Point3D((mesh.Min[0] + mesh.Max[0]) / 2, (mesh.Min[1] + mesh.Max[1]) / 2, (mesh.Min[2] + mesh.Max[2]) / 2);
        _radius = Math.Max(1, 0.5 * Math.Sqrt(Sq(mesh.Max[0] - mesh.Min[0]) + Sq(mesh.Max[1] - mesh.Min[1]) + Sq(mesh.Max[2] - mesh.Min[2])));
        _yaw0 = yaw; _pitch0 = pitch;
        Reset();
    }

    private async void Upload(Thumbnails.ViewMesh mesh)
    {
        int gen = _generation;
        int handle;
        try { handle = await GlMeshRenderer.Shared.Upload(mesh); }
        catch (Exception) { if (gen == _generation) { _gl = false; _viewport.Visibility = Visibility.Visible; _image.Visibility = Visibility.Collapsed; BuildWpf(mesh); } return; }
        if (gen != _generation) { GlMeshRenderer.Shared.Release(handle); return; }
        _handle = handle;
        RequestFrame();
    }

    /// <summary>Draws the current camera; while a picture is being drawn, the newest camera follows as soon as it is done.</summary>
    private async void RequestFrame()
    {
        if (!_gl || _handle == 0) return;
        if (_rendering) { _again = true; return; }
        _rendering = true;
        try
        {
            do
            {
                _again = false;
                var dpi = VisualTreeHelper.GetDpi(this);
                int w = Math.Max(1, (int)(ActualWidth * dpi.DpiScaleX)), h = Math.Max(1, (int)(ActualHeight * dpi.DpiScaleY));
                if (ActualWidth < 2 || ActualHeight < 2) return;
                int gen = _generation, handle = _handle;
                var px = await GlMeshRenderer.Shared.Render(handle, w, h, ViewProjection(w, h));
                if (gen != _generation || px == null) return;
                if (_frame == null || _frame.PixelWidth != w || _frame.PixelHeight != h)
                {
                    _frame = new WriteableBitmap(w, h, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32, null);
                    _image.Source = _frame;
                }
                _frame.WritePixels(new Int32Rect(0, 0, w, h), px, w * 4, 0);
            } while (_again);
        }
        catch (Exception) { /* the picture stays as it was */ }
        finally { _rendering = false; }
    }

    /// <summary>The vertical field of view: 30 degrees across the narrower side of the frame.</summary>
    private double FovY(double aspect) => aspect >= 1 ? 30 : 2 * Math.Atan(Math.Tan(15 * Math.PI / 180) / aspect) * 180 / Math.PI;

    private OpenTK.Mathematics.Matrix4 ViewProjection(int w, int h)
    {
        var eye = _camera.Position; var look = _camera.LookDirection;
        var e = new OpenTK.Mathematics.Vector3((float)eye.X, (float)eye.Y, (float)eye.Z);
        var t = e + new OpenTK.Mathematics.Vector3((float)look.X, (float)look.Y, (float)look.Z);
        double aspect = (double)w / h;
        var view = OpenTK.Mathematics.Matrix4.LookAt(e, t, OpenTK.Mathematics.Vector3.UnitY);
        var proj = OpenTK.Mathematics.Matrix4.CreatePerspectiveFieldOfView((float)(FovY(aspect) * Math.PI / 180), (float)aspect,
                                                                           (float)_camera.NearPlaneDistance, (float)_camera.FarPlaneDistance);
        return view * proj;
    }

    private void BuildWpf(Thumbnails.ViewMesh mesh)
    {
        var group = new Model3DGroup();
        var later = new System.Collections.Generic.List<GeometryModel3D>();   // see-through parts go after the solid ones
        foreach (var part in mesh.Parts)
        {
            bool seeThrough = HasSeeThrough(part.Bgra);
            int nv = part.Positions.Length / 3;
            var geo = new MeshGeometry3D();
            var points = new Point3DCollection(nv); var uvs = new PointCollection(nv); var idx = new Int32Collection(nv);
            for (int i = 0; i < nv; i++)
            {
                points.Add(new Point3D(part.Positions[i * 3], part.Positions[i * 3 + 1], part.Positions[i * 3 + 2]));
                uvs.Add(new Point(part.Uvs[i * 2], part.Uvs[i * 2 + 1]));
                idx.Add(i);
            }
            points.Freeze(); uvs.Freeze(); idx.Freeze();
            geo.Positions = points; geo.TextureCoordinates = uvs; geo.TriangleIndices = idx;
            if (seeThrough)
            {
                var centers = new float[nv / 3 * 3];
                for (int t = 0; t < nv / 3; t++)
                    for (int c = 0; c < 3; c++)
                        centers[t * 3 + c] = (part.Positions[t * 9 + c] + part.Positions[t * 9 + 3 + c] + part.Positions[t * 9 + 6 + c]) / 3f;
                _cutouts.Add((geo, centers));
            }
            else geo.Freeze();
            Brush brush;
            if (part.Bgra != null)
            {
                var bmp = BitmapSource.Create(part.TexW, part.TexH, 96, 96, PixelFormats.Bgra32, null, part.Bgra, part.TexW * 4);
                bmp.Freeze();
                brush = new ImageBrush(bmp) { ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 1, 1), TileMode = TileMode.Tile };
            }
            else brush = new SolidColorBrush(Color.FromArgb(255, (byte)(part.Flat >> 0), (byte)(part.Flat >> 8), (byte)(part.Flat >> 16)));
            brush.Freeze();
            var mat = new DiffuseMaterial(brush); mat.Freeze();
            var gm = new GeometryModel3D(geo, mat) { BackMaterial = mat };   // drawn from both sides: the game's single-sided cards stay visible
            if (seeThrough) later.Add(gm);
            else { gm.Freeze(); group.Children.Add(gm); }
        }
        foreach (var gm in later) group.Children.Add(gm);
        if (later.Count == 0) group.Freeze();
        _model.Content = group;
        if (_cutouts.Count > 0) SortCutouts();
    }

    public void Clear()
    {
        _model.Content = null;
        _mesh = null;
        _cutouts.Clear(); _sortTimer.Stop();
        _generation++;
        if (_handle != 0) { GlMeshRenderer.Shared.Release(_handle); _handle = 0; }
        _image.Source = null; _frame = null;
    }

    /// <summary>Back to the first view: the whole model framed from the starting direction.</summary>
    public void Reset()
    {
        _yaw = _yaw0; _pitch = _pitch0; _target = _center;
        _distance = _radius / Math.Sin(_camera.FieldOfView * Math.PI / 360) * 0.8;   // the bounding sphere over-frames most shapes
        Place();
    }

    private void Place()
    {
        double a = _yaw * Math.PI / 180, p = _pitch * Math.PI / 180;
        // game direction (cos p cos a, cos p sin a, sin p) in viewer space (x, z, y)
        var dir = new Vector3D(Math.Cos(p) * Math.Cos(a), Math.Sin(p), Math.Cos(p) * Math.Sin(a));
        _camera.Position = _target + dir * _distance;
        _camera.LookDirection = -dir;
        // near and far hug the model: a near plane far closer than the model wastes the depth buffer's precision, and
        // surfaces close together then flicker through each other when zoomed in
        double from = _distance - (_target - _center).Length;   // the model's centre along the view, roughly
        _camera.NearPlaneDistance = from > _radius ? Math.Max((from - _radius) * 0.8, _radius * 0.01) : Math.Max(_distance * 0.05, _radius * 0.005);
        _camera.FarPlaneDistance = Math.Max(from, _distance) + _radius * 1.5;
        RequestFrame();
        if (_cutouts.Count == 0) return;
        // while turning: at most every quarter second; once the camera rests: again right after
        if ((DateTime.UtcNow - _lastSort).TotalMilliseconds > 250) SortCutouts();
        _sortTimer.Stop(); _sortTimer.Start();
    }

    private void Begin(MouseButtonEventArgs e, bool pan)
    {
        if (_mesh == null) return;
        if (e.ClickCount == 2 && !pan) { Reset(); e.Handled = true; return; }
        _drag = e.GetPosition(this); _panning = pan;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (_drag is not { } from || _mesh == null) return;
        var now = e.GetPosition(this);
        double dx = now.X - from.X, dy = now.Y - from.Y;
        _drag = now;
        if (_panning)
        {
            // move the target in the camera's plane; one pixel = the view height at the target / the frame height
            double fov = _gl ? FovY(ActualWidth / Math.Max(1, ActualHeight)) : _camera.FieldOfView;
            double perPixel = 2 * _distance * Math.Tan(fov * Math.PI / 360) / Math.Max(1, ActualHeight);
            var look = _camera.LookDirection; look.Normalize();
            var right = Vector3D.CrossProduct(look, new Vector3D(0, 1, 0)); if (right.Length < 1e-6) right = new Vector3D(1, 0, 0); right.Normalize();
            var up = Vector3D.CrossProduct(right, look); up.Normalize();
            _target += (-dx * right + dy * up) * perPixel;
        }
        else
        {
            _yaw += dx * 0.4;   // the model follows the mouse, as in other 3D viewers
            _pitch = Math.Clamp(_pitch + dy * 0.4, -89, 89);
        }
        Place();
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (_mesh == null) return;
        e.Handled = true;
        _distance = Math.Clamp(_distance * (e.Delta > 0 ? 0.88 : 1 / 0.88), _radius * 0.05, _radius * 40);
        Place();
    }

    private static double Sq(double v) => v * v;

    /// <summary>The same model in a large window of its own (Escape or the close button ends it).</summary>
    public void OpenLarge(Window owner, string title, Brush plate)
    {
        if (_mesh == null) return;
        var big = new WuwaMeshView();
        var hint = new TextBlock { Text = "Drag: turn   ·   Right drag: move   ·   Wheel: zoom   ·   Double click: first view   ·   Esc: close",
                                   Margin = new Thickness(14, 0, 0, 10), FontSize = 12, Opacity = 0.55, VerticalAlignment = VerticalAlignment.Bottom,
                                   HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
        var root = new Grid { Background = plate ?? new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x20)) };
        root.Children.Add(big); root.Children.Add(hint);
        var w = new Window
        {
            Title = title, Owner = owner, Content = root, WindowState = WindowState.Maximized, ShowInTaskbar = false,
            Background = Brushes.Black, Foreground = Brushes.White, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        w.KeyDown += (_, e) => { if (e.Key == Key.Escape) w.Close(); };
        // hand focus back to the Studio before closing: otherwise Windows activates whatever app was used last
        w.Closing += (_, _) => { if (owner != null) { if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal; owner.Activate(); } };
        w.Closed += (_, _) => big.Clear();
        w.Loaded += (_, _) =>
        {
            big.Show(_mesh, _yaw0, _pitch0);
            big._yaw = _yaw; big._pitch = _pitch; big._target = _target; big._distance = _distance; big.Place();   // start where the small view is
        };
        w.Show();
    }
}
