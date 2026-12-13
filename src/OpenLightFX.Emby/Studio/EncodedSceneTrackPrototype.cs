namespace OpenLightFX.Emby.Studio;

using Google.Protobuf;
using Openlightfx;
using OpenLightFX.Emby.Services;

/// <summary>Internal, unintegrated representation of caller-encoded display states; not a projector or safety check.</summary>
internal static class EncodedSceneTrackPrototype
{
    /// <param name="callerDeclaresCompleteCoverage">Caller assertion that supplied states cover the whole timeline with no unresolved ranges; it is not independently verified.</param>
    internal static LightFXTrack Create(long durationMs, string layout, IReadOnlyList<long> cuts,
        IReadOnlyList<EncodedSceneChannel> channels, bool callerDeclaresCompleteCoverage = false)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        ArgumentNullException.ThrowIfNull(channels);
        if (!callerDeclaresCompleteCoverage)
            throw new ArgumentException("Caller must explicitly declare complete, resolved temporal coverage.", nameof(callerDeclaresCompleteCoverage));
        if (channels.Any(c => c is null)) throw new ArgumentException("Null channels are not permitted.", nameof(channels));
        if (durationMs <= 0) throw new ArgumentOutOfRangeException(nameof(durationMs));
        var declared = layout switch
        {
            "LAYOUT_AMBIENT" => new[] { "ambient" }, "LAYOUT_2_0" => new[] { "left", "right" },
            "LAYOUT_3_0" => new[] { "left", "center", "right" },
            "LAYOUT_5_0" => new[] { "left", "center", "right", "surround-left", "surround-right" },
            _ => throw new ArgumentException("Unsupported layout.", nameof(layout))
        };
        if (!cuts.SequenceEqual(cuts.OrderBy(x => x)) || cuts.Any(c => c <= 0 || c >= durationMs) || cuts.Distinct().Count() != cuts.Count)
            throw new ArgumentException("Cuts must be unique, ordered, and inside the duration.", nameof(cuts));
        if (!declared.OrderBy(x => x).SequenceEqual(channels.Select(c => c.ChannelId).OrderBy(x => x)) )
            throw new ArgumentException("Exactly one input per declared layout channel is required.", nameof(channels));
        var track = new LightFXTrack { Version = 1, Metadata = new TrackMetadata { DurationMs = (ulong)durationMs, ChannelLayout = layout } };
        foreach (var channel in channels)
        {
            if (string.IsNullOrWhiteSpace(channel.ChannelId) || channel.States is null || channel.States.Count == 0) throw new ArgumentException("Channels and states are required.");
            if (channel.States.Any(s => s is null)) throw new ArgumentException("Null states are not permitted.");
            var hint = channel.ChannelId switch { "left" => "SPATIAL_LEFT", "right" => "SPATIAL_RIGHT", "center" => "SPATIAL_CENTER", "surround-left" => "SPATIAL_SURROUND_LEFT", "surround-right" => "SPATIAL_SURROUND_RIGHT", "ambient" => "SPATIAL_AMBIENT", _ => throw new ArgumentException("Channel id does not identify a declared position.") };
            track.Channels.Add(new Channel { Id = channel.ChannelId, DisplayName = channel.ChannelId, SpatialHint = hint });
            long previous = -1;
            var states = channel.States.OrderBy(s => s.TimestampMs).ToArray();
            if (!states.SequenceEqual(channel.States)) throw new ArgumentException("States must be supplied in timestamp order.");
            if (states[0].TimestampMs != 0 || states[^1].TimestampMs != durationMs || cuts.Any(c => !states.Any(s => s.TimestampMs == c && (s.IsEventEdge || s.IsManualBoundary))))
                throw new ArgumentException("Caller-declared coverage requires boundary states and explicitly defined cuts.");
            if (states.Any(s => s.IsEventEdge && s.IsManualBoundary)) throw new ArgumentException("Event/manual timestamp collisions are rejected.");
            // Validate every caller-supplied state before optimization. Otherwise reduction
            // could erase malformed input and make the result appear valid.
            long latestHardCut = 0;
            foreach (var state in states)
            {
                if (state.TimestampMs < 0 || state.TimestampMs > durationMs || state.TimestampMs <= previous || state.R > 255 || state.G > 255 || state.B > 255 || state.Brightness > 100 || state.Interpolation is not (InterpolationMode.Step or InterpolationMode.Linear))
                    throw new ArgumentException("State timestamp, RGB/brightness, or explicit interpolation is invalid.");
                var isHardCut = cuts.Contains(state.TimestampMs);
                if (isHardCut && (!state.IsEventEdge && !state.IsManualBoundary || state.Interpolation != InterpolationMode.Step || state.TransitionMs != 0))
                    throw new ArgumentException("A hard cut requires a marked STEP state with zero transition duration.");
                if (state.TransitionMs > state.TimestampMs)
                    throw new ArgumentException("A transition may not start before movie time zero.");
                var transitionStart = state.TimestampMs - state.TransitionMs;
                if (state.TransitionMs > 0 && transitionStart < latestHardCut)
                    throw new ArgumentException("A transition may not start before the latest hard cut.");
                if (isHardCut) latestHardCut = state.TimestampMs;
                previous = state.TimestampMs;
            }
            var reducedStates = RemoveExactRedundancies(states, cuts, durationMs);
            foreach (var state in reducedStates)
                track.Keyframes.Add(new Keyframe { Id = $"{channel.ChannelId}-{state.TimestampMs}", ChannelId = channel.ChannelId,
                    TimestampMs = (ulong)state.TimestampMs, ColorMode = ColorMode.Rgb, Color = new RGBColor { R = state.R, G = state.G, B = state.B },
                    Brightness = state.Brightness, PowerOn = true, TransitionMs = state.TransitionMs,
                    Interpolation = state.Interpolation });
        }
        var parsed = new TrackParser().ParseBytes(track.ToByteArray(), "in-memory.lightfx");
        if (!parsed.IsValid) throw new ArgumentException("Generated v1 track failed validation: " + string.Join("; ", parsed.ValidationErrors));
        return parsed.Track;
    }

    // Only collapse a run of identical encoded display states. Requiring the candidate,
    // its predecessor, and successor to agree makes both the candidate's incoming
    // transition and the successor's transition (even if it starts early) unchanged.
    // Marked states, cuts, and the explicit coverage endpoints are never removed.
    private static EncodedSceneState[] RemoveExactRedundancies(EncodedSceneState[] states, IReadOnlyList<long> cuts, long durationMs)
    {
        var result = new List<EncodedSceneState>(states.Length);
        foreach (var state in states)
        {
            result.Add(state);
            while (result.Count >= 3)
            {
                int i = result.Count - 2;
                var previous = result[i - 1];
                var candidate = result[i];
                var next = result[i + 1];
                if (candidate.TimestampMs == 0 || candidate.TimestampMs == durationMs || cuts.Contains(candidate.TimestampMs) ||
                    candidate.IsEventEdge || candidate.IsManualBoundary || candidate.TransitionMs != 0 || !SameDisplayState(previous, candidate) || !SameDisplayState(candidate, next))
                    break;
                result.RemoveAt(i);
            }
        }
        return result.ToArray();
    }

    private static bool SameDisplayState(EncodedSceneState a, EncodedSceneState b) =>
        a.R == b.R && a.G == b.G && a.B == b.B && a.Brightness == b.Brightness;
}

internal sealed record EncodedSceneChannel(string ChannelId, IReadOnlyList<EncodedSceneState> States);
internal sealed record EncodedSceneState(long TimestampMs, uint R, uint G, uint B, uint Brightness,
    InterpolationMode Interpolation, uint TransitionMs = 0, bool IsEventEdge = false, bool IsManualBoundary = false);
