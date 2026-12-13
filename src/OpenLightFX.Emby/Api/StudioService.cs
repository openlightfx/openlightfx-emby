namespace OpenLightFX.Emby.Api;

using System.Globalization;
using System.Net;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Security;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;
using OpenLightFX.Emby.Configuration;
using OpenLightFX.Emby.Drivers;
using OpenLightFX.Emby.Services;
using OpenLightFX.Emby.Studio;
using OpenLightFX.Emby.Rooms;

// ─── Requests ──────────────────────────────────────────────────────────

[Route("/OpenLightFX/Studio/Session", "GET", Description = "Exchange the Studio page ticket for its Emby API session")]
[Unauthenticated]
public class GetStudioSession : IReturn<StudioSessionResponse> { }

[Route("/OpenLightFX/Studio/Bulbs", "GET", Description = "Configured bulbs and capability profiles for Studio")]
[Authenticated]
public class GetStudioBulbs : IReturn<List<StudioBulbResponse>>
{
}

[Route("/OpenLightFX/Studio/Items", "GET", Description = "Search Emby movies for Studio")]
[Authenticated]
public class GetStudioItems : IReturn<List<StudioItemResponse>>
{
    public string? Search { get; set; }
    public int? StartIndex { get; set; }
    public int? Limit { get; set; }
}

[Route("/OpenLightFX/Studio/Items/{ItemId}", "GET", Description = "One Emby movie for Studio, by numeric id or guid")]
[Authenticated]
public class GetStudioItem : IReturn<StudioItemResponse>
{
    public string ItemId { get; set; } = "";
}

[Route("/OpenLightFX/Studio/Items/{ItemId}/StreamUrl", "GET", Description = "Browser-playable video URL for a movie")]
[Authenticated]
public class GetStudioStreamUrl : IReturn<StudioStreamUrlResponse>
{
    public string ItemId { get; set; } = "";
}

[Route("/OpenLightFX/Studio/Items/{ItemId}/SourceWorkspace", "POST", Description = "Copy a movie to the configured Studio transcode directory")]
[Authenticated(Roles = "Admin")]
public class PostStudioSourceWorkspace { public string ItemId { get; set; } = ""; }

[Route("/OpenLightFX/Studio/Items/{ItemId}/SourceWorkspace", "GET", Description = "Read Studio source-copy progress")]
[Authenticated(Roles = "Admin")]
public class GetStudioSourceWorkspace { public string ItemId { get; set; } = ""; }

[Route("/OpenLightFX/Studio/Items/{ItemId}/SourceWorkspace", "DELETE", Description = "Remove the temporary Studio movie copy")]
[Authenticated(Roles = "Admin")]
public class DeleteStudioSourceWorkspace { public string ItemId { get; set; } = ""; }

[Route("/OpenLightFX/Studio/Items/{ItemId}/MediaInfo", "GET", Description = "Movie timing, HDR, and edit-proxy progress")]
[Authenticated]
public class GetStudioMediaInfo
{
    public string ItemId { get; set; } = "";
}

[Route("/OpenLightFX/Studio/Items/{ItemId}/Frame", "GET", Description = "One sRGB PNG frame for the eyedropper")]
[Authenticated(Roles = "Admin")]
public class GetStudioFrame
{
    public string ItemId { get; set; } = "";
    public long? TimeMs { get; set; }
    public int? MaxWidth { get; set; }
}

[Route("/OpenLightFX/Studio/Items/{ItemId}/Proxy", "POST", Description = "Start the H.264 edit proxy")]
[Authenticated(Roles = "Admin")]
public class PostStudioProxy
{
    public string ItemId { get; set; } = "";
}

[Route("/OpenLightFX/Studio/Items/{ItemId}/Generate", "POST", Description = "Generate lighting keyframes from a movie")]
[Authenticated(Roles = "Admin")]
[DataContract]
public class PostStudioGeneration : IReturn<StudioGenerationResponse>
{
    [DataMember(Name = "itemId")] public string ItemId { get; set; } = "";
    [DataMember(Name = "sampleRateFps")] public double SampleRateFps { get; set; } = 1;
    // Slider is 0.01–1. The job multiplies by 100 to get PySceneDetect's content score (0.27 → 27).
    [DataMember(Name = "sceneCutThreshold")] public double SceneCutThreshold { get; set; } = ContentDetector.StudioSettingDefault;
    [DataMember(Name = "centerExclusionPercent")] public double CenterExclusionPercent { get; set; }
    [DataMember(Name = "zones")] public List<StudioGenerationZoneRequest> Zones { get; set; } = new();
    // Fade the zone keyframes. Lightning and siren play on these track channels; empty means skip that effect.
    [DataMember(Name = "fades")] public bool Fades { get; set; }
    [DataMember(Name = "lightningChannels")] public List<string> LightningChannels { get; set; } = new();
    [DataMember(Name = "sirenChannels")] public List<string> SirenChannels { get; set; } = new();
}

[DataContract]
public class StudioGenerationZoneRequest
{
    [DataMember(Name = "channelId"), JsonPropertyName("channelId")] public string ChannelId { get; set; } = "";
    [DataMember(Name = "x"), JsonPropertyName("x")] public double X { get; set; }
    [DataMember(Name = "y"), JsonPropertyName("y")] public double Y { get; set; }
    [DataMember(Name = "width"), JsonPropertyName("width")] public double Width { get; set; }
    [DataMember(Name = "height"), JsonPropertyName("height")] public double Height { get; set; }
}

[Route("/OpenLightFX/Studio/Generation/{JobId}", "GET", Description = "Get lighting keyframe generation progress")]
[Authenticated(Roles = "Admin")]
public class GetStudioGeneration : IReturn<StudioGenerationResponse>
{
    public string JobId { get; set; } = "";
    public int? AfterSequence { get; set; }
}

[Route("/OpenLightFX/Studio/Illumination/Capabilities", "GET", Description = "Read optional scene-illumination engine readiness")]
[Authenticated]
public class GetSceneIlluminationCapabilities : IReturn<SceneIlluminationCapabilitiesResponse> { }

[Route("/OpenLightFX/Studio/Illumination/Worker", "GET", Description = "Read optional worker configuration status without its credential")]
[Authenticated(Roles = "Admin")]
public class GetSceneIlluminationWorkerConfig : IReturn<SceneIlluminationWorkerConfigResponse> { }

[Route("/OpenLightFX/Studio/Illumination/Worker", "PUT", Description = "Configure the trusted loopback scene-illumination endpoint")]
[Authenticated(Roles = "Admin")]
[DataContract]
public class PutSceneIlluminationWorkerConfig : IReturn<SceneIlluminationWorkerConfigResponse>
{
    [DataMember(Name = "baseUrl")] public string BaseUrl { get; set; } = "";
}

[Route("/OpenLightFX/Studio/Illumination/Pair", "POST", Description = "Pair the local worker using its one-time bootstrap code")]
[Authenticated(Roles = "Admin")]
[DataContract]
public class PostSceneIlluminationWorkerPair : IReturn<SceneIlluminationWorkerPairResponse>
{
    [DataMember(Name = "baseUrl")] public string BaseUrl { get; set; } = "";
    [DataMember(Name = "bootstrapCode")] public string BootstrapCode { get; set; } = "";
}

[Route("/OpenLightFX/Studio/Illumination/Pair/{PairingId}/Confirm", "POST", Description = "Confirm the worker identity shown by Studio")]
[Authenticated(Roles = "Admin")]
[DataContract]
public class PostSceneIlluminationWorkerConfirm : IReturn<SceneIlluminationWorkerConfirmResponse>
{
    public string PairingId { get; set; } = "";
    [DataMember(Name = "workerId")] public string WorkerId { get; set; } = "";
    [DataMember(Name = "workerFingerprint")] public string WorkerFingerprint { get; set; } = "";
}

[Route("/OpenLightFX/Studio/Illumination/Pair/{PairingId}", "DELETE", Description = "Cancel a pending worker pairing")]
[Authenticated(Roles = "Admin")]
[DataContract]
public class DeleteSceneIlluminationWorkerPair : IReturn<SceneIlluminationWorkerCancelResponse>
{
    [DataMember(Name = "pairingId")] public string PairingId { get; set; } = "";
}

[Route("/OpenLightFX/Studio/Illumination/Pair/{PairingId}/Cancel", "POST", Description = "Cancel a pending or ambiguous worker pairing using the current bootstrap code when needed")]
[Authenticated(Roles = "Admin")]
[DataContract]
public class PostSceneIlluminationWorkerPairCancel : IReturn<SceneIlluminationWorkerCancelResponse>
{
    [DataMember(Name = "pairingId")] public string PairingId { get; set; } = "";
    [DataMember(Name = "bootstrapCode")] public string BootstrapCode { get; set; } = "";
}

[Route("/OpenLightFX/Studio/Illumination/Worker", "DELETE", Description = "Revoke the paired worker credential or cancel a pending pair")]
[Authenticated(Roles = "Admin")]
[DataContract]
public class DeleteSceneIlluminationWorkerConfig : IReturn<SceneIlluminationWorkerConfigResponse> { }

[Route("/OpenLightFX/Studio/Illumination/Worker/Forget", "POST", Description = "Explicitly forget only the local worker pairing after worker-side revocation is unavailable")]
[Authenticated(Roles = "Admin")]
[DataContract]
public class PostSceneIlluminationWorkerForget : IReturn<SceneIlluminationWorkerConfigResponse>
{
    [DataMember(Name = "confirm")] public bool Confirm { get; set; }
}

[Route("/OpenLightFX/Studio/Items/{ItemId}/SceneIllumination", "POST", Description = "Queue selected detected scenes for optional LiMo illumination analysis")]
[Authenticated(Roles = "Admin")]
[DataContract]
public class PostSceneIllumination : IReturn<SceneIlluminationResponse>
{
    [DataMember(Name = "itemId")] public string ItemId { get; set; } = "";
    [DataMember(Name = "idempotencyKey")] public string IdempotencyKey { get; set; } = "";
    [DataMember(Name = "expectedSourceRevision")] public string ExpectedSourceRevision { get; set; } = "";
    [DataMember(Name = "expectedBoundaryRevision")] public string ExpectedBoundaryRevision { get; set; } = "";
    [DataMember(Name = "layout")] public string Layout { get; set; } = "";
    [DataMember(Name = "trackId")] public string TrackId { get; set; } = "";
    [DataMember(Name = "trackRevision")] public string TrackRevision { get; set; } = "";
    [DataMember(Name = "intent")] public string Intent { get; set; } = "private";
    [DataMember(Name = "selectedScenes")] public List<SceneIlluminationSelection> SelectedScenes { get; set; } = new();
}

[Route("/OpenLightFX/Studio/SceneIllumination/{JobId}", "GET", Description = "Read durable selected-scene LiMo job status")]
[Authenticated(Roles = "Admin")]
public class GetSceneIllumination : IReturn<SceneIlluminationResponse>
{
    public string JobId { get; set; } = "";
    public long? AfterEvent { get; set; }
}

[Route("/OpenLightFX/Studio/SceneIllumination/{JobId}", "DELETE", Description = "Cancel selected-scene LiMo work")]
[Authenticated(Roles = "Admin")]
public class DeleteSceneIllumination : IReturn<SceneIlluminationResponse>
{
    public string JobId { get; set; } = "";
}

[Route("/OpenLightFX/Studio/SceneIllumination/{JobId}/Result", "GET", Description = "Read validated selected-scene directional projection result")]
[Authenticated(Roles = "Admin")]
public class GetSceneIlluminationResult : IReturn<SceneIlluminationResultResponse>
{
    public string JobId { get; set; } = "";
}

[DataContract]
public sealed class SceneIlluminationCapabilitiesResponse
{
    [DataMember(Name = "protocolVersion")] public int ProtocolVersion { get; set; } = 1;
    [DataMember(Name = "engineState")] public string EngineState { get; set; } = "unpaired";
    [DataMember(Name = "canSubmit")] public bool CanSubmit { get; set; }
    [DataMember(Name = "reason", EmitDefaultValue = false)] public string? Reason { get; set; }
    [DataMember(Name = "modelManifestDigest", EmitDefaultValue = false)] public string? ModelManifestDigest { get; set; }
    [DataMember(Name = "worker", EmitDefaultValue = false)] public SceneIlluminationWorkerIdentityResponse? Worker { get; set; }
    [DataMember(Name = "profiles", EmitDefaultValue = false)] public List<string>? Profiles { get; set; }
}

[DataContract]
public sealed class SceneIlluminationWorkerIdentityResponse
{
    [DataMember(Name = "workerId")] public string WorkerId { get; set; } = "";
    [DataMember(Name = "workerFingerprint")] public string WorkerFingerprint { get; set; } = "";
    [DataMember(Name = "protocolVersion")] public string ProtocolVersion { get; set; } = "";
    [DataMember(Name = "name")] public string Name { get; set; } = "Paired local LiMo worker";
    [DataMember(Name = "fingerprintNote")] public string FingerprintNote { get; set; } = "Informational misconfiguration check only; bootstrap pairing over loopback provides the trust binding, not this public-UUID hash.";
}

[DataContract]
public sealed class SceneIlluminationWorkerConfigResponse
{
    [DataMember(Name = "configured")] public bool Configured { get; set; }
    [DataMember(Name = "endpointConfigured")] public bool EndpointConfigured { get; set; }
    [DataMember(Name = "baseUrl", EmitDefaultValue = false)] public string? BaseUrl { get; set; }
    [DataMember(Name = "pluginId")] public string PluginId { get; set; } = "";
    [DataMember(Name = "paired")] public bool Paired { get; set; }
    [DataMember(Name = "pairingPending")] public bool PairingPending { get; set; }
    [DataMember(Name = "pairingId", EmitDefaultValue = false)] public string? PairingId { get; set; }
    [DataMember(Name = "expiresAt", EmitDefaultValue = false)] public DateTimeOffset? ExpiresAt { get; set; }
    [DataMember(Name = "pairingExpired")] public bool PairingExpired { get; set; }
    [DataMember(Name = "pairingState")] public string PairingState { get; set; } = "";
    [DataMember(Name = "pairingLifecycleState")] public string PairingLifecycleState { get; set; } = "none";
    [DataMember(Name = "localPairingForgotten")] public bool LocalPairingForgotten { get; set; }
    [DataMember(Name = "workerRevocationUnconfirmed")] public bool WorkerRevocationUnconfirmed { get; set; }
    [DataMember(Name = "workerRevocationWarning", EmitDefaultValue = false)] public string? WorkerRevocationWarning { get; set; }
    [DataMember(Name = "errorCode")] public string ErrorCode { get; set; } = "";
    [DataMember(Name = "bootstrapCodeAvailable")] public bool BootstrapCodeAvailable { get; set; }
    [DataMember(Name = "workerRevoked", EmitDefaultValue = false)] public bool? WorkerRevoked { get; set; }
    [DataMember(Name = "message", EmitDefaultValue = false)] public string? Message { get; set; }
    [DataMember(Name = "worker", EmitDefaultValue = false)] public SceneIlluminationWorkerIdentityResponse? Worker { get; set; }
}

[DataContract]
public sealed class SceneIlluminationWorkerPairResponse
{
    [DataMember(Name = "pairingId")] public string PairingId { get; set; } = "";
    [DataMember(Name = "workerId")] public string WorkerId { get; set; } = "";
    [DataMember(Name = "workerFingerprint")] public string WorkerFingerprint { get; set; } = "";
    [DataMember(Name = "expiresAt")] public DateTimeOffset ExpiresAt { get; set; }
    [DataMember(Name = "fingerprintNote")] public string FingerprintNote { get; set; } = "Informational misconfiguration check only; bootstrap pairing over loopback provides the trust binding, not this public-UUID hash.";
}

[DataContract]
public sealed class SceneIlluminationWorkerConfirmResponse
{
    [DataMember(Name = "paired")] public bool Paired { get; set; }
    [DataMember(Name = "workerId")] public string WorkerId { get; set; } = "";
    [DataMember(Name = "workerFingerprint")] public string WorkerFingerprint { get; set; } = "";
}

[DataContract]
public sealed class SceneIlluminationWorkerCancelResponse
{
    [DataMember(Name = "pairingId")] public string PairingId { get; set; } = "";
    [DataMember(Name = "canceled")] public bool Canceled { get; set; }
    [DataMember(Name = "workerRevoked")] public bool WorkerRevoked { get; set; }
    [DataMember(Name = "errorCode")] public string ErrorCode { get; set; } = "";
    [DataMember(Name = "message")] public string Message { get; set; } = "";
}

[DataContract]
public sealed class SceneIlluminationResponse
{
    [DataMember(Name = "job")] public SceneIlluminationJobResponse Job { get; set; } = new();
}

[DataContract]
public sealed class SceneIlluminationResultResponse
{
    [DataMember(Name = "jobId")] public string JobId { get; set; } = "";
    [DataMember(Name = "available")] public bool Available { get; set; }
    [DataMember(Name = "applyContractVersion", EmitDefaultValue = false)] public int? ApplyContractVersion { get; set; }
    [DataMember(Name = "applyEligible", EmitDefaultValue = false)] public bool? ApplyEligible { get; set; }
    [DataMember(Name = "errorCode")] public string ErrorCode { get; set; } = "";
    [DataMember(Name = "message")] public string Message { get; set; } = "";
    [DataMember(Name = "result", EmitDefaultValue = false)] public SceneIlluminationReviewResult? Result { get; set; }
    [DataMember(Name = "scenes")] public List<SceneIlluminationReviewDraft> Scenes { get; set; } = new();

