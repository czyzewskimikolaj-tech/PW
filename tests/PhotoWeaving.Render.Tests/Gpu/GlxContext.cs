using System.Runtime.InteropServices;
using SkiaSharp;

namespace PhotoWeaving.Render.Tests.Gpu;

/// <summary>
/// An off-screen OpenGL context on Linux (GLX pbuffer, e.g. Mesa llvmpipe under <c>xvfb-run</c>) with a SkiaSharp
/// <see cref="GRContext"/>, for correctness of the GPU path only. Current on the creating thread; use it from that thread.
/// </summary>
internal sealed partial class GlxContext : IDisposable
{
    private const string X11 = "libX11.so.6";
    private const string Gl = "libGL.so.1";

    private readonly IntPtr _display;
    private readonly IntPtr _context;
    private readonly IntPtr _pbuffer;
    private readonly GRGlInterface _interface;

    public GRContext Context { get; }

    public string Renderer { get; }

    private GlxContext(IntPtr display, IntPtr context, IntPtr pbuffer, GRGlInterface glInterface, GRContext grContext, string renderer)
    {
        (_display, _context, _pbuffer, _interface, Context, Renderer) = (display, context, pbuffer, glInterface, grContext, renderer);
    }

    /// <summary>The context, or null with the reason when there is no display, GLX or GL driver.</summary>
    /// <summary>
    /// xUnit collection shared by the GPU test classes: Xlib without XInitThreads is not safe when two classes open
    /// displays in parallel ("XOpenDisplay failed" on a random test), so the classes run one after another.
    /// </summary>
    public const string Collection = "GLX";

    public static GlxContext? TryCreate(out string reason)
    {
        if (!OperatingSystem.IsLinux())
        {
            reason = "GLX context only on Linux";
            return null;
        }
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            reason = "no DISPLAY (run under xvfb-run)";
            return null;
        }
        IntPtr display;
        try
        {
            display = XOpenDisplay(IntPtr.Zero);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            reason = $"libX11 unavailable: {e.Message}";
            return null;
        }
        if (display == IntPtr.Zero)
        {
            reason = "XOpenDisplay failed";
            return null;
        }
        try
        {
            int[] attributes =
            [
                0x8010, 0x4, // GLX_DRAWABLE_TYPE, GLX_PBUFFER_BIT
                0x8011, 0x1, // GLX_RENDER_TYPE, GLX_RGBA_BIT
                8, 8, 9, 8, 10, 8, 11, 8, // GLX_RED_SIZE .. GLX_ALPHA_SIZE
                0,
            ];
            var configs = glXChooseFBConfig(display, XDefaultScreen(display), attributes, out var count);
            if (configs == IntPtr.Zero || count < 1)
                return Fail(display, "no GLX pbuffer config", out reason);
            var config = Marshal.ReadIntPtr(configs);
            XFree(configs);
            var context = glXCreateNewContext(display, config, 0x8014 /* GLX_RGBA_TYPE */, IntPtr.Zero, 1);
            if (context == IntPtr.Zero)
                return Fail(display, "glXCreateNewContext failed", out reason);
            var pbuffer = glXCreatePbuffer(display, config, [0x8041, 16, 0x8040, 16, 0]); // GLX_PBUFFER_WIDTH, _HEIGHT
            if (pbuffer == IntPtr.Zero || glXMakeContextCurrent(display, pbuffer, pbuffer, context) == 0)
            {
                glXDestroyContext(display, context);
                return Fail(display, "pbuffer or glXMakeContextCurrent failed", out reason);
            }
            // Skia's native GLX loader; a custom glXGetProcAddressARB loader crashes: GLX returns stubs for unknown
            // names (eglQueryString), and Skia calls them
            var glInterface = GRGlInterface.Create();
            var grContext = glInterface is null ? null : GRContext.CreateGl(glInterface);
            if (grContext is null)
            {
                glInterface?.Dispose();
                glXMakeContextCurrent(display, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                glXDestroyPbuffer(display, pbuffer);
                glXDestroyContext(display, context);
                return Fail(display, "GRContext.CreateGl failed", out reason);
            }
            var getString = Marshal.GetDelegateForFunctionPointer<GlGetString>(glXGetProcAddressARB("glGetString"));
            var renderer = Marshal.PtrToStringAnsi(getString(0x1F01 /* GL_RENDERER */)) ?? "?";
            reason = "";
            return new GlxContext(display, context, pbuffer, glInterface!, grContext, renderer);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return Fail(display, $"libGL unavailable: {e.Message}", out reason);
        }
    }

    /// <summary>
    /// A GPU surface for <paramref name="info"/> on this context; for <see cref="SKColorType.RgbaF32"/> (not renderable
    /// in GL) an <see cref="SKColorType.RgbaF16"/> surface, read back as F32.
    /// </summary>
    public SKSurface? Surface(SKImageInfo info) =>
        SKSurface.Create(Context, false, info.ColorType == SKColorType.RgbaF32 ? info.WithColorType(SKColorType.RgbaF16) : info);

    public void Dispose()
    {
        Context.Dispose();
        _interface.Dispose();
        glXMakeContextCurrent(_display, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        glXDestroyPbuffer(_display, _pbuffer);
        glXDestroyContext(_display, _context);
        XCloseDisplay(_display);
    }

    private static GlxContext? Fail(IntPtr display, string why, out string reason)
    {
        XCloseDisplay(display);
        reason = why;
        return null;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GlGetString(int name);

    [LibraryImport(X11)]
    private static partial IntPtr XOpenDisplay(IntPtr name);

    [LibraryImport(X11)]
    private static partial int XCloseDisplay(IntPtr display);

    [LibraryImport(X11)]
    private static partial int XDefaultScreen(IntPtr display);

    [LibraryImport(X11)]
    private static partial int XFree(IntPtr data);

    [LibraryImport(Gl)]
    private static partial IntPtr glXChooseFBConfig(IntPtr display, int screen, int[] attributes, out int count);

    [LibraryImport(Gl)]
    private static partial IntPtr glXCreateNewContext(IntPtr display, IntPtr config, int renderType, IntPtr share, int direct);

    [LibraryImport(Gl)]
    private static partial IntPtr glXCreatePbuffer(IntPtr display, IntPtr config, int[] attributes);

    [LibraryImport(Gl)]
    private static partial int glXMakeContextCurrent(IntPtr display, IntPtr draw, IntPtr read, IntPtr context);

    [LibraryImport(Gl)]
    private static partial void glXDestroyPbuffer(IntPtr display, IntPtr pbuffer);

    [LibraryImport(Gl)]
    private static partial void glXDestroyContext(IntPtr display, IntPtr context);

    [LibraryImport(Gl, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr glXGetProcAddressARB(string name);
}
