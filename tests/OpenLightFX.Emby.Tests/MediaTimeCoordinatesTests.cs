using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class MediaTimeCoordinatesTests
{
    [Fact]
    public void ConvertsIdentityAndNonzeroOffsetWithDeclaredTimeBase()
    {
        var identity = MediaTimeCoordinates.Verified(1000, 1, 1000, 0, "source-A", "v0");
        Assert.True(identity.TryConvert(125, out var identityPts));
        Assert.Equal(125, identityPts);
        var offset = MediaTimeCoordinates.Verified(1000, 1, 1000, 7, "source-A", "v0");
        Assert.True(offset.TryConvert(125, out var pts));
        Assert.Equal(132, pts);
    }

    [Fact]
    public void UsesRationalTimeBaseAndRoundsTiesTowardIncreasingPts()
    {
        var coordinates = MediaTimeCoordinates.Verified(1000, 1, 3, 0, "source-B", "v0");
        Assert.True(coordinates.TryConvert(500, out var pts));
        Assert.Equal(2, pts);
    }

    [Fact]
    public void IncludesDurationEndpointAndRetainsLegitimateNegativePts()
    {
        var coordinates = MediaTimeCoordinates.Verified(100, 1, 1000, -50, "source-C", "v0");
        Assert.True(coordinates.TryConvert(0, out var pts));
        Assert.Equal(-50, pts);
        Assert.True(coordinates.TryConvert(100, out _));
        Assert.False(coordinates.TryConvert(101, out _));
        Assert.False(coordinates.TryConvert(-1, out _));
    }

    [Fact]
    public void UnavailableTransformNeverFallsBackToRequestTime()
    {
        var coordinates = MediaTimeCoordinates.Unavailable(100, "source-D");
        Assert.False(coordinates.TryConvert(42, out _));
    }

    [Fact]
    public void OverflowIsUnavailableRatherThanWrapped()
    {
        var coordinates = MediaTimeCoordinates.Verified(long.MaxValue, 1, long.MaxValue, long.MaxValue, "source-E", "v0");
        Assert.False(coordinates.TryConvert(long.MaxValue, out _));
    }

    [Fact]
    public void VfrIntervalsDoNotCreateAnFpsBasedFrameMapping()
    {
        // Nonuniform presentation timestamps: this coordinate seam does not choose frame indices.
        long[] sourceFramePts = [0, 40, 121, 160];
        Assert.Equal(new long[] { 40, 81, 39 }, sourceFramePts.Zip(sourceFramePts.Skip(1), (a, b) => b - a));
        var coordinates = MediaTimeCoordinates.Verified(160, 1, 1000, 0, "vfr-source", "v0");
        Assert.True(coordinates.TryConvert(80, out var sourcePts));
        Assert.Equal(80, sourcePts);
        Assert.DoesNotContain(sourcePts, sourceFramePts);
    }
}
