namespace OpenLightFX.Emby.Studio;

/// <summary>Unintegrated, uncalibrated ILLUM-004 scene-scoped temporal bake prototype.</summary>
public static class SceneTemporalBakePrototype
{
    public const string Version = "uncalibrated-scene-bake-prototype-1";

    /// <remarks>
    /// This prototype has no source, source-time-transform, profile, or boundary-snapshot identity
    /// input. It cannot determine whether same-shaped inputs or samples came from stale dependencies;
    /// callers must not treat it as stale-result validation or production acceptance.
    /// </remarks>
    public static SceneTemporalBakeResult Bake(SceneBoundarySnapshot boundaries, string layout,
        IReadOnlyList<SceneRadianceSample> samples, IReadOnlyList<SceneUnresolvedInterval>? unresolved = null)
    {
        ArgumentNullException.ThrowIfNull(boundaries);
        ArgumentNullException.ThrowIfNull(samples);
        if (boundaries.DurationMs <= 0 || boundaries.BoundaryTimesMs is null)
            throw new ArgumentException("A positive movie duration and authoritative boundaries are required.", nameof(boundaries));
        var plan = SceneIntervalPlanner.Plan(boundaries, 1);
        var scenes = plan.Windows.Select(w => (w.ProposedRangeStartMs, w.ProposedRangeEndMs)).ToArray();
        var declared = layout switch
        {
            "LAYOUT_AMBIENT" => new[] { "ambient" },
            "LAYOUT_2_0" => new[] { "left", "right" },
            "LAYOUT_3_0" => new[] { "left", "center", "right" },
            "LAYOUT_5_0" => new[] { "left", "center", "right", "surround-left", "surround-right" },
            _ => throw new ArgumentException("Unsupported channel layout.", nameof(layout))
        };
        var ordered = samples.OrderBy(s => s?.ApplicableStartMs ?? long.MinValue).ThenBy(s => s?.ApplicableEndMs ?? long.MinValue).ToArray();
        long previousEnd = -1;
        var observationTimes = new HashSet<long>();
        foreach (var sample in ordered)
        {
            if (sample is null || sample.Map is null || sample.ObservationTimeMs < 0 || sample.ApplicableStartMs < 0 ||
                sample.ApplicableEndMs <= sample.ApplicableStartMs || sample.ApplicableEndMs > boundaries.DurationMs ||
                sample.ApplicableStartMs < previousEnd)
                throw new ArgumentException("Samples must have valid, non-overlapping in-movie applicability ranges and observation times.", nameof(samples));
            previousEnd = sample.ApplicableEndMs;
            if (!observationTimes.Add(sample.ObservationTimeMs))
                throw new ArgumentException("Duplicate observation timestamps are not permitted.", nameof(samples));
            var owner = scenes.FirstOrDefault(s => sample.ApplicableStartMs >= s.ProposedRangeStartMs && sample.ApplicableEndMs <= s.ProposedRangeEndMs);
            if (owner == default || sample.ObservationTimeMs < owner.ProposedRangeStartMs || sample.ObservationTimeMs >= owner.ProposedRangeEndMs)
                throw new ArgumentException("A sample and its explicit applicability range must lie wholly within one authoritative scene; observations at a cut belong to the following scene.", nameof(samples));
        }
        var gaps = new List<SceneBakeGap>();
        foreach (var scene in scenes)
        {
            var cursor = scene.ProposedRangeStartMs;
            foreach (var s in ordered.Where(x => x.ApplicableStartMs < scene.ProposedRangeEndMs && x.ApplicableEndMs > scene.ProposedRangeStartMs))
            {
                if (cursor < s.ApplicableStartMs) gaps.Add(new(cursor, s.ApplicableStartMs, "no-applicable-sample"));
                cursor = s.ApplicableEndMs;
            }
            if (cursor < scene.ProposedRangeEndMs) gaps.Add(new(cursor, scene.ProposedRangeEndMs, "no-applicable-sample"));
        }
        var unresolvedRanges = unresolved?.ToArray() ?? Array.Empty<SceneUnresolvedInterval>();
        foreach (var item in unresolvedRanges)
            if (item is null || item.StartMs < 0 || item.EndMs <= item.StartMs || item.EndMs > boundaries.DurationMs || string.IsNullOrWhiteSpace(item.Reason) ||
                !scenes.Any(s => item.StartMs >= s.ProposedRangeStartMs && item.EndMs <= s.ProposedRangeEndMs))
                throw new ArgumentException("Unresolved intervals must be valid and contained within one scene.", nameof(unresolved));
        var segments = new List<SceneChannelHoldSegment>();
        foreach (var sample in ordered)
        {
            var projected = CanonicalRadianceProjector.Project(layout, sample.Map);
            foreach (var channel in declared)
            {
                if (!projected.TryGetValue(channel, out var value) || !double.IsFinite(value.R) || !double.IsFinite(value.G) || !double.IsFinite(value.B))
                    throw new ArgumentException("Projected channel values must be finite.", nameof(samples));
                segments.Add(new(sample.ObservationTimeMs, sample.ApplicableStartMs, sample.ApplicableEndMs, channel, value));
            }
        }
        return new(Version, layout, segments, gaps, unresolvedRanges);
    }
}

/// <summary>Observation time and applicability are separate; applicability is never inferred.</summary>
public sealed record SceneRadianceSample(long ObservationTimeMs, long ApplicableStartMs, long ApplicableEndMs, EquirectangularRadianceMap Map);
public sealed record SceneChannelHoldSegment(long ObservationTimeMs, long StartMs, long EndMs, string ChannelId, LinearRgb Value);
public sealed record SceneBakeGap(long StartMs, long EndMs, string Reason);
public sealed record SceneUnresolvedInterval(long StartMs, long EndMs, string Reason);
public sealed record SceneTemporalBakeResult(string Version, string Layout, IReadOnlyList<SceneChannelHoldSegment> Segments,
    IReadOnlyList<SceneBakeGap> Gaps, IReadOnlyList<SceneUnresolvedInterval> UnresolvedIntervals);
