namespace PhotoWeaving.Imaging.Import;

/// <summary>Process-wide libvips settings the importer relies on.</summary>
internal static class VipsSetup
{
    private static readonly Lazy<bool> Applied = new(() =>
    {
        // The operation cache would keep source files open (Windows: blocks moving or deleting them) and hand back
        // stale pixels after a source changes on disk under the same path. Imports never repeat an identical
        // operation, so caching gains nothing.
        NetVips.Cache.Max = 0;
        NetVips.Cache.MaxFiles = 0;
        return true;
    });

    public static void Ensure() => _ = Applied.Value;
}
