using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenLightFX.Emby.Studio;

[DataContract]
public sealed class SceneIlluminationReviewDraft
{
    [DataMember(Name = "reviewState")] public string ReviewState { get; set; } = "scene-evidence";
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
    [DataMember(Name = "artifactSha256")] public string ArtifactSha256 { get; set; } = "";
    [DataMember(Name = "projectionVersion")] public string ProjectionVersion { get; set; } = "";
    [DataMember(Name = "bakeVersion")] public string BakeVersion { get; set; } = "";
    [DataMember(Name = "selectionReason")] public string SelectionReason { get; set; } = "";
    [DataMember(Name = "workerApplicabilityRange")] public SceneIlluminationSelection WorkerApplicabilityRange { get; set; } = new(0, 0);
    [DataMember(Name = "selectedScenes")] public List<SceneIlluminationSelection> SelectedScenes { get; set; } = new();
    [DataMember(Name = "supportedRangesMs")] public List<SceneIlluminationRange> SupportedRanges { get; set; } = new();
    [DataMember(Name = "observedRangesMs")] public List<SceneIlluminationRange> ObservedRanges { get; set; } = new();
    [DataMember(Name = "workerUnresolvedRangesMs")] public List<SceneIlluminationRange> WorkerUnresolvedRanges { get; set; } = new();
    [DataMember(Name = "applicabilityPolicy")] public string ApplicabilityPolicy { get; set; } = "observed-points-only";
    [DataMember(Name = "coverage")] public List<SceneIlluminationCoverage> Coverage { get; set; } = new();
    [DataMember(Name = "unresolvedRanges")] public List<SceneIlluminationRange> UnresolvedRanges { get; set; } = new();
    [DataMember(Name = "globalDirectionCoverage")] public List<bool> GlobalDirectionCoverage { get; set; } = new();
    [DataMember(Name = "globalChannelCoverage")] public List<bool> GlobalChannelCoverage { get; set; } = new();
    [DataMember(Name = "inputTransforms")] public List<SceneIlluminationInputTransformDto> InputTransforms { get; set; } = new();
    [DataMember(Name = "provenance")] public SceneIlluminationProvenanceDto Provenance { get; set; } = new();
    [DataMember(Name = "generatedKeyframes")] public List<StudioGeneratedKeyframe> GeneratedKeyframes { get; set; } = new();
    [DataMember(Name = "channelSamples")] public List<SceneIlluminationDraftSegment> ChannelSamples { get; set; } = new();
    [DataMember(Name = "resultRevision")] public string ResultRevision { get; set; } = "";
}

[DataContract]
public sealed class SceneIlluminationCoverage
{
    [DataMember(Name = "startMs")] public long StartMs { get; set; }
    [DataMember(Name = "endMs")] public long EndMs { get; set; }
    [DataMember(Name = "status")] public string Status { get; set; } = "partial";
    [DataMember(Name = "reason")] public string Reason { get; set; } = "";
}

[DataContract]
public sealed class SceneIlluminationRange
{
    [DataMember(Name = "startMs")] public long StartMs { get; set; }
    [DataMember(Name = "endMs")] public long EndMs { get; set; }
    [DataMember(Name = "reason")] public string Reason { get; set; } = "";
}

