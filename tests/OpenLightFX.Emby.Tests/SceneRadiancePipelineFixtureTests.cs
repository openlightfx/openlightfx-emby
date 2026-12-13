using System.Text.Json;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>ILLUM-004 fixture-first pipeline integration; synthetic mathematics only, not model accuracy.</summary>
public sealed class SceneRadiancePipelineFixtureTests
{
    private sealed record Scene(string name, double[] uniformRadiance, Source[] sources);
    private sealed record Source(double[] direction, double angularRadiusRadians, double[] radiance);

    [Fact]
    public void Shared_ground_truth_scenes_flow_through_projection_and_scene_bake()
    {
        var scenes = LoadScenes();
        var boundaries = new SceneBoundarySnapshot(9_000, new long[] { 1_000, 2_000, 3_000, 4_000, 5_000, 6_000, 7_000, 8_000 });
        var samples = scenes.Select((scene, i) => new SceneRadianceSample(i * 1_000 + 500, i * 1_000, (i + 1) * 1_000, Map(scene))).ToArray();
        foreach (var layout in new[] { "LAYOUT_AMBIENT", "LAYOUT_2_0", "LAYOUT_3_0", "LAYOUT_5_0" })
        {
            var result = SceneTemporalBakePrototype.Bake(boundaries, layout, samples);
            Assert.Empty(result.Gaps);
            Assert.Equal(samples.Length * ChannelCount(layout), result.Segments.Count);
            Assert.DoesNotContain(result.Segments, s => s.ChannelId.Contains("bulb", StringComparison.OrdinalIgnoreCase) || s.ChannelId.Contains(':'));
            Assert.All(result.Segments, s => Assert.Contains(s.ChannelId, Channels(layout)));
            // Independent analytic fixture properties: exact uniform sphere radiance and dark scene.
            var uniform = scenes.Single(s => s.name == "uniform");
            var uniformHolds = result.Segments.Where(s => s.ObservationTimeMs == Array.IndexOf(scenes, uniform) * 1_000 + 500).ToArray();
            Assert.InRange(Math.Abs(uniformHolds.Sum(s => s.Value.R) - uniform.uniformRadiance[0]), 0, 0.00001);
            Assert.InRange(Math.Abs(uniformHolds.Sum(s => s.Value.G) - uniform.uniformRadiance[1]), 0, 0.00001);
            Assert.InRange(Math.Abs(uniformHolds.Sum(s => s.Value.B) - uniform.uniformRadiance[2]), 0, 0.00001);
            Assert.Equal(new LinearRgb(0, 0, 0), Assert.Single(result.Segments, s => s.ObservationTimeMs == 6_500 && s.ChannelId == Channels(layout)[0]).Value);
        }

        var five = SceneTemporalBakePrototype.Bake(boundaries, "LAYOUT_5_0", samples);
        var warm = five.Segments.Where(s => s.ObservationTimeMs == 7_500).ToDictionary(s => s.ChannelId);
        Assert.True(warm["surround-left"].Value.R > warm["left"].Value.R);
        Assert.True(warm["surround-left"].Value.R > warm["right"].Value.R);
        Assert.True(warm["surround-left"].Value.R > warm["surround-right"].Value.R);
        Assert.True(warm["surround-left"].Value.R > warm["surround-left"].Value.B);
    }

    [Fact]
    public void Ambient_front_cap_matches_independent_spherical_solid_angle_integral()
    {
        var front = LoadScenes().Single(s => s.name == "front");
        var baked = SceneTemporalBakePrototype.Bake(new(100, Array.Empty<long>()), "LAYOUT_AMBIENT",
            new[] { new SceneRadianceSample(50, 0, 100, Map(front)) });
        var actual = Assert.Single(baked.Segments).Value;
        var capFraction = (1 - Math.Cos(front.sources[0].angularRadiusRadians)) / 2;
        // Any point in a raster cell is within rho of its center: move at most half a latitude
        // step, then at most half a longitude step (whose spherical path is no longer than that
        // angular step). A classification mismatch is therefore in the cap's rho boundary annulus.
        // Its exact normalized spherical area bounds integration error for center-classified cells.
        const double maxCellRadius = Math.PI / 180;
        var radius = front.sources[0].angularRadiusRadians;
        var boundaryAnnulusFraction = (Math.Cos(radius - maxCellRadius) - Math.Cos(radius + maxCellRadius)) / 2;
        Assert.True(boundaryAnnulusFraction > 0 && boundaryAnnulusFraction < capFraction);
        Assert.InRange(Math.Abs(actual.R - front.sources[0].radiance[0] * capFraction), 0, boundaryAnnulusFraction * front.sources[0].radiance[0]);
        Assert.InRange(Math.Abs(actual.G - front.sources[0].radiance[1] * capFraction), 0, boundaryAnnulusFraction * front.sources[0].radiance[1]);
        Assert.InRange(Math.Abs(actual.B - front.sources[0].radiance[2] * capFraction), 0, boundaryAnnulusFraction * front.sources[0].radiance[2]);
    }

