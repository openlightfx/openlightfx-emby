using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenLightFX.Emby.Studio;

[DataContract]
public sealed class SceneIlluminationReviewResult
{
    [DataMember(Name = "reviewState")] public string ReviewState { get; set; } = "review_only";
    [DataMember(Name = "applyAllowed")] public bool ApplyAllowed { get; set; }
    [DataMember(Name = "applyEligible")] public bool ApplyEligible { get; set; }
    [DataMember(Name = "partialOptInRequired")] public bool PartialOptInRequired { get; set; }
    [DataMember(Name = "warning")] public string Warning { get; set; } = "";
    [DataMember(Name = "itemId")] public string ItemId { get; set; } = "";
    [DataMember(Name = "trackId")] public string TrackId { get; set; } = "";
    [DataMember(Name = "trackRevision")] public string TrackRevision { get; set; } = "";
    [DataMember(Name = "intent")] public string Intent { get; set; } = "private";
    [DataMember(Name = "layout")] public string Layout { get; set; } = "";
    [DataMember(Name = "sourceRevision")] public string SourceRevision { get; set; } = "";
    [DataMember(Name = "boundaryRevision")] public string BoundaryRevision { get; set; } = "";
    [DataMember(Name = "profileId")] public string ProfileId { get; set; } = "";
    [DataMember(Name = "modelManifestDigest")] public string ModelManifestDigest { get; set; } = "";
    [DataMember(Name = "inputHdr")] public bool InputHdr { get; set; }
    [DataMember(Name = "inputColorTransfer")] public string InputColorTransfer { get; set; } = "";
    [DataMember(Name = "inputToneMap")] public string InputToneMap { get; set; } = "none";
    [DataMember(Name = "selectedScenes")] public List<SceneIlluminationSelection> SelectedScenes { get; set; } = new();
    [DataMember(Name = "coverage")] public List<SceneIlluminationCoverage> Coverage { get; set; } = new();
    [DataMember(Name = "supportedRangesMs")] public List<SceneIlluminationRange> SupportedRanges { get; set; } = new();
    [DataMember(Name = "workerUnresolvedRangesMs")] public List<SceneIlluminationRange> WorkerUnresolvedRanges { get; set; } = new();
    [DataMember(Name = "unresolvedRanges")] public List<SceneIlluminationRange> UnresolvedRanges { get; set; } = new();
    [DataMember(Name = "generatedKeyframes")] public List<StudioGeneratedKeyframe> GeneratedKeyframes { get; set; } = new();
    [DataMember(Name = "sceneDetails")] public List<SceneIlluminationReviewDraft> SceneDetails { get; set; } = new();
    [DataMember(Name = "resultRevision")] public string ResultRevision { get; set; } = "";
}

