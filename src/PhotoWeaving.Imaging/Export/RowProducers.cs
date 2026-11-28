namespace PhotoWeaving.Imaging.Export;

/// <summary>Rows of one output image, produced in non-decreasing order from the band store.</summary>
internal interface IRowProducer
{
    int Width { get; }

    int Height { get; }

    RowEncoder Encoder { get; }

    void ProduceRow(int row, Span<byte> output);
}

/// <summary>Full resolution: canvas row → file samples.</summary>
internal sealed class FullRowProducer(BandStore store, RowEncoder encoder, int consumer) : IRowProducer
{
    public int Width => store.Width;

    public int Height => store.Height;

    public RowEncoder Encoder => encoder;

    public void ProduceRow(int row, Span<byte> output) => encoder.Encode(store.Row(consumer, row), output, store.Width);
}

/// <summary>
/// Downscaled version: area averaging (each output pixel is the exact area-weighted mean of the canvas pixels it covers)
/// on premultiplied values, separable, streaming. Memory: a few rows of the output width, independent of the canvas.
/// libvips <c>resize</c> on the 150 Mpx stream needed 600–925 MB per target, so the reduction is done here.
/// </summary>
internal sealed class DownscaleRowProducer : IRowProducer
{
    private readonly BandStore _store;
    private readonly int _consumer;
    private readonly AreaWeights _h, _v;
    private readonly float[] _canvasRow;
    private readonly double[] _acc;

    public DownscaleRowProducer(BandStore store, RowEncoder encoder, int consumer, int width, int height)
    {
        _store = store;
        _consumer = consumer;
        Encoder = encoder;
        Width = width;
        Height = height;
        _h = new AreaWeights(store.Width, width);
        _v = new AreaWeights(store.Height, height);
        _canvasRow = new float[store.Width * 4];
        _acc = new double[width * 4];
    }

    public int Width { get; }

    public int Height { get; }

    public RowEncoder Encoder { get; }

    public void ProduceRow(int row, Span<byte> output)
    {
        Array.Clear(_acc);
        int first = _v.Start[row];
        var wy = _v.Weights[row];
        for (int k = 0; k < wy.Length; k++)
        {
            Encoder.ToPremultipliedFloat(_store.Row(_consumer, first + k), _canvasRow, _store.Width);
            double w = wy[k];
            for (int i = 0; i < Width; i++)
            {
                int x0 = _h.Start[i];
                var wx = _h.Weights[i];
                double r = 0, g = 0, b = 0, a = 0;
                for (int j = 0; j < wx.Length; j++)
                {
                    int o = (x0 + j) * 4;
                    double q = wx[j];
                    r += q * _canvasRow[o];
                    g += q * _canvasRow[o + 1];
                    b += q * _canvasRow[o + 2];
                    a += q * _canvasRow[o + 3];
                }

                int t = i * 4;
                _acc[t] += w * r;
                _acc[t + 1] += w * g;
                _acc[t + 2] += w * b;
                _acc[t + 3] += w * a;
            }
        }

        Encoder.Quantize(_acc, output, Width);
    }
}

/// <summary>Area weights of a reduction from <c>source</c> to <c>target</c> samples; the weights of each target sample sum to 1.</summary>
internal sealed class AreaWeights
{
    public AreaWeights(int source, int target)
    {
        if (target < 1 || target > source) throw new ArgumentOutOfRangeException(nameof(target));
        Start = new int[target];
        Weights = new double[target][];
        double scale = (double)source / target;
        for (int i = 0; i < target; i++)
        {
            double a = i * scale, b = Math.Min(source, (i + 1) * scale);
            int s0 = (int)Math.Floor(a), s1 = Math.Min(source, (int)Math.Ceiling(b));
            var w = new double[s1 - s0];
            double sum = 0;
            for (int s = s0; s < s1; s++)
            {
                w[s - s0] = Math.Min(b, s + 1) - Math.Max(a, s);
                sum += w[s - s0];
            }

            for (int k = 0; k < w.Length; k++) w[k] /= sum;
            Start[i] = s0;
            Weights[i] = w;
        }
    }

    public int[] Start { get; }

    public double[][] Weights { get; }
}
