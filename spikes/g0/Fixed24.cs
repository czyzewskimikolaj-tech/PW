namespace G0;

/// <summary>
/// 24-bit fixed-point values packed into the RGB channels of an RGBA8888 texel.
/// Positions: range [-32768, 32768), step 1/256 px. Slopes: range [-8, 8), step 2^-20.
/// </summary>
public static class Fixed24
{
    public const double PosScale = 256.0;
    public const double PosBias = 32768.0;
    public const double SlopeScale = 1048576.0;
    public const double SlopeBias = 8.0;

    public static uint EncodePos(double v) => Encode(v, PosScale, PosBias);
    public static uint EncodeSlope(double v) => Encode(v, SlopeScale, SlopeBias);
    public static double DecodePos(uint k) => k / PosScale - PosBias;
    public static double DecodeSlope(uint k) => k / SlopeScale - SlopeBias;

    static uint Encode(double v, double scale, double bias)
    {
        double k = Math.Round((v + bias) * scale);
        if (k < 0 || k > 0xFFFFFF) throw new ArgumentOutOfRangeException(nameof(v), v, "Value outside the 24-bit range");
        return (uint)k;
    }

    /// <summary>Writes k into an RGBA8888 buffer at texel index i (R = high byte, A = 255).</summary>
    public static void Put(byte[] rgba, int i, uint k)
    {
        rgba[i * 4 + 0] = (byte)(k >> 16);
        rgba[i * 4 + 1] = (byte)(k >> 8);
        rgba[i * 4 + 2] = (byte)k;
        rgba[i * 4 + 3] = 255;
    }

    public static uint Get(ReadOnlySpan<byte> rgba, int i) =>
        ((uint)rgba[i * 4] << 16) | ((uint)rgba[i * 4 + 1] << 8) | rgba[i * 4 + 2];

    /// <summary>SkSL helpers shared by the scene and the table test shaders.</summary>
    public const string Sksl = """
        float dec24(half4 c) { float3 b = floor(float3(c.rgb) * 255.0 + 0.5); return b.r * 65536.0 + b.g * 256.0 + b.b; }
        float decPos(half4 c) { return dec24(c) * (1.0 / 256.0) - 32768.0; }
        float decSlope(half4 c) { return dec24(c) * (1.0 / 1048576.0) - 8.0; }
        half4 encPos(float v) {
            float k = floor((v + 32768.0) * 256.0 + 0.5);
            float r = floor(k / 65536.0);
            float g = floor((k - r * 65536.0) / 256.0);
            float b = k - r * 65536.0 - g * 256.0;
            return half4(half(r / 255.0), half(g / 255.0), half(b / 255.0), 1.0);
        }
        """;
}
