namespace PhotoWeaving.Imaging.Import;

/// <summary>
/// Colour profile of a source as found in the file: the embedded ICC bytes unchanged, or an explicit "no profile,
/// assumed sRGB". No conversion happens at import; the renderer converts.
/// </summary>
public sealed class SourceColorProfile : IEquatable<SourceColorProfile>
{
    private readonly byte[] _icc;

    private SourceColorProfile(byte[] icc) => _icc = icc;

    /// <summary>The file carries no ICC profile; treat its pixels as sRGB.</summary>
    public static SourceColorProfile AssumedSrgb { get; } = new([]);

    /// <summary>Wraps a copy of the embedded profile bytes.</summary>
    public static SourceColorProfile Embedded(ReadOnlySpan<byte> icc)
    {
        if (icc.IsEmpty) throw new ArgumentException("An embedded ICC profile cannot be empty.", nameof(icc));
        return new SourceColorProfile(icc.ToArray());
    }

    public bool IsEmbedded => _icc.Length > 0;

    /// <summary>Embedded ICC bytes exactly as stored in the file; empty for <see cref="AssumedSrgb"/>.</summary>
    public ReadOnlyMemory<byte> IccBytes => _icc;

    public bool Equals(SourceColorProfile? other) =>
        other is not null && (ReferenceEquals(this, other) || _icc.AsSpan().SequenceEqual(other._icc));

    public override bool Equals(object? obj) => Equals(obj as SourceColorProfile);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(_icc);
        return hash.ToHashCode();
    }

    public override string ToString() => IsEmbedded ? $"ICC ({_icc.Length} B)" : "assumed sRGB";
}
