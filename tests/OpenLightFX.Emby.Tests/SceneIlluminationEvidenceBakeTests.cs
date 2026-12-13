using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class SceneIlluminationEvidenceBakeTests
{
    [Fact(DisplayName = "ILLUM-005 @unit stable evidence and consistent temporal radiance enable a bounded hold")]
    public void StableWorkerSequenceExtendsOnlyAcrossItsEvidenceSupportedStateRange()
    {
        var artifact = Artifact(new[] { 0.1, 0.2, 0.3 });
        var draft = SceneIlluminationReviewDraftBuilder.Build("movie", "track", "saved-revision", "private", "LAYOUT_2_0", new SceneBoundarySnapshot(3000, Array.Empty<long>()),
            new string('a', 64), new string('b', 64), SceneIlluminationHttpWorkerClient.PreviewProfileId,
            false, "", "none", artifact, new SceneIlluminationSelection(0, 3000), new SceneIlluminationSelection(1000, 2000),
            "stable-low-resolution-state-window; observation-count=10");

        Assert.Equal("low-resolution-stable-span+projected-relative-spread<=0.1;v1", draft.ApplicabilityPolicy);
        Assert.Equal(new[] { (1000L, 2000L) }, draft.SupportedRanges.Select(range => (range.StartMs, range.EndMs)));
        Assert.Equal(new[] { (0L, 1000L), (2000L, 3000L) },
            draft.UnresolvedRanges.Select(range => (range.StartMs, range.EndMs)));
        Assert.All(draft.GeneratedKeyframes, keyframe => Assert.Equal(1000, keyframe.TimestampMs));
        Assert.True(draft.PartialOptInRequired);
    }

    [Fact(DisplayName = "ILLUM-005 @unit inconsistent temporal radiance is limited to the observed frame window")]
    public void UnstableWorkerSequenceDoesNotBecomeAStateWideHold()
    {
        var artifact = Artifact(new[] { 0.1, 0.2, 0.3 }, varying: true);
        var draft = SceneIlluminationReviewDraftBuilder.Build("movie", "track", "saved-revision", "private", "LAYOUT_2_0", new SceneBoundarySnapshot(3000, Array.Empty<long>()),
            new string('a', 64), new string('b', 64), SceneIlluminationHttpWorkerClient.PreviewProfileId,
            false, "", "none", artifact, new SceneIlluminationSelection(0, 3000), new SceneIlluminationSelection(1000, 2000),
            "stable-low-resolution-state-window; observation-count=10");

        Assert.Equal("observed-frame-holds-max42ms;v1", draft.ApplicabilityPolicy);
        Assert.Equal(new[] { (1000L, 1042L), (1042L, 1083L), (1083L, 1084L) },
            draft.SupportedRanges.Select(range => (range.StartMs, range.EndMs)));
        Assert.Contains(draft.UnresolvedRanges, range => range.StartMs == 0 && range.EndMs == 1000);
        Assert.Contains(draft.UnresolvedRanges, range => range.StartMs == 1084 && range.EndMs == 3000);
    }

    [Fact(DisplayName = "ILLUM-005 @unit frame holds do not bridge missing observations")]
    public void MissingFrameLeavesAnUnresolvedGap()
    {
        var artifact = Artifact(new[] { 0.1, 0.2, 0.3 }, varying: true,
            timestamps: new long[] { 1000, 1042, 1126 });
        var draft = SceneIlluminationReviewDraftBuilder.Build("movie", "track", "rev", "private", "LAYOUT_2_0",
            new SceneBoundarySnapshot(3000, Array.Empty<long>()), new string('a', 64), new string('b', 64),
            SceneIlluminationHttpWorkerClient.PreviewProfileId, false, "", "none", artifact,
            new SceneIlluminationSelection(0, 3000), new SceneIlluminationSelection(1000, 2000), "test");

        Assert.Equal(new[] { (1000L, 1042L), (1042L, 1043L), (1126L, 1127L) },
            draft.SupportedRanges.Select(range => (range.StartMs, range.EndMs)));
        Assert.Contains(draft.UnresolvedRanges, range => range.StartMs == 1043 && range.EndMs == 1126);
    }

    private static SceneIlluminationValidatedArtifact Artifact(double[] rgb, bool varying = false, long[]? timestamps = null)
    {
        timestamps ??= new long[] { 1000, 1042, 1083 };
        var samples = timestamps.Select((timestamp, index) =>
        {
            var scale = varying && index == 1 ? 2 : 1;
            return new SceneIlluminationValidatedSample(timestamp, 2, 1,
                new[] { new LinearRgb(rgb[0] * scale, rgb[1] * scale, rgb[2] * scale), new LinearRgb(rgb[2] * scale, rgb[1] * scale, rgb[0] * scale) },
                new[] { true, true }, Enumerable.Repeat(true, 6).ToArray(), 0.9, 0.9);
        }).ToArray();
        return new SceneIlluminationValidatedArtifact(SceneIlluminationHttpWorkerClient.PreviewProfileId,
            new string('c', 64), new string('d', 64), 2, 1, new[] { true, true }, Enumerable.Repeat(true, 6).ToArray(),
            timestamps.Select(time => new SceneIlluminationSupportedRange(time, time + 1)).ToArray(),
            new[] { new SceneIlluminationSupportedRange(1001, 1042), new SceneIlluminationSupportedRange(1043, 1083) },
            Array.Empty<SceneIlluminationInputTransform>(),
            new SceneIlluminationWorkerProvenance("cf6a1fa84c808dfa810ca4acffabcec4c1de187d",
                "9642cf99a13fd829a4f7934fd8dab17e7091da9d", new[] { 0, -3 }, 20,
                new[] { "sphere_0" }, 0, "mirror-reflection-equirect-bilinear-v1"), samples);
    }
}
