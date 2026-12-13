using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class SceneRelativeObservationSeriesTests
{
    private static Observation Value(double luminance) => new(luminance, 0, new[] { new CellFeature(luminance, 0) }, 1, 1);
    private static TimestampedLinearRgbObservation Sample(long time, double value) => new(time, Value(value));

    [Fact]
    public void Maps_ordered_samples_and_compares_only_adjacent_samples_with_original_values()
    {
        var result = SceneRelativeObservationSeries.Create(new SceneBoundarySnapshot(100, new long[] { 40 }), 0, 40,
            new[] { Sample(0, .1), Sample(15, .8), Sample(39, .2) });
        Assert.Equal(new long[] { 0, 15, 39 }, result.Observations.Select(x => x.MovieTimeMs));
        Assert.Equal(new long[] { 0, 15, 39 }, result.Observations.Select(x => x.SceneRelativeTimeMs));
        Assert.Equal(2, result.Comparisons.Count);
        Assert.Equal(.7, result.Comparisons[0].Comparison.LuminanceDelta, 12);
        Assert.Equal(-.6, result.Comparisons[1].Comparison.LuminanceDelta, 12);
    }

    [Fact]
    public void Translation_preserves_relative_times_and_comparisons_and_cut_belongs_to_next_scene()
    {
        var snapshot = new SceneBoundarySnapshot(200, new long[] { 120 });
        var first = SceneRelativeObservationSeries.Create(snapshot, 0, 120, new[] { Sample(10, .1), Sample(50, .8) });
        var next = SceneRelativeObservationSeries.Create(snapshot, 120, 200, new[] { Sample(130, .1), Sample(170, .8) });
        Assert.Equal(first.Observations.Select(x => x.SceneRelativeTimeMs), next.Observations.Select(x => x.SceneRelativeTimeMs));
        Assert.Equal(first.Comparisons[0].Comparison.LuminanceDelta, next.Comparisons[0].Comparison.LuminanceDelta);
        Assert.Equal(first.Comparisons[0].Comparison.ChromaDelta, next.Comparisons[0].Comparison.ChromaDelta);
        Assert.Equal(130, next.Observations[0].MovieTimeMs);
        Assert.Throws<ArgumentOutOfRangeException>(() => SceneRelativeObservationSeries.Create(snapshot, 0, 120, new[] { Sample(120, .1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => SceneRelativeObservationSeries.Create(snapshot, 120, 200, new[] { Sample(119, .1) }));
    }

    [Fact]
    public void Explicitly_handles_empty_and_single_series_without_cross_scene_comparisons()
    {
        var snapshot = new SceneBoundarySnapshot(100, new long[] { 40, 70 });
        var empty = SceneRelativeObservationSeries.Create(snapshot, 40, 70, Array.Empty<TimestampedLinearRgbObservation>());
        var one = SceneRelativeObservationSeries.Create(snapshot, 40, 70, new[] { Sample(55, .4) });
        Assert.Empty(empty.Observations); Assert.Empty(empty.Comparisons);
        Assert.Single(one.Observations); Assert.Empty(one.Comparisons);
        Assert.Throws<ArgumentException>(() => SceneRelativeObservationSeries.Create(snapshot, 0, 70, Array.Empty<TimestampedLinearRgbObservation>()));
    }

    [Fact]
    public void Snapshots_mutable_inputs_and_exposes_read_only_result_collections()
    {
        var cells = new List<CellFeature> { new(.2, .1) };
        var inputObservation = new Observation(.2, .1, cells, 1, 1);
        var result = SceneRelativeObservationSeries.Create(new SceneBoundarySnapshot(100, Array.Empty<long>()), 0, 100,
            new[] { new TimestampedLinearRgbObservation(10, inputObservation), Sample(20, .8) });
        var originalDelta = result.Comparisons[0].Comparison.LuminanceDelta;
        cells[0] = new CellFeature(99, 1);
        cells.Add(new CellFeature(50, .5));
        Assert.Single(result.Observations[0].Observation.Cells);
        Assert.Equal(.2, result.Observations[0].Observation.Cells[0].MedianLuminance);
        Assert.Equal(originalDelta, result.Comparisons[0].Comparison.LuminanceDelta);
        Assert.Throws<NotSupportedException>(() => ((IList<CellFeature>)result.Observations[0].Observation.Cells)[0] = new CellFeature(3, 0));
        Assert.Throws<NotSupportedException>(() => ((IList<CellChange>)result.Comparisons[0].Comparison.CellChanges)[0] = new CellChange(3, 0));
        Assert.Throws<NotSupportedException>(() => ((IList<SceneRelativeObservation>)result.Observations)[0] = result.Observations[0]);
        Assert.Throws<NotSupportedException>(() => ((IList<SceneRelativeObservationPair>)result.Comparisons).Clear());
    }

    [Fact]
    public void Rejects_duplicate_out_of_order_outside_malformed_and_overflowing_inputs()
    {
        var snapshot = new SceneBoundarySnapshot(100, new long[] { 40 });
        Assert.Throws<ArgumentException>(() => SceneRelativeObservationSeries.Create(snapshot, 0, 40, new[] { Sample(10, .1), Sample(10, .2) }));
        Assert.Throws<ArgumentException>(() => SceneRelativeObservationSeries.Create(snapshot, 0, 40, new[] { Sample(11, .1), Sample(10, .2) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => SceneRelativeObservationSeries.Create(snapshot, 0, 40, new[] { Sample(40, .1) }));
        Assert.Throws<ArgumentException>(() => SceneRelativeObservationSeries.Create(snapshot, 0, 40, new[] { new TimestampedLinearRgbObservation(1, new Observation(double.NaN, 0, new[] { new CellFeature(0, 0) }, 1, 1)) }));
        Assert.Throws<ArgumentException>(() => SceneRelativeObservationSeries.Create(snapshot, 0, 40, new[] { new TimestampedLinearRgbObservation(1, new Observation(0, 0, new CellFeature[] { null! }, 1, 1)) }));
        Assert.Throws<ArgumentException>(() => SceneRelativeObservationSeries.Create(new SceneBoundarySnapshot(100, new long[] { 20, 40 }), 0, 40, Array.Empty<TimestampedLinearRgbObservation>()));
        Assert.Throws<ArgumentException>(() => SceneRelativeObservationSeries.Create(new SceneBoundarySnapshot(long.MaxValue, Array.Empty<long>()), long.MinValue, 0, Array.Empty<TimestampedLinearRgbObservation>()));
    }
}