[DataContract]
public sealed class SceneIlluminationInputTransformDto
{
    [DataMember(Name = "inputWidth")] public int InputWidth { get; set; }
    [DataMember(Name = "inputHeight")] public int InputHeight { get; set; }
    [DataMember(Name = "decodeWidth")] public int DecodeWidth { get; set; }
    [DataMember(Name = "decodeHeight")] public int DecodeHeight { get; set; }
    [DataMember(Name = "contentWidth")] public int ContentWidth { get; set; }
    [DataMember(Name = "contentHeight")] public int ContentHeight { get; set; }
    [DataMember(Name = "padLeft")] public int PadLeft { get; set; }
    [DataMember(Name = "padRight")] public int PadRight { get; set; }
    [DataMember(Name = "padTop")] public int PadTop { get; set; }
    [DataMember(Name = "padBottom")] public int PadBottom { get; set; }
    [DataMember(Name = "modelWidth")] public int ModelWidth { get; set; }
    [DataMember(Name = "modelHeight")] public int ModelHeight { get; set; }
    [DataMember(Name = "scaleX")] public double ScaleX { get; set; }
    [DataMember(Name = "scaleY")] public double ScaleY { get; set; }
    [DataMember(Name = "decodeScaleX")] public double DecodeScaleX { get; set; }
    [DataMember(Name = "decodeScaleY")] public double DecodeScaleY { get; set; }
    [DataMember(Name = "modelScaleX")] public double ModelScaleX { get; set; }
    [DataMember(Name = "modelScaleY")] public double ModelScaleY { get; set; }
    [DataMember(Name = "method")] public string Method { get; set; } = "";
}

[DataContract]
public sealed class SceneIlluminationProvenanceDto
{
    [DataMember(Name = "upstream")] public string Upstream { get; set; } = "";
    [DataMember(Name = "moge")] public string Moge { get; set; } = "";
    [DataMember(Name = "exposuresEV")] public List<int> ExposuresEv { get; set; } = new();
    [DataMember(Name = "steps")] public int Steps { get; set; }
    [DataMember(Name = "sphereTypes")] public List<string> SphereTypes { get; set; } = new();
    [DataMember(Name = "temporalPaddingFrames")] public int TemporalPaddingFrames { get; set; }
    [DataMember(Name = "reconstruction")] public string Reconstruction { get; set; } = "";
}

[DataContract]
public sealed class SceneIlluminationDraftSegment
{
    [DataMember(Name = "observationTimeMs")] public long ObservationTimeMs { get; set; }
    [DataMember(Name = "startMs")] public long StartMs { get; set; }
    [DataMember(Name = "endMs")] public long EndMs { get; set; }
    [DataMember(Name = "channelId")] public string ChannelId { get; set; } = "";
    [DataMember(Name = "linearRadiance")] public SceneIlluminationRgb LinearRadiance { get; set; } = new();
    [DataMember(Name = "directionalCoverageFraction")] public double DirectionalCoverageFraction { get; set; }
    [DataMember(Name = "coverageStatus")] public string CoverageStatus { get; set; } = "partial";
    [DataMember(Name = "directionCoverage")] public List<bool> DirectionCoverage { get; set; } = new();
    [DataMember(Name = "channelCoverage")] public List<bool> ChannelCoverage { get; set; } = new();
    [DataMember(Name = "geometryValidFraction")] public double GeometryValidFraction { get; set; }
    [DataMember(Name = "visibleProbeFraction")] public double VisibleProbeFraction { get; set; }
}

[DataContract]
public sealed class SceneIlluminationRgb
{
    [DataMember(Name = "r")] public double R { get; set; }
    [DataMember(Name = "g")] public double G { get; set; }
    [DataMember(Name = "b")] public double B { get; set; }
}

public static class SceneIlluminationReviewDraftBuilder
{
    private const double StableProjectedRelativeTolerance = 0.1;

