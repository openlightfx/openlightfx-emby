using System.Text.Json;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>ILLUM canonical fixture coverage for projection direction and radiometric normalization.</summary>
public sealed class CanonicalRadianceGroundTruthTests
{
    private sealed record Scene(string name, double[] uniformRadiance, Source[] sources);
    private sealed record Source(double[] direction, double angularRadiusRadians, double[] radiance);

    [Fact]
    public void Canonical_directional_fixture_caps_project_with_expected_symmetry_and_distribution()
    {
        var front = CanonicalRadianceProjector.Project("LAYOUT_5_0", SceneMap(LoadScene("front")));
        Assert.True(Luminance(front["center"]) > Luminance(front["left"]));
        Assert.True(Luminance(front["center"]) > Luminance(front["right"]));

        var back = CanonicalRadianceProjector.Project("LAYOUT_5_0", SceneMap(LoadScene("back")));
        AssertClose(Luminance(back["surround-left"]), Luminance(back["surround-right"]), 1e-10);
        Assert.True(Luminance(back["surround-left"]) > Luminance(back["left"]));

        var left = CanonicalRadianceProjector.Project("LAYOUT_5_0", SceneMap(LoadScene("left")));
        var right = CanonicalRadianceProjector.Project("LAYOUT_5_0", SceneMap(LoadScene("right")));
        Assert.True(Luminance(left["left"]) > Luminance(left["right"]));
        Assert.True(Luminance(right["right"]) > Luminance(right["left"]));

        var overhead = CanonicalRadianceProjector.Project("LAYOUT_5_0", SceneMap(LoadScene("overhead")));
        AssertClose(Luminance(overhead["left"]), Luminance(overhead["right"]), 1e-10);
        AssertClose(Luminance(overhead["surround-left"]), Luminance(overhead["surround-right"]), 1e-10);
        Assert.True(overhead.Values.All(value => Luminance(value) > 0));
        Assert.True(Math.Abs(Luminance(overhead["left"]) - Luminance(overhead["surround-left"])) < Luminance(overhead["left"]));
    }

    [Theory]
    [InlineData("LAYOUT_AMBIENT")]
    [InlineData("LAYOUT_2_0")]
    [InlineData("LAYOUT_3_0")]
    [InlineData("LAYOUT_5_0")]
    public void Partition_of_unity_preserves_sphere_average_for_uniform_and_scaled_maps(string layout)
    {
        foreach (var sceneName in new[] { "uniform", "colored" })
        {
            var scene = LoadScenes().Single(scene => scene.name == sceneName);
            var map = SceneMap(scene);
            foreach (var scale in new[] { 1d, 3.25d })
            {
                var scaled = new EquirectangularRadianceMap(map.Width, map.Height,
                    map.Pixels.Select(p => new LinearRgb(p.R * scale, p.G * scale, p.B * scale)).ToArray());
                var projection = CanonicalRadianceProjector.Project(layout, scaled);
                var average = SphereAverage(scaled);
                Assert.InRange(Math.Abs(projection.Values.Sum(v => v.R) - average.R), 0, 0.00001);
                Assert.InRange(Math.Abs(projection.Values.Sum(v => v.G) - average.G), 0, 0.00001);
                Assert.InRange(Math.Abs(projection.Values.Sum(v => v.B) - average.B), 0, 0.00001);
            }
        }
    }

    [Fact]
    public void Seam_crossing_and_polar_cells_are_integrated_with_solid_angle()
    {
        const int width = 360, height = 180;
        var pixels = Enumerable.Repeat(new LinearRgb(0, 0, 0), width * height).ToArray();
        // Neighboring cells on either side of the -π/+π seam form a source centered at screen-back.
        pixels[90 * width] = new LinearRgb(1, 0, 0);
        pixels[90 * width + width - 1] = new LinearRgb(1, 0, 0);
        var seam = CanonicalRadianceProjector.Project("LAYOUT_5_0", new(width, height, pixels));
        Assert.True(seam["surround-left"].R + seam["surround-right"].R > seam["left"].R + seam["right"].R);

        // Same radiance over equal-area bands near equator and pole: each cell's contribution
        // follows its exact spherical area, whose row factor is cos(φ0)-cos(φ1).
        var equatorArea = 2 * Math.PI / width * (Math.Cos(Math.PI * 89 / height) - Math.Cos(Math.PI * 90 / height));
        var poleArea = 2 * Math.PI / width * (1 - Math.Cos(Math.PI / height));
        Assert.True(equatorArea > poleArea);
        var cells = Enumerable.Repeat(new LinearRgb(0, 0, 0), width * height).ToArray();
        cells[89 * width + 10] = new LinearRgb(1, 1, 1);
        cells[0 * width + 10] = new LinearRgb(1, 1, 1);
        var weighted = CanonicalRadianceProjector.Project("LAYOUT_AMBIENT", new(width, height, cells));
        Assert.InRange(weighted["ambient"].R, (equatorArea + poleArea) / (4 * Math.PI) - 1e-10, (equatorArea + poleArea) / (4 * Math.PI) + 1e-10);
    }

