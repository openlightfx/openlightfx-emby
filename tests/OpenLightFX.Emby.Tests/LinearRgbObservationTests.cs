using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>ILLUM-001/004 observation-only features; comparisons are not scene/event decisions.</summary>
public sealed class LinearRgbObservationTests
{
    [Fact]
    public void Extracts_dark_uniform_and_color_descriptive_statistics()
    {
        var dark = LinearRgbObservation.Extract(8, 6, Enumerable.Repeat(new LinearRgb(0, 0, 0), 48).ToArray());
        Assert.Equal(0, dark.MedianLuminance); Assert.Equal(0, dark.MedianChroma);
        var gray = LinearRgbObservation.Extract(8, 6, Enumerable.Repeat(new LinearRgb(.4, .4, .4), 48).ToArray());
        Assert.Equal(.4, gray.MedianLuminance, 12); Assert.Equal(0, gray.MedianChroma);
        var red = LinearRgbObservation.Extract(8, 6, Enumerable.Repeat(new LinearRgb(1, 0, 0), 48).ToArray());
        Assert.True(red.MedianLuminance > 0); Assert.Equal(1, red.MedianChroma, 12);
        var change = LinearRgbObservation.Compare(gray, red);
        Assert.NotEqual(0, change.LuminanceDelta); Assert.True(change.ChromaDelta > 0);
    }

    [Fact]
    public void Cell_comparison_describes_localized_and_widespread_changes_without_classifying_them()
    {
        const int width = 12, height = 9;
        var baseline = Enumerable.Repeat(new LinearRgb(.2, .2, .2), width * height).ToArray();
        var local = baseline.ToArray();
        for (var y = 0; y < 3; y++) for (var x = 0; x < 3; x++) local[y * width + x] = new LinearRgb(1, 0, 0);
        var localized = LinearRgbObservation.Compare(LinearRgbObservation.Extract(width, height, baseline), LinearRgbObservation.Extract(width, height, local));
        Assert.True(localized.CellChanges.Count(c => c.LuminanceDelta != 0) < localized.CellChanges.Count);
        Assert.Equal(0, localized.MedianAbsoluteCellLuminanceDelta);

        var widespread = Enumerable.Repeat(new LinearRgb(.8, .8, .8), width * height).ToArray();
        var overall = LinearRgbObservation.Compare(LinearRgbObservation.Extract(width, height, baseline), LinearRgbObservation.Extract(width, height, widespread));
        Assert.All(overall.CellChanges, c => Assert.True(c.LuminanceDelta > 0));
        Assert.True(overall.MedianAbsoluteCellLuminanceDelta > localized.MedianAbsoluteCellLuminanceDelta);
    }

    [Fact]
    public void Rejects_malformed_and_nonfinite_frames_and_grid_mismatch()
    {
        Assert.Throws<ArgumentNullException>(() => LinearRgbObservation.Extract(2, 2, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => LinearRgbObservation.Extract(0, 2, Array.Empty<LinearRgb>()));
        Assert.Throws<ArgumentException>(() => LinearRgbObservation.Extract(4, 4, Enumerable.Repeat(new LinearRgb(1, 1, 1), 15).ToArray()));
        foreach (var bad in new[] { new LinearRgb(-1, 0, 0), new LinearRgb(double.NaN, 0, 0), new LinearRgb(0, double.PositiveInfinity, 0) })
            Assert.Throws<ArgumentException>(() => LinearRgbObservation.Extract(2, 2, Enumerable.Repeat(bad, 4).ToArray(), 2, 2));
        var a = LinearRgbObservation.Extract(4, 4, Enumerable.Repeat(new LinearRgb(0, 0, 0), 16).ToArray());
        var b = LinearRgbObservation.Extract(4, 4, Enumerable.Repeat(new LinearRgb(0, 0, 0), 16).ToArray(), 2, 2);
        Assert.Throws<ArgumentException>(() => LinearRgbObservation.Compare(a, b));
    }

    [Fact]
    public void Extreme_finite_inputs_produce_finite_features_or_are_rejected()
    {
        var maximum = double.MaxValue;
        var extracted = LinearRgbObservation.Extract(2, 2, Enumerable.Repeat(new LinearRgb(maximum, maximum, maximum), 4).ToArray(), 2, 2);
        Assert.True(double.IsFinite(extracted.MedianLuminance));
        Assert.Equal(0, extracted.MedianChroma);
        Assert.All(extracted.Cells, cell => Assert.True(double.IsFinite(cell.MedianLuminance) && double.IsFinite(cell.MedianChroma)));
        var comparison = LinearRgbObservation.Compare(
            LinearRgbObservation.Extract(2, 2, Enumerable.Repeat(new LinearRgb(maximum, 0, 0), 4).ToArray(), 2, 2),
            LinearRgbObservation.Extract(2, 2, Enumerable.Repeat(new LinearRgb(0, maximum, 0), 4).ToArray(), 2, 2));
        Assert.True(double.IsFinite(comparison.LuminanceDelta) && double.IsFinite(comparison.ChromaDelta));
        Assert.All(comparison.CellChanges, change => Assert.True(double.IsFinite(change.LuminanceDelta) && double.IsFinite(change.ChromaDelta)));
    }

    [Fact]
    public void Compare_rejects_malformed_externally_constructed_observations()
    {
        var valid = LinearRgbObservation.Extract(2, 2, Enumerable.Repeat(new LinearRgb(.1, .2, .3), 4).ToArray(), 2, 2);
        Assert.Throws<ArgumentException>(() => LinearRgbObservation.Compare(valid, new Observation(0, 0, valid.Cells, 0, 2)));
        Assert.Throws<ArgumentException>(() => LinearRgbObservation.Compare(valid, new Observation(0, 0, valid.Cells.Take(3).ToArray(), 2, 2)));
        Assert.Throws<ArgumentException>(() => LinearRgbObservation.Compare(valid, new Observation(double.NaN, 0, valid.Cells, 2, 2)));
        Assert.Throws<ArgumentException>(() => LinearRgbObservation.Compare(valid, new Observation(0, 0, new CellFeature[] { null!, valid.Cells[1], valid.Cells[2], valid.Cells[3] }, 2, 2)));
        Assert.Throws<ArgumentException>(() => LinearRgbObservation.Compare(valid, new Observation(0, 0, new[] { new CellFeature(double.PositiveInfinity, 0), valid.Cells[1], valid.Cells[2], valid.Cells[3] }, 2, 2)));
        Assert.Throws<ArgumentException>(() => LinearRgbObservation.Compare(valid, new Observation(0, 0, null!, 2, 2)));
    }

    [Fact]
    public void Feature_comparison_makes_no_temporal_or_camera_motion_claim()
    {
        var frame = LinearRgbObservation.Extract(4, 4, Enumerable.Repeat(new LinearRgb(.1, .2, .3), 16).ToArray());
        var compared = LinearRgbObservation.Compare(frame, frame);
        Assert.Equal(0, compared.LuminanceDelta);
        Assert.Equal(0, compared.ChromaDelta);
    }
}