    public static SceneIlluminationResultResponse From(SceneIlluminationJob job, bool revisionsCurrent)
    {
        if (!revisionsCurrent || !SceneIlluminationJobResponse.CanExposeResult(job))
            return new SceneIlluminationResultResponse
            {
                JobId = job.Id, Available = false, ErrorCode = job.ErrorCode.Length > 0 ? job.ErrorCode : "result_not_ready",
                Message = job.Message, Result = null, Scenes = new()
            };
        var drafts = job.WorkerTasks.Select(task => JsonSerializer.Deserialize<SceneIlluminationReviewDraft>(task.DraftJson!,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Stored scene-illumination draft is invalid.")).ToList();
        foreach (var draft in drafts)
        {
            draft.ReviewState = "scene-evidence";
            draft.ApplyAllowed = false;
            draft.ApplyEligible = false;
        }
        var result = SceneIlluminationReviewResultBuilder.Build(job, drafts);
        return new SceneIlluminationResultResponse
        {
            JobId = job.Id, Available = true, ApplyContractVersion = 1,
            ApplyEligible = result.ApplyEligible, ErrorCode = "",
            Message = "Validated scene evidence is ready for review. Partial coverage is not actionable until Studio explicitly opts into supported ranges.",
            Result = result, Scenes = drafts
        };
    }
}

[DataContract]
public sealed class SceneIlluminationJobResponse
{
    [DataMember(Name = "id")] public string Id { get; set; } = "";
    [DataMember(Name = "itemId")] public string ItemId { get; set; } = "";
    [DataMember(Name = "status")] public string Status { get; set; } = "";
    [DataMember(Name = "state")] public string State { get; set; } = "";
    [DataMember(Name = "error")] public string Error { get; set; } = "";
    [DataMember(Name = "workerStatus")] public string WorkerStatus { get; set; } = "not_submitted";
    [DataMember(Name = "eventCursor")] public long EventCursor { get; set; }
    [DataMember(Name = "resultAvailable")] public bool ResultAvailable { get; set; }
    [DataMember(Name = "cancellationAcknowledged")] public bool CancellationAcknowledged { get; set; }
    [DataMember(Name = "scenes")] public SceneIlluminationSceneProgress Scenes { get; set; } = new();
    [DataMember(Name = "errorCode")] public string ErrorCode { get; set; } = "";
    [DataMember(Name = "message")] public string Message { get; set; } = "";
    [DataMember(Name = "boundaryFingerprint")] public string BoundaryFingerprint { get; set; } = "";
    [DataMember(Name = "sourceRevision")] public string SourceRevision { get; set; } = "";
    [DataMember(Name = "boundaryRevision")] public string BoundaryRevision { get; set; } = "";
    [DataMember(Name = "plannerVersion")] public string PlannerVersion { get; set; } = "";
    [DataMember(Name = "layout")] public string Layout { get; set; } = "";
    [DataMember(Name = "trackId")] public string TrackId { get; set; } = "";
    [DataMember(Name = "trackRevision")] public string TrackRevision { get; set; } = "";
    [DataMember(Name = "intent")] public string Intent { get; set; } = "private";
    [DataMember(Name = "modelManifestDigest")] public string ModelManifestDigest { get; set; } = "";
    [DataMember(Name = "createdAt")] public DateTimeOffset CreatedAt { get; set; }
    [DataMember(Name = "selectedScenes")] public List<SceneIlluminationSelection> SelectedScenes { get; set; } = new();

    public static bool CanExposeResult(SceneIlluminationJob job) => job.Status == "completed" && job.ErrorCode.Length == 0
        && !job.CancelRequested && !job.Invalidated && job.PlanPrepared
        && job.SelectedScenes.Count > 0 && job.PlannedScenes.Count == job.SelectedScenes.Count
        && job.SelectedScenes.All(job.PlannedScenes.Contains)
        && job.WorkerTasks.Count > 0 && job.WorkerTasks.All(task => task.Status == "completed" && !string.IsNullOrEmpty(task.DraftJson));

    public static SceneIlluminationJobResponse From(SceneIlluminationJob job)
    {
        var workerStates = job.WorkerTasks.Select(task => task.Status).Distinct(StringComparer.Ordinal).ToArray();
        var available = CanExposeResult(job);
        var resolvedScenes = job.PlanPrepared ? job.SelectedScenes.Count(scene =>
        {
            var tasks = job.WorkerTasks.Where(task => task.ParentSceneStartMs == scene.StartMs && task.ParentSceneEndMs == scene.EndMs).ToArray();
            return tasks.Length > 0 && tasks.All(task => !string.IsNullOrEmpty(task.DraftJson))
                && !job.PlannerUnresolvedRanges.Any(range => range.StartMs < scene.EndMs && range.EndMs > scene.StartMs)
                && tasks.SelectMany(task => JsonSerializer.Deserialize<SceneIlluminationReviewDraft>(task.DraftJson!,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?.UnresolvedRanges ?? new List<SceneIlluminationRange>())
                    .All(range => range.EndMs <= scene.StartMs || range.StartMs >= scene.EndMs);
        }) : 0;
        return new SceneIlluminationJobResponse
        {
            Id = job.Id, ItemId = job.ItemId, Status = job.Status, State = job.Status, Error = job.Message,
            WorkerStatus = workerStates.Length == 0 ? "not_submitted" : workerStates.Length == 1 ? workerStates[0] : "mixed",
            EventCursor = job.EventCursor, ResultAvailable = available, CancellationAcknowledged = job.CancellationAcknowledged,
            Scenes = new SceneIlluminationSceneProgress
            {
                Total = job.SelectedScenes.Count, Resolved = resolvedScenes, Unresolved = job.SelectedScenes.Count - resolvedScenes
            },
            ErrorCode = job.ErrorCode, Message = job.Message,
            BoundaryFingerprint = job.BoundaryFingerprint, SourceRevision = job.SourceRevision,
            BoundaryRevision = job.ExpectedBoundaryRevision, PlannerVersion = job.PlannerVersion,
            Layout = job.Layout, TrackId = job.TrackId, TrackRevision = job.TrackRevision,
            Intent = job.Intent,
            ModelManifestDigest = job.ExpectedModelManifestDigest, CreatedAt = job.CreatedAt, SelectedScenes = job.SelectedScenes
        };
    }
}

[DataContract]
public sealed class SceneIlluminationSceneProgress
{
    [DataMember(Name = "total")] public int Total { get; set; }
    [DataMember(Name = "resolved")] public int Resolved { get; set; }
    [DataMember(Name = "unresolved")] public int Unresolved { get; set; }
}

[Route("/OpenLightFX/Studio/Items/{ItemId}/Proxy/Media", "GET", Description = "Direct-play the edit proxy")]
[Unauthenticated]
public class GetStudioProxyMedia
{
    public string ItemId { get; set; } = "";
}

[Route("/OpenLightFX/Studio/Tracks", "GET", Description = "List .lightfx tracks Studio can edit for a movie")]
[Authenticated]
public class GetStudioTracks : IReturn<List<StudioTrackResponse>>
{
    public string? ItemId { get; set; }
}

[Route("/OpenLightFX/Studio/Tracks/{TrackId}", "GET", Description = "Download a .lightfx track")]
[Authenticated]
public class GetStudioTrack : IReturnVoid
{
    public string TrackId { get; set; } = "";
}

[Route("/OpenLightFX/Studio/Tracks/{TrackId}", "PUT", Description = "Validate and save a .lightfx track")]
[Authenticated(Roles = "Admin")]
public class PutStudioTrack : IRequiresRequestStream, IReturn<StudioTrackResponse>
{
    public string TrackId { get; set; } = "";
    public string? ItemId { get; set; }
    public Stream? RequestStream { get; set; }
}

[Route("/OpenLightFX/Studio/Tracks/{TrackId}", "DELETE", Description = "Delete a movie's .lightfx track")]
[Authenticated(Roles = "Admin")]
public class DeleteStudioTrack
{
    public string TrackId { get; set; } = "";
    public string? ItemId { get; set; }
}

[Route("/OpenLightFX/Studio/Items/{ItemId}/ActiveTrack", "POST", Description = "Select the active track for every room")]
[Authenticated(Roles = "Admin")]
public class PostStudioActiveTrack : IReturn<StudioActiveTrackResponse>
{
    public string ItemId { get; set; } = "";
    public string TrackId { get; set; } = "";
    public bool Disabled { get; set; }
    public string? ServerId { get; set; }
}

[Route("/OpenLightFX/Studio/Projects/{TrackId}", "GET", Description = "Read the Studio project sidecar")]
[Authenticated]
public class GetStudioProject
{
    public string TrackId { get; set; } = "";
    public string? ItemId { get; set; }
}

[Route("/OpenLightFX/Studio/Projects/{TrackId}", "PUT", Description = "Store the Studio project sidecar")]
[Authenticated(Roles = "Admin")]
public class PutStudioProject : IRequiresRequestStream
{
    public string TrackId { get; set; } = "";
    public string? ItemId { get; set; }
    public Stream? RequestStream { get; set; }
}

[Route("/OpenLightFX/Studio/Preview/Start", "POST", Description = "Start a live bulb preview")]
[Authenticated(Roles = "Admin")]
public class StartStudioPreview : IReturn<StudioPreviewResponse>
{
    public string RoomId { get; set; } = "";
    public List<StudioRoutingChannelInput> Channels { get; set; } = new();
    public bool? Takeover { get; set; }
}

[Route("/OpenLightFX/Studio/Preview/Frame", "POST", Description = "Send one coalesced preview frame")]
[Authenticated(Roles = "Admin")]
public class PostStudioPreviewFrame : IReturn<StudioPreviewResponse>
{
    public List<StudioPreviewStateDto>? States { get; set; }
}

[Route("/OpenLightFX/Studio/Preview/Stop", "POST", Description = "Stop preview and restore bulbs")]
[Authenticated(Roles = "Admin")]
public class StopStudioPreview : IReturn<StudioPreviewResponse>
{
}

// ─── Responses ─────────────────────────────────────────────────────────

[DataContract]
public class StudioSessionResponse
{
    [DataMember(Name = "accessToken")]
    [JsonPropertyName("accessToken")]
    public string AccessToken { get; set; } = "";
}

[DataContract]
public class StudioBulbResponse
{
    [DataMember(Name = "id")]
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [DataMember(Name = "name")]
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [DataMember(Name = "protocol")]
    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = "";

    [DataMember(Name = "capabilities")]
    [JsonPropertyName("capabilities")]
    public StudioBulbCapabilitiesResponse Capabilities { get; set; } = new();

    [DataMember(Name = "ipAddress")]
    [JsonPropertyName("ipAddress")]
    public string? IpAddress { get; set; }
    [DataMember(Name = "model")]
    [JsonPropertyName("model")]
    public string? Model { get; set; }
    [DataMember(Name = "roomId")]
    [JsonPropertyName("roomId")]
    public string? RoomId { get; set; }
    [DataMember(Name = "position")]
    [JsonPropertyName("position")]
    public string? Position { get; set; }
    [DataMember(Name = "follows")]
    [JsonPropertyName("follows")]
    public string? Follows { get; set; }
    [DataMember(Name = "lastSeenAt")]
    [JsonPropertyName("lastSeenAt")]
    public string? LastSeenAt { get; set; }

    [DataMember(Name = "isNamed")]
    [JsonPropertyName("isNamed")]
    public bool IsNamed { get; set; }
}

[DataContract]
public class StudioBulbCapabilitiesResponse
{
    [DataMember(Name = "rgb")]
    [JsonPropertyName("rgb")]
    public bool Rgb { get; set; }

    [DataMember(Name = "minTransitionMs")]
    [JsonPropertyName("minTransitionMs")]
    public int MinTransitionMs { get; set; }
}

[DataContract]
public class StudioItemResponse
{
    [DataMember(Name = "itemId")]
    [JsonPropertyName("itemId")]
    public string ItemId { get; set; } = "";

    [DataMember(Name = "name")]
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [DataMember(Name = "year")]
    [JsonPropertyName("year")]
    public int Year { get; set; }

    [DataMember(Name = "runtimeMs")]
    [JsonPropertyName("runtimeMs")]
    public long RuntimeMs { get; set; }

    /// <summary>Emby cache tag for the Primary image. Empty when the movie has no poster.</summary>
    [DataMember(Name = "primaryImageTag")]
    [JsonPropertyName("primaryImageTag")]
    public string PrimaryImageTag { get; set; } = "";

    /// <summary>Emby image URL, or null when there is no Primary image.</summary>
    [DataMember(Name = "posterUrl")]
    [JsonPropertyName("posterUrl")]
    public string? PosterUrl { get; set; }

    [DataMember(Name = "dateAdded")]
    [JsonPropertyName("dateAdded")]
    public string DateAdded { get; set; } = "";

    [DataMember(Name = "trackCount")]
    [JsonPropertyName("trackCount")]
    public int TrackCount { get; set; }

    [DataMember(Name = "hasActiveTrack")]
    [JsonPropertyName("hasActiveTrack")]
    public bool HasActiveTrack { get; set; }
}

[DataContract]
public class StudioStreamUrlResponse
{
    [DataMember(Name = "url")]
    [JsonPropertyName("url")]
    public string Url { get; set; } = "";
}

[DataContract]
public class StudioActiveTrackResponse
{
    [DataMember(Name = "trackId"), JsonPropertyName("trackId")] public string TrackId { get; set; } = "";
    [DataMember(Name = "embyUrl"), JsonPropertyName("embyUrl")] public string EmbyUrl { get; set; } = "";
}

[DataContract]
public class StudioTrackResponse
{
    [DataMember(Name = "trackId")]
    [JsonPropertyName("trackId")]
    public string TrackId { get; set; } = "";

    [DataMember(Name = "title")]
    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [DataMember(Name = "itemId")]
    [JsonPropertyName("itemId")]
    public string ItemId { get; set; } = "";

    [DataMember(Name = "updatedAt")]
    [JsonPropertyName("updatedAt")]
    public string UpdatedAt { get; set; } = "";
}

[DataContract]
public class StudioMediaInfoResponse
{
    [DataMember(Name = "runtimeMs")]
    public long RuntimeMs { get; set; }

    [DataMember(Name = "chapters")]
    public List<StudioChapterResponse> Chapters { get; set; } = new();

    [DataMember(Name = "width")]
    public int Width { get; set; }

    [DataMember(Name = "height")]
    public int Height { get; set; }

    [DataMember(Name = "videoCodec")]
    public string VideoCodec { get; set; } = "";

    [DataMember(Name = "hdr")]
    public bool Hdr { get; set; }

    [DataMember(Name = "colorTransfer")]
    public string ColorTransfer { get; set; } = "";

    [DataMember(Name = "audioCodec")]
    public string AudioCodec { get; set; } = "";

    [DataMember(Name = "proxy")]
    public StudioProxyStatusResponse Proxy { get; set; } = new();
}

[DataContract]
public class StudioChapterResponse
{
    [DataMember(Name = "timeMs")]
    public long TimeMs { get; set; }

    [DataMember(Name = "title")]
    public string Title { get; set; } = "";
}

[DataContract]
public class StudioGenerationResponse
{
    [DataMember(Name = "jobId"), JsonPropertyName("jobId")] public string JobId { get; set; } = "";
    [DataMember(Name = "state"), JsonPropertyName("state")] public string State { get; set; } = "";
    [DataMember(Name = "error"), JsonPropertyName("error")] public string Error { get; set; } = "";
    [DataMember(Name = "progress"), JsonPropertyName("progress")] public double Progress { get; set; }
    [DataMember(Name = "throughMs"), JsonPropertyName("throughMs")] public long ThroughMs { get; set; }
    [DataMember(Name = "sequence"), JsonPropertyName("sequence")] public int Sequence { get; set; }
    [DataMember(Name = "keyframes"), JsonPropertyName("keyframes")] public List<StudioGeneratedKeyframe> Keyframes { get; set; } = new();
    // Full set of prefilled effects so far, not a delta. Lightning and siren only.
    [DataMember(Name = "effects"), JsonPropertyName("effects")] public List<StudioGeneratedEffect> Effects { get; set; } = new();
}

[DataContract]
public class StudioProxyStatusResponse
{
    [DataMember(Name = "state")]
    public string State { get; set; } = "missing";

    [DataMember(Name = "encodedThroughMs")]
    public long EncodedThroughMs { get; set; }

    [DataMember(Name = "fps")]
    public double Fps { get; set; }

    [DataMember(Name = "keyframeIntervalMs")]
    public int KeyframeIntervalMs { get; set; }

    [DataMember(Name = "width")]
    public int Width { get; set; }

    [DataMember(Name = "height")]
    public int Height { get; set; }

    [DataMember(Name = "editUrl")]
    public string? EditUrl { get; set; }

    [DataMember(Name = "reason")]
    public string? Reason { get; set; }
}

[DataContract]
public class StudioPreviewStateDto
{
    [DataMember(Name = "channelId")]
    [JsonPropertyName("channelId")]
    public string ChannelId { get; set; } = "";

    [DataMember(Name = "r")]
    [JsonPropertyName("r")]
    public int R { get; set; }

    [DataMember(Name = "g")]
    [JsonPropertyName("g")]
    public int G { get; set; }

    [DataMember(Name = "b")]
    [JsonPropertyName("b")]
    public int B { get; set; }

    [DataMember(Name = "colorTemperature")]
    [JsonPropertyName("colorTemperature")]
    public int ColorTemperature { get; set; }

    [DataMember(Name = "brightness")]
    [JsonPropertyName("brightness")]
    public int Brightness { get; set; }

    [DataMember(Name = "transitionMs")]
    [JsonPropertyName("transitionMs")]
    public int TransitionMs { get; set; }
}

[DataContract]
public class StudioPreviewResponse
{
    [DataMember(Name = "status")]
    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    /// <summary>False after an idle restore so the next frame is told preview is not active.</summary>
    [DataMember(Name = "active")]
    [JsonPropertyName("active")]
    public bool Active { get; set; } = true;
}

// ─── Service ───────────────────────────────────────────────────────────

public class StudioService : IService, IRequiresRequest
{
    private static readonly SemaphoreSlim WorkerPairingLifecycle = SceneIlluminationWorkerSubmissionGate.Lifecycle;
    private const int ItemSearchLimit = 200;
    private const int MaxProxyRangeBytes = 8 * 1024 * 1024;

    private readonly ILibraryManager _library;
    private readonly ILogger _logger;
    private readonly IHttpResultFactory _results;
    private readonly IFfmpegManager _ffmpeg;
    private readonly IImageProcessor _images;
    private readonly IAuthenticationRepository _authentication;
    private readonly IUserManager _users;
    private readonly TrackParser _parser = new();
    private readonly ConfigurationService _config = new();

    public IRequest Request { get; set; } = null!;

    protected virtual SceneCutStore OpenSceneCutStore() => SceneCutStore.Open();

    public StudioService(
        ILibraryManager library,
        ILogManager logManager,
        IHttpResultFactory results,
        IFfmpegManager ffmpeg,
        IImageProcessor images,
        IAuthenticationRepository authentication,
        IUserManager users)
    {
        _library = library;
        _logger = logManager.GetLogger("OpenLightFX.Studio");
        _results = results;
        _ffmpeg = ffmpeg;
        _images = images;
        _authentication = authentication;
        _users = users;
    }

    public object Get(GetStudioSession request)
    {
        var token = StudioSessionAuth.RequireToken(
            Request, StudioTicketScope.Assets, _authentication, _users);
        Request?.Response?.AddHeader("Cache-Control", "no-store");
        return new StudioSessionResponse { AccessToken = token };
    }

    public object Get(GetStudioBulbs request)
    {
        var known = ServerEntryPoint.Instance?.RoomStore.Bulbs ?? Array.Empty<KnownBulbRecord>();
        return known.Select(b => new StudioBulbResponse
        {
            Id = b.Id, Name = b.Name, Protocol = b.Config.Protocol.ToString().ToLowerInvariant(),
            IpAddress = b.Config.IpAddress?.ToString(), Model = b.Config.Model, RoomId = b.RoomId,
            Position = b.Position, Follows = b.Follows, LastSeenAt = b.LastSeenAt, IsNamed = b.IsNamed
        }).ToList();
    }

    public object Get(GetStudioItems request)
    {
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = new[] { "Movie" },
            Recursive = true,
            IsVirtualItem = false,
            StartIndex = Math.Max(0, request.StartIndex ?? 0),
            Limit = Math.Clamp(request.Limit ?? ItemSearchLimit, 1, ItemSearchLimit),
            // Newest additions first, so a small limit returns the most recent movies.
            OrderBy = new[]
            {
                (MediaBrowser.Model.Querying.ItemSortBy.DateCreated, MediaBrowser.Model.Entities.SortOrder.Descending),
                (MediaBrowser.Model.Querying.ItemSortBy.SortName, MediaBrowser.Model.Entities.SortOrder.Ascending)
            }
        };

        if (!string.IsNullOrWhiteSpace(request.Search))
            query.SearchTerm = request.Search.Trim();

        var items = _library.GetItemList(query);
        var requestUri = Request?.AbsoluteUri;
        return items
            .Where(item => !string.IsNullOrEmpty(item.Path))
            .Select(item => ToStudioItem(item, requestUri))
            .ToList();
    }

    public object Get(GetStudioItem request)
    {
        var item = FindItem(request.ItemId);
        if (item is not Movie || string.IsNullOrEmpty(item.Path))
            throw new ResourceNotFoundException("Movie not found");
        return ToStudioItem(item, Request?.AbsoluteUri);
    }

    private StudioItemResponse ToStudioItem(BaseItem item, string? requestUri)
    {
        var itemId = PublicItemId(item);
        var tag = PrimaryImageTag(item);
        var tracks = Discover(item);
        var activePath = ServerEntryPoint.Instance?.SelectionService.GetGlobalSelectedTrack(itemId);
        return new StudioItemResponse
        {
            ItemId = itemId,
            Name = item.Name ?? "",
            Year = item.ProductionYear ?? 0,
            RuntimeMs = item.RunTimeTicks is long ticks
                ? ticks / TimeSpan.TicksPerMillisecond
                : 0,
            PrimaryImageTag = tag,
            PosterUrl = StudioPosters.PosterUrl(requestUri, itemId, tag),
            DateAdded = item.DateCreated.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
            TrackCount = tracks.Count,
            HasActiveTrack = !string.IsNullOrEmpty(activePath) && tracks.Any(track => PathsEqual(track.FilePath, activePath))
        };
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private string PrimaryImageTag(BaseItem item)
    {
        try
        {
            return StudioPosters.PrimaryImageTag(_images, item);
        }
        catch (Exception ex)
        {
            _logger.ErrorException("Primary image tag failed for '{0}'", ex, item.Name);
            return "";
        }
    }

    public object Post(PostStudioSourceWorkspace request)
    {
        var item = RequireItem(request.ItemId);
        if (string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
            throw new ResourceNotFoundException("Movie file not found");
        var configured = Plugin.Instance?.GetPluginOptions().TranscodeTempDirectory;
        if (string.IsNullOrWhiteSpace(configured)) return new StudioSourceWorkspaceResponse { Required = false };
        var itemId = PublicItemId(item);
        var durableProxyPath = ProxyOutputPath(item);
        // Scene detection and prefill now run on the edit proxy. If it is already
        // complete, copy only that artifact to fast storage, even when cuts need rerunning.
        var proxyReady = StudioProxyJob.IsComplete(durableProxyPath);
        var workspace = StudioSourceWorkspace.Start(
            itemId, item.Path, configured, durableProxyPath, proxyOnly: proxyReady);
        return SourceWorkspaceResponse(workspace, required: true);
    }

    public object Get(GetStudioSourceWorkspace request)
    {
        var workspace = StudioSourceWorkspace.Find(PublicItemId(RequireItem(request.ItemId)));
        if (workspace == null) throw new ResourceNotFoundException("Studio source copy was not started");
        return SourceWorkspaceResponse(workspace, required: true);
    }

    public object Delete(DeleteStudioSourceWorkspace request)
    {
        StudioSourceWorkspace.Release(PublicItemId(RequireItem(request.ItemId)));
        return new StudioSourceWorkspaceResponse { State = "released" };
    }

    private static StudioSourceWorkspaceResponse SourceWorkspaceResponse(StudioSourceWorkspace? workspace, bool required)
    {
        if (workspace == null) return new StudioSourceWorkspaceResponse { Required = required };
        var snapshot = workspace.Snapshot();
        return new StudioSourceWorkspaceResponse
        {
            Required = required,
            State = snapshot.State,
            Error = snapshot.Error,
            CopiedBytes = snapshot.Copied,
            TotalBytes = snapshot.Length
        };
    }

    public object Get(GetStudioStreamUrl request)
    {
        var item = RequireItem(request.ItemId);
        string? mediaSourceId = null;
        try
        {
            mediaSourceId = item.GetDefaultMediaSourceId();
        }
        catch (Exception ex)
        {
            _logger.Debug("No media source id for item {0}: {1}", request.ItemId, ex.Message);
        }

        var origin = StudioStreamUrls.FromAbsoluteUri(Request?.AbsoluteUri);
        var url = StudioStreamUrls.Build(
            origin,
            new StudioMediaInfo(
                PublicItemId(item),
                item.Container,
                item.VideoCodec,
                item.AudioCodec,
                mediaSourceId),
            StudioStreamUrls.ReadAccessToken(Request));

        return new StudioStreamUrlResponse { Url = url };
    }

    public async Task<object> Get(GetStudioMediaInfo request)
    {
        var item = RequireItem(request.ItemId);
        var source = await ProbeAsync(item).ConfigureAwait(false);
        var itemId = PublicItemId(item);
        var job = EnsureProxy(item, source);
        if (job.State == "ready")
            EnsureSceneCutDetection(item, source, job);
        StudioSessionAuth.Remember(Request, StudioTicketScope.ProxyMedia);
        return ToMediaInfo(item, source, job);
    }

    public async Task<object> Post(PostStudioProxy request)
    {
        var item = RequireItem(request.ItemId);
        var source = await ProbeAsync(item).ConfigureAwait(false);
        var itemId = PublicItemId(item);
        if (StudioProxyCache.TryGet(itemId, out var existing) && existing.State == "failed")
            StudioProxyCache.Forget(itemId);
        var job = EnsureProxy(item, source);
        StudioSessionAuth.Remember(Request, StudioTicketScope.ProxyMedia);
        return ToProxy(job, EditUrl(itemId));
    }

    public async Task<object> Post(PostStudioGeneration request)
    {
        var item = RequireItem(request.ItemId);
        if (string.IsNullOrEmpty(item.Path))
            throw new ArgumentException("Movie has no media file");
        if (!double.IsFinite(request.SampleRateFps) || !double.IsFinite(request.CenterExclusionPercent))
            throw new ArgumentException("Generation settings must be finite numbers");
        if (request.Zones == null || request.Zones.Count == 0 || request.Zones.Count > 6)
            throw new ArgumentException("Select a sampling zone for each track channel");
        if (request.Zones.Any(zone => string.IsNullOrWhiteSpace(zone.ChannelId)
            || !double.IsFinite(zone.X) || !double.IsFinite(zone.Y)
            || !double.IsFinite(zone.Width) || !double.IsFinite(zone.Height)
            || zone.X < 0 || zone.Y < 0 || zone.Width <= 0 || zone.Height <= 0
            || zone.X + zone.Width > 1 || zone.Y + zone.Height > 1))
            throw new ArgumentException("A sampling zone is outside the video frame");
        if (request.Zones.Select(zone => zone.ChannelId).Distinct(StringComparer.Ordinal).Count() != request.Zones.Count)
            throw new ArgumentException("Each channel can have only one sampling zone");
        var zoneIds = request.Zones.Select(zone => zone.ChannelId).ToHashSet(StringComparer.Ordinal);
        var lightning = EffectChannels(request.LightningChannels, zoneIds, "Lightning");
        var siren = EffectChannels(request.SirenChannels, zoneIds, "Siren");

        var source = await ProbeAsync(item).ConfigureAwait(false);
        var proxy = EnsureProxy(item, source);
        var analysisPath = proxy.OutputPath;
        if (proxy.State != "ready" || !StudioProxyJob.IsComplete(analysisPath))
            throw new ConflictException("Wait for the edit proxy to finish processing before pre-filling the track");
        var durableProxyPath = ProxyOutputPath(item);
        var sceneCuts = SceneCutStore.Open().TryLoad(PublicItemId(item));
        if (!StudioProxyJob.IsComplete(durableProxyPath)
            || sceneCuts == null
            || sceneCuts.Status(SceneCutSource.Capture(durableProxyPath), SceneCutActivity.IsRunning(PublicItemId(item))) != "ready"
            || Math.Abs(sceneCuts.Detector.Threshold - ConfiguredSceneCutThreshold()) >= 0.0001)
            throw new ConflictException("Wait for scene detection to finish before pre-filling the track");
        var ffmpeg = RequireTool(FfmpegPath(), "ffmpeg");
        var zscale = source.Hdr && await HasZscaleAsync(ffmpeg).ConfigureAwait(false);
        var options = new AiTrackGenerationOptions(
            Math.Clamp(request.SampleRateFps, 0.1, 5),
            ConfiguredSceneCutThreshold(),
            Math.Clamp(request.CenterExclusionPercent, 0, 90),
            request.Zones.Select(zone => new AiTrackZone(zone.ChannelId, zone.X, zone.Y, zone.Width, zone.Height)).ToList(),
            request.Fades,
            lightning,
            siren);
        try
        {
            var job = AiTrackGenerationJobs.Start(
                PublicItemId(item), analysisPath, source.RuntimeMs, options, ffmpeg, source.Hdr, source.ColorTransfer, zscale,
                videoStreamIndex: 0, sourceWidth: proxy.Width, sourceHeight: proxy.Height,
                sourceIdentityPath: durableProxyPath);
            return GenerationResponse(job, 0);
        }
        catch (InvalidOperationException ex)
        {
            throw new ConflictException(ex.Message);
        }
    }

    public object Get(GetStudioGeneration request)
    {
        var job = AiTrackGenerationJobs.Find(request.JobId);
        if (job == null)
            throw new ResourceNotFoundException("Generation job not found");
        return GenerationResponse(job, request.AfterSequence ?? 0);
    }

    public async Task<object> Get(GetSceneIlluminationCapabilities request)
    {
        using var operationLease = await SceneIlluminationWorkerOperationFence.AcquireReadAsync(CancellationToken.None).ConfigureAwait(false);
        var pairingStore = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath);
        var configuration = pairingStore.LoadForGpuOperations();
        if (configuration == null)
        {
            var pairingStatus = pairingStore.GetStatus();
            return new SceneIlluminationCapabilitiesResponse
            {
                EngineState = "unpaired", CanSubmit = false,
                Reason = pairingStatus.PairingPending ? "Worker pairing is awaiting explicit identity confirmation." : "No optional LiMo worker is paired."
            };
        }
        if (SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity)
            return ApplyPlaybackFenceRecovery(new SceneIlluminationCapabilitiesResponse
            {
                EngineState = "initializing", CanSubmit = false,
                Worker = new SceneIlluminationWorkerIdentityResponse
                {
                    WorkerId = configuration.WorkerId!, WorkerFingerprint = configuration.WorkerFingerprint!,
                    ProtocolVersion = configuration.ProtocolVersion!
                }
            });
        try
        {
            await using var worker = new SceneIlluminationHttpWorkerClient(configuration);
            var capabilities = await worker.GetCapabilitiesAsync(CancellationToken.None).ConfigureAwait(false);
            return ApplyPlaybackFenceRecovery(new SceneIlluminationCapabilitiesResponse
            {
                EngineState = capabilities.Ready ? "ready" : capabilities.CanInitialize ? "initializing" : "incompatible",
                CanSubmit = capabilities.Ready || capabilities.CanInitialize,
                Reason = capabilities.Ready ? null : SafeWorkerReason(capabilities.Reason),
                ModelManifestDigest = capabilities.Ready ? capabilities.ModelManifestDigest : null,
                Worker = new SceneIlluminationWorkerIdentityResponse
                {
                    WorkerId = capabilities.WorkerId!, WorkerFingerprint = capabilities.WorkerFingerprint!,
                    ProtocolVersion = capabilities.WorkerProtocolVersion!
                },
                Profiles = capabilities.Profiles.ToList()
            });
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return new SceneIlluminationCapabilitiesResponse { EngineState = "incompatible", Reason = "The configured worker did not provide the supported capability and model-manifest contract." };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new SceneIlluminationCapabilitiesResponse { EngineState = "offline", Reason = "The configured optional worker could not be contacted." };
        }
    }

    internal static SceneIlluminationCapabilitiesResponse ApplyPlaybackFenceRecovery(SceneIlluminationCapabilitiesResponse response)
    {
        if (!SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity) return response;
        response.EngineState = "initializing";
        response.CanSubmit = false;
        response.Reason = SceneIlluminationPlaybackFence.PlaybackIdentityRecoveryReason;
        return response;
    }

    public async Task<object> Get(GetSceneIlluminationWorkerConfig request)
    {
        await WorkerPairingLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var store = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath);
            var status = store.GetStatus();
            string? message = null;
            if (status.PairingPending && status.PairingExpiresAt is DateTimeOffset expiresAt
                && expiresAt <= DateTimeOffset.UtcNow)
            {
                try
                {
                    if (status.LifecycleState == "pending" && status.WorkerCredentialState is "confirming" or "confirmed")
                    {
                        await ReconcileExpiredPendingConfirmationAsync(store, status, CancellationToken.None).ConfigureAwait(false);
                        message = "Expired pairing confirmation was reconciled with the worker before changing local pairing state.";
                    }
                    else
                    {
                        var cancel = await CancelPendingPairOnWorkerAsync(store, status.PairingId!, CancellationToken.None).ConfigureAwait(false);
                        message = PairCancellationMessage(cancel);
                        status = store.GetStatus();
                        return WorkerConfigResponse(status, workerRevoked: cancel.Canceled, errorCode: cancel.ErrorCode, message: message);
                    }
                    status = store.GetStatus();
                }
                catch (ConflictException ex)
                {
                    status = store.GetStatus();
                    message = ex.Message;
                }
            }
            return WorkerConfigResponse(status, message: message);
        }
        finally { WorkerPairingLifecycle.Release(); }
    }

    public async Task<object> Put(PutSceneIlluminationWorkerConfig request)
    {
        await WorkerPairingLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                var store = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath);
                store.ConfigureBaseUrl(request.BaseUrl);
                return WorkerConfigResponse(store.GetStatus());
            }
            catch (ArgumentException ex) { throw new ArgumentException(ex.Message); }
            catch (InvalidOperationException ex) { throw new ConflictException(ex.Message); }
        }
        finally { WorkerPairingLifecycle.Release(); }
    }

    public async Task<object> Post(PostSceneIlluminationWorkerPair request)
    {
        await WorkerPairingLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var store = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath);
            var status = store.GetStatus();
            if (status.Paired || status.WorkerCredentialState is "confirming" or "confirmed")
                throw new ConflictException("Worker pairing is already confirmed or confirmation is being reconciled.");
            if (status.PairingPending && status.LifecycleState == "pending"
                && status.WorkerId != null && status.WorkerFingerprint != null
                && status.ProtocolVersion == "2" && status.PairingExpiresAt is DateTimeOffset savedExpiry)
                return new SceneIlluminationWorkerPairResponse
                {
                    PairingId = status.PairingId!, WorkerId = status.WorkerId,
                    WorkerFingerprint = status.WorkerFingerprint, ExpiresAt = savedExpiry
                };
            SceneIlluminationWorkerPairingReservation? reservation = null;
            var pairAttempt = 0;
            try
            {
                if (status.PairingPending)
                {
                    var pendingCredentials = store.LoadPending();
                    if (pendingCredentials == null || string.IsNullOrEmpty(status.PairingId))
                        throw new ConflictException("A pending pairing reservation is incomplete; cancel it before starting another.");
                    var retryCode = string.IsNullOrEmpty(request.BootstrapCode)
                        ? pendingCredentials.BootstrapCode : request.BootstrapCode;
                    if (retryCode.Length is < 8 or > 64 || retryCode.Any(character => !char.IsAscii(character) || char.IsControl(character)))
                        throw new ConflictException("The original pairing response was uncertain and its protected bootstrap code is unavailable; re-enter the current code to retry or cancel the reservation.");
                    reservation = store.ReservePairing(request.BaseUrl, status.PairingId,
                        pendingCredentials.Token, retryCode);
                }
                else
                {
                    var requestId = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    var credential = "olfxw_" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
                        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                    reservation = store.ReservePairing(request.BaseUrl, requestId, credential, request.BootstrapCode);
                }
                pairAttempt = store.BeginPairRequestAttempt(reservation.RequestId, reservation.BaseUrl);
                await using var worker = SceneIlluminationHttpWorkerClient.CreateUnpaired(reservation.BaseUrl);
                var paired = await worker.PairAsync(reservation.BootstrapCode, reservation.PluginId,
                    reservation.RequestId, reservation.Credential, CancellationToken.None).ConfigureAwait(false);
                store.SavePendingPairIdentity(paired, reservation.BaseUrl, reservation.PluginId, reservation.RequestId);
                return new SceneIlluminationWorkerPairResponse
                {
                    PairingId = reservation.RequestId, WorkerId = paired.WorkerId,
                    WorkerFingerprint = paired.WorkerFingerprint, ExpiresAt = paired.CredentialExpiresAt
                };
            }
            catch (SceneIlluminationWorkerPairingException ex) when (ex.WorkerErrorCode == "invalid_pairing_code")
            {
                // Only a definitive invalid_pairing_code response on the first attempt
                // proves no earlier ambiguous POST can still create this request.
                var current = store.GetStatus();
                if (pairAttempt == 1 && reservation != null && current.PairingPending
                    && current.PairingId == reservation.RequestId && current.WorkerCredentialState.Length == 0)
                    store.CancelPending(reservation.RequestId);
                throw new ConflictException(pairAttempt == 1
                    ? "Worker rejected the bootstrap code before reserving this request. Verify the current code and retry pairing."
                    : "Worker rejected this code after an ambiguous earlier submission; the original request is retained. Re-enter the current code or cancel the request.");
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Gone or HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests)
            {
                throw new ConflictException("Worker rejected this pairing attempt; the durable local reservation is retained for safe retry or cancellation.");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                throw new ConflictException("Worker pairing response is uncertain; the same durable request and credential are retained for idempotent retry.");
            }
            catch (InvalidDataException ex) { throw new ConflictException(ex.Message); }
            catch (InvalidOperationException ex) { throw new ConflictException(ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new ConflictException("Worker pairing state could not be durably updated; the protected reservation is retained for retry."); }
            catch (ArgumentException ex) { throw new ArgumentException(ex.Message); }
        }
        finally { WorkerPairingLifecycle.Release(); }
    }

    public async Task<object> Post(PostSceneIlluminationWorkerConfirm request)
    {
        await WorkerPairingLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var store = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath);
            var pending = store.GetStatus();
            var credentials = store.LoadPending();
            if (!pending.PairingPending || pending.PairingId != request.PairingId || credentials == null
                || pending.WorkerId != request.WorkerId || pending.WorkerFingerprint != request.WorkerFingerprint
                || pending.ProtocolVersion != "2" || !store.BeginConfirmation(request.PairingId, pending.BaseUrl))
                throw new ConflictException("Worker identity does not match the pending pairing confirmation or the pending credential expired.");
            try
            {
                await using var worker = new SceneIlluminationHttpWorkerClient(credentials);
                if (!await worker.ConfirmPairAsync(request.PairingId, CancellationToken.None).ConfigureAwait(false))
                {
                    store.MarkPendingPairExpired(request.PairingId, pending.BaseUrl);
                    throw new ConflictException("Worker pending credential expired before confirmation.");
                }
                if (!store.MarkWorkerConfirmed(request.PairingId, pending.BaseUrl)
                    || !store.ConfirmPair(request.PairingId, pending.BaseUrl, pending.WorkerId!,
                        pending.WorkerFingerprint!, pending.ProtocolVersion!))
                    throw new ConflictException("Worker confirmed the credential, but local state did not commit; retry confirmation to reconcile safely.");
                return new SceneIlluminationWorkerConfirmResponse
                {
                    Paired = true, WorkerId = pending.WorkerId!, WorkerFingerprint = pending.WorkerFingerprint!
                };
            }
            catch (ConflictException) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
            {
                throw new ConflictException("Worker confirmation is uncertain; the protected pending credential is retained for idempotent retry or revocation.");
            }
        }
        finally { WorkerPairingLifecycle.Release(); }
    }

    public async Task<object> Delete(DeleteSceneIlluminationWorkerPair request)
    {
        await WorkerPairingLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var store = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath);
            var pending = store.GetStatus();
            if (!pending.PairingPending || pending.PairingId != request.PairingId)
                throw new ResourceNotFoundException("Pending worker pairing not found");
            var outcome = await CancelPendingPairOnWorkerAsync(store, request.PairingId,
                CancellationToken.None).ConfigureAwait(false);
            return PairCancellationResponse(request.PairingId, outcome);
        }
        finally { WorkerPairingLifecycle.Release(); }
    }

    public async Task<object> Post(PostSceneIlluminationWorkerPairCancel request)
    {
        await WorkerPairingLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var store = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath);
            var pending = store.GetStatus();
            if (!pending.PairingPending || pending.PairingId != request.PairingId)
                throw new ResourceNotFoundException("Pending worker pairing not found");
            var outcome = await CancelPendingPairOnWorkerAsync(store, request.PairingId, CancellationToken.None,
                request.BootstrapCode).ConfigureAwait(false);
            return PairCancellationResponse(request.PairingId, outcome);
        }
        finally { WorkerPairingLifecycle.Release(); }
    }

    public async Task<object> Delete(DeleteSceneIlluminationWorkerConfig request)
    {
        var operationFence = await SceneIlluminationWorkerOperationFence.TryAcquireExclusiveAsync(
            TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        if (operationFence == null)
        {
            var current = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath).GetStatus();
            return WorkerConfigResponse(current, workerRevoked: false, errorCode: "worker_operations_in_flight",
                message: "Forget/revoke was not completed because an authenticated worker operation is still in flight. The local pairing remains unchanged; retry after it finishes.");
        }
        using var operationFenceLease = operationFence;
        await WorkerPairingLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var store = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath);
            var status = store.GetStatus();
            if (status.PairingPending)
            {
                var outcome = await CancelPendingPairOnWorkerAsync(store, status.PairingId!, CancellationToken.None).ConfigureAwait(false);
                return WorkerConfigResponse(store.GetStatus(), workerRevoked: outcome.Canceled,
                    errorCode: outcome.ErrorCode, message: PairCancellationMessage(outcome));
            }
            var credentials = store.BeginRevocation();
            if (credentials == null)
            {
                store.RevokeLocal();
                return WorkerConfigResponse(store.GetStatus());
            }
            await RevokeAndClearWorkerCredentialAsync(store, credentials);
            return WorkerConfigResponse(store.GetStatus(), workerRevoked: true,
                message: "Worker revocation was confirmed and the local credential was cleared.");
        }
        finally { WorkerPairingLifecycle.Release(); }
    }

    public async Task<object> Post(PostSceneIlluminationWorkerForget request)
    {
        if (!request.Confirm)
            throw new ConflictException("Confirm local-only forget explicitly. The worker credential will not be remotely revoked.");
        var operationFence = await SceneIlluminationWorkerOperationFence.TryAcquireExclusiveAsync(
            TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        if (operationFence == null)
        {
            var current = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath).GetStatus();
            return WorkerConfigResponse(current, workerRevoked: false, errorCode: "worker_operations_in_flight",
                message: "Forget was not completed because an authenticated worker operation is still in flight. The local pairing remains unchanged; retry after it finishes.");
        }
        using var operationFenceLease = operationFence;
        await WorkerPairingLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var store = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath);
            if (!request.Confirm)
                throw new ConflictException("Confirm local-only forget explicitly. The worker credential will not be remotely revoked.");
            store.ForgetLocalPairing(explicitlyConfirmed: true);
            return WorkerConfigResponse(store.GetStatus(), workerRevoked: false,
                errorCode: "worker_revocation_unconfirmed",
                message: WorkerRevocationWarningText,
                localPairingForgotten: true);
        }
        finally { WorkerPairingLifecycle.Release(); }
    }

    private static async Task ReconcileExpiredPendingConfirmationAsync(SceneIlluminationWorkerConfigurationStore store,
        SceneIlluminationWorkerPairingStatus status, CancellationToken cancellationToken)
    {
        var requestId = status.PairingId ?? throw new ConflictException("Pending worker pairing identity is missing.");
        var credentials = store.LoadPending();
        if (credentials == null || !store.BeginConfirmation(requestId, status.BaseUrl))
            throw new ConflictException("Expired confirmation state could not be reconciled; the protected credential remains for retry.");
        try
        {
            await using var worker = new SceneIlluminationHttpWorkerClient(credentials);
            if (await worker.ConfirmPairAsync(requestId, cancellationToken).ConfigureAwait(false))
            {
                if (!store.MarkWorkerConfirmed(requestId, status.BaseUrl)
                    || !store.ConfirmPair(requestId, status.BaseUrl, status.WorkerId!, status.WorkerFingerprint!, status.ProtocolVersion!))
                    throw new ConflictException("Worker confirmation was recovered but local state did not commit; retry configuration reconciliation.");
                return;
            }
            store.MarkPendingPairExpired(requestId, status.BaseUrl);
            var canceled = await CancelPendingPairOnWorkerAsync(store, requestId, cancellationToken).ConfigureAwait(false);
            if (!canceled.Canceled) throw new ConflictException(PairCancellationMessage(canceled));
        }
        catch (ConflictException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new ConflictException("Expired worker confirmation is uncertain; the protected credential remains for safe retry.");
        }
    }

    private static async Task<SceneIlluminationPairCancellationResult> CancelPendingPairOnWorkerAsync(
        SceneIlluminationWorkerConfigurationStore store, string requestId, CancellationToken cancellationToken,
        string? reenteredBootstrapCode = null)
    {
        SceneIlluminationWorkerCredentials? credentials;
        try { credentials = store.BeginPairCancellation(requestId, reenteredBootstrapCode); }
        catch (ArgumentException)
        { return new(false, true, false, "bootstrap_proof_required"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { throw new ConflictException("Could not durably save the cancellation proof; the protected pairing state remains for retry."); }
        if (credentials == null)
            throw new ConflictException("Pending pairing state no longer matches the durable local cancellation request.");
        try
        {
            await using var worker = new SceneIlluminationHttpWorkerClient(credentials);
            var outcome = await worker.CancelPairAsync(requestId, credentials.BootstrapCode, cancellationToken).ConfigureAwait(false);
            if (outcome.Canceled) store.CompletePairCancellation(requestId);
            return outcome;
        }
        catch (ConflictException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new ConflictException("Worker cancellation is uncertain; the same protected credential, request ID, and bootstrap proof are retained for safe retry.");
        }
    }

    private static SceneIlluminationWorkerCancelResponse PairCancellationResponse(string pairingId,
        SceneIlluminationPairCancellationResult outcome) => new()
    {
        PairingId = pairingId, Canceled = outcome.Canceled, WorkerRevoked = outcome.Canceled,
        ErrorCode = outcome.ErrorCode ?? "", Message = PairCancellationMessage(outcome)
    };

    private static string PairCancellationMessage(SceneIlluminationPairCancellationResult outcome) => outcome.Canceled
        ? "Worker confirmed cancellation of this exact pairing request; its credential cannot access jobs or capabilities."
        : outcome.BootstrapProofRequired
            ? "The worker has not recorded this request and requires the current bootstrap code. Re-enter it using the Cancel action; the protected credential remains reserved."
            : outcome.BootstrapProofExpired
                ? "The worker bootstrap proof expired before cancellation was confirmed. Refresh the worker code and re-enter it; the protected pairing reservation remains for retry."
                : outcome.ErrorCode == "pairing_cancel_capacity"
                    ? "The worker's bounded cancellation-fence quota is full. Retry later; the protected pairing state remains pending."
                    : "Worker did not confirm cancellation; the protected pairing state remains pending for retry.";

    private static async Task RevokeAndClearWorkerCredentialAsync(SceneIlluminationWorkerConfigurationStore store,
        SceneIlluminationWorkerCredentials credentials)
    {
        try
        {
            await using var worker = new SceneIlluminationHttpWorkerClient(credentials);
            if (!await worker.RevokePairAsync(CancellationToken.None).ConfigureAwait(false))
                throw new ConflictException("Worker did not confirm revocation; the local credential is retained for retry.");
            store.CompleteRevocation();
        }
        catch (ConflictException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
        {
            throw new ConflictException("Worker revocation was not confirmed; the protected local credential is retained for idempotent retry.");
        }
    }

    private const string WorkerRevocationWarningText = "A previously paired worker's revocation is UNCONFIRMED. Its credential may still be active; a delayed confirmation may still activate it, and already-submitted work may continue. Local forget prevents future plugin dispatches after its fence but cannot retract an operation already received by the worker. Secure or retire that worker.";

    private static SceneIlluminationWorkerConfigResponse WorkerConfigResponse(SceneIlluminationWorkerPairingStatus status,
        bool? workerRevoked = null, string? errorCode = null, string? message = null, bool localPairingForgotten = false) => new()
    {
        Configured = status.Paired, EndpointConfigured = status.Configured,
        BaseUrl = status.Configured ? status.BaseUrl : null,
        PluginId = status.PluginId, Paired = status.Paired, PairingPending = status.PairingPending,
        PairingId = status.PairingId, ExpiresAt = status.PairingExpiresAt,
        PairingExpired = status.PairingPending && status.WorkerCredentialState is not ("confirming" or "confirmed")
            && status.PairingExpiresAt <= DateTimeOffset.UtcNow,
        PairingState = status.WorkerCredentialState,
        PairingLifecycleState = status.LifecycleState,
        ErrorCode = errorCode ?? (status.WorkerRevocationUnconfirmed ? "worker_revocation_unconfirmed" : ""),
        BootstrapCodeAvailable = status.BootstrapCodeAvailable,
        LocalPairingForgotten = localPairingForgotten,
        WorkerRevocationUnconfirmed = status.WorkerRevocationUnconfirmed,
        WorkerRevocationWarning = status.WorkerRevocationUnconfirmed ? WorkerRevocationWarningText : null,
        WorkerRevoked = workerRevoked,
        Message = message ?? (status.WorkerRevocationUnconfirmed ? WorkerRevocationWarningText : null),
        Worker = !status.Paired && !status.PairingPending ? null : new SceneIlluminationWorkerIdentityResponse
        {
            WorkerId = status.WorkerId ?? "", WorkerFingerprint = status.WorkerFingerprint ?? "",
            ProtocolVersion = status.ProtocolVersion ?? ""
        }
    };

    private static string SafeWorkerReason(string? reason) => reason switch
    {
        "LiMo backend reported not ready." => "LiMo backend reports that required runtime assets are unavailable.",
        "Worker runtime is cold; model assets will be verified on first submission." => "Worker runtime is cold; the first submitted job will verify and load local model assets.",
        "Worker GPU is yielded until playback stops; unsent work will wait for explicit resume." => "Worker GPU is yielded for playback; prepared work will wait until the worker confirms it is idle.",
        "Worker resumed lazily; local model assets will be loaded only when new work is accepted." => "Worker is idle; model assets load only after a new job is safely admitted.",
        _ => "LiMo worker is not ready."
    };

    private static bool IsSha256Revision(string value) => value.Length == 64
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    public async Task<object> Post(PostSceneIllumination request)
    {
        if (string.IsNullOrWhiteSpace(request.ItemId) || request.ItemId.Length > 256)
            throw new ArgumentException("A bounded itemId is required.");
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 128)
            throw new ArgumentException("A bounded idempotencyKey is required.");
        if (request.SelectedScenes == null || request.SelectedScenes.Count < 1)
            throw new ArgumentException("Movie timing is required.");
        if (request.SelectedScenes.Any(scene => scene == null || scene.StartMs < 0 || scene.EndMs <= scene.StartMs)
            || request.SelectedScenes.Distinct().Count() != request.SelectedScenes.Count)
            throw new ArgumentException("Selected scene ranges must be unique, non-empty intervals.");

        if (request.Layout is not ("LAYOUT_AMBIENT" or "LAYOUT_2_0" or "LAYOUT_3_0" or "LAYOUT_5_0"))
            throw new ArgumentException("A supported positional track layout is required.");
        if (string.IsNullOrWhiteSpace(request.TrackId) || request.TrackId.Length > 256
            || string.IsNullOrWhiteSpace(request.TrackRevision) || request.TrackRevision.Length > 256)
            throw new ArgumentException("trackId and saved trackRevision are required for an explicit review conflict check.");
        if (request.Intent != "private")
            throw new ConflictException("Creator/commercial generation is not cleared for this LiMo profile; only private review is supported.");
        if (!IsSha256Revision(request.ExpectedSourceRevision) || !IsSha256Revision(request.ExpectedBoundaryRevision))
            throw new ArgumentException("expectedSourceRevision and expectedBoundaryRevision from the current SceneCuts response are required.");
        var dataPath = Plugin.Instance!.DataFolderPath;
        var store = new SceneIlluminationJobStore(dataPath);
        try
        {
            var retry = store.FindByIdempotency(request.ItemId, request.IdempotencyKey, request.SelectedScenes,
                request.ExpectedSourceRevision, request.ExpectedBoundaryRevision, request.Layout, request.TrackId, request.TrackRevision);
            if (retry != null) return new SceneIlluminationResponse { Job = SceneIlluminationJobResponse.From(retry) };
        }
        catch (InvalidOperationException ex) { throw new ConflictException(ex.Message); }

        var item = RequireItem(request.ItemId);
        var itemId = PublicItemId(item);
        if (!StudioTrackFiles.IsSafeTrackId(request.TrackId)) throw new ArgumentException("trackId contains unsupported characters");
        var selectedTrack = Discover(item).SingleOrDefault(track => string.Equals(track.TrackId, request.TrackId, StringComparison.Ordinal));
        if (selectedTrack == null) throw new ConflictException("Selected track is not saved for this movie; save it before requesting a reviewable scene result.");
        var trackRevision = selectedTrack.UpdatedAt.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);
        var trackInfo = _parser.ParseBytes(File.ReadAllBytes(selectedTrack.FilePath), request.TrackId + ".lightfx");
        if (!trackInfo.IsValid || !string.Equals(trackInfo.Track.Metadata?.ChannelLayout, request.Layout, StringComparison.Ordinal))
            throw new ConflictException("Selected track layout does not match the requested scene projection layout.");
        if (!string.Equals(trackRevision, request.TrackRevision, StringComparison.Ordinal))
            throw new ConflictException("Track changed since it was opened. Reload and retry with its current revision.");
        var source = await ProbeAsync(item).ConfigureAwait(false);
        var ffmpegPath = RequireTool(FfmpegPath(), "ffmpeg");
        var useZscale = source.Hdr && await HasZscaleAsync(ffmpegPath).ConfigureAwait(false);
        var proxyPath = ProxyOutputPath(item);
        if (!StudioProxyJob.IsComplete(proxyPath))
            throw new ConflictException("Wait for the edit proxy to finish processing before selecting scenes for LiMo.");
        var capturedSource = SceneCutSource.Capture(proxyPath);
        var sceneCuts = OpenSceneCutStore().TryLoad(itemId);
        if (SceneCutActivity.IsRunning(itemId))
            throw new ConflictException("Wait for scene detection to finish before analyzing the movie.");
        if (!double.IsFinite(source.RuntimeMs) || source.RuntimeMs <= 0)
            throw new ConflictException("Movie duration is unavailable; selected-scene LiMo work cannot be planned.");
        var liveDurationSeconds = item.RunTimeTicks is long liveTicks && liveTicks > 0
            ? liveTicks / (double)TimeSpan.TicksPerSecond : source.RuntimeMs / 1000d;

        SceneBoundarySnapshot snapshot;
        ScenePlan plan;
        try
        {
            snapshot = SceneBoundarySnapshotFactory.CreateAvailable(sceneCuts, capturedSource,
                SceneCutActivity.IsRunning(itemId), liveDurationSeconds);
            plan = SceneIntervalPlanner.Plan(snapshot, 21_000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or OverflowException)
        {
            throw new ConflictException("Scene boundaries are not ready for LiMo selection: " + ex.Message);
        }

        var authoritativeScenes = plan.Windows.Where(window => window.Kind == "scene-representative")
            .Select(window => new SceneIlluminationSelection(window.ProposedRangeStartMs, window.ProposedRangeEndMs)).ToHashSet();
        if (!authoritativeScenes.SetEquals(request.SelectedScenes))
            throw new ConflictException("Movie scene boundaries changed. Refresh movie information and retry.");
        var sourceRevision = SceneIlluminationBoundaryIdentity.SourceRevision(capturedSource, sceneCuts, item.Path);
        var boundaryRevision = SceneIlluminationBoundaryIdentity.MarkerRevision(liveDurationSeconds, snapshot.BoundaryTimesMs);
        if (sourceRevision != request.ExpectedSourceRevision || boundaryRevision != request.ExpectedBoundaryRevision)
            throw new ConflictException("Movie source or scene boundaries changed. Refresh scene cuts and select the scenes again.");

        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"),
            ItemId = itemId,
            RequestItemKey = request.ItemId,
            IdempotencyKey = request.IdempotencyKey,
            Status = "preparing",
            ErrorCode = "",
            Message = "Whole movie accepted; preparing scene-aware analysis.",
            BoundaryFingerprint = SceneIlluminationBoundaryIdentity.Fingerprint(itemId, sceneCuts, capturedSource, snapshot, item.Path),
            ExpectedSourceRevision = request.ExpectedSourceRevision,
            ExpectedBoundaryRevision = request.ExpectedBoundaryRevision,
            SourceRevision = sourceRevision,
            SourcePath = Path.GetFullPath(proxyPath),
            SourceSize = capturedSource.Size,
            DurationMs = snapshot.DurationMs,
            SourceHdr = source.Hdr,
            SourceColorTransfer = source.ColorTransfer,
            UseZscale = useZscale,
            InputToneMap = StudioFramePlan.ToneMap(source.Hdr),
            SourceMtimeUtc = capturedSource.MtimeUtc,
            PlannerVersion = plan.Version,
            Layout = request.Layout,
            TrackId = request.TrackId,
            TrackRevision = request.TrackRevision,
            Intent = request.Intent,
            CreatedAt = DateTimeOffset.UtcNow,
            SelectedScenes = request.SelectedScenes.OrderBy(scene => scene.StartMs).ToList()
        };
        await WorkerPairingLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var workerConfigStore = new SceneIlluminationWorkerConfigurationStore(dataPath);
            var workerCredentials = workerConfigStore.Load();
            if (workerCredentials == null || workerConfigStore.GetStatus().LifecycleState != "paired")
                throw new ConflictException("A confirmed LiMo worker pairing is required before starting selected-scene analysis.");
            job.WorkerPairingGeneration = workerCredentials.PairingGeneration;
            job.WorkerPluginId = workerCredentials.PluginId;
            job.WorkerId = workerCredentials.WorkerId;
            job.WorkerFingerprint = workerCredentials.WorkerFingerprint;
            try
            {
                job = store.CreateOrGet(job, () =>
                {
                    lock (SceneCutStore.IoGate)
                    {
                        var latestSource = SceneCutSource.Capture(proxyPath);
                        var latestCuts = OpenSceneCutStore().TryLoad(itemId);
                        if (SceneCutActivity.IsRunning(itemId)) return false;
                        var latestSnapshot = SceneBoundarySnapshotFactory.CreateAvailable(latestCuts, latestSource, false, liveDurationSeconds);
                        var latestBoundary = SceneIlluminationBoundaryIdentity.MarkerRevision(liveDurationSeconds, latestSnapshot.BoundaryTimesMs);
                        var latestSourceRevision = SceneIlluminationBoundaryIdentity.SourceRevision(latestSource, latestCuts, item.Path);
                        var sourceAgain = SceneCutSource.Capture(proxyPath);
                        var latestSourceRevisionAgain = SceneIlluminationBoundaryIdentity.SourceRevision(sourceAgain, latestCuts, item.Path);
                        return latestSourceRevision == request.ExpectedSourceRevision && latestBoundary == request.ExpectedBoundaryRevision
                            && latestSource.Size == capturedSource.Size && latestSource.MtimeUtc == capturedSource.MtimeUtc
                            && latestSourceRevision == latestSourceRevisionAgain && sourceAgain.Size == latestSource.Size && sourceAgain.MtimeUtc == latestSource.MtimeUtc;
                    }
                });
            }
            catch (InvalidOperationException ex) { throw new ConflictException(ex.Message); }
        }
        finally { WorkerPairingLifecycle.Release(); }
        if (job.Status == "preparing") ScheduleSceneIlluminationPreparation(job);
        return new SceneIlluminationResponse { Job = SceneIlluminationJobResponse.From(job) };
    }

    private void ScheduleSceneIlluminationPreparation(SceneIlluminationJob job)
    {
        var store = new SceneIlluminationJobStore(Plugin.Instance!.DataFolderPath);
        var owner = Guid.NewGuid().ToString("N");
        // Publish the cancellation handle before claiming/scheduling so DELETE cannot pass through an empty registry.
        var preparationCancellation = SceneIlluminationPreparationWaitRegistry.Register(job.Id, CancellationToken.None);
        if (!store.TryClaimPreparation(job.Id, owner, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(45)))
        {
            preparationCancellation.Dispose();
            return;
        }
        try
        {
            _ = Task.Run(async () =>
            {
                using (preparationCancellation)
                using (var heartbeatStop = new CancellationTokenSource())
                {
                    var heartbeat = RenewSceneIlluminationLeaseAsync(store, job.Id, owner, heartbeatStop.Token);
                    try
                    {
                        // Keep the movie job progressing even if Studio closes. Reconcile
                        // each worker receipt before admitting another task.
                        while (!preparationCancellation.Token.IsCancellationRequested)
                        {
                            var current = store.Find(job.Id);
                            if (current == null || current.CancelRequested || current.Invalidated
                                || current.Status is "completed" or "failed" or "canceled") break;
                            if (HasPollableSceneWorkerTasks(current))
                                await RefreshSceneIlluminationJobAsync(current, preparationCancellation.Token).ConfigureAwait(false);
                            else
                                await PrepareAndSubmitSceneIlluminationAsync(current, owner, preparationCancellation.Token).ConfigureAwait(false);
                            await Task.Delay(TimeSpan.FromSeconds(3), preparationCancellation.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        var current = store.Find(job.Id);
                        if (current?.CancelRequested != true)
                            FailSceneIlluminationJobForPreparation(store, job.Id, owner, "preparation_canceled",
                                "Scene preparation was canceled before all unsent worker work could be resumed.");
                    }
                    catch
                    {
                        FailSceneIlluminationJobForPreparation(store, job.Id, owner, "scene_preparation_failed",
                            "Scene preparation stopped unexpectedly; no unvalidated result was accepted.");
                    }
                    finally
                    {
                        heartbeatStop.Cancel();
                        try { await heartbeat.ConfigureAwait(false); } catch (OperationCanceledException) { }
                        store.ReleasePreparationLease(job.Id, owner);
                    }
                }
            });
        }
        catch
        {
            preparationCancellation.Dispose();
            store.ReleasePreparationLease(job.Id, owner);
            throw;
        }
    }

    private static async Task RenewSceneIlluminationLeaseAsync(SceneIlluminationJobStore store, string id, string owner, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            if (!store.RenewPreparationLease(id, owner, TimeSpan.FromSeconds(45))) return;
    }

    internal static bool TryPersistPlannedSceneEvidence(SceneIlluminationJobStore store, string jobId, string leaseOwner,
        SceneIlluminationSelection scene, IReadOnlyList<SceneIlluminationWorkerTask> plannedTasks,
        IReadOnlyList<SceneUnresolvedInterval> unresolvedPlan, string plannerVersion)
    {
        return store.TryUpdatePreparation(jobId, leaseOwner, DateTimeOffset.UtcNow, value =>
        {
            if (value.PlannedScenes.Contains(scene)) return;
            value.WorkerTasks.AddRange(plannedTasks);
            value.PlannerUnresolvedRanges.AddRange(unresolvedPlan);
            value.PlannedScenes.Add(scene);
            value.PlannerVersion = plannerVersion;
            value.PlanPrepared = value.SelectedScenes.All(value.PlannedScenes.Contains);
            value.Status = "preparing";
            value.Message = "Low-resolution state evidence planned; only stable spans receive worker jobs, all change/budget gaps remain unresolved.";
        });
    }

    internal async Task<SceneIlluminationJob> PrepareAndSubmitSceneIlluminationAsync(SceneIlluminationJob job, string leaseOwner, CancellationToken cancellationToken)
    {
        var store = new SceneIlluminationJobStore(Plugin.Instance!.DataFolderPath);
        var latestJob = store.Find(job.Id)!;
        if (!store.OwnsLivePreparationLease(job.Id, leaseOwner, DateTimeOffset.UtcNow)) return latestJob;
        var pairingStore = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance.DataFolderPath);
        var credentials = pairingStore.Load();
        if (credentials == null || pairingStore.GetStatus().LifecycleState != "paired")
        {
            var mayHaveRemoteWork = latestJob.WorkerTasks.Any(task => task.WorkerJobId != null || task.Status == "submitting");
            return UpdatePreparationWhileLeaseOwned(store, job.Id, leaseOwner, value =>
            {
                value.Invalidated = true;
                value.ErrorCode = "worker_credential_unavailable";
                value.Message = "The original local worker credential is unavailable. Remote work and cancellation are unconfirmed; already-submitted work may continue. This does not confirm worker revocation.";
                if (value.CancelRequested)
                {
                    value.Status = "canceling";
                    value.CancellationAcknowledged = false;
                }
                else if (mayHaveRemoteWork)
                {
                    if (value.Status == "preparing") value.Status = "worker_unavailable";
                }
                else value.Status = "failed";
            });
        }
        if (!SceneIlluminationJobStore.IsBoundToPairing(latestJob, credentials))
        {
            return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "worker_pairing_mismatch",
                "This job belongs to an earlier worker pairing. No request was sent to the replacement worker; remote work and cancellation are unconfirmed, and already-submitted work may continue.");
        }
        try
        {
            await using var worker = new SceneIlluminationHttpWorkerClient(credentials);
            if (latestJob.CancelRequested || !store.OwnsLivePreparationLease(job.Id, leaseOwner, DateTimeOffset.UtcNow))
                return store.Find(job.Id)!;
            var capabilities = await worker.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
            if (!store.OwnsLivePreparationLease(job.Id, leaseOwner, DateTimeOffset.UtcNow))
                return store.Find(job.Id)!;
            var ambiguousTasks = latestJob.WorkerTasks.Where(task => task.WorkerJobId == null && task.Status == "submitting").ToArray();
            if (ambiguousTasks.Length > 0)
            {
                if (!capabilities.NonSubmittingLookup)
                    return MarkWorkerReceiptUnconfirmedDuringPreparation(store, job.Id, leaseOwner,
                        "The worker does not advertise non-submitting receipt lookup for this ambiguous request.");
                foreach (var ambiguousTask in ambiguousTasks)
                {
                    if (string.IsNullOrEmpty(ambiguousTask.ManifestJson))
                        return MarkWorkerReceiptUnconfirmedDuringPreparation(store, job.Id, leaseOwner,
                            "The exact original manifest is unavailable for receipt lookup.");
                    SceneIlluminationWorkerLookupResult lookup;
                    try
                    {
                        lookup = await worker.LookupJobByManifestAsync(ambiguousTask.ManifestJson,
                            string.IsNullOrEmpty(ambiguousTask.ExpectedManifestDigest) ? null : ambiguousTask.ExpectedManifestDigest,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (SceneIlluminationWorkerLookupConflictException)
                    { return MarkWorkerReceiptConflictDuringPreparation(store, job.Id, leaseOwner); }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
                    { return MarkWorkerReceiptUnconfirmedDuringPreparation(store, job.Id, leaseOwner, "Non-submitting receipt lookup could not be completed."); }
                    if (!lookup.Supported || !lookup.Found || lookup.Job == null)
                        return MarkWorkerReceiptUnconfirmedDuringPreparation(store, job.Id, leaseOwner,
                            "No retained receipt was found for the exact original manifest; it may have been evicted.");
                    if (!await PersistLookupReceiptAsync(store, credentials, latestJob, ambiguousTask, lookup.Job,
                        cancellationToken, preparationOwner: leaseOwner).ConfigureAwait(false))
                        return store.Find(job.Id)!;
                }
                latestJob = store.Find(job.Id)!;
                job = latestJob;
                if (latestJob.WorkerTasks.All(task => task.WorkerJobId != null)) return latestJob;
            }
            var persistedJob = store.Find(job.Id)!;
            var hasUnsubmittedTasks = !persistedJob.PlanPrepared
                || persistedJob.WorkerTasks.Any(task => task.WorkerJobId == null && task.Status != "submitting");
            var expectedRuntimeDigest = capabilities.Ready
                ? capabilities.ModelManifestDigest
                : capabilities.ConfiguredManifestDigest;
            if (hasUnsubmittedTasks && ((!capabilities.Ready && !capabilities.CanInitialize)
                || !capabilities.Profiles.Contains(job.ProfileId, StringComparer.Ordinal)))
                return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "worker_not_ready", SafeWorkerReason(capabilities.Reason));
            if (hasUnsubmittedTasks && (capabilities.ConfiguredManifestDigest == null || expectedRuntimeDigest == null))
                return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "worker_manifest_identity_unavailable",
                    "Worker did not provide a stable configured manifest digest; no new inference request was sent.");
            if (hasUnsubmittedTasks && capabilities.Ready
                && capabilities.ConfiguredManifestDigest != capabilities.ModelManifestDigest)
                return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "worker_manifest_identity_mismatch",
                    "Worker configured and loaded manifest identities differ; no new scene request was sent.");
            if (hasUnsubmittedTasks && persistedJob.ExpectedModelManifestDigest.Length > 0
                && persistedJob.ExpectedModelManifestDigest != expectedRuntimeDigest)
                return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "worker_model_changed",
                    "Worker model manifest changed before unsubmitted work; no mismatched scene request was sent.");
            if (hasUnsubmittedTasks)
            {
                var taskDigests = persistedJob.WorkerTasks.Select(task => task.ExpectedManifestDigest)
                    .Where(digest => digest.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
                var pinnedSubmissionDigest = persistedJob.ExpectedSubmissionManifestDigest;
                if (pinnedSubmissionDigest.Length == 0 && taskDigests.Length == 1)
                    pinnedSubmissionDigest = taskDigests[0];
                if (pinnedSubmissionDigest.Length == 0 && taskDigests.Length == 0
                    && !persistedJob.PlanPrepared && persistedJob.PlannedScenes.Count == 0 && persistedJob.WorkerTasks.Count == 0)
                    pinnedSubmissionDigest = capabilities.ConfiguredManifestDigest!;
                if (taskDigests.Length > 1 || pinnedSubmissionDigest.Length == 0
                    || pinnedSubmissionDigest != capabilities.ConfiguredManifestDigest)
                    return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "worker_manifest_identity_mismatch",
                        "The original configured worker manifest identity is unavailable or changed; no new scene request was sent.");
                var capturedSubmissionDigest = pinnedSubmissionDigest;
                var capturedModelDigest = expectedRuntimeDigest!;
                var pinned = await SceneIlluminationWorkerSubmissionGate.CommitIfCurrentAsync(
                    Plugin.Instance!.DataFolderPath, credentials, persistedJob, null,
                    () => store.TryPinWorkerManifestIdentityForPreparation(job.Id, leaseOwner,
                        DateTimeOffset.UtcNow, capturedSubmissionDigest, capturedModelDigest),
                    cancellationToken).ConfigureAwait(false);
                if (!pinned) return store.Find(job.Id)!;
                job = store.Find(job.Id)!;
            }
            var ffmpeg = RequireTool(FfmpegPath(), "ffmpeg");
            var existing = store.Find(job.Id)!;
            if (string.IsNullOrEmpty(existing.WorkerSubmissionNamespace) && !existing.PlanPrepared && existing.WorkerTasks.Count == 0)
            {
                if (!store.TryUpdatePreparation(existing.Id, leaseOwner, DateTimeOffset.UtcNow,
                    value => value.WorkerSubmissionNamespace = Guid.NewGuid().ToString("N"))) return store.Find(job.Id)!;
                existing = store.Find(job.Id)!;
            }
            foreach (var scene in existing.SelectedScenes)
            {
                existing = store.Find(job.Id)!;
                if (existing.CancelRequested || !store.OwnsLivePreparationLease(job.Id, leaseOwner, DateTimeOffset.UtcNow))
                    return store.Find(job.Id)!;
                if (existing.PlannedScenes.Contains(scene)) continue;
                if (!IsSceneIlluminationRevisionCurrent(existing, scene, existing.DurationMs, out var currentBoundaries))
                    return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "stale_source_revision", "Movie, saved track, or scene boundaries changed before work planning.");
                if (!store.OwnsLivePreparationLease(job.Id, leaseOwner, DateTimeOffset.UtcNow)) return store.Find(job.Id)!;
                IReadOnlyList<byte[]> observations;
                SceneEvidencePlan evidencePlan;
                try
                {
                    observations = await SceneRepresentativeWindowSelector.ObserveAsync(ffmpeg, existing.SourcePath,
                        scene.StartMs, scene.EndMs, cancellationToken, existing.SourceHdr, existing.SourceColorTransfer, existing.UseZscale).ConfigureAwait(false);
                    evidencePlan = SceneRepresentativeWindowSelector.PlanEvidenceWindows(currentBoundaries!, scene.StartMs,
                        scene.EndMs, observations);
                }
                catch (InvalidDataException ex)
                {
                    evidencePlan = new SceneEvidencePlan(Array.Empty<SceneInputWindow>(),
                        new[] { new SceneUnresolvedInterval(scene.StartMs, scene.EndMs,
                            ex.Message.Contains("black", StringComparison.OrdinalIgnoreCase) ? "scene-has-no-inferable-visible-light" : "scene-observation-unavailable") },
                        SceneIntervalPlanner.Version);
                }
                if (!IsSceneIlluminationRevisionCurrent(existing, scene, existing.DurationMs))
                    return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "stale_source_revision", "Movie or scene boundaries changed during evidence planning.");
                var plannedTasks = evidencePlan.Windows.Select(window =>
                {
                    var scope = new SceneIlluminationSelection(window.ApplicableStartMs, window.ApplicableEndMs);
                    return new SceneIlluminationWorkerTask
                    {
                        ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                        StartMs = scope.StartMs, EndMs = scope.EndMs,
                        ObservedStartMs = window.StartMs, ObservedEndMs = window.EndMs,
                        PlannedInputTimestampsMs = window.FrameTimestampsMs.ToList(),
                        IdempotencyKey = WorkerIdempotencyKey(existing.WorkerSubmissionNamespace, existing.Id, scene, scope, window),
                        WorkerSubmissionNamespace = existing.WorkerSubmissionNamespace,
                        WorkerPairingGeneration = existing.WorkerPairingGeneration,
                        WorkerPluginId = existing.WorkerPluginId,
                        WorkerId = existing.WorkerId,
                        WorkerFingerprint = existing.WorkerFingerprint,
                        ExpectedManifestDigest = existing.ExpectedSubmissionManifestDigest,
                        Status = "preparing", SelectionReason = window.SelectionReason
                    };
                }).ToList();
                var unresolvedPlan = evidencePlan.UnresolvedRanges.ToList();
                if (plannedTasks.Count == 0 && unresolvedPlan.Count == 0)
                    unresolvedPlan.Add(new SceneUnresolvedInterval(scene.StartMs, scene.EndMs, "no-stable-inference-window-selected"));
                if (!TryPersistPlannedSceneEvidence(store, existing.Id, leaseOwner, scene,
                    plannedTasks, unresolvedPlan, evidencePlan.PlannerVersion)) return store.Find(job.Id)!;
            }
            existing = store.Find(job.Id)!;
            if (!store.OwnsLivePreparationLease(job.Id, leaseOwner, DateTimeOffset.UtcNow)) return existing;
            if (!existing.PlanPrepared)
            {
                store.TryUpdatePreparation(job.Id, leaseOwner, DateTimeOffset.UtcNow, value => { value.Status = "preparing"; });
                return store.Find(job.Id)!;
            }
            if (existing.WorkerTasks.Count == 0)
                return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "no_stable_window", "No evidence-supported stable state window was available; no inference result was fabricated.");

            if (HasPollableSceneWorkerTasks(existing)) return existing;
            foreach (var plannedTask in store.Find(job.Id)!.WorkerTasks)
            {
                existing = store.Find(job.Id)!;
                if (existing.CancelRequested || !store.OwnsLivePreparationLease(job.Id, leaseOwner, DateTimeOffset.UtcNow))
                    return store.Find(job.Id)!;
                var task = existing.WorkerTasks.Single(candidate => candidate.ParentSceneStartMs == plannedTask.ParentSceneStartMs
                    && candidate.ParentSceneEndMs == plannedTask.ParentSceneEndMs && candidate.StartMs == plannedTask.StartMs && candidate.EndMs == plannedTask.EndMs);
                if (task.WorkerJobId != null) continue;
                if (task.Status == "submitting")
                {
                    if (string.IsNullOrEmpty(task.ManifestJson) || !capabilities.NonSubmittingLookup)
                        return MarkWorkerReceiptUnconfirmedDuringPreparation(store, job.Id, leaseOwner,
                            "This worker cannot perform non-submitting receipt lookup for the exact ambiguous manifest.");
                    SceneIlluminationWorkerLookupResult lookup;
                    try { lookup = await worker.LookupJobByManifestAsync(task.ManifestJson,
                        string.IsNullOrEmpty(task.ExpectedManifestDigest) ? null : task.ExpectedManifestDigest,
                        cancellationToken).ConfigureAwait(false); }
                    catch (SceneIlluminationWorkerLookupConflictException)
                    { return MarkWorkerReceiptConflictDuringPreparation(store, job.Id, leaseOwner); }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
                    { return MarkWorkerReceiptUnconfirmedDuringPreparation(store, job.Id, leaseOwner,
                        "The original submission receipt could not be confirmed by non-submitting lookup."); }
                    if (!lookup.Supported || !lookup.Found || lookup.Job == null)
                        return MarkWorkerReceiptUnconfirmedDuringPreparation(store, job.Id, leaseOwner,
                            "No retained worker receipt was found for the exact ambiguous manifest; the worker may have evicted it.");
                    if (!await PersistLookupReceiptAsync(store, credentials, existing, task, lookup.Job,
                        cancellationToken, preparationOwner: leaseOwner).ConfigureAwait(false))
                        return store.Find(job.Id)!;
                    continue;
                }
                var parentScene = new SceneIlluminationSelection(task.ParentSceneStartMs, task.ParentSceneEndMs);
                if (!IsSceneIlluminationRevisionCurrent(existing, parentScene, existing.DurationMs))
                    return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "stale_source_revision", "Movie or scene boundaries changed before worker submission.");
                if (!store.OwnsLivePreparationLease(job.Id, leaseOwner, DateTimeOffset.UtcNow)) return store.Find(job.Id)!;
                string manifestJson;
                if (!string.IsNullOrEmpty(task.ManifestJson)) manifestJson = task.ManifestJson;
                else
                {
                    var window = new SceneInputWindow(task.ObservedStartMs, task.ObservedEndMs, task.StartMs, task.EndMs,
                        task.PlannedInputTimestampsMs, task.SelectionReason);
                    var privateInputRoot = Path.Combine(Plugin.Instance!.DataFolderPath, "OpenLightFX", "scene-illumination", "tmp");
                    var frames = await SceneRepresentativeWindowSelector.ExtractWindowAsync(ffmpeg, existing.SourcePath,
                        window, parentScene.StartMs, parentScene.EndMs, privateInputRoot, cancellationToken,
                        existing.SourceHdr, existing.SourceColorTransfer, existing.UseZscale).ConfigureAwait(false);
                    SceneRepresentativeWindowSelector.ValidateInferenceCadence(frames.Select(frame => frame.TimestampMs).ToArray());
                    var scope = new SceneIlluminationSelection(task.StartMs, task.EndMs);
                    var manifest = new SceneIlluminationWorkerManifest(task.IdempotencyKey,
                        WorkerSceneKey(existing.BoundaryFingerprint, parentScene, scope), existing.ExpectedBoundaryRevision,
                        scope.StartMs, scope.EndMs, frames, existing.ProfileId);
                    manifestJson = SceneIlluminationHttpWorkerClient.BuildManifestJson(manifest);
                    if (!store.TryUpdatePreparation(existing.Id, leaseOwner, DateTimeOffset.UtcNow, value =>
                    {
                        var saved = value.WorkerTasks.Single(candidate => candidate.ParentSceneStartMs == task.ParentSceneStartMs
                            && candidate.ParentSceneEndMs == task.ParentSceneEndMs && candidate.StartMs == task.StartMs && candidate.EndMs == task.EndMs);
                        saved.ManifestJson = manifestJson;
                        saved.InputTimestampsMs = frames.Select(frame => frame.TimestampMs).ToList();
                        saved.InputSizes = frames.Select(frame => SceneRepresentativeWindowSelector.ReadPngDimensions(frame.Data)).ToList();
                    })) return store.Find(job.Id)!;
                }
                existing = store.Find(job.Id)!;
                if (existing.CancelRequested || !store.OwnsLivePreparationLease(job.Id, leaseOwner, DateTimeOffset.UtcNow))
                    return store.Find(job.Id)!;
                if (!IsSceneIlluminationRevisionCurrent(existing, parentScene, existing.DurationMs))
                    return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "stale_source_revision", "Movie or scene boundaries changed before worker submission; persisted input was not sent.");
                if (!store.OwnsLivePreparationLease(job.Id, leaseOwner, DateTimeOffset.UtcNow)) return store.Find(job.Id)!;
                var expectedManifestDigest = string.IsNullOrEmpty(task.ExpectedManifestDigest)
                    ? existing.ExpectedSubmissionManifestDigest : task.ExpectedManifestDigest;
                if (expectedManifestDigest.Length == 0 || expectedManifestDigest != existing.ExpectedSubmissionManifestDigest)
                    return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "worker_manifest_identity_unavailable",
                        "The original configured worker manifest digest was not durably captured; no inference request was sent.");
                var submission = await SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(
                    Plugin.Instance!.DataFolderPath, credentials, existing, task, worker, manifestJson, expectedManifestDigest,
                    () => store.TryMarkWorkerSubmission(job.Id, task, expectedManifestDigest, leaseOwner, DateTimeOffset.UtcNow),
                    markedHere => store.TryDeferWorkerSubmissionForPlayback(job.Id, task, markedHere, leaseOwner),
                    () => store.TryDeferWorkerSubmissionAfterGpuFenced(job.Id, task, leaseOwner), cancellationToken).ConfigureAwait(false);
                if (submission == null)
                {
                    var current = store.Find(job.Id)!;
                    if (current.CancelRequested || !store.OwnsLivePreparationLease(job.Id, leaseOwner, DateTimeOffset.UtcNow))
                        return current;
                    if (current.WorkerTasks.Any(candidate => candidate.ParentSceneStartMs == task.ParentSceneStartMs
                        && candidate.ParentSceneEndMs == task.ParentSceneEndMs && candidate.StartMs == task.StartMs
                        && candidate.EndMs == task.EndMs && candidate.WorkerJobId != null)) continue;
                    throw new InvalidOperationException("Could not durably mark the worker submission attempt.");
                }
                if (!store.TryRecordWorkerSubmissionResponse(existing.Id, task, submission, leaseOwner, DateTimeOffset.UtcNow))
                {
                    var current = store.Find(existing.Id)!;
                    // Cancellation/reconciliation may have terminalized this task while
                    // the original POST response was delayed. Never overwrite that state.
                    if (current.CancelRequested || current.Status is "completed" or "failed" or "canceled") return current;
                    if (current.WorkerTasks.Any(candidate => candidate.ParentSceneStartMs == task.ParentSceneStartMs
                        && candidate.ParentSceneEndMs == task.ParentSceneEndMs && candidate.StartMs == task.StartMs
                        && candidate.EndMs == task.EndMs && candidate.WorkerJobId == submission.JobId)) continue;
                    throw new InvalidOperationException("Could not durably record the worker submission response.");
                }
                if (submission.Status == "canceled")
                    return await FinalizeSceneCancellationForPairingAsync(Plugin.Instance!.DataFolderPath, credentials, store, job.Id,
                        "Worker acknowledged cancellation; no scene result was produced.", cancellationToken).ConfigureAwait(false);
                if (!store.TryUpdatePreparation(existing.Id, leaseOwner, DateTimeOffset.UtcNow, value =>
                {
                    value.Message = submission.Status == "failed"
                        ? "LiMo worker rejected or failed this stable state; no result was accepted."
                        : "Evidence-scoped stable state was submitted; worker status is reported separately from unresolved scene ranges.";
                })) return store.Find(job.Id)!;
                if (submission.Status == "failed") return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "worker_inference_failed", "LiMo worker rejected or failed a stable state; no result was accepted.");
                // Reconcile and persist this receipt before submitting the next scene.
                return store.Find(job.Id)!;
            }
            var updated = store.Find(job.Id)!;
            if (updated.PlanPrepared && updated.WorkerTasks.Count > 0 && updated.WorkerTasks.All(task => task.WorkerJobId != null))
                return updated;
            return UpdatePreparationWhileLeaseOwned(store, job.Id, leaseOwner,
                value => { value.Status = AggregateSceneIlluminationState(value); });
        }
        catch (OperationCanceledException)
        {
            var current = store.Find(job.Id)!;
            return current.CancelRequested
                ? current
                : FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "preparation_canceled", "Scene preparation was canceled before all worker inputs were submitted.");
        }
        catch (SceneIlluminationWorkerGpuFencedException)
        {
            return MarkWorkerReceiptUnconfirmedDuringPreparation(store, job.Id, leaseOwner,
                "Worker rejected this attempt before admission, but the persisted task cannot prove that no earlier attempt with this idempotency key was admitted.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.TooManyRequests)
        {
            return UpdatePreparationWhileLeaseOwned(store, job.Id, leaseOwner, value =>
            {
                value.Status = "preparing";
                value.CancellationAcknowledged = false;
                value.ErrorCode = "worker_capacity_or_request_rejected";
                value.Message = "Worker did not accept this manifest (for example, its bounded queue may be full); the exact manifest is retained for safe retry.";
            });
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "worker_credential_rejected", "Worker rejected this installation's paired credential; re-pair before retrying.");
        }
        catch (SceneIlluminationWorkerPairingChangedException)
        {
            var current = store.Find(job.Id)!;
            if (current.CancelRequested) return current;
            return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, "worker_pairing_changed",
                "Worker pairing changed during preparation. No further work was submitted; already-submitted work may continue on the previous worker, and its results are suppressed.");
        }
        catch (HttpRequestException)
        {
            return UpdatePreparationWhileLeaseOwned(store, job.Id, leaseOwner, value =>
            {
                var allSubmitted = value.PlanPrepared && value.WorkerTasks.Count > 0
                    && value.WorkerTasks.All(task => task.WorkerJobId != null);
                value.Status = allSubmitted ? "queued" : "preparing";
                value.CancellationAcknowledged = false;
                value.ErrorCode = "worker_offline";
                value.Message = "Worker is temporarily unavailable; the durable manifest can be retried idempotently.";
            });
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or InvalidOperationException)
        {
            // Keep the API response deliberately generic, but retain a bounded diagnostic for
            // operators: preparation previously swallowed the exact ffmpeg/planner failure,
            // making a rejected scene impossible to distinguish from a worker-side failure.
            _logger.Error($"Scene illumination preparation rejected job {job.Id} ({ex.GetType().Name}, HRESULT 0x{ex.HResult:X8}): {BoundScenePreparationDiagnostic(ex.Message)}");
            var current = store.Find(job.Id)!;
            if (current.CancelRequested) return current;
            var code = ex is InvalidDataException ? "scene_preparation_invalid" : "scene_preparation_failed";
            return FailSceneIlluminationJobForPreparation(store, job.Id, leaseOwner, code, "Selected-scene inputs could not be safely prepared or validated; no result was accepted.");
        }
    }

    private static string BoundScenePreparationDiagnostic(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "(no detail)";
        // FFmpeg and filesystem exceptions can embed local filenames. Keep the useful
        // decoder/planner reason while preventing media and home-directory paths in logs.
        var sanitized = Regex.Replace(message, @"(?:[A-Za-z]:\\|/)\S+", "<local-path>");
        sanitized = Regex.Replace(sanitized, @"\s+", " ").Trim();
        return sanitized.Length <= 240 ? sanitized : sanitized[..240];
    }

    private static SceneIlluminationJob MarkWorkerReceiptUnconfirmed(SceneIlluminationJobStore store, string jobId,
        string detail = "The worker receipt is unavailable or may have been evicted.") => store.UpdateWhileNonterminalOrCancellationPending(jobId, job =>
    {
        job.ErrorCode = "worker_receipt_unconfirmed";
        job.Message = $"{detail} The original submission may have been accepted, so no POST was retried and no cancellation or success was acknowledged. Remote work may continue.";
        if (job.CancelRequested)
        {
            job.Status = "canceling";
            job.CancellationAcknowledged = false;
        }
        else job.Status = "submission_unconfirmed";
    })!;

    private static SceneIlluminationJob MarkWorkerReceiptConflict(SceneIlluminationJobStore store, string jobId) =>
        store.UpdateWhileNonterminalOrCancellationPending(jobId, job =>
        {
            var cancellationWasRequested = job.CancelRequested;
            job.Invalidated = true;
            job.Status = cancellationWasRequested ? "canceling" : "failed";
            job.CancellationAcknowledged = false;
            job.ErrorCode = "worker_receipt_conflict";
            job.Message = "Worker lookup found the same idempotency key bound to different manifest content. No resubmission, cancellation, or result was accepted.";
            foreach (var task in job.WorkerTasks) { task.DraftJson = null; task.ResultJson = null; }
        })!;

    private static SceneIlluminationJob UpdatePreparationWhileLeaseOwned(SceneIlluminationJobStore store,
        string jobId, string leaseOwner, Action<SceneIlluminationJob> update)
    {
        store.TryUpdatePreparation(jobId, leaseOwner, DateTimeOffset.UtcNow, update);
        return store.Find(jobId)!;
    }

    private static SceneIlluminationJob MarkWorkerReceiptUnconfirmedDuringPreparation(SceneIlluminationJobStore store,
        string jobId, string leaseOwner, string detail)
    {
        store.TryUpdatePreparation(jobId, leaseOwner, DateTimeOffset.UtcNow, job =>
        {
            job.ErrorCode = "worker_receipt_unconfirmed";
            job.Message = $"{detail} The original submission may have been accepted; no POST was retried and no cancellation or success was acknowledged. Remote work may continue.";
            job.Status = "submission_unconfirmed";
            job.CancellationAcknowledged = false;
        });
        return store.Find(jobId)!;
    }

    private static SceneIlluminationJob MarkWorkerReceiptConflictDuringPreparation(SceneIlluminationJobStore store,
        string jobId, string leaseOwner)
    {
        store.TryUpdatePreparation(jobId, leaseOwner, DateTimeOffset.UtcNow, job =>
        {
            job.Invalidated = true;
            job.Status = "failed";
            job.CancellationAcknowledged = false;
            job.ErrorCode = "worker_receipt_conflict";
            job.Message = "Worker lookup found the same idempotency key bound to different manifest content. No resubmission, cancellation, or result was accepted.";
            foreach (var task in job.WorkerTasks) { task.DraftJson = null; task.ResultJson = null; }
        });
        return store.Find(jobId)!;
    }

    private static async Task<bool> PersistLookupReceiptAsync(SceneIlluminationJobStore jobStore,
        SceneIlluminationWorkerCredentials credentials, SceneIlluminationJob job,
        SceneIlluminationWorkerTask task, SceneIlluminationWorkerStatus receipt, CancellationToken cancellationToken,
        string? preparationOwner = null)
    {
        return await SceneIlluminationWorkerSubmissionGate.CommitIfCurrentAsync(Plugin.Instance!.DataFolderPath,
            credentials, job, task,
            () => jobStore.TryRecordWorkerSubmissionResponse(job.Id, task, receipt, preparationOwner,
                preparationOwner == null ? null : DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> CancelOutstandingSceneWorkerTasksAsync(SceneIlluminationHttpWorkerClient worker,
        SceneIlluminationWorkerCredentials credentials, SceneIlluminationJobStore store, SceneIlluminationJob job,
        CancellationToken cancellationToken)
    {
        if (!SceneIlluminationJobStore.IsBoundToPairing(job, credentials))
            throw new SceneIlluminationWorkerPairingChangedException();
        // Preparing tasks with no request sent are definitely local and can be discarded. A
        // `submitting` task is ambiguous: resend its exact durable idempotency body to recover the
        // worker job ID, then cancel that ID before acknowledging cancellation.
        store.UpdateWhileCancellationPending(job.Id, value =>
        {
            foreach (var task in value.WorkerTasks.Where(task => task.WorkerJobId == null && task.Status != "submitting"))
            {
                task.Status = "canceled";
                task.ManifestJson = null;
            }
        });
        var ambiguousTasks = store.Find(job.Id)!.WorkerTasks
            .Where(task => task.WorkerJobId == null && task.Status == "submitting").ToArray();
        var unresolvedReceipt = false;
        SceneIlluminationWorkerCapabilities? lookupCapabilities = null;
        if (ambiguousTasks.Length > 0)
        {
            try { lookupCapabilities = await worker.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
            {
                MarkWorkerReceiptUnconfirmed(store, job.Id, "The original submission receipt could not be queried.");
                unresolvedReceipt = true;
            }
        }
        foreach (var task in ambiguousTasks)
        {
            if (string.IsNullOrEmpty(task.ManifestJson) || lookupCapabilities?.NonSubmittingLookup != true)
            {
                MarkWorkerReceiptUnconfirmed(store, job.Id,
                    "This worker cannot perform non-submitting lookup for the exact ambiguous manifest.");
                unresolvedReceipt = true;
                continue;
            }
            SceneIlluminationWorkerLookupResult lookup;
            try
            {
                lookup = await worker.LookupJobByManifestAsync(task.ManifestJson,
                    string.IsNullOrEmpty(task.ExpectedManifestDigest) ? null : task.ExpectedManifestDigest,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (SceneIlluminationWorkerLookupConflictException)
            {
                MarkWorkerReceiptConflict(store, job.Id);
                unresolvedReceipt = true;
                continue;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
            {
                MarkWorkerReceiptUnconfirmed(store, job.Id, "The original submission receipt could not be confirmed by non-submitting lookup.");
                unresolvedReceipt = true;
                continue;
            }
            if (!lookup.Supported || !lookup.Found || lookup.Job == null)
            {
                MarkWorkerReceiptUnconfirmed(store, job.Id,
                    "No retained receipt was found for the exact manifest; the worker may have evicted it.");
                unresolvedReceipt = true;
                continue;
            }
            var recovered = lookup.Job;
            if (!await PersistLookupReceiptAsync(store, credentials, job, task, recovered, cancellationToken).ConfigureAwait(false))
            {
                MarkWorkerReceiptUnconfirmed(store, job.Id, "A matching receipt was found but could not be committed to its original task.");
                unresolvedReceipt = true;
                continue;
            }
            if (recovered.Status == "completed")
            {
                store.UpdateWhileCancellationPending(job.Id, value =>
                {
                    value.Invalidated = true;
                    value.LateCompletionObserved = true;
                    value.CancelRequested = true;
                    value.Status = "canceling";
                    value.CancellationAcknowledged = false;
                    value.ErrorCode = "cancel_too_late";
                    value.Message = "Worker completed before cancellation could be confirmed; all drafts are suppressed and remaining worker tasks are being canceled.";
                    foreach (var candidate in value.WorkerTasks)
                    {
                        candidate.DraftJson = null;
                        candidate.ResultJson = null;
                    }
                });
                continue;
            }
            if (recovered.Status == "failed")
            {
                store.UpdateWhileCancellationPending(job.Id, value =>
                {
                    value.Status = "canceling";
                    value.CancelRequested = true;
                    value.CancellationAcknowledged = false;
                    value.ErrorCode = "worker_inference_failed";
                    value.Message = "One worker task failed before cancellation; other submitted tasks are still being canceled and no cancellation acknowledgment is claimed.";
                    var saved = value.WorkerTasks.Single(candidate => candidate.ParentSceneStartMs == task.ParentSceneStartMs
                        && candidate.ParentSceneEndMs == task.ParentSceneEndMs && candidate.StartMs == task.StartMs && candidate.EndMs == task.EndMs);
                    saved.Status = "failed";
                    saved.ManifestJson = null;
                });
            }
        }
        var active = store.Find(job.Id)!.WorkerTasks.Where(task => task.WorkerJobId != null
            && SceneIlluminationJobStore.IsWorkerActiveStatus(task.Status)).ToArray();
        foreach (var task in active)
        {
            SceneIlluminationWorkerStatus remote;
            try
            {
                using var operationLease = await SceneIlluminationWorkerOperationFence.AcquireReadAsync(cancellationToken).ConfigureAwait(false);
                remote = await SceneIlluminationWorkerSubmissionGate.DispatchCurrentPairingRequestUnderLeaseAsync(
                    Plugin.Instance!.DataFolderPath, credentials, job, task,
                    () => worker.CancelAsync(task.WorkerJobId!, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (remote.JobId != task.WorkerJobId) throw new InvalidDataException("Worker returned a mismatched job identity.");
                if (remote.Status == "cancel_requested")
                    remote = await SceneIlluminationWorkerSubmissionGate.DispatchCurrentPairingRequestUnderLeaseAsync(
                        Plugin.Instance!.DataFolderPath, credentials, job, task,
                        () => worker.GetJobAsync(task.WorkerJobId!, cancellationToken), cancellationToken).ConfigureAwait(false);
                store.UpdateWhileCancellationPending(job.Id, value =>
                    {
                        var saved = value.WorkerTasks.Single(candidate => candidate.WorkerJobId == remote.JobId);
                        saved.Cursor = remote.Cursor;
                        if (remote.Status == "canceled") { saved.Status = "canceled"; saved.ManifestJson = null; }
                        else if (remote.Status == "completed")
                        {
                            saved.Status = "completed";
                            value.Invalidated = true;
                            value.LateCompletionObserved = true;
                            value.CancelRequested = true;
                            value.Status = "canceling";
                            value.CancellationAcknowledged = false;
                            value.ErrorCode = "cancel_too_late";
                            value.Message = "Worker had already completed before cancellation; drafts are suppressed while remaining tasks are canceled.";
                            foreach (var candidate in value.WorkerTasks)
                            {
                                candidate.DraftJson = null;
                                candidate.ResultJson = null;
                            }
                        }
                        else if (remote.Status == "failed")
                        {
                            saved.Status = "failed"; saved.ManifestJson = null;
                            value.Status = "canceling"; value.CancelRequested = true; value.CancellationAcknowledged = false;
                            value.ErrorCode = "worker_inference_failed";
                            value.Message = "One worker task failed before cancellation; other submitted tasks are still being canceled and no cancellation acknowledgment is claimed.";
                        }
                        else saved.Status = remote.Status;
                    });
            }
            catch (SceneIlluminationWorkerPairingChangedException) { throw; }
            catch (HttpRequestException)
            {
                MarkWorkerReceiptUnconfirmed(store, job.Id,
                    "A worker cancellation response was unavailable; other active tasks are still being reconciled.");
                unresolvedReceipt = true;
                continue;
            }
            catch (TaskCanceledException)
            {
                MarkWorkerReceiptUnconfirmed(store, job.Id,
                    "A worker cancellation response timed out; other active tasks are still being reconciled.");
                unresolvedReceipt = true;
                continue;
            }
            catch (InvalidDataException)
            {
                MarkWorkerReceiptConflict(store, job.Id);
                unresolvedReceipt = true;
                continue;
            }
            if (remote.Status != "canceled") unresolvedReceipt = true;
        }
        var latestAfterCancel = store.Find(job.Id)!;
        var allRemoteTasksCanceled = latestAfterCancel.WorkerTasks.Where(task => task.WorkerJobId != null)
            .All(task => task.Status == "canceled")
            && !latestAfterCancel.WorkerTasks.Any(task => task.WorkerJobId == null && task.Status == "submitting");
        return !unresolvedReceipt && allRemoteTasksCanceled;
    }

    private static bool HasPollableSceneWorkerTasks(SceneIlluminationJob job) =>
        job.WorkerTasks.Any(task => task.WorkerJobId != null
            && (SceneIlluminationJobStore.IsWorkerActiveStatus(task.Status) || task.Status == "completed" && string.IsNullOrEmpty(task.DraftJson)));

    private static bool NeedsAmbiguousSubmissionLookup(SceneIlluminationJob job) =>
        job.Status == "preparing" || job.Status == "submission_unconfirmed"
            && job.WorkerTasks.Any(task => task.WorkerJobId == null && task.Status == "submitting");

    private static string AggregateSceneIlluminationState(SceneIlluminationJob job)
    {
        if (job.CancelRequested) return "canceling";
        if (job.WorkerTasks.Any(task => task.Status == "failed")) return "failed";
        if (!job.PlanPrepared || job.WorkerTasks.Any(task => task.WorkerJobId == null)) return "preparing";
        if (job.WorkerTasks.Count == 0) return "failed";
        if (job.WorkerTasks.Any(task => task.Status == "geometry")) return "geometry";
        if (job.WorkerTasks.Any(task => task.Status == "inference")) return "inference";
        if (job.WorkerTasks.Any(task => task.Status == "reconstructing")) return "reconstructing";
        if (job.WorkerTasks.Any(task => task.Status == "preparing")) return "preparing";
        return job.WorkerTasks.All(task => task.Status == "completed") ? "reconstructing" : "queued";
    }

    private static async Task<SceneIlluminationJob> FinalizeSceneCancellationForPairingAsync(string pluginDataPath,
        SceneIlluminationWorkerCredentials credentials, SceneIlluminationJobStore store, string jobId, string message,
        CancellationToken cancellationToken)
    {
        var job = store.Find(jobId) ?? throw new ResourceNotFoundException("Scene illumination job not found");
        var hasRemoteHistory = job.WorkerTasks.Any(task => task.WorkerJobId != null || task.Status == "submitting");
        if (!hasRemoteHistory) return CancelSceneIlluminationJob(store, jobId, message);
        try
        {
            return await SceneIlluminationWorkerSubmissionGate.CommitIfCurrentAsync(pluginDataPath, credentials, job, null,
                () =>
                {
                    var current = store.Find(jobId)!;
                    if (current.CancellationAcknowledged && (current.Status is "canceled" or "failed")) return current;
                    _ = CancelSceneIlluminationJob(store, jobId, message);
                    return store.Update(jobId, value =>
                    {
                        if (value.CancellationAcknowledged && (value.Status is "canceled" or "failed")) return;
                        var remoteTasks = value.WorkerTasks.Where(task => task.WorkerJobId != null).ToArray();
                        var remoteFailed = remoteTasks.Any(task => task.Status == "failed");
                        if (remoteFailed)
                        {
                            value.Status = value.Invalidated ? "failed" : "canceling";
                            value.CancelRequested = true;
                            value.CancellationAcknowledged = false;
                            if (value.ErrorCode.Length == 0) value.ErrorCode = "worker_inference_failed";
                            value.Message = "A worker task failed; other tasks were reconciled, but cancellation of the failed remote work is not acknowledged.";
                            return;
                        }
                        var allRemoteCanceled = remoteTasks.Length > 0 && remoteTasks.All(task => task.Status == "canceled")
                            && !value.WorkerTasks.Any(task => task.WorkerJobId == null && task.Status == "submitting");
                        var lateCompletion = value.LateCompletionObserved || value.ErrorCode == "cancel_too_late"
                            || value.WorkerTasks.Any(task => task.WorkerJobId != null && task.Status == "completed");
                        if (!value.CancelRequested || !allRemoteCanceled || lateCompletion)
                        {
                            value.CancellationAcknowledged = false;
                            return;
                        }
                        value.Status = value.Invalidated ? "failed" : "canceled";
                        value.CancelRequested = false;
                        value.CancellationAcknowledged = true;
                        value.Message = "The original worker confirmed cancellation of all submitted work.";
                    })!;
                }, cancellationToken).ConfigureAwait(false);
        }
        catch (SceneIlluminationWorkerPairingChangedException)
        {
            return store.UpdateWhileCancellationPending(jobId, value =>
            {
                value.Status = "canceling"; value.CancellationAcknowledged = false;
                value.ErrorCode = "worker_revocation_unconfirmed";
                value.Message = "Worker pairing changed before cancellation finalization. Remote cancellation remains unconfirmed and submitted work may continue.";
                foreach (var task in value.WorkerTasks) { task.DraftJson = null; task.ResultJson = null; }
            })!;
        }
    }

    internal static SceneIlluminationJob CancelSceneIlluminationJob(SceneIlluminationJobStore store, string id, string message) =>
        store.Update(id, job =>
        {
            if ((job.Status is "canceled" or "failed") && job.CancellationAcknowledged) return;
            foreach (var task in job.WorkerTasks)
            {
                task.DraftJson = null;
                task.ResultJson = null;
                if (task.WorkerJobId == null && task.Status != "submitting")
                {
                    task.Status = "canceled";
                    task.ManifestJson = null;
                }
            }
            var remoteWorkActive = job.WorkerTasks.Any(task => task.WorkerJobId != null && SceneIlluminationJobStore.IsWorkerActiveStatus(task.Status)
                || task.WorkerJobId == null && task.Status == "submitting");
            var hasRemoteHistory = job.WorkerTasks.Any(task => task.WorkerJobId != null || task.Status == "submitting");
            var remoteCompletedBeforeCancellation = job.WorkerTasks.Any(task => task.WorkerJobId != null && task.Status == "completed");
            if (job.CancelRequested && remoteCompletedBeforeCancellation)
            {
                job.LateCompletionObserved = true;
                job.Invalidated = true;
                if (job.ErrorCode.Length == 0) job.ErrorCode = "cancel_too_late";
            }
            var completedBeforeCancellation = job.LateCompletionObserved || job.ErrorCode == "cancel_too_late"
                || remoteCompletedBeforeCancellation;
            job.Status = remoteWorkActive ? "canceling"
                : job.Invalidated ? "failed"
                : hasRemoteHistory ? "canceling" : "canceled";
            // Remote-history acknowledgments are assigned only by FinalizeSceneCancellationForPairingAsync.
            job.CancellationAcknowledged = !hasRemoteHistory && !remoteWorkActive && !completedBeforeCancellation;
            if (job.CancellationAcknowledged) job.CancelRequested = false;
            if (!job.Invalidated) job.ErrorCode = "";
            job.Message = completedBeforeCancellation && job.CancelRequested
                ? "Worker completed before cancellation could be confirmed. Results were suppressed and cancellation is not acknowledged."
                : message;
        })!;

    private static void ApplySceneIlluminationFailure(SceneIlluminationJob job, string code, string message)
    {
        job.Invalidated = true;
        var active = job.WorkerTasks.Any(task => task.WorkerJobId != null && SceneIlluminationJobStore.IsWorkerActiveStatus(task.Status)
            || task.WorkerJobId == null && task.Status == "submitting");
        var hasRemoteHistory = job.WorkerTasks.Any(task => task.WorkerJobId != null || task.Status == "submitting");
        if (code == "stale_source_revision")
        {
            job.CancelRequested = true;
            job.Status = active || hasRemoteHistory || !string.IsNullOrEmpty(job.PreparationLeaseOwner) ? "canceling" : "failed";
            job.CancellationAcknowledged = !active && !hasRemoteHistory && string.IsNullOrEmpty(job.PreparationLeaseOwner);
        }
        else if (job.CancelRequested && hasRemoteHistory)
        {
            // A concurrent preparation failure cannot clear an already requested remote cancellation.
            job.Status = "canceling";
            job.CancellationAcknowledged = false;
        }
        else
        {
            job.CancelRequested = false;
            job.Status = "failed";
        }
        job.ErrorCode = code; job.Message = message;
        foreach (var task in job.WorkerTasks)
        {
            task.DraftJson = null;
            task.ResultJson = null;
            if (task.WorkerJobId == null && task.Status != "submitting") task.ManifestJson = null;
        }
    }

    private static SceneIlluminationJob FailSceneIlluminationJob(SceneIlluminationJobStore store, string id, string code, string message) =>
        store.UpdateUnlessAcknowledgedCancellation(id, job => ApplySceneIlluminationFailure(job, code, message))!;

    internal static SceneIlluminationJob FailSceneIlluminationJobForPreparation(SceneIlluminationJobStore store,
        string id, string leaseOwner, string code, string message)
    {
        store.TryUpdatePreparation(id, leaseOwner, DateTimeOffset.UtcNow,
            job => ApplySceneIlluminationFailure(job, code, message));
        return store.Find(id)!;
    }

    private static string WorkerIdempotencyKey(string submissionNamespace, string jobId,
        SceneIlluminationSelection scene, SceneIlluminationSelection state, SceneInputWindow window)
    {
        var canonical = $"{jobId}:{scene.StartMs}:{scene.EndMs}:{state.StartMs}:{state.EndMs}:{window.StartMs}:{window.EndMs}:"
            + string.Join(",", window.FrameTimestampsMs);
        var identity = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        return $"{submissionNamespace}-{identity}";
    }

    private static string WorkerSceneKey(string boundaryFingerprint, SceneIlluminationSelection scene, SceneIlluminationSelection state) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{boundaryFingerprint}:{scene.StartMs}:{scene.EndMs}:{state.StartMs}:{state.EndMs}"))).ToLowerInvariant();

    private bool IsTrackRevisionCurrent(SceneIlluminationJob job)
    {
        try
        {
            if (!StudioTrackFiles.IsSafeTrackId(job.TrackId) || string.IsNullOrEmpty(job.TrackRevision)) return false;
            var item = RequireItem(job.RequestItemKey);
            var track = Discover(item).SingleOrDefault(candidate => string.Equals(candidate.TrackId, job.TrackId, StringComparison.Ordinal));
            if (track == null || track.UpdatedAt.UtcDateTime.ToString("o", CultureInfo.InvariantCulture) != job.TrackRevision) return false;
            var parsed = _parser.ParseBytes(File.ReadAllBytes(track.FilePath), job.TrackId + ".lightfx");
            return parsed.IsValid && string.Equals(parsed.Track.Metadata?.ChannelLayout, job.Layout, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or ResourceNotFoundException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal virtual bool IsSceneIlluminationRevisionCurrent(SceneIlluminationJob job, SceneIlluminationSelection scene,
        long runtimeMs, out SceneBoundarySnapshot? currentSnapshot)
    {
        currentSnapshot = null;
        if (runtimeMs <= 0 || !StudioProxyJob.IsComplete(job.SourcePath) || !IsTrackRevisionCurrent(job)) return false;
        BaseItem mediaItem;
        try { mediaItem = RequireItem(job.RequestItemKey); }
        catch (ResourceNotFoundException) { return false; }
        lock (SceneCutStore.IoGate)
        {
            var source = SceneCutSource.Capture(job.SourcePath);
            var cuts = OpenSceneCutStore().TryLoad(job.ItemId);
            if (SceneCutActivity.IsRunning(job.ItemId)) return false;
            var snapshot = SceneBoundarySnapshotFactory.CreateAvailable(cuts, source, false, runtimeMs / 1000d);
            var sourceRevision = SceneIlluminationBoundaryIdentity.SourceRevision(source, cuts, mediaItem.Path);
            var boundaryRevision = SceneIlluminationBoundaryIdentity.MarkerRevision(snapshot.DurationMs / 1000d, snapshot.BoundaryTimesMs);
            var ordered = snapshot.BoundaryTimesMs.Append(0).Append(snapshot.DurationMs).Distinct().Order().ToArray();
            var startIndex = Array.BinarySearch(ordered, scene.StartMs);
            var valid = sourceRevision == job.ExpectedSourceRevision && boundaryRevision == job.ExpectedBoundaryRevision
                && startIndex >= 0 && startIndex + 1 < ordered.Length && ordered[startIndex + 1] == scene.EndMs;
            if (valid) currentSnapshot = snapshot;
            return valid;
        }
    }

    internal virtual bool IsSceneIlluminationRevisionCurrent(SceneIlluminationJob job, SceneIlluminationSelection scene, long runtimeMs) =>
        IsSceneIlluminationRevisionCurrent(job, scene, runtimeMs, out _);

    internal static async Task<SceneIlluminationJob> RecoverPersistedSceneIlluminationCompletionAsync(
        string dataPath, string jobId, CancellationToken cancellationToken)
    {
        var store = new SceneIlluminationJobStore(dataPath);
        var job = store.Find(jobId) ?? throw new ResourceNotFoundException("Scene illumination job not found");
        if (job.Status is "completed" or "failed" or "canceled" || job.Invalidated || job.CancelRequested
            || !job.PlanPrepared || job.SelectedScenes.Count == 0
            || job.PlannedScenes.Count != job.SelectedScenes.Count || job.WorkerTasks.Count == 0
            || job.WorkerTasks.Any(task => task.Status != "completed" || string.IsNullOrEmpty(task.DraftJson)))
            return job;

        var pairingStore = new SceneIlluminationWorkerConfigurationStore(dataPath);
        var credentials = pairingStore.Load();
        if (credentials == null || pairingStore.GetStatus().LifecycleState != "paired")
            return store.UpdateUnlessTerminalOrCancelRequested(job.Id, value =>
            {
                value.Invalidated = true;
                value.Status = "failed";
                value.CancellationAcknowledged = false;
                value.ErrorCode = "worker_credential_unavailable";
                value.Message = "A validated task draft was recovered, but its original local worker credential is unavailable. The old worker's revocation and any remaining remote work are unconfirmed; the draft was withheld.";
                foreach (var task in value.WorkerTasks) { task.DraftJson = null; task.ResultJson = null; }
            })!;
        if (!SceneIlluminationJobStore.IsBoundToPairing(job, credentials))
            return FailSceneIlluminationJob(store, job.Id, "worker_pairing_mismatch",
                "A validated task draft belongs to an earlier worker pairing. It was withheld; no result was rebound to the replacement worker.");

        try
        {
            return await SceneIlluminationWorkerSubmissionGate.CommitIfCurrentAsync(dataPath, credentials, job, null,
                () => store.UpdateUnlessTerminalOrCancelRequested(job.Id, value =>
                {
                    if (value.Invalidated || value.CancelRequested) return;
                    value.Status = "completed";
                    value.ErrorCode = "";
                    value.Message = "Recovered a fully persisted, validated review draft after restart under the same worker pairing generation.";
                })!, cancellationToken).ConfigureAwait(false);
        }
        catch (SceneIlluminationWorkerPairingChangedException)
        {
            return FailSceneIlluminationJob(store, job.Id, "worker_revocation_unconfirmed",
                "Worker pairing changed before the recovered draft could be committed. The old result was withheld; remote work and revocation remain unconfirmed.");
        }
    }

    public async Task<object> Get(GetSceneIllumination request)
    {
        var store = new SceneIlluminationJobStore(Plugin.Instance!.DataFolderPath);
        var job = store.Find(request.JobId);
        if (job == null) throw new ResourceNotFoundException("Scene illumination job not found");
        if (job.CancelRequested) job = await ReconcileSceneIlluminationCancellationAsync(job, CancellationToken.None).ConfigureAwait(false);
        else if (job.Status is not ("completed" or "failed" or "canceled")) ScheduleSceneIlluminationPreparation(job);
        job = await RecoverPersistedSceneIlluminationCompletionAsync(Plugin.Instance!.DataFolderPath, job.Id, CancellationToken.None).ConfigureAwait(false);
        if (job.Status == "completed" && job.SelectedScenes.Any(scene => !IsSceneIlluminationRevisionCurrent(job, scene, job.DurationMs)))
            job = FailSceneIlluminationJob(store, job.Id, "stale_source_revision", "Movie or scene boundaries changed after inference; the saved result is no longer available for review.");
        return new SceneIlluminationResponse { Job = SceneIlluminationJobResponse.From(job) };
    }

    internal async Task<SceneIlluminationJob> RefreshSceneIlluminationJobAsync(SceneIlluminationJob job, CancellationToken cancellationToken)
    {
        var store = new SceneIlluminationJobStore(Plugin.Instance!.DataFolderPath);
        job = store.Find(job.Id)!;
        if (job.Invalidated || job.CancelRequested) return job;
        var workerPairingStore = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance.DataFolderPath);
        var credentials = workerPairingStore.Load();
        if (credentials == null || workerPairingStore.GetStatus().LifecycleState != "paired")
            return store.UpdateUnlessTerminalOrCancelRequested(job.Id, value =>
            {
                value.Invalidated = true;
                value.ErrorCode = "worker_credential_unavailable";
                value.Message = "The original local worker credential is unavailable. Remote work and cancellation are unconfirmed; already-submitted work may continue. This does not confirm worker revocation.";
                foreach (var task in value.WorkerTasks) { task.DraftJson = null; task.ResultJson = null; }
            })!;
        if (!SceneIlluminationJobStore.IsBoundToPairing(job, credentials))
            return FailSceneIlluminationJob(store, job.Id, "worker_pairing_mismatch",
                "This job belongs to an earlier worker pairing. No poll or replay was sent to the replacement worker; remote work is unconfirmed and already-submitted work may continue.");
        try
        {
            await using var worker = new SceneIlluminationHttpWorkerClient(credentials);
            var capabilities = await worker.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false); // validates paired worker identity; receipt polling is independent of the current runtime manifest
            if (job.ExpectedModelManifestDigest.Length == 0)
            {
                var originalTaskDigests = job.WorkerTasks.Select(task => task.ExpectedManifestDigest)
                    .Where(digest => digest.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
                if (originalTaskDigests.Length != 1)
                    return FailSceneIlluminationJob(store, job.Id, "worker_manifest_identity_unavailable",
                        "The original submission lacks a single pinned manifest identity; its receipt cannot be safely reconciled.");
                job = await SceneIlluminationWorkerSubmissionGate.CommitIfCurrentAsync(
                    Plugin.Instance!.DataFolderPath, credentials, job, null,
                    () => store.UpdateUnlessTerminalOrCancelRequested(job.Id, value => value.ExpectedModelManifestDigest = originalTaskDigests[0])!,
                    cancellationToken).ConfigureAwait(false);
            }
            foreach (var task in job.WorkerTasks.Where(task => task.WorkerJobId != null
                         && (SceneIlluminationJobStore.IsWorkerActiveStatus(task.Status) || task.Status == "completed" && string.IsNullOrEmpty(task.DraftJson))))
            {
                SceneIlluminationWorkerStatus remote;
                try { remote = await worker.GetJobAsync(task.WorkerJobId!, cancellationToken).ConfigureAwait(false); }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    if (!capabilities.NonSubmittingLookup || string.IsNullOrEmpty(task.ManifestJson))
                        return MarkWorkerReceiptUnconfirmed(store, job.Id,
                            "The worker receipt is missing and a non-submitting exact-manifest lookup is unavailable.");
                    SceneIlluminationWorkerLookupResult lookup;
                    try
                    {
                        lookup = await worker.LookupJobByManifestAsync(task.ManifestJson,
                            string.IsNullOrEmpty(task.ExpectedManifestDigest) ? null : task.ExpectedManifestDigest,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (SceneIlluminationWorkerLookupConflictException)
                    { return MarkWorkerReceiptConflict(store, job.Id); }
                    catch (Exception lookupError) when (lookupError is HttpRequestException or TaskCanceledException or InvalidDataException)
                    { return MarkWorkerReceiptUnconfirmed(store, job.Id, "The missing worker receipt could not be reconciled by non-submitting lookup."); }
                    if (!lookup.Supported || !lookup.Found || lookup.Job == null)
                        return MarkWorkerReceiptUnconfirmed(store, job.Id,
                            "The worker receipt is absent or evicted. The exact manifest was not resubmitted.");
                    if (lookup.Job.JobId != task.WorkerJobId)
                        return MarkWorkerReceiptConflict(store, job.Id);
                    remote = lookup.Job;
                }
                await WorkerPairingLifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    SceneIlluminationWorkerSubmissionGate.AssertCurrentPairingUnderLifecycle(
                        Plugin.Instance!.DataFolderPath, credentials, job, task);
                    if (remote.Cursor < task.Cursor || remote.JobId != task.WorkerJobId)
                        throw new InvalidDataException("worker_job_identity_or_cursor_invalid");
                if (remote.Status == "completed")
                {
                    if (remote.Result == null)
                    {
                        store.UpdateUnlessTerminalOrCancelRequested(job.Id, value =>
                        {
                            var saved = value.WorkerTasks.Single(candidate => candidate.WorkerJobId == remote.JobId);
                            saved.Cursor = remote.Cursor; saved.Status = "failed"; saved.ManifestJson = null; saved.ErrorCode = "worker_artifact_missing";
                            value.Status = "failed"; value.ErrorCode = "worker_artifact_missing";
                            value.Message = "Worker completed without a result artifact.";
                        });
                        continue;
                    }
                    if (!IsSceneIlluminationRevisionCurrent(job, new SceneIlluminationSelection(task.ParentSceneStartMs, task.ParentSceneEndMs), job.DurationMs, out var snapshot))
                        return FailSceneIlluminationJob(store, job.Id, "stale_source_revision", "Source, track, or scene boundaries changed before result validation; result was rejected.");
                    SceneIlluminationValidatedArtifact artifact;
                    try
                    {
                        artifact = SceneIlluminationArtifactValidator.Validate(remote.Result.Value, task.InputTimestampsMs, task.InputSizes,
                            task.StartMs, task.EndMs, job.ProfileId, job.ExpectedModelManifestDigest);
                    }
                    catch (InvalidDataException ex)
                    {
                        var code = ex.Message.StartsWith("worker_artifact_", StringComparison.Ordinal) ? ex.Message : "worker_artifact_invalid";
                        store.UpdateUnlessTerminalOrCancelRequested(job.Id, value =>
                        {
                            var saved = value.WorkerTasks.Single(candidate => candidate.WorkerJobId == remote.JobId);
                            saved.Cursor = remote.Cursor; saved.Status = "failed"; saved.ManifestJson = null; saved.ErrorCode = code;
                            value.Status = "failed"; value.ErrorCode = code;
                            value.Message = "Worker artifact failed integrity, provenance, coverage, dimensions, or timeline validation; no result was accepted.";
                        });
                        continue;
                    }
                    var selectionReason = task.SelectionReason.Length == 0 ? "persisted selected-scene representative window" : task.SelectionReason;
                    var draft = SceneIlluminationReviewDraftBuilder.Build(job.ItemId, job.TrackId, job.TrackRevision,
                        job.Intent, job.Layout, snapshot!, job.SourceRevision, job.ExpectedBoundaryRevision, job.ProfileId, job.SourceHdr, job.SourceColorTransfer, job.InputToneMap, artifact,
                        new SceneIlluminationSelection(task.ParentSceneStartMs, task.ParentSceneEndMs),
                        new SceneIlluminationSelection(task.StartMs, task.EndMs), selectionReason);
                    var draftJson = JsonSerializer.Serialize(draft, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                    store.UpdateUnlessTerminalOrCancelRequested(job.Id, value =>
                    {
                        var saved = value.WorkerTasks.Single(candidate => candidate.WorkerJobId == remote.JobId);
                        saved.Cursor = remote.Cursor; saved.Status = "completed"; saved.ManifestJson = null;
                        // Retain the validated draft and artifact digest, not a second
                        // multi-megabyte raw artifact for every scene in the movie.
                        saved.ResultJson = null; saved.DraftJson = draftJson;
                    });
                    continue;
                }
                store.UpdateUnlessTerminalOrCancelRequested(job.Id, value =>
                {
                    var saved = value.WorkerTasks.Single(candidate => candidate.WorkerJobId == remote.JobId);
                    saved.Cursor = remote.Cursor;
                    saved.Status = remote.Status;
                    if (remote.Status is "failed" or "canceled") saved.ManifestJson = null;
                    if (remote.Status == "failed") saved.ErrorCode = "worker_inference_failed";
                });
                if (remote.Status == "failed")
                    store.UpdateUnlessTerminalOrCancelRequested(job.Id, value => { value.Status = "failed"; value.ErrorCode = "worker_inference_failed"; value.Message = "LiMo worker reported inference failure; no result was accepted."; });
                if (remote.Status == "canceled")
                    store.UpdateUnlessTerminalOrCancelRequested(job.Id, value => { value.Status = "canceled"; value.Message = "Worker acknowledged cancellation; no scene result was produced."; });
                }
                finally { WorkerPairingLifecycle.Release(); }
            }
            var refreshed = store.Find(job.Id)!;
            if (refreshed.Status is "failed" or "canceled") return refreshed;
            if (refreshed.PlanPrepared && refreshed.PlannedScenes.Count == refreshed.SelectedScenes.Count
                && refreshed.WorkerTasks.Count > 0 && refreshed.WorkerTasks.All(task => task.Status == "completed" && !string.IsNullOrEmpty(task.DraftJson)))
                return await SceneIlluminationWorkerSubmissionGate.CommitIfCurrentAsync(
                    Plugin.Instance!.DataFolderPath, credentials, refreshed, null,
                    () => store.UpdateUnlessTerminalOrCancelRequested(job.Id, value =>
                    {
                        if (value.Invalidated || value.CancelRequested) return;
                        value.Status = "completed"; value.ErrorCode = "";
                        value.Message = "Worker artifacts passed validation and produced a review-only linear-radiance projection. This uncalibrated draft is not a .lightfx track and cannot be applied or exported.";
                    })!, cancellationToken).ConfigureAwait(false);
            return await SceneIlluminationWorkerSubmissionGate.CommitIfCurrentAsync(
                Plugin.Instance!.DataFolderPath, credentials, refreshed, null,
                () => store.UpdateUnlessTerminalOrCancelRequested(job.Id, value =>
                {
                    if (value.Invalidated || value.CancelRequested) return;
                    value.Status = AggregateSceneIlluminationState(value);
                    value.ErrorCode = "";
                    value.Message = "Worker progress is current; no validated result is available yet.";
                })!, cancellationToken).ConfigureAwait(false);
        }
        catch (SceneIlluminationWorkerPairingChangedException)
        {
            var currentPairing = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance!.DataFolderPath).GetStatus();
            var code = currentPairing.Paired ? "worker_pairing_mismatch" : "worker_revocation_unconfirmed";
            return FailSceneIlluminationJob(store, job.Id, code,
                "Worker pairing changed while reconciling an earlier submission. No new request was sent; already-submitted work may continue on the previous worker, and its result is suppressed.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            var code = ex is HttpRequestException or TaskCanceledException ? "worker_offline" : "worker_artifact_invalid";
            return store.UpdateUnlessTerminalOrCancelRequested(job.Id, value => { value.ErrorCode = code; value.Message = code == "worker_offline" ? "Worker status is temporarily unavailable; last confirmed state is retained." : "Worker result could not be safely projected; no result was accepted."; })!;
        }
    }

    public async Task<object> Get(GetSceneIlluminationResult request)
    {
        var store = new SceneIlluminationJobStore(Plugin.Instance!.DataFolderPath);
        var job = store.Find(request.JobId);
        if (job == null) throw new ResourceNotFoundException("Scene illumination job not found");
        if (job.CancelRequested) job = await ReconcileSceneIlluminationCancellationAsync(job, CancellationToken.None).ConfigureAwait(false);
        else if (job.Status is not ("completed" or "failed" or "canceled")) ScheduleSceneIlluminationPreparation(job);
        job = await RecoverPersistedSceneIlluminationCompletionAsync(Plugin.Instance!.DataFolderPath, job.Id, CancellationToken.None).ConfigureAwait(false);
        var revisionsCurrent = true;
        if (job.Status == "completed" && job.ErrorCode.Length == 0
            && job.SelectedScenes.Any(scene => !IsSceneIlluminationRevisionCurrent(job, scene, job.DurationMs)))
        {
            job = FailSceneIlluminationJob(store, job.Id, "stale_source_revision",
                "Movie or scene boundaries changed after inference; the saved result is no longer available for review.");
            revisionsCurrent = false;
        }
        return SceneIlluminationResultResponse.From(job, revisionsCurrent);
    }

    public async Task<object> Delete(DeleteSceneIllumination request)
    {
        var store = new SceneIlluminationJobStore(Plugin.Instance!.DataFolderPath);
        var job = store.Find(request.JobId);
        if (job == null) throw new ResourceNotFoundException("Scene illumination job not found");
        job = store.RequestCancel(job.Id)!;
        var preparationStopped = await SceneIlluminationPreparationWaitRegistry.CancelAndWaitAsync(
            job.Id, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        if (!preparationStopped)
            return new SceneIlluminationResponse { Job = SceneIlluminationJobResponse.From(store.Find(job.Id)!) };
        if (job.Status == "canceling") job = await ReconcileSceneIlluminationCancellationAsync(job, CancellationToken.None).ConfigureAwait(false);
        return new SceneIlluminationResponse { Job = SceneIlluminationJobResponse.From(job) };
    }

    internal async Task<SceneIlluminationJob> ReconcileSceneIlluminationCancellationAsync(SceneIlluminationJob job,
        CancellationToken cancellationToken, Action? beforeFinalStateReload = null)
    {
        var store = new SceneIlluminationJobStore(Plugin.Instance!.DataFolderPath);
        if (store.ReleaseExpiredPreparationLease(job.Id))
            job = store.Find(job.Id)!;
        var active = job.WorkerTasks.Any(task => task.WorkerJobId != null && SceneIlluminationJobStore.IsWorkerActiveStatus(task.Status)
            || task.WorkerJobId == null && task.Status == "submitting");
        var hasRemoteHistory = job.WorkerTasks.Any(task => task.WorkerJobId != null || task.Status == "submitting");
        var pairingStore = new SceneIlluminationWorkerConfigurationStore(Plugin.Instance.DataFolderPath);
        var credentials = pairingStore.Load();
        if (hasRemoteHistory && credentials == null)
            return store.UpdateWhileCancellationPending(job.Id, value =>
            {
                value.Invalidated = true; value.Status = "canceling"; value.CancellationAcknowledged = false;
                value.ErrorCode = "worker_credential_unavailable";
                value.Message = "The original local worker credential is unavailable. Remote work and cancellation are unconfirmed; already-submitted work may continue. This does not confirm worker revocation.";
                foreach (var task in value.WorkerTasks) { task.DraftJson = null; task.ResultJson = null; }
            })!;
        if (hasRemoteHistory && !SceneIlluminationJobStore.IsBoundToPairing(job, credentials!))
            return store.UpdateWhileCancellationPending(job.Id, value =>
            {
                value.Invalidated = true; value.Status = "canceling"; value.CancellationAcknowledged = false;
                value.ErrorCode = "worker_pairing_mismatch";
                value.Message = "This job belongs to an earlier worker pairing. No cancellation was sent to the replacement worker; remote work and cancellation are unconfirmed, and already-submitted work may continue.";
                foreach (var task in value.WorkerTasks) { task.DraftJson = null; task.ResultJson = null; }
            })!;
        try
        {
            if (!active && string.IsNullOrEmpty(job.PreparationLeaseOwner))
            {
                if (hasRemoteHistory)
                    return await FinalizeSceneCancellationForPairingAsync(Plugin.Instance!.DataFolderPath, credentials!, store,
                        job.Id, "Cancellation acknowledged by the original worker; no scene result was applied.", cancellationToken).ConfigureAwait(false);
                return CancelSceneIlluminationJob(store, job.Id, "Cancellation acknowledged before worker submission; no scene result was applied.");
            }
            if (active)
            {
                await using var worker = new SceneIlluminationHttpWorkerClient(credentials!);
                if (!await CancelOutstandingSceneWorkerTasksAsync(worker, credentials!, store, job, cancellationToken).ConfigureAwait(false))
                {
                    var latest = store.Find(job.Id)!;
                    if (latest.Status != "canceling") return latest;
                    return store.UpdateWhileCancellationPending(job.Id, value =>
                    {
                        value.Status = "canceling"; value.CancellationAcknowledged = false;
                        value.Message = "Cancellation is pending worker safe-boundary acknowledgment.";
                    })!;
                }
            }
            beforeFinalStateReload?.Invoke();
            job = store.Find(job.Id)!;
            if (!string.IsNullOrEmpty(job.PreparationLeaseOwner))
                return store.UpdateWhileCancellationPending(job.Id, value =>
                {
                    value.Status = "canceling"; value.CancellationAcknowledged = false;
                    value.Message = "Worker cancel requests are acknowledged; local frame extraction is stopping at its next safe boundary.";
                })!;
            if (hasRemoteHistory)
                return await FinalizeSceneCancellationForPairingAsync(Plugin.Instance!.DataFolderPath, credentials!, store,
                    job.Id, "Cancellation acknowledged by the original worker; no scene result was applied.", cancellationToken).ConfigureAwait(false);
            return CancelSceneIlluminationJob(store, job.Id, "Cancellation acknowledged before worker submission; no scene result was applied.");
        }
        catch (SceneIlluminationWorkerPairingChangedException)
        {
            return store.UpdateWhileCancellationPending(job.Id, value =>
            {
                value.Status = "canceling"; value.CancellationAcknowledged = false;
                value.ErrorCode = "worker_revocation_unconfirmed";
                value.Message = "Worker pairing changed during cancellation recovery. No new manifest was submitted; already-submitted work may continue on the previous worker, and cancellation is unconfirmed.";
            })!;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return MarkWorkerReceiptUnconfirmed(store, job.Id,
                "The original worker receipt is missing or evicted. Cancellation remains unconfirmed and no resubmission was attempted.");
        }
        catch (HttpRequestException)
        {
            return store.UpdateWhileCancellationPending(job.Id, value =>
            {
                value.Status = "canceling"; value.CancellationAcknowledged = false; value.ErrorCode = "worker_offline";
                value.Message = "Worker is offline; cancellation has not been confirmed.";
            })!;
        }
    }

    public object Get(GetStudioSceneCuts request)
    {
        var item = RequireItem(request.ItemId);
        var itemId = PublicItemId(item);
        var saved = OpenSceneCutStore().TryLoad(itemId);
        var proxyPath = string.IsNullOrEmpty(item.Path) ? null : ProxyOutputPath(item);
        var current = proxyPath != null && StudioProxyJob.IsComplete(proxyPath)
            ? SceneCutSource.Capture(proxyPath)
            : null;
        var detection = SceneCutDetectionJobs.FindRunning(itemId);
        var liveSeconds = item.RunTimeTicks is long ticks && ticks > 0
            ? ticks / (double)TimeSpan.TicksPerSecond
            : 0;
        var response = detection == null
            ? SceneCutApi.Response(itemId, saved, current, running: false, liveSeconds)
            : SceneCutApi.PartialResponse(itemId, saved, detection.PartialDocument(), current, liveSeconds);
        response.SourceRevision = SceneIlluminationBoundaryIdentity.SourceRevision(current, saved, item.Path);
        return response;
    }

    public object Post(PostStudioSceneMarker request) =>
        EditSceneMarkers(request.ItemId, (document, durationSeconds) =>
        {
            var timeMs = SceneCutApi.RequireMarkerTime(request.TimeMs, durationSeconds);
            var label = SceneCutApi.MarkerLabel(request.Label);
            // Idempotent for the same manual marker (a retried request or a sidecar migration).
            if (document.Markers.Any(marker => !marker.IsDetected && marker.TimeMs == timeMs && marker.Label == label))
                return false;
            document.Markers.Add(SceneMarkerEntry.CreateManual(timeMs, label));
            return true;
        });

    public object Put(PutStudioSceneMarker request) =>
        EditSceneMarkers(request.ItemId, (document, durationSeconds) =>
        {
            var marker = RequireSceneMarker(document, request.MarkerId);
            var changed = false;
            if (request.TimeMs != null)
            {
                var timeMs = SceneCutApi.RequireMarkerTime(request.TimeMs, durationSeconds);
                changed |= marker.TimeMs != timeMs;
                marker.TimeMs = timeMs;
            }
            if (request.Label != null)
            {
                var label = SceneCutApi.MarkerLabel(request.Label);
                changed |= marker.Label != label;
                marker.Label = label;
            }
            return changed;
        }, request.MarkerId);

    public object Delete(DeleteStudioSceneMarker request) =>
        EditSceneMarkers(request.ItemId, (document, _) =>
        {
            var marker = RequireSceneMarker(document, request.MarkerId);
            return document.Markers.Remove(marker);
        }, request.MarkerId);

    public object Post(PostStudioSceneMarkerTransition request)
    {
        var item = RequireItem(request.ItemId);
        var itemId = PublicItemId(item);
        var liveSeconds = item.RunTimeTicks is long ticks && ticks > 0
            ? ticks / (double)TimeSpan.TicksPerSecond : 0;
        var proxyPath = string.IsNullOrEmpty(item.Path) ? null : ProxyOutputPath(item);
        SceneCutSource? CurrentSource() => proxyPath != null && StudioProxyJob.IsComplete(proxyPath)
            ? SceneCutSource.Capture(proxyPath) : null;
        try
        {
            var (document, receipt) = OpenSceneCutStore().Transition(itemId, liveSeconds,
                request.OperationId, request.MarkerId, request.Expected, request.Desired, CurrentSource, request.ExpectedVersion);
            var response = SceneCutApi.TransitionResponse(itemId, document, receipt, CurrentSource(),
                SceneCutActivity.IsRunning(itemId), liveSeconds);
            response.Document.SourceRevision = SceneIlluminationBoundaryIdentity.SourceRevision(CurrentSource(), document, item.Path);
            return response;
        }
        catch (SceneMarkerOperationIdConflictException ex)
        {
            return WithStatus(JsonResult(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new { error = "operation_id_reused", message = ex.Message })), HttpStatusCode.Conflict);
        }
        catch (ArgumentException ex)
        {
            return WithStatus(JsonResult(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new { error = "invalid_transition", message = ex.Message })), HttpStatusCode.BadRequest);
        }
    }

    public async Task<object> Post(PostStudioSceneCuts request)
    {
        var item = RequireItem(request.ItemId);
        if (string.IsNullOrEmpty(item.Path))
            throw new ArgumentException("Movie has no media file");
        double threshold;
        try
        {
            threshold = ConfiguredSceneCutThreshold();
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new ArgumentException("Scene cut threshold must be a finite number");
        }

        var source = await ProbeAsync(item).ConfigureAwait(false);
        var proxy = EnsureProxy(item, source);
        if (proxy.State is "building")
        {
            var combinedJob = SceneCutDetectionJobs.FindRunning(PublicItemId(item));
            if (combinedJob != null) return SceneCutApi.Job(combinedJob);
        }
        if (proxy.State != "ready")
            throw new ConflictException("Wait for the edit proxy to finish processing before detecting scenes");

        EnsureSceneCutDetection(item, source, proxy);
        var currentJob = SceneCutDetectionJobs.FindForItem(PublicItemId(item));
        if (currentJob != null) return SceneCutApi.Job(currentJob);

        var ffmpeg = RequireTool(FfmpegPath(), "ffmpeg");
        try
        {
            var job = SceneCutDetectionJobs.Start(
                PublicItemId(item), proxy.OutputPath, source.RuntimeMs, threshold, ffmpeg,
                hdr: false, transfer: null, zscale: false, videoStreamIndex: 0,
                sourceWidth: proxy.Width, sourceHeight: proxy.Height, sourceIdentityPath: ProxyOutputPath(item));
            return SceneCutApi.Job(job);
        }
        catch (InvalidOperationException ex)
        {
            throw new ConflictException(ex.Message);
        }
    }

    /// <summary>Apply one marker edit to the movie's scene-cut document and return the updated JSON.</summary>
    private StudioSceneCutsResponse EditSceneMarkers(
        string requestItemId,
        Func<SceneCutDocument, double, bool> edit,
        string? markerId = null)
    {
        var item = RequireItem(requestItemId);
        var itemId = PublicItemId(item);
        var liveSeconds = item.RunTimeTicks is long ticks && ticks > 0
            ? ticks / (double)TimeSpan.TicksPerSecond
            : 0;
        var detection = SceneCutDetectionJobs.FindRunning(itemId);
        // A finishing run replaces detected markers, so editing one now would be lost.
        if (detection != null && markerId != null && !markerId.StartsWith("m", StringComparison.Ordinal))
            throw new ConflictException("Wait for scene detection to finish before editing detected scene markers");
        var saved = OpenSceneCutStore().Update(itemId, liveSeconds, document =>
            edit(document, document.EffectiveDuration(liveSeconds)));
        var proxyPath = string.IsNullOrEmpty(item.Path) ? null : ProxyOutputPath(item);
        var current = proxyPath != null && StudioProxyJob.IsComplete(proxyPath)
            ? SceneCutSource.Capture(proxyPath)
            : null;
        var response = detection == null
            ? SceneCutApi.Response(itemId, saved, current, running: false, liveSeconds)
            : SceneCutApi.PartialResponse(itemId, saved, detection.PartialDocument(), current, liveSeconds);
        response.SourceRevision = SceneIlluminationBoundaryIdentity.SourceRevision(current, saved, item.Path);
        return response;
    }

    private static SceneMarkerEntry RequireSceneMarker(SceneCutDocument document, string markerId) =>
        document.Markers.FirstOrDefault(marker => string.Equals(marker.Id, markerId, StringComparison.Ordinal))
        ?? throw new ResourceNotFoundException("Scene marker not found");

    public object Get(GetStudioSceneCutJob request)
    {
        var job = SceneCutDetectionJobs.Find(request.JobId);
        if (job == null)
            throw new ResourceNotFoundException("Scene cut detection job not found");
        return SceneCutApi.Job(job);
    }

    private static StudioGenerationResponse GenerationResponse(AiTrackGenerationJob job, int afterSequence)
    {
        var snapshot = job.Snapshot(afterSequence);
        return new StudioGenerationResponse
        {
            JobId = job.Id,
            State = snapshot.State,
            Error = snapshot.Error,
            Progress = snapshot.Progress,
            ThroughMs = snapshot.ThroughMs,
            Sequence = snapshot.Count,
            Keyframes = snapshot.NewKeyframes,
            Effects = snapshot.Effects
        };
    }

    private static List<string> EffectChannels(List<string>? requested, HashSet<string> zoneIds, string label)
    {
        if (requested == null || requested.Count == 0) return new List<string>();
        var distinct = requested
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (distinct.Count > 6)
            throw new ArgumentException(label + " can target at most six channels");
        if (distinct.Any(id => !zoneIds.Contains(id)))
            throw new ArgumentException(label + " must use a track channel that has a sampling zone");
        return distinct;
    }

    public async Task<object> Get(GetStudioFrame request)
    {
        if (request.TimeMs is not long timeMs)
            throw new ArgumentException("timeMs is required");
        if (timeMs < 0)
            throw new ArgumentException("timeMs is past the runtime");

        var item = RequireItem(request.ItemId);
        if (string.IsNullOrEmpty(item.Path))
            throw new ArgumentException("Item has no media file");

        var source = await ProbeAsync(item).ConfigureAwait(false);
        if (source.RuntimeMs > 0 && timeMs > source.RuntimeMs)
            throw new ArgumentException("timeMs is past the runtime");

        var ffmpeg = RequireTool(FfmpegPath(), "ffmpeg");
        var zscale = source.Hdr && await HasZscaleAsync(ffmpeg).ConfigureAwait(false);
        var (probeCode, packets, _) = await StudioProcess.RunAsync(
            RequireTool(FfprobePath(), "ffprobe"),
            StudioFramePlan.ProbeArguments(SourcePath(item), timeMs, source.StartSeconds, source.VideoStreamIndex),
            CancellationToken.None).ConfigureAwait(false);
        if (probeCode != 0)
            throw new ServiceUnavailableException("Frame position could not be read");
        long frameTime;
        try
        {
            frameTime = StudioFramePlan.CoveringFrameSeekMs(Encoding.UTF8.GetString(packets), timeMs, source.StartSeconds);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or KeyNotFoundException)
        {
            throw new ServiceUnavailableException("Frame position could not be read");
        }
        var arguments = StudioFramePlan.Arguments(SourcePath(item), frameTime, source.Hdr, source.ColorTransfer, request.MaxWidth, zscale, source.VideoStreamIndex);
        var (code, png, log) = await StudioProcess.RunAsync(ffmpeg, arguments, CancellationToken.None).ConfigureAwait(false);
        if (code != 0 || png.Length < 8 || png[0] != 0x89)
            throw new ServiceUnavailableException("Frame extraction failed");

        var actual = StudioFramePlan.SourceTimeMs(log, frameTime);
        return _results.GetResult(
            Request,
            new ReadOnlyMemory<byte>(png),
            "image/png",
            new Dictionary<string, string>
            {
                ["X-OpenLightFX-Tone-Map"] = StudioFramePlan.ToneMap(source.Hdr),
                ["X-OpenLightFX-Source-Time-Ms"] = actual.ToString(CultureInfo.InvariantCulture),
                ["Cache-Control"] = "no-cache"
            });
    }

    public async Task<object> Get(GetStudioProxyMedia request)
    {
        StudioSessionAuth.RequireToken(Request, StudioTicketScope.ProxyMedia, _authentication, _users);
        var item = RequireItem(request.ItemId);
        var itemId = PublicItemId(item);
        var workspace = StudioSourceWorkspace.Find(itemId);
        var expectedOutput = ResolveProxyOutputPath(item, workspace);
        var outputComplete = expectedOutput != null && StudioProxyJob.IsComplete(expectedOutput);
        StudioProxyJob job;
        if (expectedOutput != null
            && StudioProxyCache.TryGet(itemId, out var cachedJob)
            && PathsEqual(cachedJob.OutputPath, expectedOutput)
            && (cachedJob.State != "ready" || outputComplete))
        {
            if (outputComplete && cachedJob.State != "ready")
                cachedJob.MarkReady(cachedJob.EncodedThroughMs);
            job = cachedJob;
        }
        else
        {
            var source = await ProbeAsync(item).ConfigureAwait(false);
            job = EnsureProxy(item, source);
        }
        if (job.State == "failed")
            return FailedProxy(job);

        var range = Request?.Headers?["Range"];
        // An open-ended read of a file that is still growing must stay open. A closed
        // 206 whose total is the current length makes the video element treat that
        // byte as EOF and error on the truncated fragment.
        if (job.State is "building" or "missing" && StudioProxyReadPlan.IsOpenEnded(range))
            return GrowingProxy(job, StudioProxyReadPlan.RangeStart(range));

        var length = await WaitForRangeAsync(job, range).ConfigureAwait(false);
        var slice = StudioByteRange.Resolve(range, length);
        if (slice.Status == 416)
        {
            if (job.State is "building" or "missing")
                return GrowingProxy(job, slice.Start);
            var text = Encoding.UTF8.GetBytes($"edit copy has reached {job.EncodedThroughMs} ms");
            var denied = _results.GetResult(Request, new ReadOnlyMemory<byte>(text), "text/plain", new Dictionary<string, string>
            {
                ["Accept-Ranges"] = "bytes"
            });
            return WithStatus(denied, HttpStatusCode.RequestedRangeNotSatisfiable);
        }

        var headers = new Dictionary<string, string>
        {
            ["Accept-Ranges"] = "bytes",
            ["Cache-Control"] = "no-cache"
        };
        if (slice.Status == 200)
        {
            headers["Content-Length"] = length.ToString(CultureInfo.InvariantCulture);
            var fullFile = new FileStream(
                job.OutputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return _results.GetResult(Request, fullFile, "video/mp4", headers);
        }

        // Browsers may request an open-ended range (bytes=0-). Never cast the full
        // remaining proxy length to int or allocate it at once: long films can exceed
        // 2 GB, overflowing that cast and returning an empty 206 forever.
        var responseEnd = Math.Min(slice.End, slice.Start + MaxProxyRangeBytes - 1L);
        var count = checked((int)(responseEnd - slice.Start + 1));
        var bytes = new byte[count];
        using (var stream = new FileStream(job.OutputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            stream.Seek(slice.Start, SeekOrigin.Begin);
            var read = 0;
            while (read < bytes.Length)
            {
                var n = stream.Read(bytes, read, bytes.Length - read);
                if (n == 0)
                    break;
                read += n;
            }
            if (read < bytes.Length)
                Array.Resize(ref bytes, read);
        }

        headers["Content-Length"] = bytes.Length.ToString(CultureInfo.InvariantCulture);
        if (bytes.Length > 0)
            headers["Content-Range"] = $"bytes {slice.Start}-{slice.Start + bytes.Length - 1}/{length}";

        var result = _results.GetResult(Request, new ReadOnlyMemory<byte>(bytes), "video/mp4", headers);
        return WithStatus(result, HttpStatusCode.PartialContent);
    }

    private object GrowingProxy(StudioProxyJob job, long start)
    {
        var headers = new Dictionary<string, string>
        {
            ["Cache-Control"] = "no-store",
            ["Accept-Ranges"] = "none"
        };
        if (start > 0)
            headers["Content-Range"] = $"bytes {start}-*/*";
        var result = _results.GetResult(Request, new StudioGrowingStream(job, start), "video/mp4", headers);
        return start > 0 ? WithStatus(result, HttpStatusCode.PartialContent) : result;
    }

    private object FailedProxy(StudioProxyJob job)
    {
        var text = Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(job.Reason) ? "edit proxy failed" : job.Reason);
        var result = _results.GetResult(Request, new ReadOnlyMemory<byte>(text), "text/plain", new Dictionary<string, string>
        {
            ["Cache-Control"] = "no-store"
        });
        return WithStatus(result, HttpStatusCode.InternalServerError);
    }

    /// <summary>
    /// GetResult over a byte buffer is not an IHttpResult, so setting the status on it
    /// was skipped and ranged reads went out as 200. Set it on the response as well.
    /// </summary>
    private object WithStatus(object result, HttpStatusCode status)
    {
        if (result is IHttpResult http)
        {
            http.StatusCode = status;
            http.Status = (int)status;
        }
        if (Request?.Response != null)
            Request.Response.StatusCode = (int)status;
        return result;
    }

    public object Get(GetStudioTracks request)
    {
        if (string.IsNullOrWhiteSpace(request.ItemId))
            throw new ArgumentException("itemId is required");

        var item = RequireItem(request.ItemId);
        if (string.IsNullOrEmpty(item.Path))
            return new List<StudioTrackResponse>();

        var listed = Discover(item);
        IndexOrNull()?.RememberAll(listed);
        return listed.Select(ToResponse).ToList();
    }

    private static StudioTrackResponse ToResponse(StudioListedTrack track) => new()
    {
        TrackId = track.TrackId,
        Title = track.Title,
        ItemId = track.ItemId,
        UpdatedAt = track.UpdatedAt.UtcDateTime.ToString("o")
    };

    public object Get(GetStudioTrack request)
    {
        if (!StudioTrackFiles.IsSafeTrackId(request.TrackId))
            throw new ArgumentException("trackId contains unsupported characters");

        var bytes = ReadTrackBytes(request.TrackId);
        if (bytes == null)
            throw new ResourceNotFoundException("Track not found");

        return _results.GetResult(
            Request,
            new ReadOnlyMemory<byte>(bytes),
            "application/octet-stream",
            new Dictionary<string, string> { ["Cache-Control"] = "no-cache" });
    }

    public async Task<object> Put(PutStudioTrack request)
    {
        if (string.IsNullOrWhiteSpace(request.ItemId))
            throw new ArgumentException("itemId is required");
        if (!StudioTrackFiles.IsSafeTrackId(request.TrackId))
            throw new ArgumentException("trackId contains unsupported characters");

        var item = RequireItem(request.ItemId);
        if (string.IsNullOrEmpty(item.Path))
            throw new ArgumentException("Item has no file path to store a light track beside");

        var bytes = await ReadBodyAsync(request.RequestStream).ConfigureAwait(false);
        var info = StudioTrackFiles.ParseForSave(_parser, bytes, request.TrackId);
        var root = TrackStorageRoot();
        var path = StudioTrackStorage.TrackPath(root, item.Path, ItemImdbId(item), request.TrackId);
        var legacyPath = StudioTrackFiles.FindFile(item.Path, request.TrackId);
        var conflictPath = File.Exists(path) ? path : legacyPath ?? path;
        try
        {
            StudioTrackFiles.EnsureNoConflict(conflictPath, Request?.Headers?["If-Match"]);
        }
        catch (TrackSaveConflictException ex)
        {
            throw new ConflictException(ex.Message);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"Could not save track: {ex.Message}");
        }

        var entry = ServerEntryPoint.Instance;
        entry?.TrackDiscoveryService.InvalidateCache(item.Path);
        if (legacyPath != null && !PathsEqual(legacyPath, path))
            entry?.SelectionService.ReplaceTrackPath(legacyPath, path);
        var itemId = PublicItemId(item);
        var updated = StudioTrackFiles.UpdatedAtToken(path);
        IndexOrNull()?.Remember(request.TrackId, itemId, path);

        _logger.Info("Saved Studio track '{0}' for item {1} at '{2}'", request.TrackId, itemId, path);
        return new StudioTrackResponse
        {
            TrackId = request.TrackId,
            Title = info.Title,
            ItemId = itemId,
            UpdatedAt = updated
        };
    }

    public object Delete(DeleteStudioTrack request)
    {
        if (string.IsNullOrWhiteSpace(request.ItemId))
            throw new ArgumentException("itemId is required");
        if (!StudioTrackFiles.IsSafeTrackId(request.TrackId))
            throw new ArgumentException("trackId contains unsupported characters");

        var item = RequireItem(request.ItemId);
        if (string.IsNullOrEmpty(item.Path))
            throw new ResourceNotFoundException("Item has no file path");

        var itemId = PublicItemId(item);
        var track = Discover(item).FirstOrDefault(candidate =>
            string.Equals(candidate.TrackId, request.TrackId, StringComparison.Ordinal)
            && string.Equals(candidate.ItemId, itemId, StringComparison.Ordinal));
        if (track == null || !File.Exists(track.FilePath))
            throw new ResourceNotFoundException("Track not found for this movie");

        var trackPaths = new[]
        {
            track.FilePath,
            StudioTrackStorage.TrackPath(TrackStorageRoot(), item.Path, ItemImdbId(item), request.TrackId),
            StudioTrackFiles.FindFile(item.Path, request.TrackId)
        }.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var trackPath in trackPaths)
                if (File.Exists(trackPath)) File.Delete(trackPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"Could not delete track: {ex.Message}");
        }

        var sidecarPaths = new[]
        {
            StudioSidecar.GetPathForTrackFile(track.FilePath, request.TrackId),
            StudioSidecar.GetPath(item.Path, request.TrackId),
            StudioTrackStorage.ProjectPath(TrackStorageRoot(), item.Path, ItemImdbId(item), request.TrackId)
        }.Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var sidecarPath in sidecarPaths)
        {
            if (!File.Exists(sidecarPath)) continue;
            try
            {
                File.Delete(sidecarPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.Warn("Deleted track '{0}' but could not remove project sidecar '{1}': {2}",
                    request.TrackId, sidecarPath, ex.Message);
            }
        }

        var entry = ServerEntryPoint.Instance;
        entry?.TrackDiscoveryService.InvalidateCache(item.Path);
        foreach (var trackPath in trackPaths)
        {
            entry?.StudioTrackIndex.Forget(track.TrackId, trackPath);
            entry?.SelectionService.ClearTrackPath(trackPath);
        }
        _logger.Info("Deleted Studio track '{0}' for item {1} at '{2}'", request.TrackId, itemId, track.FilePath);
        return new StudioTrackResponse { TrackId = request.TrackId, ItemId = itemId };
    }

    public object Get(GetStudioProject request)
    {
        if (string.IsNullOrWhiteSpace(request.ItemId))
            throw new ArgumentException("itemId is required");
        if (!StudioTrackFiles.IsSafeTrackId(request.TrackId))
            throw new ArgumentException("trackId contains unsupported characters");

        var item = RequireItem(request.ItemId);
        if (string.IsNullOrEmpty(item.Path))
            throw new ResourceNotFoundException("Item has no file path");

        var path = StudioTrackStorage.ProjectPath(
            TrackStorageRoot(), item.Path, ItemImdbId(item), request.TrackId);
        if (!File.Exists(path))
            path = StudioSidecar.GetPath(item.Path, request.TrackId);
        if (!File.Exists(path))
            throw new ResourceNotFoundException("Project sidecar not found");

        var bytes = File.ReadAllBytes(path);
        var (document, legacyMarkers) = StudioSidecar.ExtractSceneMarkers(bytes);
        if (!ReferenceEquals(document, bytes))
        {
            MigrateSidecarSceneMarkers(item, legacyMarkers);
            try
            {
                File.WriteAllBytes(path, document);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Re-importing on a later read is harmless: identical manual markers are not duplicated.
                _logger.Warn("Could not remove migrated scene markers from '{0}': {1}", path, ex.Message);
            }
            bytes = document;
        }
        return JsonResult(bytes);
    }

    /// <summary>Move markers from a pre-store sidecar into the movie's scene-cut document as manual markers.</summary>
    private void MigrateSidecarSceneMarkers(BaseItem item, IReadOnlyList<(long TimeMs, string Label)> markers)
    {
        if (markers.Count == 0) return;
        var liveSeconds = item.RunTimeTicks is long ticks && ticks > 0
            ? ticks / (double)TimeSpan.TicksPerSecond
            : 0;
        var itemId = PublicItemId(item);
        SceneCutStore.Open().Update(itemId, liveSeconds, document =>
        {
            var added = false;
            foreach (var (timeMs, rawLabel) in markers)
            {
                var label = SceneCutApi.MarkerLabel(rawLabel);
                if (document.Markers.Any(marker => !marker.IsDetected && marker.TimeMs == timeMs && marker.Label == label))
                    continue;
                document.Markers.Add(SceneMarkerEntry.CreateManual(timeMs, label));
                added = true;
            }
            return added;
        });
        _logger.Info("Moved {0} scene marker(s) from a Studio sidecar into the scene markers for item {1}", markers.Count, itemId);
    }

    public async Task<object> Put(PutStudioProject request)
    {
        if (string.IsNullOrWhiteSpace(request.ItemId))
            throw new ArgumentException("itemId is required");
        if (!StudioTrackFiles.IsSafeTrackId(request.TrackId))
            throw new ArgumentException("trackId contains unsupported characters");

        var item = RequireItem(request.ItemId);
        if (string.IsNullOrEmpty(item.Path))
            throw new ArgumentException("Item has no file path to store a project sidecar beside");

        var raw = await ReadLimitedAsync(request.RequestStream, StudioSidecar.MaxBytes, "Project body exceeds 4 MB")
            .ConfigureAwait(false);
        var bytes = StudioSidecar.Normalize(raw);
        var path = StudioTrackStorage.ProjectPath(
            TrackStorageRoot(), item.Path, ItemImdbId(item), request.TrackId);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"Could not save project: {ex.Message}");
        }

        _logger.Info("Saved Studio sidecar '{0}' for item {1}", request.TrackId, PublicItemId(item));
        return JsonResult(bytes);
    }

    private object JsonResult(byte[] json) =>
        _results.GetResult(
            Request,
            new ReadOnlyMemory<byte>(json),
            "application/json; charset=utf-8",
            new Dictionary<string, string> { ["Cache-Control"] = "no-cache" });

    public object Post(PostStudioActiveTrack request)
    {
        var entry = RequireEntry();
        if (string.IsNullOrWhiteSpace(request.ItemId)) throw new ArgumentException("itemId_required: A movie is required.");
        var item = RequireItem(request.ItemId);
        var publicItemId = PublicItemId(item);
        if (request.Disabled)
        {
            if (!string.IsNullOrEmpty(request.TrackId))
                throw new ArgumentException("track_selection_invalid: Choose a track or disable lighting, not both.");
            entry.SelectionService.DisableGlobalSelection(publicItemId);
        }
        else
        {
            if (!StudioTrackFiles.IsSafeTrackId(request.TrackId)) throw new ArgumentException("track_not_found: The selected track is not available.");
            if (!entry.StudioTrackIndex.TryGet(request.TrackId, out var track) ||
                !string.Equals(track.ItemId, publicItemId, StringComparison.Ordinal) ||
                !File.Exists(track.FilePath))
                throw new ResourceNotFoundException("track_not_found: The selected track is not available for this movie.");
            entry.SelectionService.SetGlobalSelectionAndClearDeviceOverrides(publicItemId, track.FilePath);
        }
        var serverQuery = string.IsNullOrWhiteSpace(request.ServerId)
            ? string.Empty
            : $"&serverId={Uri.EscapeDataString(request.ServerId)}";
        return new StudioActiveTrackResponse
        {
            TrackId = request.TrackId,
            EmbyUrl = $"/web/index.html#!/item?id={Uri.EscapeDataString(publicItemId)}{serverQuery}"
        };
    }

    public async Task<object> Post(StartStudioPreview request)
    {
        var entry = RequireEntry();
        var room = entry.RoomStore.FindRoom(request.RoomId)
            ?? throw new ResourceNotFoundException("room_not_found: Room not found.");
        var roomBulbs = room.Bulbs
            .Select(assignment => entry.RoomStore.FindBulb(assignment.Id))
            .Where(bulb => bulb?.Config != null)
            .Select(bulb => bulb!.Config)
            .ToList();
        if (roomBulbs.Count == 0)
            throw new ArgumentException("room_has_no_bulbs: Add a bulb to this room before starting preview.");
        if (request.Channels.Count == 0)
            throw new ArgumentException("channels_required: Select a track with at least one channel.");

        var channels = request.Channels.Select(channel =>
            new RoutingChannel(channel.Id, channel.SpatialHint, channel.DisplayName)).ToArray();
        var routing = RoomRouter.Route(channels, room, entry.RoomStore.Bulbs);
        var mapping = routing.Channels
            .Where(channel => channel.BulbIds.Count > 0)
            .ToDictionary(channel => channel.ChannelId,
                channel => (IReadOnlyList<string>)channel.BulbIds,
                StringComparer.Ordinal);
        if (mapping.Count == 0)
            throw new ArgumentException("room_has_no_bulbs: Place at least one bulb in this room before previewing.");

        if (request.Takeover == true)
            await entry.SuspendPlaybackLightingAsync(room.Id).ConfigureAwait(false);

        var started = await entry.Preview.TryStartAsync(
            () => entry.RoomPlaybackActive(room.Id),
            request.Takeover == true,
            mapping,
            roomBulbs,
            PhotosensitivityEnabled(),
            BulbDriverFactory.Create,
            DateTimeOffset.UtcNow, room.Id).ConfigureAwait(false);

        if (!started)
            throw new ConflictException("playback_active");

        _logger.Info("Studio preview started for room {0}", room.Name);
        return new StudioPreviewResponse { Status = "started", Active = true };
    }

    public async Task<object> Post(PostStudioPreviewFrame request)
    {
        var entry = RequireEntry();
        var samples = (request.States ?? new List<StudioPreviewStateDto>())
            .Select(state => new StudioPreviewChannelSample(
                state.ChannelId, state.R, state.G, state.B, state.ColorTemperature, state.Brightness, state.TransitionMs))
            .ToList();

        try
        {
            await entry.Preview.SubmitChannelFrameAsync(samples, DateTimeOffset.UtcNow).ConfigureAwait(false);
        }
        catch (StudioPreviewNotActiveException)
        {
            throw new ConflictException("Preview is not active");
        }

        return new StudioPreviewResponse { Status = "ok" };
    }

    public async Task<object> Post(StopStudioPreview request)
    {
        var entry = RequireEntry();
        await entry.Preview.StopAsync().ConfigureAwait(false);
        _logger.Info("Studio preview stopped");
        return new StudioPreviewResponse { Status = "stopped" };
    }

    // ─── Helpers ───────────────────────────────────────────────────────

    private ServerEntryPoint RequireEntry() =>
        ServerEntryPoint.Instance ?? throw new ServiceUnavailableException("OpenLightFX is not running");

    private StudioTrackIndex? IndexOrNull() => ServerEntryPoint.Instance?.StudioTrackIndex;

    protected virtual BaseItem RequireItem(string itemId)
    {
        var item = FindItem(itemId);
        if (item == null)
            throw new ResourceNotFoundException("Item not found");
        return item;
    }

    private BaseItem? FindItem(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
            return null;

        if (long.TryParse(itemId, out var internalId))
        {
            var byInternal = _library.GetItemById(internalId);
            if (byInternal != null)
                return byInternal;
        }

        if (Guid.TryParse(itemId, out var guid))
            return _library.GetItemById(guid);

        return null;
    }

    private static string SourcePath(BaseItem item) =>
        string.IsNullOrEmpty(item.Path)
            ? ""
            : StudioSourceWorkspace.Find(PublicItemId(item))?.ResolveSource(item.Path) ?? item.Path;

    private async Task<StudioSourceInfo> ProbeAsync(BaseItem item)
    {
        var itemRuntime = item.RunTimeTicks is long ticks && ticks > 0
            ? ticks / TimeSpan.TicksPerMillisecond
            : 0;
        var fallback = new StudioSourceInfo(
            itemRuntime,
            item.Width,
            item.Height,
            item.VideoCodec ?? "",
            item.AudioCodec ?? "",
            false,
            "",
            24);

        if (string.IsNullOrEmpty(item.Path))
            return fallback;

        var ffprobe = FfprobePath();
        if (string.IsNullOrEmpty(ffprobe) || !File.Exists(ffprobe))
            return fallback;

        var (code, stdout, _) = await StudioProcess.RunAsync(
            ffprobe,
            new[] { "-v", "error", "-print_format", "json", "-show_streams", "-show_format", "-show_chapters", SourcePath(item) },
            CancellationToken.None).ConfigureAwait(false);
        if (code != 0 || stdout.Length == 0)
            return fallback;

        var parsed = StudioFfprobe.Parse(Encoding.UTF8.GetString(stdout), itemRuntime);
        return parsed with
        {
            Width = parsed.Width > 0 ? parsed.Width : item.Width,
            Height = parsed.Height > 0 ? parsed.Height : item.Height,
            VideoCodec = parsed.VideoCodec.Length > 0 ? parsed.VideoCodec : item.VideoCodec ?? "",
            AudioCodec = parsed.AudioCodec.Length > 0 ? parsed.AudioCodec : item.AudioCodec ?? ""
        };
    }

    private static string ProxyOutputPath(BaseItem item)
    {
        return StudioTrackStorage.ProxyPath(TrackStorageRoot(), item.Path, ItemImdbId(item));
    }

    private void EnsureProxyIsSaved(string temporaryOutput, string durableOutput, string itemId)
    {
        var marker = StudioProxyJob.CompleteMarker(durableOutput);
        var proxyCopy = durableOutput + ".studio-copying";
        var markerCopy = marker + ".studio-copying";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(durableOutput)!);
            File.Copy(temporaryOutput, proxyCopy, true);
            File.Move(proxyCopy, durableOutput, true);
            File.WriteAllText(markerCopy, StudioProxyPlan.CacheVersion);
            File.Move(markerCopy, marker, true);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(proxyCopy)) File.Delete(proxyCopy); } catch { }
            try { if (File.Exists(markerCopy)) File.Delete(markerCopy); } catch { }
            _logger.Warn("Could not save processed edit proxy to the movie library for {0}: {1}", itemId, ex.Message);
        }
    }

    private static double ConfiguredSceneCutThreshold()
    {
        var configured = Plugin.Instance?.GetPluginOptions().StudioSceneCutThreshold ?? 0.27;
        if (!double.IsFinite(configured)) configured = 0.27;
        return ContentDetector.ThresholdFromStudioSetting(Math.Clamp(configured, 0.01, 1.0));
    }

    private void EnsureSceneCutDetection(BaseItem item, StudioSourceInfo source, StudioProxyJob proxy)
    {
        var itemId = PublicItemId(item);
        if (proxy.State != "ready" || SceneCutActivity.IsRunning(itemId)) return;
        var inputPath = proxy.OutputPath;
        var durableProxyPath = ProxyOutputPath(item);
        if (string.IsNullOrWhiteSpace(inputPath) || !StudioProxyJob.IsComplete(inputPath)
            || !StudioProxyJob.IsComplete(durableProxyPath)) return;

        var saved = SceneCutStore.Open().TryLoad(itemId);
        var current = SceneCutSource.Capture(durableProxyPath);
        var threshold = ConfiguredSceneCutThreshold();
        if (saved != null && saved.Status(current, false) == "ready"
            && Math.Abs(saved.Detector.Threshold - threshold) < 0.0001) return;

        try
        {
            var ffmpeg = RequireTool(FfmpegPath(), "ffmpeg");
            SceneCutDetectionJobs.Start(
                itemId, inputPath, source.RuntimeMs, threshold, ffmpeg,
                hdr: false, transfer: null, zscale: false, videoStreamIndex: 0,
                sourceWidth: proxy.Width, sourceHeight: proxy.Height, sourceIdentityPath: durableProxyPath);
        }
        catch (InvalidOperationException ex)
        {
            _logger.Warn("Could not start scene-cut detection for {0}: {1}", itemId, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.Warn("Could not start scene-cut detection for {0}: {1}", itemId, ex.Message);
        }
    }

    private static bool NeedsSceneCutDetection(string itemId, string durableProxyPath, double threshold)
    {
        if (!StudioProxyJob.IsComplete(durableProxyPath)) return true;
        var saved = SceneCutStore.Open().TryLoad(itemId);
        return saved == null
            || saved.Status(SceneCutSource.Capture(durableProxyPath), running: false) != "ready"
            || Math.Abs(saved.Detector.Threshold - threshold) >= 0.0001;
    }

    // Select one usable artifact for MediaInfo, range reads, and prefill: prefer a
    // completed fast-workspace copy, then a completed durable copy. The optional source
    // workspace only blocks encoding when neither copy exists yet.
    private string? ResolveProxyOutputPath(BaseItem item, StudioSourceWorkspace? workspace)
    {
        var durableOutput = ProxyOutputPath(item);
        var workspaceReady = workspace?.Snapshot().State == "ready";
        if (workspaceReady && StudioProxyJob.IsComplete(workspace!.ProxyPath))
            return workspace.ProxyPath;
        if (StudioProxyJob.IsComplete(durableOutput))
            return durableOutput;
        if (workspaceReady)
            return workspace!.ProxyPath;
        return string.IsNullOrWhiteSpace(Plugin.Instance?.GetPluginOptions().TranscodeTempDirectory)
            ? durableOutput
            : null;
    }

    private StudioProxyJob EnsureProxy(BaseItem item, StudioSourceInfo source)
    {
        var itemId = PublicItemId(item);
        var durableOutput = ProxyOutputPath(item);
        var workspace = StudioSourceWorkspace.Find(itemId);
        var output = ResolveProxyOutputPath(item, workspace);
        if (output == null)
        {
            var size = OutputSize(source.Width, source.Height);
            return StudioProxyJob.Missing(itemId, source.Fps, size.Width, size.Height);
        }
        if (StudioProxyCache.TryGet(itemId, out var cachedJob))
        {
            if (!PathsEqual(cachedJob.OutputPath, output))
                StudioProxyCache.Forget(itemId, deleteOutput: false);
            else if (StudioProxyJob.IsComplete(output))
            {
                cachedJob.MarkReady(source.RuntimeMs);
                return cachedJob;
            }
            else if (cachedJob.State == "ready")
                StudioProxyCache.Forget(itemId, deleteOutput: false);
        }
        return StudioProxyCache.GetOrAdd(itemId, () =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var (width, height) = OutputSize(source.Width, source.Height);
            var saveProcessedProxy = workspace != null && !PathsEqual(output, durableOutput)
                ? new Action(() => EnsureProxyIsSaved(output, durableOutput, itemId))
                : null;
            var job = new StudioProxyJob(itemId, output, source.Fps, width, height, saveProcessedProxy);
            if (StudioProxyJob.IsComplete(output))
            {
                job.MarkReady(source.RuntimeMs);
                return job;
            }
            // A file without the completion marker is an encode that was interrupted.
            StudioProxyJob.DiscardPartial(output);

            if (string.IsNullOrEmpty(item.Path))
            {
                job.MarkFailed("Item has no media file");
                return job;
            }

            SceneCutDetectionJob? sceneCuts = null;
            try
            {
                var threshold = ConfiguredSceneCutThreshold();
                if (!SceneCutActivity.IsRunning(itemId) && NeedsSceneCutDetection(itemId, durableOutput, threshold))
                    sceneCuts = SceneCutDetectionJobs.PrepareForProxy(
                        itemId, output, source.RuntimeMs, threshold, source.Width, source.Height, durableOutput);

                var ffmpeg = RequireTool(FfmpegPath(), "ffmpeg");
                var input = SourcePath(item);
                var (detectWidth, detectHeight) = AiTrackAnalysis.DetectionSize(source.Width, source.Height);
                var includeSceneDetection = sceneCuts != null;
                var cudaPipeline = StudioProxyPlan.Arguments(
                    input, output, source.Fps, source.VideoStreamIndex,
                    useGpuEncoder: true, useCudaPipeline: true,
                    includeSceneDetection: includeSceneDetection,
                    detectionWidth: detectWidth, detectionHeight: detectHeight);
                var nvencWithCpuScale = StudioProxyPlan.Arguments(
                    input, output, source.Fps, source.VideoStreamIndex,
                    useGpuEncoder: true,
                    useHardwareDecode: !includeSceneDetection,
                    includeSceneDetection: includeSceneDetection,
                    detectionWidth: detectWidth, detectionHeight: detectHeight);
                var software = StudioProxyPlan.Arguments(
                    input, output, source.Fps, source.VideoStreamIndex,
                    useHardwareDecode: false,
                    includeSceneDetection: includeSceneDetection,
                    detectionWidth: detectWidth, detectionHeight: detectHeight);
                job.StartWithFallbacks(ffmpeg, cudaPipeline, new IReadOnlyList<string>[]
                {
                    nvencWithCpuScale,
                    software
                }, sceneCuts);
            }
            catch (Exception ex)
            {
                sceneCuts?.CompleteProxyStream(success: false);
                _logger.ErrorException("Edit proxy failed to start for {0}", ex, itemId);
                job.MarkFailed("ffmpeg failed to start");
            }
            return job;
        });
    }

    private StudioMediaInfoResponse ToMediaInfo(BaseItem item, StudioSourceInfo source, StudioProxyJob job) => new()
    {
        RuntimeMs = source.RuntimeMs,
        Chapters = source.Chapters?
            .Select((chapter, index) => new StudioChapterResponse
            {
                TimeMs = chapter.TimeMs,
                Title = string.IsNullOrWhiteSpace(chapter.Title) ? $"Chapter {index + 1}" : chapter.Title
            })
            .ToList() ?? new List<StudioChapterResponse>(),
        Width = source.Width,
        Height = source.Height,
        VideoCodec = source.VideoCodec,
        Hdr = source.Hdr,
        ColorTransfer = source.ColorTransfer,
        AudioCodec = source.AudioCodec,
        Proxy = ToProxy(job, EditUrl(PublicItemId(item)))
    };

    private static StudioProxyStatusResponse ToProxy(StudioProxyJob job, string? editUrl) => new()
    {
        State = job.State,
        EncodedThroughMs = job.EncodedThroughMs,
        Fps = job.Fps,
        KeyframeIntervalMs = job.KeyframeIntervalMs,
        Width = job.Width,
        Height = job.Height,
        EditUrl = job.State is "failed" or "missing" ? null : editUrl,
        Reason = job.State == "failed" ? job.Reason : null
    };

    private string EditUrl(string itemId) =>
        StudioEditUrls.ProxyMedia(Request?.AbsoluteUri, itemId);

    internal virtual string? FfmpegPath() => _ffmpeg.FfmpegConfiguration?.EncoderPath;

    private string? FfprobePath()
    {
        // DetectPath is Emby's ffdetect, not ffprobe; running it with ffprobe arguments
        // fails and every probe silently fell back to Emby's item fields.
        var probe = _ffmpeg.FfmpegConfiguration?.ProbePath;
        if (!string.IsNullOrEmpty(probe) && File.Exists(probe))
            return probe;
        var ffmpeg = FfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg))
            return probe;
        var sibling = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe");
        return File.Exists(sibling) ? sibling : probe;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ZscaleByFfmpeg = new();

    private static async Task<bool> HasZscaleAsync(string ffmpeg)
    {
        if (ZscaleByFfmpeg.TryGetValue(ffmpeg, out var known))
            return known;
        var (code, stdout, _) = await StudioProcess.RunAsync(
            ffmpeg, new[] { "-hide_banner", "-filters" }, CancellationToken.None).ConfigureAwait(false);
        var has = code == 0 && StudioFramePlan.HasZscale(Encoding.UTF8.GetString(stdout));
        ZscaleByFfmpeg[ffmpeg] = has;
        return has;
    }

    private static string RequireTool(string? path, string name)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            throw new ServiceUnavailableException($"Emby {name} is not available");
        return path;
    }

    private static async Task<long> WaitForRangeAsync(StudioProxyJob job, string? range)
    {
        var deadline = DateTime.UtcNow.AddSeconds(4);
        long length = 0;
        while (true)
        {
            length = File.Exists(job.OutputPath) ? new FileInfo(job.OutputPath).Length : 0;
            var slice = StudioByteRange.Resolve(range, length);
            // A malformed range never becomes satisfiable. Otherwise a 416 only means the
            // encode has not reached the start yet (length is 0 before ffmpeg creates the
            // file), so keep waiting while the job is still building.
            if (StudioByteRange.Resolve(range, long.MaxValue).Status == 416)
                return length;
            var building = job.State == "building" || job.State == "missing";
            if (slice.Status != 416 && length > slice.End)
                return length;
            if (slice.Status == 416 && !building)
                return length;
            if (DateTime.UtcNow >= deadline)
                return length;
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    private static (int Width, int Height) OutputSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return (1280, 720);
        var scale = Math.Max(width, height) > StudioProxyPlan.MaxLongSide
            ? StudioProxyPlan.MaxLongSide / (double)Math.Max(width, height)
            : 1;
        var outWidth = Even(Math.Max(2, (int)Math.Round(width * scale)));
        var outHeight = Even(Math.Max(2, (int)Math.Round(height * scale)));
        return (outWidth, outHeight);
    }

    private static int Even(int value) => value % 2 == 0 ? value : value - 1;

    private static string TrackStorageRoot()
    {
        var plugin = Plugin.Instance;
        var options = plugin?.GetPluginOptions();
        return StudioTrackStorage.ResolveRoot(options?.LightfxStoragePath, plugin?.DataFolderPath);
    }

    private static string? ItemImdbId(BaseItem item)
    {
        string? imdbId = null;
        item.ProviderIds?.TryGetValue("Imdb", out imdbId);
        return imdbId;
    }

    private static string PublicItemId(BaseItem item) => StudioExternalId.PublicId(item);

    private List<Models.BulbConfig> LoadBulbs() =>
        ServerEntryPoint.Instance?.RoomStore.Bulbs.Select(bulb => bulb.Config).ToList() ?? new List<Models.BulbConfig>();

    private bool PhotosensitivityEnabled() =>
        Plugin.Instance?.GetPluginOptions().PhotosensitivityMode == true;

    private List<StudioListedTrack> Discover(BaseItem item)
    {
        string? imdbId = null;
        item.ProviderIds?.TryGetValue("Imdb", out imdbId);

        var options = Plugin.Instance?.GetPluginOptions();
        var scanPaths = options != null
            ? _config.GetScanPaths(options.AdditionalScanPaths)
            : Enumerable.Empty<string>();

        var discovery = ServerEntryPoint.Instance?.TrackDiscoveryService
            ?? new TrackDiscoveryService(_parser, _logger);
        var tracks = discovery.DiscoverTracks(item.Path, imdbId, scanPaths, TrackStorageRoot());
        return StudioTrackFiles.ToListItems(PublicItemId(item), tracks).ToList();
    }

    private byte[]? ReadTrackBytes(string trackId)
    {
        var index = IndexOrNull();
        if (index != null && index.TryGet(trackId, out var entry) && File.Exists(entry.FilePath))
            return File.ReadAllBytes(entry.FilePath);

        var library = ServerEntryPoint.Instance?.LibraryManager ?? _library;
        var movies = library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { "Movie" },
            Recursive = true,
            IsVirtualItem = false
        });

        foreach (var movie in movies)
        {
            if (string.IsNullOrEmpty(movie.Path))
                continue;

            string? imdbId = null;
            movie.ProviderIds?.TryGetValue("Imdb", out imdbId);
            var stored = StudioTrackStorage.TrackPath(TrackStorageRoot(), movie.Path, imdbId, trackId);
            var found = File.Exists(stored) ? stored : StudioTrackFiles.FindFile(movie.Path, trackId);
            if (found == null)
                continue;

            index?.Remember(trackId, PublicItemId(movie), found);
            return File.ReadAllBytes(found);
        }

        return null;
    }

    private static Task<byte[]> ReadBodyAsync(Stream? stream) =>
        ReadLimitedAsync(stream, StudioTrackFiles.MaxTrackBytes, "V-001: Track body exceeds 32 MB");

    private static async Task<byte[]> ReadLimitedAsync(Stream? stream, int maxBytes, string tooLarge)
    {
        if (stream == null)
            throw new ArgumentException("V-001: Track body is empty");

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk).ConfigureAwait(false);
            if (read == 0)
                break;
            if (buffer.Length + read > maxBytes)
                throw new ArgumentException(tooLarge);
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