    [Fact]
    public void Cut_shift_flash_fade_darkness_and_missing_data_remain_explicit()
    {
        const long shift = 10_000;
        var fixture = LoadScenes().ToDictionary(s => s.name);
        var cut = LoadTemporalScene("cuts-and-lighting");
        var cutStates = cut.GetProperty("states").EnumerateArray().ToArray();
        var cuts = cut.GetProperty("eventTimesMs").EnumerateArray().Select(x => x.GetInt64()).ToArray();
        var originalSamples = cutStates.Select(state =>
        {
            var range = state.GetProperty("rangeMs").EnumerateArray().Select(x => x.GetInt64()).ToArray();
            return new SceneRadianceSample((range[0] + range[1]) / 2, range[0], range[1], Map(fixture[state.GetProperty("illumination").GetString()!]));
        }).ToArray();
        var original = SceneTemporalBakePrototype.Bake(new(cut.GetProperty("durationMs").GetInt64(), cuts), "LAYOUT_5_0", originalSamples);
        var shifted = SceneTemporalBakePrototype.Bake(new(cut.GetProperty("durationMs").GetInt64() + shift, cuts.Select(x => x + shift).ToArray()), "LAYOUT_5_0",
            originalSamples.Select(s => new SceneRadianceSample(s.ObservationTimeMs + shift, s.ApplicableStartMs + shift, s.ApplicableEndMs + shift, s.Map)).ToArray());
        Assert.Equal(original.Segments.Select(s => (s.StartMs, s.EndMs, s.ChannelId, s.Value)), shifted.Segments.Select(s => (s.StartMs - shift, s.EndMs - shift, s.ChannelId, s.Value)));
        var beforeCut = original.Segments.Where(s => s.EndMs == cuts[0]).ToDictionary(s => s.ChannelId);
        var afterCut = original.Segments.Where(s => s.StartMs == cuts[0]).ToDictionary(s => s.ChannelId);
        Assert.True(beforeCut["center"].Value.R > beforeCut["left"].Value.R);
        Assert.True(afterCut["left"].Value.B > afterCut["right"].Value.B);
        Assert.DoesNotContain(original.Segments, s => s.StartMs < cuts[0] && s.EndMs > cuts[0]);

        var sparse = SceneTemporalBakePrototype.Bake(new(1_000, Array.Empty<long>()), "LAYOUT_AMBIENT",
            new[] { new SceneRadianceSample(250, 200, 400, Map(LoadScenes().Single(s => s.name == "dark"))) },
            new[] { new SceneUnresolvedInterval(700, 900, "fixture-unresolved") });
        Assert.Equal(new[] { new SceneBakeGap(0, 200, "no-applicable-sample"), new SceneBakeGap(400, 1_000, "no-applicable-sample") }, sparse.Gaps);
        Assert.Equal(new SceneUnresolvedInterval(700, 900, "fixture-unresolved"), Assert.Single(sparse.UnresolvedIntervals));
        Assert.DoesNotContain(sparse.Segments, s => s.StartMs < 200 || s.EndMs > 400);
        Assert.Equal(new LinearRgb(0, 0, 0), Assert.Single(sparse.Segments).Value); // fixture is intentionally dark, not a gap substitute.

        var temporal = LoadTemporalScene("brightness-flash-fade");
        var temporalStates = temporal.GetProperty("states").EnumerateArray().ToArray();
        var duration = temporal.GetProperty("durationMs").GetInt64();
        var temporalBoundaries = temporalStates.SelectMany(s => s.GetProperty("rangeMs").EnumerateArray().Select(x => x.GetInt64())).Distinct().Order().ToArray();
        var temporalBake = SceneTemporalBakePrototype.Bake(new(duration, temporalBoundaries.Skip(1).SkipLast(1).ToArray()), "LAYOUT_AMBIENT",
            temporalStates.Select(state =>
            {
                var range = state.GetProperty("rangeMs").EnumerateArray().Select(x => x.GetInt64()).ToArray();
                return new SceneRadianceSample(range[0], range[0], range[1], Map(LoadScenes().Single(x => x.name == state.GetProperty("illumination").GetString())));
            }).ToArray());
        var fadeState = temporalStates.Single(s => s.TryGetProperty("radianceMultiplier", out _));
        var fadeRange = fadeState.GetProperty("rangeMs").EnumerateArray().Select(x => x.GetInt64()).ToArray();
        var fadeMultiplier = fadeState.GetProperty("radianceMultiplier").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        var flashObservation = temporal.GetProperty("observations").EnumerateArray().Single(o => o.GetProperty("kind").GetString() == "brightness-change").GetProperty("timeMs").GetInt64();
        var flashEnd = temporal.GetProperty("observations").EnumerateArray().Single(o => o.GetProperty("kind").GetString() == "flash").GetProperty("timeMs").GetInt64();
        var baseline = temporalBake.Segments.ToArray();
        var events = new[] { new SceneLinearModulationEvent(flashObservation, flashEnd, 1, 1), new SceneLinearModulationEvent(fadeRange[0], fadeRange[1], fadeMultiplier[0], fadeMultiplier[1]) };
        var modulated = SceneEventModulationPrototype.Apply(new(duration, temporalBoundaries.Skip(1).SkipLast(1).ToArray()), baseline, events);
        // Neutral multipliers test only that fixture-declared event timing is carried through;
        // this fixture has no flash amplitude declaration, so no brightness claim is made.
        Assert.Contains(modulated.Segments, s => s.StartMs == flashObservation && s.EndMs == flashEnd && s.IsEventModulated);
        var fade = Assert.Single(modulated.Segments, s => s.StartMs == fadeRange[0] && s.EndMs == fadeRange[1]);
        Assert.Equal(fadeMultiplier[0], fade.StartValue.R / fade.Baseline.Value.R, 10);
        Assert.Equal(fadeMultiplier[1], fade.ExclusiveEndValue.R / fade.Baseline.Value.R, 10);
        var darkness = temporalStates.Single(s => s.GetProperty("illumination").GetString() == "dark");
        var darkRange = darkness.GetProperty("rangeMs").EnumerateArray().Select(x => x.GetInt64()).ToArray();
        Assert.All(temporalBake.Segments.Where(s => s.StartMs == darkRange[0]), s => Assert.Equal(new LinearRgb(0, 0, 0), s.Value));
        Assert.DoesNotContain(modulated.Segments, s => !s.IsEventModulated && s.StartMs >= duration);
    }

