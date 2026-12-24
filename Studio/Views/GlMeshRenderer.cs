using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using WuwaExtract;

namespace ResonanceStudio.Views;

/// <summary>Draws model views with OpenGL into an image, off screen, on a thread of its own. Pixels whose texture alpha is
/// below one half are thrown away (the game's cut-out leaves and hair cards), so whatever lies behind them shows. The context
/// is made directly through Windows (not GLFW), so it never meets Snooper's window, which lives on its own thread.
/// If OpenGL cannot start, Ready stays false and the caller keeps its own drawing.</summary>
internal sealed class GlMeshRenderer
{
    private static readonly Lazy<GlMeshRenderer> _shared = new(() => new GlMeshRenderer(), LazyThreadSafetyMode.ExecutionAndPublication);
    public static GlMeshRenderer Shared => _shared.Value;

    public bool Ready { get; private set; }
    public string Failure { get; private set; }

    private readonly BlockingCollection<Action> _jobs = new();
    private readonly ManualResetEventSlim _started = new();
    private int _program, _uMvp, _uFlat, _uUseTex;
    private int _fbo, _color, _depth, _resolveFbo, _resolveColor, _fbW, _fbH;
    private int _next = 1;
    private readonly Dictionary<int, List<GpuPart>> _meshes = new();

    private sealed class GpuPart
    {
        public int Vao, Vbo, Tex, Count;
        public Vector4 Flat;
    }

    private GlMeshRenderer()
    {
        var t = new Thread(Loop) { IsBackground = true, Name = "Model view (OpenGL)" };
        t.Start();
        _started.Wait(TimeSpan.FromSeconds(10));
    }

    private void Loop()
    {
        try { MakeContext(); MakeProgram(); Ready = true; Serilog.Log.Information("Model view: OpenGL {Version} on {Renderer}", GL.GetString(StringName.Version), GL.GetString(StringName.Renderer)); }
        catch (Exception e) { Failure = e.Message; Serilog.Log.Warning("Model view: OpenGL unavailable ({Reason}); using the plain 3D view", e.Message); }
        _started.Set();
        if (!Ready) return;
        foreach (var job in _jobs.GetConsumingEnumerable())
            try { job(); } catch (Exception) { /* a failed job only loses its own picture */ }
    }

