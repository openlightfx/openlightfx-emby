namespace OpenLightFX.Emby.Api;

using System.Globalization;
using System.Net;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Json.Serialization;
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
        return detection == null
            ? SceneCutApi.Response(itemId, saved, current, running: false, liveSeconds)
            : SceneCutApi.PartialResponse(itemId, saved, detection.PartialDocument(), current, liveSeconds);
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
            return SceneCutApi.TransitionResponse(itemId, document, receipt, CurrentSource(),
                SceneCutActivity.IsRunning(itemId), liveSeconds);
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
        return detection == null
            ? SceneCutApi.Response(itemId, saved, current, running: false, liveSeconds)
            : SceneCutApi.PartialResponse(itemId, saved, detection.PartialDocument(), current, liveSeconds);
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

    private string? FfmpegPath() => _ffmpeg.FfmpegConfiguration?.EncoderPath;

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
