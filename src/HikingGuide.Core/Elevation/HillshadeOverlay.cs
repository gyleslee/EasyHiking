namespace HikingGuide.Core.Elevation;

/// <summary>地图阴影的逐像素不透明度；只压暗背光区域，不覆盖平地和受光面的底图颜色。</summary>
public static class HillshadeOverlay
{
    // 单独更新阴影身份，不使未改变的等高线缓存失效。
    public const string AlgorithmVersion = "shadow-signed-relief-3";
    private const int FilterRadius = 3;
    // One elevation sample for the derivative and one for cubic interpolation.
    public const int ElevationHalo = FilterRadius + 2;
    private static readonly int[] Weights = [1, 6, 15, 20, 15, 6, 1];
    private static readonly double FlatLight = Math.Sin(TerrainTileMath.LightAltitude * Math.PI / 180);

    public static double Opacity(double west, double east, double north, double south, double groundStep) =>
        ShadowOpacity(Deficit(west, east, north, south, groundStep));

    public static int MaxTileZoom(double resolutionMeters, double latitude) =>
        Math.Clamp(TerrainRgb.MaxNativeZoom(resolutionMeters, latitude) + 5, 14, 19);

    public static double Deficit(double west, double east, double north, double south, double groundStep)
    {
        if (!double.IsFinite(west) || !double.IsFinite(east) || !double.IsFinite(north) ||
            !double.IsFinite(south) || !double.IsFinite(groundStep) || groundStep <= 0) return double.NaN;
        var light = TerrainTileMath.Shade(west, east, north, south, groundStep);
        return (FlatLight - light) / FlatLight;
    }

    private static double ShadowOpacity(double deficit)
    {
        if (!(deficit > 0)) return 0;
        var shadow = Math.Min(deficit, 1);
        double alpha = shadow * shadow * (3 - 2 * shadow);
        // Lift mid-shadows while keeping the light boundary and darkest limit smooth.
        return alpha + .36 * alpha * (1 - alpha);
    }

    // Smooth signed illumination before clipping to shadow-only alpha. Keeping
    // both sides of the light boundary avoids a dark halo from blurring alpha.
    public static byte[] Rasterize(double[,] deficit, int cells, int size, CancellationToken token)
    {
        int nodes = cells + 3;
        int rows = nodes + 2 * FilterRadius;
        var sums = new double[rows, nodes];
        var weights = new int[rows, nodes];
        for (int y = 0; y < rows; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < nodes; x++)
            {
                for (int dx = 0; dx < Weights.Length; dx++)
                {
                    double value = deficit[y, x + dx];
                    if (!double.IsFinite(value)) continue;
                    sums[y, x] += value * Weights[dx];
                    weights[y, x] += Weights[dx];
                }
            }
        }
        var smooth = new double[nodes, nodes];
        for (int y = 0; y < nodes; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < nodes; x++)
            {
                if (!double.IsFinite(deficit[y + FilterRadius, x + FilterRadius])) continue;
                double total = 0;
                int weight = 0;
                for (int dy = 0; dy < Weights.Length; dy++)
                {
                    total += sums[y + dy, x] * Weights[dy];
                    weight += weights[y + dy, x] * Weights[dy];
                }
                smooth[y, x] = total / weight;
            }
        }

        var horizontal = new double[nodes, size];
        var positions = Enumerable.Range(0, size).Select(pixel =>
        {
            double node = (pixel + .5) * cells / size;
            int cell = (int)node;
            return (Cell: cell, Fraction: node - cell);
        }).ToArray();
        for (int y = 0; y < nodes; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < size; x++)
            {
                var (cell, fraction) = positions[x];
                horizontal[y, x] = Interpolate(smooth[y, cell], smooth[y, cell + 1], smooth[y, cell + 2],
                    smooth[y, cell + 3], fraction);
            }
        }
        var pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            token.ThrowIfCancellationRequested();
            var (cell, fraction) = positions[y];
            for (int x = 0; x < size; x++)
            {
                var value = Interpolate(horizontal[cell, x], horizontal[cell + 1, x],
                    horizontal[cell + 2, x], horizontal[cell + 3, x], fraction);
                pixels[(y * size + x) * 4 + 3] = (byte)Math.Round(255 * ShadowOpacity(value));
            }
        }
        return pixels;
    }

    private static double Interpolate(double a, double b, double c, double d, double t)
    {
        // Monotone cubic: smooth derivatives without adding peaks at cell edges.
        static double Slope(double left, double right) =>
            left * right <= 0 ? 0 : 2 * left * right / (left + right);
        double delta = c - b;
        double start = Slope(b - a, delta);
        double end = Slope(delta, d - c);
        return Math.Clamp(b + t * (start + t * (3 * delta - 2 * start - end + t * (start + end - 2 * delta))),
            Math.Min(b, c), Math.Max(b, c));
    }
}
