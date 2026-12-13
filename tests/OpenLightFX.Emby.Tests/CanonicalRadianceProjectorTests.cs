using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>ILLUM-004 @unit: uncalibrated canonical projection prototype, not production quality.</summary>
public sealed class CanonicalRadianceProjectorTests
{
    [Theory]
    [InlineData("LAYOUT_5_0", 0, "center")]
    [InlineData("LAYOUT_5_0", -45, "left")]
    [InlineData("LAYOUT_5_0", 45, "right")]
    [InlineData("LAYOUT_5_0", -135, "surround-left")]
    [InlineData("LAYOUT_5_0", 135, "surround-right")]
    public void Known_azimuths_project_to_expected_declared_channel(string layout, double azimuth, string expected)
    {
        var result = CanonicalRadianceProjector.Project(layout, Spot(azimuth, 0, new LinearRgb(1, 0.2, 0.1)));
        Assert.Equal(expected, result.MaxBy(pair => pair.Value.R).Key);
    }

    [Theory]
    [InlineData("LAYOUT_AMBIENT", 1)]
    [InlineData("LAYOUT_2_0", 2)]
    [InlineData("LAYOUT_3_0", 3)]
    [InlineData("LAYOUT_5_0", 5)]
    public void Produces_exactly_layout_channels_and_projects_uniform_and_dark_maps(string layout, int count)
    {
        var uniform = CanonicalRadianceProjector.Project(layout, Constant(96, 48, new LinearRgb(0.25, 0.5, 0.75)));
        Assert.Equal(count, uniform.Count);
        Assert.InRange(Math.Abs(uniform.Values.Sum(c => c.R) - 0.25), 0, 1e-12);
        Assert.InRange(Math.Abs(uniform.Values.Sum(c => c.G) - 0.5), 0, 1e-12);
        Assert.InRange(Math.Abs(uniform.Values.Sum(c => c.B) - 0.75), 0, 1e-12);
        var dark = CanonicalRadianceProjector.Project(layout, Constant(32, 16, new LinearRgb(0, 0, 0)));
        Assert.All(dark.Values, c => Assert.Equal(new LinearRgb(0, 0, 0), c));
        Assert.DoesNotContain("height", uniform.Keys);
        Assert.DoesNotContain("lfe", uniform.Keys);
    }

    [Fact]
    public void Solid_angle_integration_is_resolution_invariant_and_elevation_is_integrated()
    {
        var coarse = CanonicalRadianceProjector.Project("LAYOUT_5_0", Constant(48, 24, new LinearRgb(0.3, 0.4, 0.5)));
        var fine = CanonicalRadianceProjector.Project("LAYOUT_5_0", Constant(192, 96, new LinearRgb(0.3, 0.4, 0.5)));
        foreach (var id in coarse.Keys)
        {
            Assert.InRange(Math.Abs(coarse[id].R - fine[id].R), 0, 1e-6);
            Assert.InRange(Math.Abs(coarse[id].G - fine[id].G), 0, 1e-6);
        }
        var overhead = CanonicalLight(0, 80, new LinearRgb(1, 1, 1));
        var output = CanonicalRadianceProjector.Project("LAYOUT_3_0", overhead);
        Assert.Equal(new[] { "center", "left", "right" }, output.Keys.OrderBy(x => x, StringComparer.Ordinal));
        Assert.All(output.Values, value => Assert.True(double.IsFinite(value.R) && value.R > 0));
    }

