using NetVips;

namespace PhotoWeaving.Imaging;

/// <summary>Assembly marker and libvips start-up checks.</summary>
public static class ImagingAssembly
{
    public const string Name = "PhotoWeaving.Imaging";

    /// <summary>libvips version as "major.minor.micro".</summary>
    public static string VipsVersion =>
        $"{NetVips.NetVips.Version(0)}.{NetVips.NetVips.Version(1)}.{NetVips.NetVips.Version(2)}";

    /// <summary>True when libvips is loaded and initialised.</summary>
    public static bool IsVipsReady => ModuleInitializer.VipsInitialized;
}