    private Task<T> Run<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Ready) { tcs.SetException(new InvalidOperationException(Failure ?? "OpenGL is not available")); return tcs.Task; }
        _jobs.Add(() => { try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); } });
        return tcs.Task;
    }

    /// <summary>Puts a mesh on the graphics card; the handle draws it until Release.</summary>
    public Task<int> Upload(Thumbnails.ViewMesh mesh) => Run(() =>
    {
        var parts = new List<GpuPart>();
        foreach (var part in mesh.Parts)
        {
            int nv = part.Positions.Length / 3;
            var data = new float[nv * 5];
            for (int i = 0; i < nv; i++)
            {
                data[i * 5] = part.Positions[i * 3]; data[i * 5 + 1] = part.Positions[i * 3 + 1]; data[i * 5 + 2] = part.Positions[i * 3 + 2];
                data[i * 5 + 3] = part.Uvs[i * 2]; data[i * 5 + 4] = part.Uvs[i * 2 + 1];
            }
            var g = new GpuPart { Count = nv, Vao = GL.GenVertexArray(), Vbo = GL.GenBuffer() };
            GL.BindVertexArray(g.Vao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, g.Vbo);
            GL.BufferData(BufferTarget.ArrayBuffer, data.Length * sizeof(float), data, BufferUsageHint.StaticDraw);
            GL.EnableVertexAttribArray(0);
            GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 5 * sizeof(float), 0);
            GL.EnableVertexAttribArray(1);
            GL.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, 5 * sizeof(float), 3 * sizeof(float));
            GL.BindVertexArray(0);
            if (part.Bgra != null)
            {
                g.Tex = GL.GenTexture();
                GL.BindTexture(TextureTarget.Texture2D, g.Tex);
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, part.TexW, part.TexH, 0, PixelFormat.Bgra, PixelType.UnsignedByte, part.Bgra);
                GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
            }
            g.Flat = new Vector4((part.Flat & 0xFF) / 255f, ((part.Flat >> 8) & 0xFF) / 255f, ((part.Flat >> 16) & 0xFF) / 255f, 1f);
            parts.Add(g);
        }
        int h = _next++;
        _meshes[h] = parts;
        return h;
    });

    public void Release(int handle)
    {
        if (!Ready || handle == 0) return;
        _jobs.Add(() =>
        {
            if (!_meshes.Remove(handle, out var parts)) return;
            foreach (var g in parts)
            {
                GL.DeleteVertexArray(g.Vao); GL.DeleteBuffer(g.Vbo);
                if (g.Tex != 0) GL.DeleteTexture(g.Tex);
            }
        });
    }

    /// <summary>One picture of a mesh: w x h pixels, premultiplied BGRA, top row first; transparent where nothing is drawn.</summary>
    public Task<byte[]> Render(int handle, int w, int h, Matrix4 viewProjection) => Run(() =>
    {
        if (!_meshes.TryGetValue(handle, out var parts)) return null;
        Size(w, h);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        GL.Viewport(0, 0, w, h);
        GL.ClearColor(0, 0, 0, 0);
        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        GL.Enable(EnableCap.DepthTest);
        GL.Disable(EnableCap.CullFace);   // the game's single-sided cards are seen from both sides
        GL.UseProgram(_program);
        var mvp = viewProjection * Matrix4.CreateScale(1, -1, 1);   // read back top row first
        GL.UniformMatrix4(_uMvp, true, ref mvp);   // OpenTK matrices are row-major: the shader multiplies a row vector by them
        GL.ActiveTexture(TextureUnit.Texture0);
        foreach (var g in parts)
        {
            GL.Uniform1(_uUseTex, g.Tex != 0 ? 1 : 0);
            GL.Uniform4(_uFlat, g.Flat);
            GL.BindTexture(TextureTarget.Texture2D, g.Tex);
            GL.BindVertexArray(g.Vao);
            GL.DrawArrays(PrimitiveType.Triangles, 0, g.Count);
        }
        GL.BindVertexArray(0);
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _fbo);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _resolveFbo);
        GL.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _resolveFbo);
        var px = new byte[w * h * 4];
        GL.ReadPixels(0, 0, w, h, PixelFormat.Bgra, PixelType.UnsignedByte, px);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        return px;
    });

    private void Size(int w, int h)
    {
        if (w == _fbW && h == _fbH && _fbo != 0) return;
        if (_fbo != 0)
        {
            GL.DeleteFramebuffer(_fbo); GL.DeleteFramebuffer(_resolveFbo);
            GL.DeleteRenderbuffer(_color); GL.DeleteRenderbuffer(_depth); GL.DeleteRenderbuffer(_resolveColor);
        }
        _fbW = w; _fbH = h;
        const int samples = 4;
        _fbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        _color = GL.GenRenderbuffer();
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _color);
        GL.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, samples, RenderbufferStorage.Rgba8, w, h);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, _color);
        _depth = GL.GenRenderbuffer();
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _depth);
        GL.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, samples, RenderbufferStorage.DepthComponent24, w, h);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, _depth);
        _resolveFbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _resolveFbo);
        _resolveColor = GL.GenRenderbuffer();
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _resolveColor);
        GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.Rgba8, w, h);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, _resolveColor);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }

    private void MakeProgram()
    {
        const string vs = @"#version 330 core
layout(location = 0) in vec3 pos;
layout(location = 1) in vec2 tex;
uniform mat4 mvp;
out vec2 uv;
void main() { uv = tex; gl_Position = vec4(pos, 1.0) * mvp; }";
        const string fs = @"#version 330 core
in vec2 uv;
uniform sampler2D image;
uniform int useTex;
uniform vec4 flatColor;
out vec4 color;
void main()
{
    vec4 c = useTex == 1 ? texture(image, uv) : flatColor;
    // the cut-out test reads the full-size texture: averaged smaller copies would thin out grass blades and hair tips
    float a = useTex == 1 ? textureLod(image, uv, 0.0).a : 1.0;
    if (a < 0.5) discard;   // cut-out pixel: whatever is behind it shows
    color = vec4(c.rgb, 1.0);
}";
        int Compile(ShaderType type, string src)
        {
            int s = GL.CreateShader(type);
            GL.ShaderSource(s, src);
            GL.CompileShader(s);
            GL.GetShader(s, ShaderParameter.CompileStatus, out int ok);
            if (ok == 0) throw new InvalidOperationException("shader: " + GL.GetShaderInfoLog(s));
            return s;
        }
        int v = Compile(ShaderType.VertexShader, vs), f = Compile(ShaderType.FragmentShader, fs);
        _program = GL.CreateProgram();
        GL.AttachShader(_program, v); GL.AttachShader(_program, f);
        GL.LinkProgram(_program);
        GL.GetProgram(_program, GetProgramParameterName.LinkStatus, out int linked);
        if (linked == 0) throw new InvalidOperationException("program: " + GL.GetProgramInfoLog(_program));
        GL.DeleteShader(v); GL.DeleteShader(f);
        _uMvp = GL.GetUniformLocation(_program, "mvp");
        _uFlat = GL.GetUniformLocation(_program, "flatColor");
        _uUseTex = GL.GetUniformLocation(_program, "useTex");
        GL.UseProgram(_program);
        GL.Uniform1(GL.GetUniformLocation(_program, "image"), 0);
    }

    // ------------------------------------------------------------------ a context through Windows itself (WGL)

    private void MakeContext()
    {
        var hwnd = CreateWindowEx(0, "STATIC", "", 0x80000000 /* WS_POPUP */, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("no window for OpenGL");
        var dc = GetDC(hwnd);
        var pfd = new PIXELFORMATDESCRIPTOR
        {
            nSize = (short)Marshal.SizeOf<PIXELFORMATDESCRIPTOR>(), nVersion = 1,
            dwFlags = 0x04 | 0x20 | 0x01,   // draw to window, support OpenGL, double buffer
            iPixelType = 0, cColorBits = 32, cDepthBits = 24, cStencilBits = 8,
        };
        int format = ChoosePixelFormat(dc, ref pfd);
        if (format == 0 || !SetPixelFormat(dc, format, ref pfd)) throw new InvalidOperationException("no OpenGL pixel format");
        var rc = wglCreateContext(dc);
        if (rc == IntPtr.Zero || !wglMakeCurrent(dc, rc)) throw new InvalidOperationException("no OpenGL context");
        GL.LoadBindings(new Bindings());
        GL.GetInteger(GetPName.MajorVersion, out int major);
        if (major < 3) throw new InvalidOperationException("OpenGL 3.3 is needed");
    }

    private sealed class Bindings : OpenTK.IBindingsContext
    {
        private static readonly IntPtr Lib = LoadLibrary("opengl32.dll");
        public IntPtr GetProcAddress(string name)
        {
            var p = wglGetProcAddress(name);
            long v = p.ToInt64();
            return v is 0 or 1 or 2 or 3 or -1 ? GetProcAddressNative(Lib, name) : p;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PIXELFORMATDESCRIPTOR
    {
        public short nSize, nVersion; public int dwFlags; public byte iPixelType, cColorBits, cRedBits, cRedShift, cGreenBits, cGreenShift, cBlueBits,
            cBlueShift, cAlphaBits, cAlphaShift, cAccumBits, cAccumRedBits, cAccumGreenBits, cAccumBlueBits, cAccumAlphaBits, cDepthBits, cStencilBits,
            cAuxBuffers, iLayerType, bReserved; public int dwLayerMask, dwVisibleMask, dwDamageMask;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("gdi32.dll")] private static extern int ChoosePixelFormat(IntPtr dc, ref PIXELFORMATDESCRIPTOR pfd);
    [DllImport("gdi32.dll")] private static extern bool SetPixelFormat(IntPtr dc, int format, ref PIXELFORMATDESCRIPTOR pfd);
    [DllImport("opengl32.dll")] private static extern IntPtr wglCreateContext(IntPtr dc);
    [DllImport("opengl32.dll")] private static extern bool wglMakeCurrent(IntPtr dc, IntPtr rc);
    [DllImport("opengl32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr wglGetProcAddress(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibrary(string name);
    [DllImport("kernel32.dll", EntryPoint = "GetProcAddress", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddressNative(IntPtr lib, string name);
}
