using PhotoWeaving.Render.Shader;
using SkiaSharp;

namespace PhotoWeaving.Render.Tests.Shader;

/// <summary>The generated SkSL of every supported scene compiles.</summary>
public class SkslCompileTests
{
    [Theory, MemberData(nameof(ShaderScenes.Names), MemberType = typeof(ShaderScenes))]
    public void Full_variant_compiles(string name)
    {
        var scene = ShaderScenes.Scene(name);
        using var shader = WeaveShader.Create(scene.Project, scene.Sources);
        var sksl = shader.Sksl(shader.FullVariant);
        using var effect = SKRuntimeEffect.CreateShader(sksl, out var errors);
        Assert.True(effect is not null, $"{name}: {errors}");
    }
}
