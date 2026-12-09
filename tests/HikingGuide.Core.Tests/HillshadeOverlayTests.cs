using HikingGuide.Core.Elevation;

namespace HikingGuide.Core.Tests;

public sealed class HillshadeOverlayTests
{
    [Fact]
    public void SmoothRasterPreservesClearLightAndTransitionsAcrossTileSeams()
    {
        const int cells = 16, pixels = 128;
        static byte[] Draw(int start, Func<int, double> lighting)
        {
            const int halo = HillshadeOverlay.ElevationHalo - 1;
            var field = new double[cells + 1 + 2 * halo, cells + 1 + 2 * halo];
            for (int y = 0; y < field.GetLength(0); y++)
            for (int x = 0; x < field.GetLength(1); x++)
                field[y, x] = lighting(start + x - halo);
            return HillshadeOverlay.Rasterize(field, cells, pixels, default);
        }
        Assert.All(Draw(0, _ => -.3), value => Assert.Equal(0, value));
        Assert.All(Draw(0, _ => double.NaN), value => Assert.Equal(0, value));
        double Deficit(int x) => (x - 8) / 25d;
        var left = Draw(0, Deficit);
        var right = Draw(cells, Deficit);
        var beforeSeam = left[(pixels - 1) * 4 + 3];
        var afterSeam = right[3];
        Assert.InRange(afterSeam - beforeSeam, 0, 3);
        Assert.Equal(0, left[3]);
        Assert.True(right[(pixels - 1) * 4 + 3] > afterSeam);
    }

    [Fact]
    public void TileZoomRespectsDemResolution() =>
        Assert.True(HillshadeOverlay.MaxTileZoom(30, 23) < HillshadeOverlay.MaxTileZoom(10, 23));

    [Theory]
    [InlineData(0)] [InlineData(500)] [InlineData(-50)]
    public void FlatTerrainNeverCoversBasemap(double elevation) =>
        Assert.Equal(0, HillshadeOverlay.Opacity(elevation, elevation, elevation, elevation, 10));

    [Fact]
    public void SunFacingSlopeIsTransparentAndOppositeSlopeHasShadow()
    {
        Assert.Equal(0, HillshadeOverlay.Opacity(0, 20, 0, 0, 10));
        Assert.InRange(HillshadeOverlay.Opacity(20, 0, 0, 0, 10), .5, 1);
    }

    [Fact]
    public void BackSlopeDarkensContinuouslyWithoutStepAtFlatTerrain()
    {
        var previous=0d;
        for(var i=0;i<=100;i++)
        {
            var alpha=HillshadeOverlay.Opacity(i*.2,0,0,0,10);
            Assert.InRange(alpha,previous,1);
            Assert.InRange(alpha-previous,0,.03);
            previous=alpha;
        }
        Assert.InRange(HillshadeOverlay.Opacity(.001,0,0,0,10),0,1e-8);
    }

    [Fact]
    public void DeepShadowSaturatesAndIsIndependentOfAbsoluteElevation()
    {
        Assert.Equal(1,HillshadeOverlay.Opacity(100,0,0,0,10));
        Assert.Equal(HillshadeOverlay.Opacity(20,0,0,0,10),HillshadeOverlay.Opacity(1020,1000,1000,1000,10),12);
    }

    [Theory]
    [InlineData(double.NaN,0,0,0,10)] [InlineData(0,double.PositiveInfinity,0,0,10)]
    [InlineData(0,0,0,0,0)] [InlineData(0,0,0,0,-1)] [InlineData(0,0,0,0,double.NaN)]
    public void InvalidSamplesStayTransparent(double west,double east,double north,double south,double step) =>
        Assert.Equal(0,HillshadeOverlay.Opacity(west,east,north,south,step));
}