public static class SceneIlluminationReviewResultBuilder
{
    public static SceneIlluminationReviewResult Build(SceneIlluminationJob job, IReadOnlyList<SceneIlluminationReviewDraft> details)
    {
        if (details.Count == 0) throw new ArgumentException("At least one validated scene draft is required.", nameof(details));
        if (details.Any(detail => detail.ItemId != job.ItemId || detail.TrackId != job.TrackId
            || detail.TrackRevision != job.TrackRevision || detail.Layout != job.Layout || detail.SourceRevision != job.SourceRevision
            || detail.BoundaryRevision != job.ExpectedBoundaryRevision || detail.ProfileId != job.ProfileId
            || detail.ModelManifestDigest != job.ExpectedModelManifestDigest))
            throw new InvalidDataException("Scene drafts do not share the job's source/track/layout/model identity.");
        var selected = job.SelectedScenes.OrderBy(scene => scene.StartMs).ToArray();
        var supported = details.SelectMany(detail => detail.SupportedRanges)
            .GroupBy(range => (range.StartMs, range.EndMs)).Select(group => group.First())
            .OrderBy(range => range.StartMs).ThenBy(range => range.EndMs).ToList();
        var blockingUnresolved = new List<SceneIlluminationRange>();
        foreach (var scene in selected)
        {
            var sceneSupport = supported.Where(range => range.StartMs < scene.EndMs && range.EndMs > scene.StartMs)
                .Select(range => (Start: Math.Max(scene.StartMs, range.StartMs), End: Math.Min(scene.EndMs, range.EndMs)))
                .OrderBy(range => range.Start).ThenBy(range => range.End).ToArray();
            var cursor = scene.StartMs;
            foreach (var range in sceneSupport)
            {
                if (cursor < range.Start) blockingUnresolved.Add(new SceneIlluminationRange
                    { StartMs = cursor, EndMs = range.Start, Reason = "no worker observation or evidence-supported stable hold" });
                if (range.End > cursor) cursor = range.End;
            }
            if (cursor < scene.EndMs) blockingUnresolved.Add(new SceneIlluminationRange
                { StartMs = cursor, EndMs = scene.EndMs, Reason = "no worker observation or evidence-supported stable hold" });
        }
        blockingUnresolved.AddRange(job.PlannerUnresolvedRanges.Select(range => new SceneIlluminationRange
        {
            StartMs = range.StartMs, EndMs = range.EndMs, Reason = range.Reason
        }));
        var qualityUnresolved = details.SelectMany(detail => detail.UnresolvedRanges)
            .Where(range => range.Reason.StartsWith("Directional support", StringComparison.Ordinal)
                || range.Reason.StartsWith("Worker-reported geometry", StringComparison.Ordinal));
        var blocking = NormalizeUnresolved(blockingUnresolved, selected);
        var unresolved = NormalizeUnresolved(blocking.Concat(qualityUnresolved), selected);
        // Studio cannot safely apply intervals marked unresolved, including directional
        // or geometry gaps. Authorize only the same ranges the client can apply.
        supported = SubtractUnresolved(supported, unresolved, selected);
        var supportedKeyframes = details.SelectMany(detail => detail.GeneratedKeyframes)
            .Where(frame => supported.Any(range => frame.TimestampMs >= range.StartMs && frame.TimestampMs < range.EndMs))
            .GroupBy(frame => frame.Id, StringComparer.Ordinal).Select(group => group.First())
            .OrderBy(frame => frame.TimestampMs).ThenBy(frame => frame.ChannelId, StringComparer.Ordinal).ToList();
        var coverage = selected.Select(scene =>
        {
            var unresolvedForScene = unresolved.Any(range => range.StartMs < scene.EndMs && range.EndMs > scene.StartMs);
            var supportedForScene = supported.Where(range => range.StartMs >= scene.StartMs && range.EndMs <= scene.EndMs).ToArray();
            var covered = !unresolvedForScene && Covers(scene.StartMs, scene.EndMs, supportedForScene);
            return new SceneIlluminationCoverage
            {
                StartMs = scene.StartMs, EndMs = scene.EndMs,
                Status = covered ? "covered" : "partial",
                Reason = covered
                    ? "Plugin evidence-supported applicability and validated directional masks cover the selected scene interval; worker observation gaps are listed separately."
                    : "Only explicit supported points/stable evidence spans are available; unresolved scene portions remain visible."
            };
        }).ToList();
        var partial = coverage.Any(entry => entry.Status != "covered") || unresolved.Count > 0;
        var applyAllowed = job.Intent == "private" && supportedKeyframes.Count > 0 && supported.Count > 0;
        var result = new SceneIlluminationReviewResult
        {
            ReviewState = !applyAllowed ? "review_only" : partial ? "ready_partial" : "ready",
            ApplyAllowed = applyAllowed, ApplyEligible = applyAllowed,
            PartialOptInRequired = partial,
            Warning = "Genuine worker radiance was integrity-checked and projected/baked. Studio must apply only supportedRangesMs, preserve track state outside those ranges, and require explicit opt-in for partial coverage.",
            ItemId = job.ItemId, TrackId = job.TrackId, TrackRevision = job.TrackRevision,
            Intent = job.Intent, Layout = job.Layout,
            SourceRevision = job.SourceRevision, BoundaryRevision = job.ExpectedBoundaryRevision,
            ProfileId = job.ProfileId, ModelManifestDigest = job.ExpectedModelManifestDigest,
            InputHdr = job.SourceHdr, InputColorTransfer = job.SourceColorTransfer, InputToneMap = job.InputToneMap,
            SelectedScenes = selected.ToList(), Coverage = coverage, SupportedRanges = supported,
            WorkerUnresolvedRanges = details.SelectMany(detail => detail.WorkerUnresolvedRanges).ToList(),
            UnresolvedRanges = unresolved, SceneDetails = details.ToList(),
            GeneratedKeyframes = supportedKeyframes
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var canonical = JsonNode.Parse(json)!.AsObject();
        canonical.Remove("resultRevision");
        result.ResultRevision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToJsonString()))).ToLowerInvariant();
        return result;
    }

    private static List<SceneIlluminationRange> SubtractUnresolved(IReadOnlyList<SceneIlluminationRange> supported,
        IReadOnlyList<SceneIlluminationRange> unresolved, IReadOnlyList<SceneIlluminationSelection> selected)
    {
        var result = new List<SceneIlluminationRange>();
        foreach (var scene in selected)
        {
            var supportRanges = supported.Where(range => range.StartMs < scene.EndMs && range.EndMs > scene.StartMs)
                .Select(range => (Start: Math.Max(scene.StartMs, range.StartMs), End: Math.Min(scene.EndMs, range.EndMs)));
            var blocked = unresolved.Where(range => range.StartMs < scene.EndMs && range.EndMs > scene.StartMs)
                .Select(range => (Start: Math.Max(scene.StartMs, range.StartMs), End: Math.Min(scene.EndMs, range.EndMs)))
                .OrderBy(range => range.Start).ToArray();
            foreach (var range in supportRanges)
            {
                var cursor = range.Start;
                foreach (var gap in blocked.Where(gap => gap.Start < range.End && gap.End > range.Start))
                {
                    if (gap.Start > cursor) result.Add(new SceneIlluminationRange
                        { StartMs = cursor, EndMs = Math.Min(gap.Start, range.End), Reason = "supported outside unresolved intervals" });
                    cursor = Math.Max(cursor, gap.End);
                    if (cursor >= range.End) break;
                }
                if (cursor < range.End) result.Add(new SceneIlluminationRange
                    { StartMs = cursor, EndMs = range.End, Reason = "supported outside unresolved intervals" });
            }
        }
        return result.OrderBy(range => range.StartMs).ThenBy(range => range.EndMs).ToList();
    }

    private static List<SceneIlluminationRange> NormalizeUnresolved(IEnumerable<SceneIlluminationRange> ranges,
        IReadOnlyList<SceneIlluminationSelection> selected)
    {
        var scoped = ranges.SelectMany(range => selected
                .Where(scene => range.StartMs < scene.EndMs && range.EndMs > scene.StartMs)
                .Select(scene => new SceneIlluminationRange
                {
                    StartMs = Math.Max(scene.StartMs, range.StartMs), EndMs = Math.Min(scene.EndMs, range.EndMs), Reason = range.Reason
                }))
            .Where(range => range.EndMs > range.StartMs)
            .OrderBy(range => range.StartMs).ThenBy(range => range.EndMs).ToArray();
        var merged = new List<SceneIlluminationRange>();
        foreach (var range in scoped)
        {
            var previous = merged.LastOrDefault();
            if (previous == null || range.StartMs >= previous.EndMs)
            {
                merged.Add(range);
                continue;
            }
            previous.EndMs = Math.Max(previous.EndMs, range.EndMs);
            if (!previous.Reason.Split("; ", StringSplitOptions.RemoveEmptyEntries).Contains(range.Reason, StringComparer.Ordinal))
                previous.Reason += "; " + range.Reason;
        }
        return merged;
    }

    private static bool Covers(long startMs, long endMs, IReadOnlyList<SceneIlluminationRange> ranges)
    {
        var cursor = startMs;
        foreach (var range in ranges)
        {
            if (range.StartMs > cursor) return false;
            if (range.EndMs > cursor) cursor = range.EndMs;
        }
        return cursor >= endMs;
    }
}
