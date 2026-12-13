using System.Numerics;

namespace OpenLightFX.Emby.Studio;

/// <summary>Converts movie-relative milliseconds to source presentation timestamps only when a caller asserts the affine relationship. SourceIdentity is distinct from any content digest; these caller assertions are not cryptographic authentication. This never identifies a decoded frame.</summary>
public sealed class MediaTimeCoordinates
{
    public const string TransformVersion = "movie-ms-to-source-pts-v1";
    public long DurationMs { get; }
    public long TimeBaseNumerator { get; }
    public long TimeBaseDenominator { get; }
    public long OffsetPts { get; }
    public bool IsAvailable { get; }
    public string SourceIdentity { get; }
    public string StreamIdentity { get; }

    private MediaTimeCoordinates(long durationMs, long timeBaseNumerator, long timeBaseDenominator, long offsetPts, bool available, string sourceIdentity, string streamIdentity)
    {
        DurationMs = durationMs;
        TimeBaseNumerator = timeBaseNumerator;
        TimeBaseDenominator = timeBaseDenominator;
        OffsetPts = offsetPts;
        IsAvailable = available;
        SourceIdentity = sourceIdentity;
        StreamIdentity = streamIdentity;
    }

    /// <summary>Creates a verified coordinate approximation. Source PTS = offsetPts + (movieMs / 1000 seconds) / timeBaseSeconds, rounded to nearest tick, ties toward increasing PTS. This does not identify a covering frame.</summary>
    public static MediaTimeCoordinates Verified(long durationMs, long timeBaseNumerator, long timeBaseDenominator, long offsetPts, string sourceIdentity, string streamIdentity)
    {
        if (durationMs < 0) throw new ArgumentOutOfRangeException(nameof(durationMs));
        if (timeBaseNumerator <= 0) throw new ArgumentOutOfRangeException(nameof(timeBaseNumerator));
        if (timeBaseDenominator <= 0) throw new ArgumentOutOfRangeException(nameof(timeBaseDenominator));
        if (string.IsNullOrWhiteSpace(sourceIdentity)) throw new ArgumentException("Source identity is required.", nameof(sourceIdentity));
        if (string.IsNullOrWhiteSpace(streamIdentity)) throw new ArgumentException("Stream identity is required.", nameof(streamIdentity));
        return new(durationMs, timeBaseNumerator, timeBaseDenominator, offsetPts, true, sourceIdentity, streamIdentity);
    }

    public static MediaTimeCoordinates Unavailable(long durationMs, string sourceIdentity)
    {
        if (durationMs < 0) throw new ArgumentOutOfRangeException(nameof(durationMs));
        return new(durationMs, 0, 0, 0, false, sourceIdentity ?? "", "");
    }

    public bool TryConvert(long movieRelativeMs, out long sourcePts)
    {
        sourcePts = default;
        if (!IsAvailable || movieRelativeMs < 0 || movieRelativeMs > DurationMs) return false;
        var numerator = (BigInteger)movieRelativeMs * TimeBaseDenominator;
        var denominator = (BigInteger)1000 * TimeBaseNumerator;
        var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        if (remainder * 2 >= denominator) quotient++;
        var result = (BigInteger)OffsetPts + quotient;
        if (result < long.MinValue || result > long.MaxValue) return false;
        sourcePts = (long)result;
        return true;
    }
}
