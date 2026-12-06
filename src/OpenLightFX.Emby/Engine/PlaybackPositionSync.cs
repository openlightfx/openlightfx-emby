namespace OpenLightFX.Emby.Engine;

/// <summary>Projects Emby's latest reported playhead to the time a sync check runs.</summary>
public static class PlaybackPositionSync
{
    /// <summary>Negative offsets advance lighting; positive offsets delay it.</summary>
    public static ulong TrackPositionMs(ulong playbackPositionMs, int offsetMs)
    {
        if (offsetMs >= 0)
        {
            var delay = (ulong)offsetMs;
            return playbackPositionMs >= delay ? playbackPositionMs - delay : 0;
        }

        var advance = (ulong)-(long)offsetMs;
        return playbackPositionMs > ulong.MaxValue - advance
            ? ulong.MaxValue
            : playbackPositionMs + advance;
    }

    public static ulong EstimateCurrentPositionMs(
        ulong reportedPositionMs,
        long reportTimestampTicks,
        long nowTimestampTicks,
        long timestampFrequency)
    {
        if (timestampFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(timestampFrequency));

        var elapsedTicks = Math.Max(0, nowTimestampTicks - reportTimestampTicks);
        var elapsedMs = (ulong)(elapsedTicks * 1000.0 / timestampFrequency);
        return reportedPositionMs + elapsedMs;
    }
}