    [Fact]
    public void Finite_extreme_radiance_never_overflows_and_preserves_partition_of_unity()
    {
        var maximum = double.MaxValue;
        var ambient = CanonicalRadianceProjector.Project("LAYOUT_AMBIENT", Constant(1, 1, new LinearRgb(maximum, maximum, maximum)));
        Assert.Equal(maximum, ambient["ambient"].R);
        Assert.Equal(maximum, ambient["ambient"].G);
        Assert.Equal(maximum, ambient["ambient"].B);

        var manyCells = CanonicalRadianceProjector.Project("LAYOUT_5_0", Constant(64, 32, new LinearRgb(maximum, maximum, maximum)));
        Assert.All(manyCells.Values, value => Assert.True(double.IsFinite(value.R) && double.IsFinite(value.G) && double.IsFinite(value.B)));
        Assert.InRange(Math.Abs(manyCells.Values.Sum(value => value.R / maximum) - 1), 0, 1e-12);
        Assert.InRange(Math.Abs(manyCells.Values.Sum(value => value.G / maximum) - 1), 0, 1e-12);
        Assert.InRange(Math.Abs(manyCells.Values.Sum(value => value.B / maximum) - 1), 0, 1e-12);
    }

    [Fact]
    public void Colored_sources_remain_linear_and_separate()
    {
        var map = Merge(Spot(-90, 0, new LinearRgb(1, 0, 0)), Spot(90, 0, new LinearRgb(0, 0, 2)));
        var projected = CanonicalRadianceProjector.Project("LAYOUT_2_0", map);
        Assert.True(projected["left"].R > projected["left"].B);
        Assert.True(projected["right"].B > projected["right"].R);
        Assert.True(projected["right"].B > projected["left"].B);
        Assert.True(projected["left"].R > 0);
    }

    [Fact]
    public void Invalid_layout_dimensions_pixel_count_and_radiance_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => CanonicalRadianceProjector.Project("LAYOUT_7_1", Constant(2, 2, new LinearRgb(1, 1, 1))));
        Assert.Throws<ArgumentOutOfRangeException>(() => CanonicalRadianceProjector.Project("LAYOUT_2_0", new EquirectangularRadianceMap(0, 2, Array.Empty<LinearRgb>())));
        Assert.Throws<ArgumentException>(() => CanonicalRadianceProjector.Project("LAYOUT_2_0", new EquirectangularRadianceMap(2, 2, new[] { new LinearRgb(1, 1, 1) })));
        foreach (var invalid in new[] { new LinearRgb(-1, 0, 0), new LinearRgb(double.NaN, 0, 0), new LinearRgb(0, double.PositiveInfinity, 0) })
            Assert.Throws<ArgumentException>(() => CanonicalRadianceProjector.Project("LAYOUT_AMBIENT", Constant(4, 2, invalid)));
    }

    private static EquirectangularRadianceMap Constant(int width, int height, LinearRgb value) =>
        new(width, height, Enumerable.Repeat(value, width * height).ToArray());

    private static EquirectangularRadianceMap Spot(double azimuthDegrees, double elevationDegrees, LinearRgb color)
    {
        const int width = 720, height = 360;
        var pixels = Enumerable.Repeat(new LinearRgb(0, 0, 0), width * height).ToArray();
        var azimuth = azimuthDegrees * Math.PI / 180;
        var elevation = elevationDegrees * Math.PI / 180;
        var x = ((int)Math.Round((azimuth / (2 * Math.PI) + 0.5) * width - 0.5) % width + width) % width;
        var y = Math.Clamp((int)Math.Round((Math.PI / 2 - elevation) / Math.PI * height - 0.5), 0, height - 1);
        pixels[y * width + x] = color;
        return new EquirectangularRadianceMap(width, height, pixels);
    }

    private static EquirectangularRadianceMap Merge(EquirectangularRadianceMap a, EquirectangularRadianceMap b) =>
        new(a.Width, a.Height, a.Pixels.Zip(b.Pixels, (x, y) => new LinearRgb(x.R + y.R, x.G + y.G, x.B + y.B)).ToArray());

    private static EquirectangularRadianceMap CanonicalLight(double azimuthDegrees, double elevationDegrees, LinearRgb color)
    {
        // A map pixel is a finite solid-angle cell, so this fixture uses a sampled direction rather than a point delta.
        return Spot(azimuthDegrees, elevationDegrees, color);
    }
}
