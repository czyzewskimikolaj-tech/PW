using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Weave;

namespace PhotoWeaving.Render.Textures;

public enum SceneTextureKind
{
    Source,
    OrderMap,
    Guides,
    LayerAtlas,
}

/// <summary>One texture of a scene; <see cref="Index"/> = source or atlas number, 0 for the others.</summary>
public readonly record struct SceneTexture(SceneTextureKind Kind, int Index, int Width, int Height, int BytesPerTexel)
{
    public long Bytes => (long)Width * Height * BytesPerTexel;
}

/// <summary>Size of a source texture handed to the shader (proxy or pyramid level), in texels.</summary>
public readonly record struct SourceTextureSize(int Width, int Height, int BytesPerTexel = 4);

public enum TextureBudgetError
{
    /// <summary>A texture side exceeds <see cref="TextureBudget.MaxSide"/>.</summary>
    SideTooLarge,
    /// <summary>The scene needs more than <see cref="TextureBudget.MaxTextures"/> textures.</summary>
    TooManyTextures,
}

public sealed class TextureBudgetException(TextureBudgetError error, SceneTexture? texture, int count, string message)
    : InvalidOperationException(message)
{
    public TextureBudgetError Error { get; } = error;

    /// <summary>The texture over the side limit (<see cref="TextureBudgetError.SideTooLarge"/>).</summary>
    public SceneTexture? Texture { get; } = texture;

    /// <summary>Textures the scene needs.</summary>
    public int Count { get; } = count;
}

/// <summary>
/// Texture set of a scene (budget: at most 8 = 4 sources, order map, guides, 2 layer atlases) and the size
/// of each. The order map is present when strips of different sets can cross (two sets, or a set and a single Bézier
/// strip), the guide table when there is a set, both layer atlases when there is a single Bézier strip.
/// </summary>
public static class TextureBudget
{
    public const int MaxTextures = 8;

    /// <summary>Largest texture side the renderer accepts (D3D11 on the target laptop, docs/srodowisko.md).</summary>
    public const int MaxSide = 16_384;

    public const int LayerAtlasCount = 2;

    /// <summary>Layer atlas size: 8 slots 1024², 32 slots 512² or 128 slots 256².</summary>
    public const int LayerAtlasWidth = 4096;
    public const int LayerAtlasHeight = 2048;
    public const int LayerAtlasBytesPerTexel = 4;

    /// <summary>Textures of a scene in binding order; throws <see cref="TextureBudgetException"/> beyond the budget.</summary>
    public static IReadOnlyList<SceneTexture> Plan(IReadOnlyList<SourceTextureSize> sources, int stripSets, int bezierStrips)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentOutOfRangeException.ThrowIfNegative(stripSets);
        ArgumentOutOfRangeException.ThrowIfNegative(bezierStrips);

        var textures = new List<SceneTexture>();
        for (var i = 0; i < sources.Count; i++)
        {
            var s = sources[i];
            if (s.Width <= 0 || s.Height <= 0 || s.BytesPerTexel <= 0) throw new ArgumentOutOfRangeException(nameof(sources), s, "Empty source texture.");
            textures.Add(new SceneTexture(SceneTextureKind.Source, i, s.Width, s.Height, s.BytesPerTexel));
        }
        if (stripSets >= 2 || (stripSets >= 1 && bezierStrips >= 1))
            textures.Add(new SceneTexture(SceneTextureKind.OrderMap, 0, OrderMap.Width, OrderMap.Height, OrderMapTexture.BytesPerTexel));
        if (stripSets >= 1)
            textures.Add(new SceneTexture(SceneTextureKind.Guides, 0, GuideTexture.Width, GuideTexture.HeightFor(stripSets), GuideTable.BytesPerTexel));
        if (bezierStrips >= 1)
            for (var a = 0; a < LayerAtlasCount; a++)
                textures.Add(new SceneTexture(SceneTextureKind.LayerAtlas, a, LayerAtlasWidth, LayerAtlasHeight, LayerAtlasBytesPerTexel));

        foreach (var t in textures)
            if (t.Width > MaxSide || t.Height > MaxSide)
                throw new TextureBudgetException(TextureBudgetError.SideTooLarge, t, textures.Count,
                    $"{t.Kind} {t.Index}: {t.Width} × {t.Height} exceeds the texture side limit {MaxSide}.");
        if (textures.Count > MaxTextures)
            throw new TextureBudgetException(TextureBudgetError.TooManyTextures, null, textures.Count,
                $"The scene needs {textures.Count} textures, the budget is {MaxTextures}.");
        return textures;
    }

    public static long TotalBytes(IReadOnlyList<SceneTexture> textures) => textures.Sum(t => t.Bytes);
}
