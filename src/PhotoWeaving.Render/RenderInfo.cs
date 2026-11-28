using SkiaSharp;

namespace PhotoWeaving.Render;

/// <summary>Renderer identity and a minimal SkSL self-check used by the skeleton smoke tests and <c>Cli version</c>.</summary>
public static class RenderInfo
{
    /// <summary>SkiaSharp native library version actually loaded.</summary>
    public static string SkiaVersion => SkiaSharpVersion.Native.ToString();

    private const string SmokeSksl = """
        uniform float4 color;
        half4 main(float2 p) { return half4(color); }
        """;

    /// <summary>Compiles a trivial runtime shader and fills a CPU raster surface with it; returns the top-left pixel.</summary>
    public static SKColor SmokeRenderCpu(SKColor color)
    {
        using var effect = SKRuntimeEffect.CreateShader(SmokeSksl, out var errors)
            ?? throw new InvalidOperationException("SkSL compile failed: " + errors);
        var uniforms = new SKRuntimeEffectUniforms(effect)
        {
            ["color"] = new[] { color.Red / 255f, color.Green / 255f, color.Blue / 255f, color.Alpha / 255f },
        };
        using var shader = effect.ToShader(uniforms);
        var info = new SKImageInfo(8, 8, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info) ?? throw new InvalidOperationException("Raster surface failed");
        using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
        surface.Canvas.DrawRect(0, 0, 8, 8, paint);
        using var bitmap = new SKBitmap(info);
        if (!surface.ReadPixels(info, bitmap.GetPixels(), info.RowBytes, 0, 0))
            throw new InvalidOperationException("ReadPixels failed");
        return bitmap.GetPixel(0, 0);
    }
}
