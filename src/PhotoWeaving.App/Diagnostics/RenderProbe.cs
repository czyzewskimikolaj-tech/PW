using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Egl;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;

namespace PhotoWeaving.App.Diagnostics;

/// <summary>What the compositor actually rendered the window with, read on the render thread inside a frame.</summary>
/// <param name="Mode">AngleEgl/D3D11, AngleEgl/D3D9, Egl, Glx, Wgl, Vulkan, Software or the context type name.</param>
/// <param name="ContextType">Type of the platform graphics context that drew the frame, or "none".</param>
/// <param name="GrContextBackend">SkiaSharp <c>GRContext.Backend</c>, or null when Skia drew on the CPU.</param>
public sealed record RenderInfo(string Mode, string ContextType, string? GrContextBackend, string? GlVersion, string? GlRenderer)
{
    public bool HasGrContext => GrContextBackend is not null;

    public static RenderInfo Software { get; } = new("Software", "none", null, null, null);
}

/// <summary>
/// Invisible 1×1 composition visual: its first <see cref="OnRender"/> leases the Skia API of the frame being drawn
/// (<see cref="ISkiaSharpApiLeaseFeature"/>) and reports the GRContext and the platform graphics context it runs on.
/// The public Avalonia API has no getter for the chosen rendering mode, so the probe reads it from the frame itself.
/// </summary>
internal sealed class RenderProbe : CompositionCustomVisualHandler
{
    private const int GlRendererName = 0x1F01;
    private const int GlVersionName = 0x1F02;

    private readonly Action<RenderInfo, long> _onFirstFrame;
    private int _done;

    /// <param name="onFirstFrame">Called once on the render thread with the result and <see cref="Environment.TickCount64"/>.</param>
    public RenderProbe(Action<RenderInfo, long> onFirstFrame) => _onFirstFrame = onFirstFrame;

    /// <summary>Attaches the probe as the child visual of <paramref name="element"/>; returns false without a compositor.</summary>
    public static bool AttachTo(Visual element, RenderProbe probe)
    {
        if (ElementComposition.GetElementVisual(element)?.Compositor is not { } compositor) return false;
        var visual = compositor.CreateCustomVisual(probe);
        visual.Size = new Vector(1, 1);
        ElementComposition.SetElementChildVisual(element, visual);
        visual.SendHandlerMessage(InvalidateMessage);
        return true;
    }

    public static void Detach(Visual element) => ElementComposition.SetElementChildVisual(element, null);

    private static readonly object InvalidateMessage = new();

    public override void OnMessage(object message)
    {
        if (ReferenceEquals(message, InvalidateMessage)) Invalidate();
    }

    public override void OnRender(ImmediateDrawingContext context)
    {
        if (Interlocked.Exchange(ref _done, 1) != 0) return;
        long now = Environment.TickCount64;
        RenderInfo info;
        try
        {
            info = Read(context);
        }
        catch (Exception ex)
        {
            info = new RenderInfo(RenderInfo.Software.Mode, "probe failed: " + ex.GetType().Name + ": " + ex.Message, null, null, null);
        }
        _onFirstFrame(info, now);
    }

    private static RenderInfo Read(ImmediateDrawingContext context)
    {
        if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature feature)
            return RenderInfo.Software with { ContextType = "no Skia lease" };
        using var lease = feature.Lease();
        string? backend = lease.GrContext?.Backend.ToString();
        using var platform = lease.TryLeasePlatformGraphicsApi();
        if (platform?.Context is not { } graphics)
            return backend is null ? RenderInfo.Software : new RenderInfo("unknown", "none", backend, null, null);

        string? glVersion = null, glRenderer = null;
        if (graphics is IGlContext gl)
        {
            glVersion = gl.Version.Type + " " + gl.Version.Major + "." + gl.Version.Minor + "; " + GlString(gl, GlVersionName);
            glRenderer = GlString(gl, GlRendererName);
        }
        return new RenderInfo(ModeOf(graphics), graphics.GetType().FullName ?? graphics.GetType().Name, backend, glVersion, glRenderer);
    }

    /// <summary>Maps the context type to a rendering mode name; ANGLE's back end is read from its EGL display.</summary>
    internal static string ModeOf(IPlatformGraphicsContext graphics)
    {
        if (graphics is EglContext egl)
        {
            var display = egl.Display;
            if (!display.GetType().Name.Contains("Angle", StringComparison.Ordinal)) return "Egl";
            // AngleWin32EglDisplay.PlatformApi is internal; reflection keeps the probe on the public surface otherwise
            object? api = display.GetType().GetProperty("PlatformApi", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?.GetValue(display);
            return api?.ToString() switch
            {
                "DirectX11" => "AngleEgl/D3D11",
                "DirectX9" => "AngleEgl/D3D9",
                { } other => "AngleEgl/" + other,
                null => "AngleEgl",
            };
        }
        string name = graphics.GetType().Name;
        if (name.Contains("Glx", StringComparison.Ordinal)) return "Glx";
        if (name.Contains("Wgl", StringComparison.Ordinal)) return "Wgl";
        if (name.Contains("Vulkan", StringComparison.Ordinal)) return "Vulkan";
        return name;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr GlGetString(int name);

    // the context is current: Skia is drawing this frame with it
    private static string? GlString(IGlContext gl, int name)
    {
        IntPtr proc = gl.GlInterface.GetProcAddress("glGetString");
        if (proc == IntPtr.Zero) return null;
        IntPtr text = Marshal.GetDelegateForFunctionPointer<GlGetString>(proc)(name);
        return text == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(text);
    }
}
