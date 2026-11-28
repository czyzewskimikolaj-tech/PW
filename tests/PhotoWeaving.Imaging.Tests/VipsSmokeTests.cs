using NetVips;

namespace PhotoWeaving.Imaging.Tests;

/// <summary>libvips from the NetVips.Native packages loads on Linux and Windows with every codec the import and export need.</summary>
public class VipsSmokeTests
{
    [Fact]
    public void Vips_is_initialised_with_expected_version()
    {
        Assert.True(ImagingAssembly.IsVipsReady, "libvips failed to initialise");
        Assert.StartsWith("8.", ImagingAssembly.VipsVersion);
    }

    [Theory]
    [InlineData(".jpg")]
    [InlineData(".png")]
    [InlineData(".webp")]
    [InlineData(".tif")]
    public void Format_round_trips_through_buffer(string suffix)
    {
        using var image = (Image.Black(64, 48, bands: 3) + new double[] { 10, 120, 240 }).Cast(Enums.BandFormat.Uchar);
        var bytes = image.WriteToBuffer(suffix);
        using var back = Image.NewFromBuffer(bytes);
        Assert.Equal(64, back.Width);
        Assert.Equal(48, back.Height);
    }

    [Fact]
    public void Lcms_icc_transform_is_available()
    {
        using var image = (Image.Black(8, 8, bands: 3) + 128).Cast(Enums.BandFormat.Uchar);
        using var tagged = image.IccTransform("srgb", inputProfile: "srgb");
        Assert.Equal(8, tagged.Width);
    }
}
