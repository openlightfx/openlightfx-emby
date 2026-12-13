using System.Text.Json;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

[Collection("Scene illumination GPU fence")]
public sealed class SceneIlluminationApiContractTests
{
    [Fact(DisplayName = "ILLUM-005 @unit Studio capability route is optional, authenticated and secret-free")]
    public void CapabilitiesRouteIsOptionalAuthenticatedStudioDiscoveryAndContainsNoSecretFields()
    {
        AssertRoute(typeof(GetSceneIlluminationCapabilities), "/OpenLightFX/Studio/Illumination/Capabilities", "GET", admin: false);
        Assert.DoesNotContain(typeof(SceneIlluminationWorkerConfigResponse).GetProperties(), property =>
            property.Name.Contains("Token", StringComparison.OrdinalIgnoreCase)
            || property.Name.Contains("Credential", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(SceneIlluminationCapabilitiesResponse).GetProperties(), property =>
            property.Name.Contains("Token", StringComparison.OrdinalIgnoreCase)
            || property.Name.Contains("Credential", StringComparison.OrdinalIgnoreCase));
    }

    [Fact(DisplayName = "ILLUM-005 @unit ambiguous tokenless playback capability exposes safe recovery")]
    public void AmbiguousPlaybackFenceDisablesSubmissionAndExplainsRecovery()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        try
        {
            SceneIlluminationPlaybackFence.ReportPlaybackStart("ambiguous-capability", "same-item", null, 1);
            SceneIlluminationPlaybackFence.ReportPlaybackStart("ambiguous-capability", "same-item", null, 2);
            Assert.False(SceneIlluminationPlaybackFence.ReportPlaybackStop("ambiguous-capability", "same-item", null,
                null, null, snapshotReliable: true, version: 3));
            var response = StudioService.ApplyPlaybackFenceRecovery(new SceneIlluminationCapabilitiesResponse
            {
                EngineState = "ready", CanSubmit = true
            });
            Assert.False(response.CanSubmit);
            Assert.Equal("initializing", response.EngineState);
            Assert.Contains("restart Emby", response.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("can occur", response.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("repeated same-item playback", response.Reason, StringComparison.OrdinalIgnoreCase);
        }
        finally { SceneIlluminationPlaybackFence.ResetForTests(); }
    }

    [Fact(DisplayName = "ILLUM-005 @unit worker configuration and generation writes require admin auth")]
    public void WritesRequireAdminAndJobStatusDoesNotSerializePrivateInputOrWorkerCredentials()
    {
        AssertRoute(typeof(PutSceneIlluminationWorkerConfig), "/OpenLightFX/Studio/Illumination/Worker", "PUT", admin: true);
        AssertRoute(typeof(PostSceneIllumination), "/OpenLightFX/Studio/Items/{ItemId}/SceneIllumination", "POST", admin: true);
        AssertRoute(typeof(DeleteSceneIllumination), "/OpenLightFX/Studio/SceneIllumination/{JobId}", "DELETE", admin: true);
        var fields = typeof(SceneIlluminationJobResponse).GetProperties().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(nameof(SceneIlluminationJob.SourcePath), fields);
        Assert.DoesNotContain(nameof(SceneIlluminationJob.IdempotencyKey), fields);
        Assert.DoesNotContain(nameof(SceneIlluminationJob.WorkerTasks), fields);
    }

    [Theory(DisplayName = "ILLUM-005 @unit stale, failed, canceled, and incomplete jobs expose no actionable drafts")]
    [InlineData("failed", true, false)]
    [InlineData("canceled", true, false)]
    [InlineData("completed", false, false)]
    [InlineData("completed", true, true)]
    public void InvalidOrIncompleteResultResponseSuppressesEveryDraft(string status, bool revisionsCurrent, bool incomplete)
    {
        var scene = new SceneIlluminationSelection(0, 1000);
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), ItemId = "movie", RequestItemKey = "movie",
            Status = status, ErrorCode = "", PlanPrepared = true, SelectedScenes = new() { scene },
            PlannedScenes = new() { scene }, TrackId = "track", TrackRevision = "saved-revision",
            Intent = "private", Layout = "LAYOUT_2_0", SourceRevision = new string('a', 64),
            ExpectedBoundaryRevision = new string('b', 64), ProfileId = SceneIlluminationHttpWorkerClient.PreviewProfileId,
            ExpectedModelManifestDigest = new string('c', 64),
            WorkerTasks = new() { new SceneIlluminationWorkerTask
            {
                ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
                Status = incomplete ? "inference" : "completed",
                DraftJson = JsonSerializer.Serialize(new SceneIlluminationReviewDraft
                {
                    ItemId = "movie", TrackId = "track", TrackRevision = "saved-revision", Intent = "private",
                    Layout = "LAYOUT_2_0", SourceRevision = new string('a', 64), BoundaryRevision = new string('b', 64),
                    ProfileId = SceneIlluminationHttpWorkerClient.PreviewProfileId,
                    ModelManifestDigest = new string('c', 64), SelectedScenes = new() { scene }
                }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
            } }
        };

        var response = SceneIlluminationResultResponse.From(job, revisionsCurrent);

        Assert.False(response.Available);
        Assert.Null(response.Result);
        Assert.Empty(response.Scenes);
        Assert.Null(response.ApplyEligible);
    }

    [Fact(DisplayName = "ILLUM-005 @unit partial completed results remain visible but non-actionable")]
    public void PartialCompletedResultHasExplicitSupportButCannotBeAppliedBeforeOptIn()
    {
        var scene = new SceneIlluminationSelection(0, 1000);
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), ItemId = "movie", RequestItemKey = "movie", Status = "completed", ErrorCode = "",
            PlanPrepared = true, SelectedScenes = new() { scene }, PlannedScenes = new() { scene },
            TrackId = "track", TrackRevision = "saved-revision", Intent = "private", Layout = "LAYOUT_2_0",
            SourceRevision = new string('a', 64), ExpectedBoundaryRevision = new string('b', 64),
            ProfileId = SceneIlluminationHttpWorkerClient.PreviewProfileId, ExpectedModelManifestDigest = new string('c', 64)
        };
        var draft = new SceneIlluminationReviewDraft
        {
            ItemId = job.ItemId, TrackId = job.TrackId, TrackRevision = job.TrackRevision, Intent = job.Intent,
            Layout = job.Layout, SourceRevision = job.SourceRevision, BoundaryRevision = job.ExpectedBoundaryRevision,
            ProfileId = job.ProfileId, ModelManifestDigest = job.ExpectedModelManifestDigest,
            SelectedScenes = new() { scene },
            SupportedRanges = new() { new SceneIlluminationRange { StartMs = 100, EndMs = 101, Reason = "observed" } },
            UnresolvedRanges = new() { new SceneIlluminationRange { StartMs = 0, EndMs = 100, Reason = "unobserved" } },
            GeneratedKeyframes = new() { new StudioGeneratedKeyframe { Id = "point", ChannelId = "left", TimestampMs = 100, Brightness = 10 } }
        };
        job.WorkerTasks.Add(new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
            Status = "completed", DraftJson = JsonSerializer.Serialize(draft, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
        });

