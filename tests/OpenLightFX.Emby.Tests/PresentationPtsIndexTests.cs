using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class PresentationPtsIndexTests
{
    private static PresentationPtsIndex.FrameInterval I(long start, long? end) => new(start, end);

    [Fact]
    public void SortsVfrIntervalsAndUsesExactHalfOpenEdgesWithoutFpsGuessing()
    {
        var index = PresentationPtsIndex.Create("digest", "video:0", 1, 90000,
            [I(40, 121), I(0, 40), I(160, 200)]);
        Assert.True(index.TryFindFrame("digest", "video:0", 0, out var first)); Assert.Equal(0, first);
        Assert.True(index.TryFindFrame("digest", "video:0", 40, out var second)); Assert.Equal(1, second);
        Assert.True(index.TryFindFrame("digest", "video:0", 120, out second)); Assert.Equal(1, second);
        Assert.False(index.TryFindFrame("digest", "video:0", 121, out _));
        Assert.False(index.TryFindFrame("digest", "video:0", 159, out _));
        Assert.True(index.TryFindFrame("digest", "video:0", 160, out var third)); Assert.Equal(2, third);
        Assert.False(index.TryFindFrame("digest", "video:0", 200, out _));
    }

    [Fact]
    public void PreservesNegativePtsAndRejectsMismatchedSourceOrStream()
    {
        var index = PresentationPtsIndex.Create("source-A", "v0", 1, 1000, [I(-20, -10)]);
        Assert.True(index.TryFindFrame("source-A", "v0", -15, out _));
        Assert.False(index.TryFindFrame("source-B", "v0", -15, out _));
        Assert.False(index.TryFindFrame("source-A", "v1", -15, out _));
    }

    [Fact]
    public void RejectsMissingDurationDuplicateOverlapZeroAndInvertedIntervals()
    {
        Assert.Throws<ArgumentException>(() => PresentationPtsIndex.Create("d", "s", 1, 1, [I(0, null)]));
        Assert.Throws<ArgumentException>(() => PresentationPtsIndex.Create("d", "s", 1, 1, [I(0, 2), I(0, 2)]));
        Assert.Throws<ArgumentException>(() => PresentationPtsIndex.Create("d", "s", 1, 1, [I(0, 3), I(2, 4)]));
        Assert.Throws<ArgumentException>(() => PresentationPtsIndex.Create("d", "s", 1, 1, [I(0, 0)]));
        Assert.Throws<ArgumentException>(() => PresentationPtsIndex.Create("d", "s", 1, 1, [I(1, 0)]));
    }

    [Fact]
    public void RejectsInvalidIdentityTimebaseAndOversizedInput()
    {
        Assert.Throws<ArgumentException>(() => PresentationPtsIndex.Create(" ", "s", 1, 1, [I(0, 1)]));
        Assert.Throws<ArgumentException>(() => PresentationPtsIndex.Create("d", " ", 1, 1, [I(0, 1)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => PresentationPtsIndex.Create("d", "s", 0, 1, [I(0, 1)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => PresentationPtsIndex.Create("d", "s", 1, 0, [I(0, 1)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => PresentationPtsIndex.Create("d", "s", 1, 1, Enumerable.Repeat(I(0, 1), PresentationPtsIndex.MaximumFrames + 1)));
    }

    [Fact]
    public void CoveringLookupComparesExactRationalTimeAndRequiresMatchingBindings()
    {
        var half = MediaTimeCoordinates.Verified(1000, 1, 3, 0, "identity", "s");
        var fractional = PresentationPtsIndex.Create("digest", "s", 1, 3, [I(0, 2), I(2, 3)]);
        Assert.True(CoveringFrameLookup.TryFind(half, fractional, "identity", "digest", "s", 500, out var frame));
        Assert.Equal(0, frame); // 1.5 ticks is in [0,2), unlike nearest-tick lookup.
        Assert.True(CoveringFrameLookup.TryFind(half, fractional, "identity", "digest", "s", 667, out frame));
        Assert.Equal(1, frame); // exact 2-tick boundary belongs to [2,3).

        var negativeOffset = MediaTimeCoordinates.Verified(100, 1, 1000, -20, "identity", "s");
        var negative = PresentationPtsIndex.Create("digest", "s", 1, 1000, [I(-20, -10)]);
        Assert.True(CoveringFrameLookup.TryFind(negativeOffset, negative, "identity", "digest", "s", 5, out _));
        Assert.False(CoveringFrameLookup.TryFind(half, fractional, "other", "digest", "s", 500, out _));
        Assert.False(CoveringFrameLookup.TryFind(half, fractional, "identity", "other-digest", "s", 500, out _));
        Assert.False(CoveringFrameLookup.TryFind(half, fractional, "identity", "digest", "other", 500, out _));
        Assert.False(CoveringFrameLookup.TryFind(MediaTimeCoordinates.Verified(1000, 1, 2, 0, "identity", "s"), fractional, "identity", "digest", "s", 500, out _));
        Assert.False(CoveringFrameLookup.TryFind(MediaTimeCoordinates.Unavailable(1000, "identity"), fractional, "identity", "digest", "s", 500, out _));
        Assert.False(CoveringFrameLookup.TryFind(half, fractional, "identity", "digest", "s", 1000, out _));

        var gaps = PresentationPtsIndex.Create("d", "s", 1, 1000, [I(0, 10), I(20, 30)]);
        var gapCoordinates = MediaTimeCoordinates.Verified(100, 1, 1000, 0, "identity", "s");
        Assert.False(CoveringFrameLookup.TryFind(gapCoordinates, gaps, "identity", "d", "s", 15, out _));
        var overflow = MediaTimeCoordinates.Verified(long.MaxValue, 1, long.MaxValue, long.MaxValue, "identity", "s");
        var broad = PresentationPtsIndex.Create("d", "s", 1, long.MaxValue, [I(long.MinValue, long.MaxValue)]);
        Assert.False(CoveringFrameLookup.TryFind(overflow, broad, "identity", "d", "s", long.MaxValue - 1, out _));
    }

    [Fact]
    public void IdentityBindsTimebaseStreamDigestAndIntervalsAndInputIsCopied()
    {
        var input = new[] { I(0, 10), I(20, 30) };
        var original = PresentationPtsIndex.Create("d", "s", 1, 1000, input);
        var identity = original.Identity;
        input[0] = I(0, 20);
        Assert.Equal(identity, original.Identity);
        Assert.NotEqual(identity, PresentationPtsIndex.Create("e", "s", 1, 1000, [I(0, 10), I(20, 30)]).Identity);
        Assert.NotEqual(identity, PresentationPtsIndex.Create("d", "other", 1, 1000, [I(0, 10), I(20, 30)]).Identity);
        Assert.NotEqual(identity, PresentationPtsIndex.Create("d", "s", 2, 1000, [I(0, 10), I(20, 30)]).Identity);
        Assert.NotEqual(identity, PresentationPtsIndex.Create("d", "s", 1, 1000, [I(0, 11), I(20, 30)]).Identity);
    }
}
