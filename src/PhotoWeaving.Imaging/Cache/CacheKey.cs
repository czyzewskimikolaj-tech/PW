using System.Security.Cryptography;
using System.Text;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Imaging.Cache;

/// <summary>Entry kinds used by the application (free-form kinds are allowed; see <see cref="CacheKey"/>).</summary>
public static class CacheKinds
{
    public const string Proxy = "proxy";
    public const string Pyramid = "pyramid";
}

/// <summary>
/// Identity of a cache entry. The source fingerprint is part of the key, so a changed source never hits an entry built
/// from its old content. <see cref="Parameters"/> carries everything else the bytes depend on (proxy size, format version).
/// </summary>
public sealed record CacheKey
{
    public const int MaxKindLength = 32;
    public const int MaxParametersLength = 1024;
    private const string Version = "v1";

    public SourceFingerprint Source { get; }
    /// <summary>Lower-case ASCII letters, digits and '-', 1 to <see cref="MaxKindLength"/> characters.</summary>
    public string Kind { get; }
    public string Parameters { get; }

    public CacheKey(SourceFingerprint source, string kind, string parameters = "")
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(parameters);
        if (!source.IsValid) throw new ArgumentException("Invalid source fingerprint.", nameof(source));
        if (kind.Length is 0 or > MaxKindLength || !kind.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            throw new ArgumentException("Kind must be 1-32 characters [a-z0-9-].", nameof(kind));
        if (parameters.Length > MaxParametersLength || parameters.Any(char.IsControl))
            throw new ArgumentException("Parameters must be at most 1024 characters without control characters.", nameof(parameters));
        Source = source;
        Kind = kind;
        Parameters = parameters;
        Canonical = $"{Version}|{kind}|{source.SizeBytes}|{source.Sha256}|{parameters}";
        Stem = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical)))[..32];
    }

    public static CacheKey Proxy(SourceFingerprint source, string parameters = "") => new(source, CacheKinds.Proxy, parameters);
    public static CacheKey Pyramid(SourceFingerprint source, string parameters = "") => new(source, CacheKinds.Pyramid, parameters);

    /// <summary>Stored in the entry header; parsed back when the store is opened.</summary>
    internal string Canonical { get; }

    /// <summary>File name stem: first 32 hex digits of SHA-256 of <see cref="Canonical"/>.</summary>
    internal string Stem { get; }

    internal static CacheKey? TryParseCanonical(string canonical)
    {
        var parts = canonical.Split('|', 5);
        if (parts.Length != 5 || parts[0] != Version || !long.TryParse(parts[2], out var size)) return null;
        try
        {
            return new CacheKey(new SourceFingerprint(size, parts[3]), parts[1], parts[4]);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public bool Equals(CacheKey? other) => other is not null && Canonical == other.Canonical;
    public override int GetHashCode() => Canonical.GetHashCode(StringComparison.Ordinal);
    public override string ToString() => Canonical;
}
