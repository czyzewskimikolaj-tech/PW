namespace PhotoWeaving.Render.Sources;

/// <summary>
/// <see cref="ISourceImage"/> over a packed pixel buffer in memory (for example a proxy, <c>Rgba8888</c> premultiplied).
/// The buffer is not copied; the caller must not change it while rendering.
/// </summary>
public sealed class MemorySourceImage : ISourceImage
{
    private readonly ReadOnlyMemory<byte> _pixels;
    private readonly int _rowBytes;

    public MemorySourceImage(int width, int height, ReadOnlyMemory<byte> pixels, SourceSampleType sampleType,
        SourceAlphaMode alphaMode, double scaleX = 1, double scaleY = 1)
    {
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width), "Image size must be positive.");
        _rowBytes = checked(width * SourceImages.BytesPerPixel(sampleType));
        if (pixels.Length != (long)_rowBytes * height)
            throw new ArgumentException("Buffer length does not match width × height × bytes per pixel.", nameof(pixels));
        Width = width;
        Height = height;
        _pixels = pixels;
        SampleType = sampleType;
        AlphaMode = alphaMode;
        ScaleX = scaleX;
        ScaleY = scaleY;
    }

    public int Width { get; }
    public int Height { get; }
    public double ScaleX { get; }
    public double ScaleY { get; }
    public SourceSampleType SampleType { get; }
    public SourceAlphaMode AlphaMode { get; }

    public void ReadRegion(int x, int y, int width, int height, Span<byte> destination, int strideBytes)
    {
        if (x < 0 || y < 0 || width < 0 || height < 0 || x + width > Width || y + height > Height)
            throw new ArgumentOutOfRangeException(nameof(x), "Region outside the image.");
        var bpp = SourceImages.BytesPerPixel(SampleType);
        var src = _pixels.Span;
        for (var r = 0; r < height; r++)
            src.Slice((y + r) * _rowBytes + x * bpp, width * bpp).CopyTo(destination.Slice(r * strideBytes));
    }
}
