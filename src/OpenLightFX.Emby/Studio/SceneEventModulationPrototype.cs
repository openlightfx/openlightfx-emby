namespace OpenLightFX.Emby.Studio;

/// <summary>ILLUM-004 uncalibrated event modulation over an explicit unmodulated hold baseline.</summary>
public static class SceneEventModulationPrototype
{
    public const string Version = "uncalibrated-event-modulation-prototype-1";

    public static SceneModulatedBaseline Apply(SceneBoundarySnapshot boundaries,
        IReadOnlyList<SceneChannelHoldSegment> baseline, IReadOnlyList<SceneLinearModulationEvent> events)
    {
        ArgumentNullException.ThrowIfNull(boundaries);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(events);
        if (boundaries.DurationMs <= 0 || boundaries.BoundaryTimesMs is null)
            throw new ArgumentException("Positive duration and authoritative boundaries are required.", nameof(boundaries));
        var scenes = SceneIntervalPlanner.Plan(boundaries, 1).Windows
            .Select(w => (w.ProposedRangeStartMs, w.ProposedRangeEndMs)).ToArray();
        var holds = baseline.ToArray();
        if (holds.Any(x => x is null || string.IsNullOrWhiteSpace(x.ChannelId) || x.StartMs < 0 ||
            x.EndMs <= x.StartMs || x.EndMs > boundaries.DurationMs || !Valid(x.Value)))
            throw new ArgumentException("Baseline holds must have valid ranges, channels, and finite nonnegative radiance.", nameof(baseline));
        foreach (var channel in holds.GroupBy(x => x.ChannelId, StringComparer.Ordinal))
        {
            var ordered = channel.OrderBy(x => x.StartMs).ThenBy(x => x.EndMs).ToArray();
            for (var i = 1; i < ordered.Length; i++)
                if (ordered[i].StartMs < ordered[i - 1].EndMs)
                    throw new ArgumentException("Baseline ranges may not overlap within a channel.", nameof(baseline));
        }
        foreach (var hold in holds)
            if (!scenes.Any(s => hold.StartMs >= s.ProposedRangeStartMs && hold.EndMs <= s.ProposedRangeEndMs))
                throw new ArgumentException("Baseline holds cannot cross scene cuts.", nameof(baseline));
        var channelRanges = holds.GroupBy(x => x.ChannelId, StringComparer.Ordinal)
            .Select(g => g.Select(x => (x.StartMs, x.EndMs)).OrderBy(x => x.StartMs).ToArray()).ToArray();
        if (channelRanges.Length > 1 && channelRanges.Skip(1).Any(r => !r.SequenceEqual(channelRanges[0])))
            throw new ArgumentException("Every baseline channel must declare the same ranges, including gaps.", nameof(baseline));
        if (events.Any(x => x is null))
            throw new ArgumentException("Events cannot contain null entries.", nameof(events));
        var orderedEvents = events.OrderBy(x => x.StartMs).ThenBy(x => x.EndMs).ToArray();
        for (var i = 0; i < orderedEvents.Length; i++)
        {
            var e = orderedEvents[i];
            if (e is null || e.StartMs < 0 || e.EndMs <= e.StartMs || e.EndMs > boundaries.DurationMs ||
                !Valid(e.StartMultiplier) || !Valid(e.ExclusiveEndMultiplier))
                throw new ArgumentException("Events require valid half-open ranges and finite nonnegative endpoint multipliers.", nameof(events));
            if (i > 0 && e.StartMs < orderedEvents[i - 1].EndMs)
                throw new ArgumentException("Modulation events may not overlap.", nameof(events));
            if (!scenes.Any(s => e.StartMs >= s.ProposedRangeStartMs && e.EndMs <= s.ProposedRangeEndMs))
                throw new ArgumentException("Events cannot cross scene cuts.", nameof(events));
            if (!holds.Any(h => e.StartMs >= h.StartMs && e.EndMs <= h.EndMs))
                throw new ArgumentException("Each event must be wholly covered by one explicit baseline hold.", nameof(events));
        }

        var result = new List<SceneModulatedHold>();
        foreach (var hold in holds.OrderBy(x => x.StartMs).ThenBy(x => x.ChannelId, StringComparer.Ordinal))
        {
            var relevant = orderedEvents.Where(e => e.StartMs >= hold.StartMs && e.EndMs <= hold.EndMs).ToArray();
            var cursor = hold.StartMs;
            foreach (var e in relevant)
            {
                if (cursor < e.StartMs) result.Add(new(hold, cursor, e.StartMs, hold.Value, hold.Value, false));
                var start = Scale(hold.Value, e.StartMultiplier);
                var end = Scale(hold.Value, e.ExclusiveEndMultiplier);
                result.Add(new(hold, e.StartMs, e.EndMs, start, end, true));
                cursor = e.EndMs;
            }
            if (cursor < hold.EndMs) result.Add(new(hold, cursor, hold.EndMs, hold.Value, hold.Value, false));
        }
        return new SceneModulatedBaseline(Version, result);
    }

    private static bool Valid(LinearRgb x) => double.IsFinite(x.R) && double.IsFinite(x.G) && double.IsFinite(x.B) && x.R >= 0 && x.G >= 0 && x.B >= 0;
    private static bool Valid(double x) => double.IsFinite(x) && x >= 0;
    private static LinearRgb Scale(LinearRgb x, double n)
    {
        var value = new LinearRgb(x.R * n, x.G * n, x.B * n);
        if (!Valid(value)) throw new ArgumentException("Modulated radiance must remain finite and nonnegative.");
        return value;
    }
}

/// <summary>Caller-declared half-open event; ExclusiveEndMultiplier is the limiting value at EndMs.</summary>
public sealed record SceneLinearModulationEvent(long StartMs, long EndMs, double StartMultiplier, double ExclusiveEndMultiplier);

/// <summary>A typed output, not accepted as SceneChannelHoldSegment baseline, preventing repeat application.</summary>
public sealed record SceneModulatedBaseline(string Version, IReadOnlyList<SceneModulatedHold> Segments);
public sealed record SceneModulatedHold(SceneChannelHoldSegment Baseline, long StartMs, long EndMs,
    LinearRgb StartValue, LinearRgb ExclusiveEndValue, bool IsEventModulated);