    private static JsonDocument LoadFixtureDocument() => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "illumination", "ground-truth.json")));

    private static JsonElement LoadTemporalScene(string name)
    {
        using var doc = LoadFixtureDocument();
        return doc.RootElement.GetProperty("temporalScenes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name).Clone();
    }

    private static Scene[] LoadScenes()
    {
        using var doc = LoadFixtureDocument();
        return JsonSerializer.Deserialize<Scene[]>(doc.RootElement.GetProperty("scenes").GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    private static EquirectangularRadianceMap Map(Scene scene)
    {
        const int width = 360, height = 180;
        var pixels = Enumerable.Repeat(new LinearRgb(scene.uniformRadiance[0], scene.uniformRadiance[1], scene.uniformRadiance[2]), width * height).ToArray();
        for (var y = 0; y < height; y++) for (var x = 0; x < width; x++)
        {
            var elevation = Math.PI / 2 - Math.PI * (y + .5) / height;
            var azimuth = 2 * Math.PI * ((x + .5) / width - .5);
            var d = new[] { Math.Cos(elevation) * Math.Sin(azimuth), Math.Sin(elevation), Math.Cos(elevation) * Math.Cos(azimuth) };
            foreach (var s in scene.sources)
                if (d[0] * s.direction[0] + d[1] * s.direction[1] + d[2] * s.direction[2] + 1e-15 >= Math.Cos(s.angularRadiusRadians))
                    pixels[y * width + x] = new(pixels[y * width + x].R + s.radiance[0], pixels[y * width + x].G + s.radiance[1], pixels[y * width + x].B + s.radiance[2]);
        }
        return new(width, height, pixels);
    }

    private static string[] Channels(string layout) => layout switch
    {
        "LAYOUT_AMBIENT" => new[] { "ambient" }, "LAYOUT_2_0" => new[] { "left", "right" },
        "LAYOUT_3_0" => new[] { "left", "center", "right" },
        _ => new[] { "left", "center", "right", "surround-left", "surround-right" }
    };
    private static int ChannelCount(string layout) => Channels(layout).Length;
}