        var response = SceneIlluminationResultResponse.From(job, revisionsCurrent: true);

        Assert.True(response.Available);
        Assert.Equal("ready_partial", response.Result!.ReviewState);
        Assert.True(response.ApplyEligible);
        Assert.True(response.Result.ApplyAllowed);
        Assert.False(Assert.Single(response.Scenes).ApplyEligible);
        Assert.Single(response.Result.SupportedRanges);
    }

    [Fact(DisplayName = "ILLUM-005 @unit job status reports actual work and bound track identity")]
    public void StatusAndDraftAreExplicitlyReviewOnlyWithTrackIdentityAndUnverifiedCoverage()
    {
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), ItemId = "movie", RequestItemKey = "movie",
            Status = "inference", ErrorCode = "", Message = "Worker progress is current.",
            TrackId = "track", TrackRevision = "updatedAt", Layout = "LAYOUT_5_0",
            SelectedScenes = new List<SceneIlluminationSelection> { new(0, 1000) },
            WorkerTasks = new List<SceneIlluminationWorkerTask> { new() { StartMs = 0, EndMs = 1000, Status = "inference" } }
        };

        var response = SceneIlluminationJobResponse.From(job);

        Assert.Equal("inference", response.State);
        Assert.Equal("inference", response.WorkerStatus);
        Assert.False(response.ResultAvailable);
        Assert.Equal(1, response.Scenes.Total);
        Assert.Equal("track", job.TrackId);
    }

    private static void AssertRoute(Type type, string path, string verbs, bool admin)
    {
        var route = Assert.Single(type.GetCustomAttributes(false), attribute => attribute.GetType().Name == "RouteAttribute");
        Assert.Equal(path, route.GetType().GetProperty("Path")!.GetValue(route));
        Assert.Equal(verbs, route.GetType().GetProperty("Verbs")!.GetValue(route));
        var auth = Assert.Single(type.GetCustomAttributes(false), attribute => attribute.GetType().Name == "AuthenticatedAttribute");
        var roles = auth.GetType().GetProperty("Roles")?.GetValue(auth) as string;
        if (admin) Assert.Equal("Admin", roles);
        else Assert.True(string.IsNullOrEmpty(roles));
    }
}