    [Fact]
    public void Warm_rear_left_fixture_projects_warm_radiance_to_rear_left_not_blue_pixel_color()
    {
        var scene = LoadScene("warm-rear-left");
        var projection = CanonicalRadianceProjector.Project("LAYOUT_5_0", SceneMap(scene));

        Assert.True(projection["surround-left"].R > projection["left"].R);
        Assert.True(projection["surround-left"].R > projection["right"].R);
        Assert.True(projection["surround-left"].R > projection["surround-right"].R);
        Assert.True(projection["surround-left"].R > projection["surround-left"].B);

        // The shared ground-truth JSON describes warm incoming radiance only. Its companion
        // fixture README explains that a separate analytic render has a blue-albedo floor;
        // that pixel is not present in this JSON/map and is not used as source radiance here.
        // These assertions verify the directional fixture's mathematical projection, not
        // calibration or inference of lighting from the rendered floor.
    }

    [Fact]
    public void Null_sample_is_rejected_as_argument_error()
    {
        var map = new EquirectangularRadianceMap(1, 1, new LinearRgb[] { null! });
        Assert.Throws<ArgumentException>(() => CanonicalRadianceProjector.Project("LAYOUT_AMBIENT", map));
    }

    private static Scene LoadScene(string name) => LoadScenes().Single(scene => scene.name == name);

    private static Scene[] LoadScenes()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "illumination", "ground-truth.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return JsonSerializer.Deserialize<Scene[]>(document.RootElement.GetProperty("scenes").GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    private static EquirectangularRadianceMap SceneMap(Scene scene)
    {
        const int width = 720, height = 360;
        var pixels = Enumerable.Repeat(new LinearRgb(scene.uniformRadiance[0], scene.uniformRadiance[1], scene.uniformRadiance[2]), width * height).ToArray();
        for (var y = 0; y < height; y++)
        {
            var elevation = Math.PI / 2 - Math.PI * (y + 0.5) / height;
            for (var x = 0; x < width; x++)
            {
                var azimuth = 2 * Math.PI * ((x + 0.5) / width - 0.5);
                var direction = new[] { Math.Cos(elevation) * Math.Sin(azimuth), Math.Sin(elevation), Math.Cos(elevation) * Math.Cos(azimuth) };
                var index = y * width + x;
                var pixel = pixels[index];
                foreach (var source in scene.sources)
                {
                    var dot = direction[0] * source.direction[0] + direction[1] * source.direction[1] + direction[2] * source.direction[2];
                    if (dot + 1e-15 < Math.Cos(source.angularRadiusRadians)) continue;
                    pixel = new LinearRgb(pixel.R + source.radiance[0], pixel.G + source.radiance[1], pixel.B + source.radiance[2]);
                }
                pixels[index] = pixel;
            }
        }
        return new(width, height, pixels);
    }

    private static double Luminance(LinearRgb value) => value.R + value.G + value.B;

    private static void AssertClose(double actual, double expected, double tolerance)
    {
        Assert.InRange(Math.Abs(actual - expected), 0, tolerance);
    }

    private static LinearRgb SphereAverage(EquirectangularRadianceMap map)
    {
        var result = new double[3];
        var dPhi = 2 * Math.PI / map.Width;
        for (var y = 0; y < map.Height; y++)
        {
            var area = dPhi * (Math.Cos(Math.PI * y / map.Height) - Math.Cos(Math.PI * (y + 1) / map.Height));
            for (var x = 0; x < map.Width; x++)
            {
                var p = map.Pixels[y * map.Width + x];
                result[0] += p.R * area / (4 * Math.PI);
                result[1] += p.G * area / (4 * Math.PI);
                result[2] += p.B * area / (4 * Math.PI);
            }
        }
        return new(result[0], result[1], result[2]);
    }
}