    public static SceneIlluminationReviewDraft Build(string itemId, string trackId, string trackRevision,
        string intent, string layout, SceneBoundarySnapshot boundaries,
        string sourceRevision, string boundaryRevision, string profileId, bool inputHdr, string inputColorTransfer,
        string inputToneMap, SceneIlluminationValidatedArtifact artifact, SceneIlluminationSelection selection,
        SceneIlluminationSelection workerApplicabilityRange, string selectionReason)
    {
        if (selection.StartMs < 0 || selection.EndMs <= selection.StartMs || selection.EndMs > boundaries.DurationMs
            || workerApplicabilityRange.StartMs < selection.StartMs || workerApplicabilityRange.EndMs > selection.EndMs
            || workerApplicabilityRange.EndMs <= workerApplicabilityRange.StartMs
            || artifact.SupportedRanges.Any(range => range.StartMs < workerApplicabilityRange.StartMs || range.EndMs > workerApplicabilityRange.EndMs)
            || artifact.UnresolvedRanges.Any(range => range.StartMs < workerApplicabilityRange.StartMs || range.EndMs > workerApplicabilityRange.EndMs))
            throw new InvalidDataException("Validated worker temporal coverage escapes the selected scene scope.");
        var stableEvidence = selectionReason.StartsWith("stable-low-resolution-state-window", StringComparison.Ordinal);
        var stableModelOutput = stableEvidence && artifact.Samples.Count > 1 && IsStableProjection(layout, artifact.Samples);
        var applicabilityPolicy = stableModelOutput
            ? "low-resolution-stable-span+projected-relative-spread<=0.1;v1"
            : "observed-frame-holds-max42ms;v1";
        var representativeSamples = stableModelOutput
            ? new[] { CombineStableSamples(artifact.Samples) }
            : artifact.Samples.ToArray();
        var applyStartMs = stableModelOutput ? workerApplicabilityRange.StartMs : selection.StartMs;
        var applyEndMs = stableModelOutput ? workerApplicabilityRange.EndMs : selection.EndMs;
        var bakeSamples = stableModelOutput
            ? new[]
            {
                new SceneRadianceSample(representativeSamples[0].TimestampMs - selection.StartMs,
                    applyStartMs - selection.StartMs, applyEndMs - selection.StartMs,
                    new EquirectangularRadianceMap(artifact.Width, artifact.Height, representativeSamples[0].Pixels))
            }
            : representativeSamples.Select((sample, index) =>
            {
                // A decoded frame is presented until the next consecutive 24-fps
                // observation. Do not extrapolate across a gap, beyond the final
                // observation, or outside this worker's applicability scope.
                var next = index + 1 < representativeSamples.Length ? representativeSamples[index + 1].TimestampMs : sample.TimestampMs;
                var end = next > sample.TimestampMs && next - sample.TimestampMs <= 42
                    ? next : sample.TimestampMs + 1;
                end = Math.Min(end, workerApplicabilityRange.EndMs);
                return new SceneRadianceSample(sample.TimestampMs - selection.StartMs,
                    sample.TimestampMs - selection.StartMs, end - selection.StartMs,
                    new EquirectangularRadianceMap(sample.Width, sample.Height, sample.Pixels));
            }).ToArray();
        var scopeDuration = selection.EndMs - selection.StartMs;
        var scopeBoundaries = new SceneBoundarySnapshot(scopeDuration, Array.Empty<long>());
        var baked = SceneTemporalBakePrototype.Bake(scopeBoundaries, layout, bakeSamples);
        var bakedUnresolved = baked.Gaps.Select(gap => new SceneIlluminationRange
        {
            StartMs = gap.StartMs + selection.StartMs, EndMs = gap.EndMs + selection.StartMs, Reason = gap.Reason
        }).ToArray();
        var fullMap = new EquirectangularRadianceMap(artifact.Width, artifact.Height,
            Enumerable.Repeat(new LinearRgb(1, 1, 1), artifact.Width * artifact.Height).ToArray());
        var fullChannelCoverage = CanonicalRadianceProjector.Project(layout, fullMap);
        var masksByTimestamp = representativeSamples.ToDictionary(sample => sample.TimestampMs,
            sample => ProjectCoverageFractions(layout, sample));
        var segments = baked.Segments.Select(segment =>
        {
            var absoluteObservationTime = segment.ObservationTimeMs + selection.StartMs;
            var sample = representativeSamples.First(value => value.TimestampMs == absoluteObservationTime);
            var fractions = masksByTimestamp[absoluteObservationTime];
            var denominator = fullChannelCoverage[segment.ChannelId].R;
            var coverageFraction = denominator <= 0 ? 0 : Math.Clamp(fractions[segment.ChannelId] / denominator, 0, 1);
            return new SceneIlluminationDraftSegment
            {
                ObservationTimeMs = absoluteObservationTime,
                StartMs = segment.StartMs + selection.StartMs, EndMs = segment.EndMs + selection.StartMs,
                ChannelId = segment.ChannelId,
                LinearRadiance = new SceneIlluminationRgb { R = segment.Value.R, G = segment.Value.G, B = segment.Value.B },
                DirectionalCoverageFraction = coverageFraction,
                CoverageStatus = coverageFraction >= 0.999999 ? "covered" : "partial",
                // Coverage was validated above and is summarized numerically for each
                // projected channel. Do not duplicate the complete mask for every lane
                // and every frame in a whole-movie job.
                GeometryValidFraction = sample.GeometryValidFraction, VisibleProbeFraction = sample.VisibleProbeFraction
            };
        }).ToList();
        var unresolved = bakedUnresolved.ToList();
        foreach (var segment in segments.Where(segment => segment.DirectionalCoverageFraction < 0.999999))
            unresolved.Add(new SceneIlluminationRange
            {
                StartMs = segment.StartMs, EndMs = segment.EndMs,
                Reason = $"Directional support for {segment.ChannelId} is incomplete ({segment.DirectionalCoverageFraction:P1} weighted sphere coverage)."
            });
        foreach (var sample in representativeSamples.Where(sample => sample.GeometryValidFraction < 0.1 || sample.VisibleProbeFraction < 0.1))
            unresolved.Add(new SceneIlluminationRange
            {
                StartMs = sample.TimestampMs, EndMs = Math.Min(selection.EndMs, sample.TimestampMs + 1),
                Reason = "Worker-reported geometry/probe coverage is below the plugin's explicit 10% review threshold."
            });
        var draft = new SceneIlluminationReviewDraft
        {
            ReviewState = "scene-evidence", ApplyAllowed = false, ApplyEligible = false,
            PartialOptInRequired = unresolved.Count > 0,
            Warning = "Directional radiance is projected from genuine worker samples. Stable holds extend only inside low-resolution stable spans after the worker sequence passes the consistency test; otherwise consecutive observations hold only until the next frame, with no extrapolation across gaps. Unsupported scene portions and directional gaps remain unresolved. Partial coverage requires explicit opt-in and range-bounded merge.",
            ItemId = itemId, TrackId = trackId, TrackRevision = trackRevision, Intent = intent, Layout = layout,
            SourceRevision = sourceRevision, BoundaryRevision = boundaryRevision, ProfileId = profileId,
            ModelManifestDigest = artifact.ModelManifestDigest, InputHdr = inputHdr,
            InputColorTransfer = inputColorTransfer, InputToneMap = inputToneMap, ArtifactSha256 = artifact.ArtifactSha256,
            ProjectionVersion = CanonicalRadianceProjector.Version, BakeVersion = baked.Version,
            SelectionReason = selectionReason, WorkerApplicabilityRange = workerApplicabilityRange,
            SelectedScenes = new List<SceneIlluminationSelection> { selection },
            ApplicabilityPolicy = applicabilityPolicy,
            SupportedRanges = stableModelOutput
                ? new List<SceneIlluminationRange> { new() { StartMs = applyStartMs, EndMs = applyEndMs, Reason = applicabilityPolicy } }
                : bakeSamples.Select(sample => new SceneIlluminationRange
                {
                    StartMs = sample.ApplicableStartMs + selection.StartMs,
                    EndMs = sample.ApplicableEndMs + selection.StartMs,
                    Reason = applicabilityPolicy
                }).ToList(),
            ObservedRanges = artifact.SupportedRanges.Select(range => new SceneIlluminationRange
            {
                StartMs = range.StartMs, EndMs = range.EndMs, Reason = "worker-observed-one-millisecond-point"
            }).ToList(),
            WorkerUnresolvedRanges = artifact.UnresolvedRanges.Select(range => new SceneIlluminationRange
            {
                StartMs = range.StartMs, EndMs = range.EndMs, Reason = "worker-reports this interval as unsupported by observations"
            }).ToList(),
            Coverage = new List<SceneIlluminationCoverage>
            {
                new() { StartMs = selection.StartMs, EndMs = selection.EndMs,
                    Status = unresolved.Count == 0 ? "covered" : "partial",
                    Reason = unresolved.Count == 0
                        ? "Evidence-supported plugin applicability and projected direction masks cover this selected scope; worker observation gaps remain listed separately."
                        : "Only consecutive observed-frame holds or evidence-supported spans are available; temporal and directional gaps remain unresolved." }
            },
            UnresolvedRanges = unresolved,
            GlobalDirectionCoverage = artifact.Coverage.ToList(), GlobalChannelCoverage = artifact.ChannelCoverage.ToList(),
            InputTransforms = artifact.InputTransforms.Select(transform => new SceneIlluminationInputTransformDto
            {
                InputWidth = transform.InputWidth, InputHeight = transform.InputHeight, DecodeWidth = transform.DecodeWidth,
                DecodeHeight = transform.DecodeHeight, ContentWidth = transform.ContentWidth, ContentHeight = transform.ContentHeight,
                PadLeft = transform.PadLeft, PadRight = transform.PadRight, PadTop = transform.PadTop, PadBottom = transform.PadBottom,
                ModelWidth = transform.ModelWidth, ModelHeight = transform.ModelHeight,
                ScaleX = transform.ScaleX, ScaleY = transform.ScaleY, DecodeScaleX = transform.DecodeScaleX,
                DecodeScaleY = transform.DecodeScaleY, ModelScaleX = transform.ModelScaleX, ModelScaleY = transform.ModelScaleY,
                Method = transform.Method
            }).ToList(),
            Provenance = new SceneIlluminationProvenanceDto
            {
                Upstream = artifact.Provenance.Upstream, Moge = artifact.Provenance.Moge,
                ExposuresEv = artifact.Provenance.ExposuresEv.ToList(), Steps = artifact.Provenance.Steps,
                SphereTypes = artifact.Provenance.SphereTypes.ToList(), TemporalPaddingFrames = artifact.Provenance.TemporalPaddingFrames,
                Reconstruction = artifact.Provenance.Reconstruction
            },
            GeneratedKeyframes = segments.Select(segment => ToReviewKeyframe(itemId, trackId, segment)).ToList(),
            ChannelSamples = segments
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(draft, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var canonical = JsonNode.Parse(json)!.AsObject();
        canonical.Remove("resultRevision");
        draft.ResultRevision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToJsonString()))).ToLowerInvariant();
        return draft;
    }

    private static bool IsStableProjection(string layout, IReadOnlyList<SceneIlluminationValidatedSample> samples)
    {
        var first = samples[0];
        if (samples.Any(sample => !sample.DirectionCoverage.SequenceEqual(first.DirectionCoverage)
            || !sample.ChannelCoverage.SequenceEqual(first.ChannelCoverage))) return false;
        var projected = samples.Select(sample => CanonicalRadianceProjector.Project(layout,
            new EquirectangularRadianceMap(sample.Width, sample.Height, sample.Pixels))).ToArray();
        var channels = projected[0].Keys;
        foreach (var channel in channels)
        {
            foreach (var component in new Func<LinearRgb, double>[] { value => value.R, value => value.G, value => value.B })
            {
                var values = projected.Select(frame => component(frame[channel])).ToArray();
                var scale = Math.Max(0.01, values.Select(value => Math.Abs(value)).Max());
                if (values.Max() - values.Min() > scale * StableProjectedRelativeTolerance) return false;
            }
        }
        return true;
    }

    private static SceneIlluminationValidatedSample CombineStableSamples(IReadOnlyList<SceneIlluminationValidatedSample> samples)
    {
        var first = samples[0];
        var componentCount = first.Width * first.Height * 3;
        var channelCoverage = new bool[componentCount];
        var directionCoverage = new bool[first.Width * first.Height];
        var pixels = new LinearRgb[first.Width * first.Height];
        for (var index = 0; index < componentCount; index++)
            channelCoverage[index] = samples.All(sample => sample.ChannelCoverage[index]);
        for (var direction = 0; direction < directionCoverage.Length; direction++)
        {
            directionCoverage[direction] = channelCoverage.Skip(direction * 3).Take(3).Any(covered => covered);
            double Component(int channel)
            {
                if (!channelCoverage[direction * 3 + channel]) return 0;
                return Median(samples.Select(sample =>
                {
                    var rgb = sample.Pixels[direction];
                    return channel == 0 ? rgb.R : channel == 1 ? rgb.G : rgb.B;
                }));
            }
            pixels[direction] = new LinearRgb(Component(0), Component(1), Component(2));
        }
        return new SceneIlluminationValidatedSample(samples[samples.Count / 2].TimestampMs,
            first.Width, first.Height, pixels, directionCoverage, channelCoverage,
            samples.Min(sample => sample.GeometryValidFraction), samples.Min(sample => sample.VisibleProbeFraction));
    }

    private static double Median(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        return ordered.Length % 2 == 0 ? (ordered[ordered.Length / 2 - 1] + ordered[ordered.Length / 2]) / 2 : ordered[ordered.Length / 2];
    }

    private static IReadOnlyDictionary<string, double> ProjectCoverageFractions(string layout, SceneIlluminationValidatedSample sample)
    {
        var masks = new List<LinearRgb>[3];
        for (var channel = 0; channel < 3; channel++)
        {
            masks[channel] = new List<LinearRgb>(sample.Width * sample.Height);
            for (var direction = 0; direction < sample.Width * sample.Height; direction++)
            {
                var covered = sample.ChannelCoverage[direction * 3 + channel] ? 1d : 0d;
                masks[channel].Add(new LinearRgb(covered, covered, covered));
            }
        }
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var projected in masks.Select(mask => CanonicalRadianceProjector.Project(layout,
                     new EquirectangularRadianceMap(sample.Width, sample.Height, mask))))
            foreach (var pair in projected)
                result[pair.Key] = result.GetValueOrDefault(pair.Key) + pair.Value.R / 3;
        return result;
    }

    private static StudioGeneratedKeyframe ToReviewKeyframe(string itemId, string trackId, SceneIlluminationDraftSegment segment)
    {
        var radiance = segment.LinearRadiance;
        var luminance = Math.Max(0, 0.2126 * radiance.R + 0.7152 * radiance.G + 0.0722 * radiance.B);
        var brightness = (int)Math.Clamp(Math.Round(100 * luminance / (1 + luminance), MidpointRounding.AwayFromZero), 0, 100);
        var maximum = Math.Max(radiance.R, Math.Max(radiance.G, radiance.B));
        byte Encode(double value) => (byte)Math.Clamp(Math.Round(255 * LinearToSrgb(maximum <= 0 ? 0 : value / maximum)), 0, 255);
        var idHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{itemId}:{trackId}:{segment.ChannelId}:{segment.StartMs}"))).ToLowerInvariant()[..16];
        return new StudioGeneratedKeyframe
        {
            Id = "limo-review-" + idHash, ChannelId = segment.ChannelId, TimestampMs = segment.StartMs,
            R = Encode(radiance.R), G = Encode(radiance.G), B = Encode(radiance.B),
            Brightness = brightness, TransitionMs = 0, PowerOn = brightness > 0
        };
    }

    private static double LinearToSrgb(double value) => value <= 0.0031308 ? 12.92 * value : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055;
}
