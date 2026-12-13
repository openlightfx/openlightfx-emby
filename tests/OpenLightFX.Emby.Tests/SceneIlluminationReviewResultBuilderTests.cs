using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class SceneIlluminationReviewResultBuilderTests
{
    [Fact(DisplayName = "ILLUM-005 @unit unresolved directional coverage cannot be authorized for apply")]
    public void DirectionalGapRemovesSupportAndDeniesAnOtherwiseEmptyResult()
    {
        var selected = new SceneIlluminationSelection(0, 1000);
        var job = new SceneIlluminationJob
        {
            ItemId = "movie", TrackId = "track", TrackRevision = "rev", Intent = "private",
            Layout = "LAYOUT_2_0", SourceRevision = "source", ExpectedBoundaryRevision = "boundary",
            ProfileId = "profile", ExpectedModelManifestDigest = "model",
            SelectedScenes = new List<SceneIlluminationSelection> { selected }
        };
        var detail = new SceneIlluminationReviewDraft
        {
            ItemId = job.ItemId, TrackId = job.TrackId, TrackRevision = job.TrackRevision,
            Layout = job.Layout, SourceRevision = job.SourceRevision, BoundaryRevision = job.ExpectedBoundaryRevision,
            ProfileId = job.ProfileId, ModelManifestDigest = job.ExpectedModelManifestDigest,
            SupportedRanges = new List<SceneIlluminationRange> { new() { StartMs = 100, EndMs = 101 } },
            UnresolvedRanges = new List<SceneIlluminationRange>
            {
                new() { StartMs = 100, EndMs = 101, Reason = "Directional support for left is incomplete." }
            },
            GeneratedKeyframes = new List<StudioGeneratedKeyframe>
            {
                new() { Id = "point", ChannelId = "left", TimestampMs = 100 }
            }
        };

        var result = SceneIlluminationReviewResultBuilder.Build(job, new[] { detail });

        Assert.False(result.ApplyAllowed);
        Assert.False(result.ApplyEligible);
        Assert.Equal("review_only", result.ReviewState);
        Assert.Empty(result.SupportedRanges);
        Assert.Empty(result.GeneratedKeyframes);
    }

    [Fact(DisplayName = "ILLUM-005 @unit merged apply result is bounded to supported selected-scene intervals")]
    public void MergedResultOmitsKeyframesOutsideSupportAndNeverLeaksUnresolvedRangesOutsideSelection()
    {
        var selected = new SceneIlluminationSelection(0, 1000);
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), ItemId = "movie", RequestItemKey = "movie",
            Status = "completed", PlanPrepared = true, TrackId = "track", TrackRevision = "saved-updated-at",
            Intent = "private", Layout = "LAYOUT_2_0", SourceRevision = new string('a', 64),
            ExpectedBoundaryRevision = new string('b', 64), ProfileId = SceneIlluminationHttpWorkerClient.PreviewProfileId,
            ExpectedModelManifestDigest = new string('c', 64),
            SelectedScenes = new List<SceneIlluminationSelection> { selected }
        };
        var keyframe = new StudioGeneratedKeyframe
        {
            Id = "limo-review-point", ChannelId = "left", TimestampMs = 100,
            R = 240, G = 100, B = 30, Brightness = 40, PowerOn = true
        };
        var detail = new SceneIlluminationReviewDraft
        {
            ReviewState = "scene-evidence", ApplyAllowed = false, ApplyEligible = false,
            ItemId = job.ItemId, TrackId = job.TrackId, TrackRevision = job.TrackRevision,
            Intent = job.Intent, Layout = job.Layout, SourceRevision = job.SourceRevision,
            BoundaryRevision = job.ExpectedBoundaryRevision, ProfileId = job.ProfileId,
            ModelManifestDigest = job.ExpectedModelManifestDigest,
            SelectedScenes = new List<SceneIlluminationSelection> { selected },
            SupportedRanges = new List<SceneIlluminationRange>
            {
                new() { StartMs = 100, EndMs = 101, Reason = "worker observation" }
            },
            UnresolvedRanges = new List<SceneIlluminationRange>
            {
                new() { StartMs = 0, EndMs = 100, Reason = "no support" },
                new() { StartMs = 101, EndMs = 1000, Reason = "no support" },
                new() { StartMs = 1000, EndMs = 2000, Reason = "outside selected scene" }
            },
            GeneratedKeyframes = new List<StudioGeneratedKeyframe> { keyframe }
        };

        var result = SceneIlluminationReviewResultBuilder.Build(job, new[] { detail });

        Assert.Equal("ready_partial", result.ReviewState);
        Assert.True(result.ApplyEligible);
        Assert.True(result.ApplyAllowed);
        Assert.True(result.PartialOptInRequired);
        Assert.Equal(new[] { (100L, 101L) }, result.SupportedRanges.Select(range => (range.StartMs, range.EndMs)));
        Assert.Equal(new[] { (0L, 100L), (101L, 1000L) }, result.UnresolvedRanges.Select(range => (range.StartMs, range.EndMs)));
        Assert.Single(result.GeneratedKeyframes);
        Assert.Contains(result.SupportedRanges, range => result.GeneratedKeyframes.All(frame =>
            frame.TimestampMs >= range.StartMs && frame.TimestampMs < range.EndMs));
        Assert.All(result.UnresolvedRanges, range => Assert.InRange(range.EndMs, 1, selected.EndMs));
    }
}
