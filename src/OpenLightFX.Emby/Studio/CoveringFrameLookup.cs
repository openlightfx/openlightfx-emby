using System.Numerics;

namespace OpenLightFX.Emby.Studio;

/// <summary>Pure unintegrated lookup. Stable source identity and content digest are separate caller assertions; this lookup does not establish their trusted binding. Integration must obtain that binding from a trusted source, and the assertions here prove neither media authenticity nor frame declarations.</summary>
public static class CoveringFrameLookup
{
    /// <summary>Finds the interval covering exact rational movie time; never rounds to a nearest PTS tick.</summary>
    public static bool TryFind(MediaTimeCoordinates coordinates, PresentationPtsIndex index,
        string assertedSourceIdentity, string assertedSourceDigest, string assertedStreamIdentity, long movieRelativeMs, out int frameIndex)
    {
        frameIndex = -1;
        ArgumentNullException.ThrowIfNull(coordinates);
        ArgumentNullException.ThrowIfNull(index);
        if (!coordinates.IsAvailable || movieRelativeMs < 0 || movieRelativeMs >= coordinates.DurationMs ||
            !string.Equals(coordinates.SourceIdentity, assertedSourceIdentity, StringComparison.Ordinal) ||
            !string.Equals(coordinates.StreamIdentity, assertedStreamIdentity, StringComparison.Ordinal) ||
            !string.Equals(index.SourceDigest, assertedSourceDigest, StringComparison.Ordinal) ||
            !string.Equals(index.StreamIdentity, assertedStreamIdentity, StringComparison.Ordinal) ||
            coordinates.TimeBaseNumerator != index.TimeBaseNumerator ||
            coordinates.TimeBaseDenominator != index.TimeBaseDenominator) return false;

        var denominator = (BigInteger)1000 * coordinates.TimeBaseNumerator;
        var exactPtsNumerator = (BigInteger)coordinates.OffsetPts * denominator +
            (BigInteger)movieRelativeMs * coordinates.TimeBaseDenominator;
        if (exactPtsNumerator < (BigInteger)long.MinValue * denominator ||
            exactPtsNumerator > (BigInteger)long.MaxValue * denominator) return false;
        for (var i = 0; i < index.Count; i++)
        {
            var interval = index.GetFrameInterval(i);
            if (exactPtsNumerator >= (BigInteger)interval.StartPts * denominator &&
                exactPtsNumerator < (BigInteger)interval.EndPts!.Value * denominator)
            {
                frameIndex = i;
                return true;
            }
            if (exactPtsNumerator < (BigInteger)interval.StartPts * denominator) return false;
        }
        return false;
    }
}
