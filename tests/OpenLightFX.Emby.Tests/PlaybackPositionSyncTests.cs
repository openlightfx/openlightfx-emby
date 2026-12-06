using OpenLightFX.Emby.Engine;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class PlaybackPositionSyncTests
{
    [Theory]
    [InlineData(10_000UL, -1_500, 11_500UL)]
    [InlineData(10_000UL, 1_500, 8_500UL)]
    [InlineData(1_000UL, 1_500, 0UL)]
    [InlineData(1_000UL, 0, 1_000UL)]
    [InlineData(0UL, int.MinValue, 2_147_483_648UL)]
    [InlineData(ulong.MaxValue, -1, ulong.MaxValue)]
    public void OffsetMapsMoviePositionToTrackPosition(ulong movie, int offset, ulong track)
    {
        Assert.Equal(track, PlaybackPositionSync.TrackPositionMs(movie, offset));
    }

    [Fact]
    public void DelayedTrackRemainsAtZeroUntilMovieCatchesUp()
    {
        Assert.Equal(0UL, PlaybackPositionSync.TrackPositionMs(500, 1500));
        Assert.Equal(100UL, PlaybackPositionSync.TrackPositionMs(1600, 1500));
    }

    [Fact]
    public void ProjectsReportedPositionForwardByElapsedMonotonicTime()
    {
        Assert.Equal(
            12_500UL,
            PlaybackPositionSync.EstimateCurrentPositionMs(
                reportedPositionMs: 10_000,
                reportTimestampTicks: 1_000,
                nowTimestampTicks: 3_500,
                timestampFrequency: 1_000));
    }

    [Fact]
    public void DoesNotProjectBackwardWhenClockTimestampIsEarlier()
    {
        Assert.Equal(
            10_000UL,
            PlaybackPositionSync.EstimateCurrentPositionMs(
                reportedPositionMs: 10_000,
                reportTimestampTicks: 3_500,
                nowTimestampTicks: 1_000,
                timestampFrequency: 1_000));
    }
}
