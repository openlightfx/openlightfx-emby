using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>ILLUM-004 @unit: mechanics only; event timing and multipliers are caller evidence, not calibrated.</summary>
public sealed class SceneEventModulationPrototypeTests
{
    [Fact]
    public void Flash_and_fade_preserve_exact_half_open_boundaries_and_end_limiting_value()
    {
        var baseline = Baseline(0, 100, new LinearRgb(2, 4, 6));
        var result = Apply(100, Array.Empty<long>(), baseline, new[] {
            new SceneLinearModulationEvent(10, 20, 0, 1), new SceneLinearModulationEvent(40, 80, 1, 0) });
        Assert.Equal(new long[] { 0, 10, 20, 40, 80, 100 }, result.Segments.SelectMany(x => new[] { x.StartMs, x.EndMs }).Distinct().Order().ToArray());
        var flash = Assert.Single(result.Segments, x => x.StartMs == 10);
        Assert.Equal(new LinearRgb(0, 0, 0), flash.StartValue);
        Assert.Equal(new LinearRgb(2, 4, 6), flash.ExclusiveEndValue);
        Assert.True(flash.IsEventModulated);
        var fade = Assert.Single(result.Segments, x => x.StartMs == 40);
        Assert.Equal(new LinearRgb(2, 4, 6), fade.StartValue);
        Assert.Equal(new LinearRgb(0, 0, 0), fade.ExclusiveEndValue);
    }

    [Fact]
    public void Applies_one_linear_multiplier_to_every_channel_without_inventing_direction()
    {
        var holds = new[] { Hold(0, 100, "left", new(1, 2, 3)), Hold(0, 100, "right", new(4, 5, 6)) };
        var output = Apply(100, Array.Empty<long>(), holds, new[] { new SceneLinearModulationEvent(20, 60, .5, 2) });
        var left = Assert.Single(output.Segments, x => x.Baseline.ChannelId == "left" && x.IsEventModulated);
        var right = Assert.Single(output.Segments, x => x.Baseline.ChannelId == "right" && x.IsEventModulated);
        Assert.Equal(new LinearRgb(.5, 1, 1.5), left.StartValue);
        Assert.Equal(new LinearRgb(2, 4, 6), left.ExclusiveEndValue);
        Assert.Equal(new LinearRgb(2, 2.5, 3), right.StartValue);
        Assert.Equal(new LinearRgb(8, 10, 12), right.ExclusiveEndValue);
    }

    [Fact]
    public void Preserves_no_sample_gaps_and_darkness_and_resets_at_cuts()
    {
        var holds = new[] { Hold(0, 40, "ambient", new(1, 1, 1)), Hold(60, 100, "ambient", new(0, 0, 0)) };
        var output = Apply(100, new long[] { 50 }, holds, new[] { new SceneLinearModulationEvent(70, 90, 0, 0) });
        Assert.Equal(new[] { (0L, 40L), (60L, 70L), (70L, 90L), (90L, 100L) }, output.Segments.Select(x => (x.StartMs, x.EndMs)));
        Assert.All(output.Segments.Where(x => x.StartMs >= 60), x => Assert.Equal(new(0, 0, 0), x.StartValue));
        Assert.DoesNotContain(output.Segments, x => x.StartMs < 50 && x.EndMs > 50);
    }

    [Fact]
    public void Is_time_shift_invariant()
    {
        var a = Apply(100, Array.Empty<long>(), new[] { Hold(0, 100, "ambient", new(2, 3, 4)) }, new[] { new SceneLinearModulationEvent(20, 80, 0, 1) });
        var b = Apply(1_100, Array.Empty<long>(), new[] { Hold(1_000, 1_100, "ambient", new(2, 3, 4)) }, new[] { new SceneLinearModulationEvent(1_020, 1_080, 0, 1) });
        Assert.Equal(a.Segments.Select(x => (x.StartMs, x.EndMs, x.StartValue, x.ExclusiveEndValue)), b.Segments.Select(x => (x.StartMs - 1_000, x.EndMs - 1_000, x.StartValue, x.ExclusiveEndValue)));
    }

    [Fact]
    public void Rejects_overlap_double_application_bad_ranges_cut_crossing_bad_values_and_overflow()
    {
        var valid = new[] { Hold(0, 100, "ambient", new(1, 1, 1)) };
        Assert.Throws<ArgumentException>(() => Apply(100, Array.Empty<long>(), valid, new[] { new SceneLinearModulationEvent(10, 40, 1, 1), new SceneLinearModulationEvent(39, 50, 1, 1) }));
        Assert.Throws<ArgumentException>(() => Apply(100, Array.Empty<long>(), new[] { Hold(0, 100, "a", new(1, 1, 1)), Hold(0, 90, "b", new(1, 1, 1)) }, Array.Empty<SceneLinearModulationEvent>()));
        Assert.Throws<ArgumentException>(() => Apply(100, Array.Empty<long>(), valid, new SceneLinearModulationEvent[] { null! }));
        Assert.Throws<ArgumentException>(() => Apply(100, Array.Empty<long>(), valid, new[] { new SceneLinearModulationEvent(-1, 10, 1, 1) }));
        Assert.Throws<ArgumentException>(() => Apply(100, Array.Empty<long>(), valid, new[] { new SceneLinearModulationEvent(10, 101, 1, 1) }));
        Assert.Throws<ArgumentException>(() => Apply(100, Array.Empty<long>(), valid, new[] { new SceneLinearModulationEvent(10, 20, double.NaN, 1) }));
        Assert.Throws<ArgumentException>(() => Apply(100, Array.Empty<long>(), valid, new[] { new SceneLinearModulationEvent(10, 20, -1, 1) }));
        Assert.Throws<ArgumentException>(() => Apply(100, new long[] { 50 }, new[] { Hold(0, 100, "ambient", new(1, 1, 1)) }, Array.Empty<SceneLinearModulationEvent>()));
        Assert.Throws<ArgumentException>(() => Apply(100, new long[] { 50 }, new[] { Hold(0, 100, "ambient", new(1, 1, 1)) }, new[] { new SceneLinearModulationEvent(40, 60, 1, 1) }));
        Assert.Throws<ArgumentException>(() => Apply(100, Array.Empty<long>(), new[] { Hold(0, 100, "ambient", new(double.MaxValue, 1, 1)) }, new[] { new SceneLinearModulationEvent(10, 20, 2, 1) }));
    }

    private static SceneModulatedBaseline Apply(long duration, long[] cuts, SceneChannelHoldSegment[] holds, SceneLinearModulationEvent[] events) =>
        SceneEventModulationPrototype.Apply(new SceneBoundarySnapshot(duration, cuts), holds, events);
    private static SceneChannelHoldSegment[] Baseline(long start, long end, LinearRgb value) => new[] { Hold(start, end, "ambient", value) };
    private static SceneChannelHoldSegment Hold(long start, long end, string channel, LinearRgb value) => new(0, start, end, channel, value);
}
