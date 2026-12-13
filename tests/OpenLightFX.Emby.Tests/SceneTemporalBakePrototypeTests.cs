using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>ILLUM-004 @unit: unintegrated, uncalibrated bake mechanics only; values are not accepted lighting.</summary>
public sealed class SceneTemporalBakePrototypeTests
{
    [Fact]
    public void Stable_and_short_scenes_hold_only_over_explicit_applicability()
    {
        var result = Bake(2_000, Array.Empty<long>(), "LAYOUT_2_0", new[] { Sample(100, 0, 1_000), Sample(1_200, 1_000, 2_000) });
        Assert.Equal(new[] { (0L, 1_000L), (1_000L, 2_000L) }, result.Segments.Where(s => s.ChannelId == "left").Select(s => (s.StartMs, s.EndMs)));
        Assert.Equal(100, result.Segments[0].ObservationTimeMs);
        Assert.Empty(result.Gaps);

        var shortResult = Bake(100, Array.Empty<long>(), "LAYOUT_AMBIENT", new[] { Sample(0, 0, 100) });
        Assert.Equal((0L, 100L), (Assert.Single(shortResult.Segments).StartMs, shortResult.Segments[0].EndMs));
    }

    [Fact]
    public void Cuts_are_exact_and_same_timestamp_at_cut_belongs_to_following_scene()
    {
        var result = Bake(2_000, new long[] { 1_000 }, "LAYOUT_AMBIENT", new[] { Sample(500, 0, 1_000), Sample(1_000, 1_000, 2_000) });
        Assert.Equal(new[] { (0L, 1_000L), (1_000L, 2_000L) }, result.Segments.Select(s => (s.StartMs, s.EndMs)));
        Assert.Throws<ArgumentException>(() => Bake(2_000, new long[] { 1_000 }, "LAYOUT_AMBIENT", new[] { Sample(1_000, 0, 1_000) }));
    }

    [Fact]
    public void Time_translation_preserves_relative_segments_and_observation_time()
    {
        var a = Bake(2_000, Array.Empty<long>(), "LAYOUT_AMBIENT", new[] { Sample(100, 200, 800) });
        var b = Bake(12_000, new long[] { 10_000 }, "LAYOUT_AMBIENT", new[] { Sample(10_100, 10_200, 10_800) });
        Assert.Equal((a.Segments[0].StartMs, a.Segments[0].EndMs), (b.Segments[0].StartMs - 10_000, b.Segments[0].EndMs - 10_000));
        Assert.Equal(100, b.Segments[0].ObservationTimeMs - 10_000);
    }

    [Fact]
    public void Gaps_and_explicit_unresolved_intervals_are_metadata_not_zero_segments()
    {
        var result = Bake(1_000, Array.Empty<long>(), "LAYOUT_AMBIENT", new[] { Sample(250, 200, 400) }, new[] { new SceneUnresolvedInterval(700, 900, "budget-exhausted") });
        Assert.Equal(new SceneBakeGap(0, 200, "no-applicable-sample"), result.Gaps[0]);
        Assert.Equal(new SceneBakeGap(400, 1_000, "no-applicable-sample"), result.Gaps[1]);
        Assert.Single(result.Segments);
        Assert.Equal("budget-exhausted", Assert.Single(result.UnresolvedIntervals).Reason);
    }

    [Theory]
    [InlineData("LAYOUT_AMBIENT", new[] { "ambient" })]
    [InlineData("LAYOUT_2_0", new[] { "left", "right" })]
    [InlineData("LAYOUT_3_0", new[] { "left", "center", "right" })]
    [InlineData("LAYOUT_5_0", new[] { "left", "center", "right", "surround-left", "surround-right" })]
    public void Produces_exactly_declared_layout_channels(string layout, string[] channels)
    {
        var result = Bake(100, Array.Empty<long>(), layout, new[] { Sample(0, 0, 100) });
        Assert.Equal(channels, result.Segments.Select(s => s.ChannelId));
    }

    [Fact]
    public void Rejects_out_of_movie_duplicate_overlapping_and_malformed_samples()
    {
        Assert.Throws<ArgumentException>(() => Bake(1_000, Array.Empty<long>(), "LAYOUT_AMBIENT", new[] { Sample(1_000, 0, 100) }));
        Assert.Throws<ArgumentException>(() => Bake(1_000, Array.Empty<long>(), "LAYOUT_AMBIENT", new[] { Sample(1, 0, 500), Sample(2, 400, 600) }));
        Assert.Throws<ArgumentException>(() => Bake(1_000, Array.Empty<long>(), "LAYOUT_AMBIENT", new[] { Sample(0, 0, 100), Sample(0, 100, 200) }));
        Assert.Throws<ArgumentException>(() => Bake(1_000, Array.Empty<long>(), "LAYOUT_AMBIENT", new[] { Sample(0, 0, 1_001) }));
        Assert.Throws<ArgumentException>(() => Bake(1_000, Array.Empty<long>(), "LAYOUT_AMBIENT", new[] { new SceneRadianceSample(0, 0, 100, new EquirectangularRadianceMap(1, 1, Array.Empty<LinearRgb>())) }));
        Assert.Throws<ArgumentException>(() => Bake(1_000, Array.Empty<long>(), "LAYOUT_AMBIENT", new[] { Sample(0, 0, 100) }, new[] { new SceneUnresolvedInterval(0, 100, " ") }));
        Assert.Throws<ArgumentException>(() => Bake(1_000, Array.Empty<long>(), "LAYOUT_7_1", new[] { Sample(0, 0, 100) }));
    }

    private static SceneTemporalBakeResult Bake(long duration, long[] cuts, string layout, SceneRadianceSample[] samples,
        SceneUnresolvedInterval[]? unresolved = null) => SceneTemporalBakePrototype.Bake(new SceneBoundarySnapshot(duration, cuts), layout, samples, unresolved);

    private static SceneRadianceSample Sample(long observed, long start, long end) => new(observed, start, end,
        new EquirectangularRadianceMap(1, 1, new[] { new LinearRgb(1, 0.5, 0.25) }));
}
