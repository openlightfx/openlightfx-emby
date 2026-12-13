using Google.Protobuf;
using Openlightfx;
using OpenLightFX.Emby.Studio;
using OpenLightFX.Emby.Services;
using OpenLightFX.Emby.Engine;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>Representation only: caller-encoded RGB; no projection, calibration, or safety recomputation.</summary>
public sealed class EncodedSceneTrackPrototypeTests
{
    [Theory]
    [InlineData("LAYOUT_AMBIENT", "ambient")]
    [InlineData("LAYOUT_2_0", "left,right")]
    [InlineData("LAYOUT_3_0", "left,center,right")]
    [InlineData("LAYOUT_5_0", "left,center,right,surround-left,surround-right")]
    public void Creates_v1_and_roundtrips_declared_layout(string layout, string ids)
    {
        var channels = ids.Split(',').Select(id => new EncodedSceneChannel(id, new[] { State(0), State(100) })).ToArray();
        var track = EncodedSceneTrackPrototype.Create(100, layout, Array.Empty<long>(), channels, callerDeclaresCompleteCoverage: true);
        var parsed = new TrackParser().ParseBytes(track.ToByteArray(), "memory.lightfx");
        Assert.True(parsed.IsValid, string.Join(";", parsed.ValidationErrors));
        Assert.Equal(1u, LightFXTrack.Parser.ParseFrom(track.ToByteArray()).Version);
        Assert.Equal(ids.Split(','), parsed.Track.Channels.Select(c => c.Id));
    }

    [Fact]
    public void Cut_requires_explicit_state_and_edge_is_step_at_exact_cut()
    {
        var channel = new EncodedSceneChannel("ambient", new[] { State(0), State(50, edge: true, interpolation: InterpolationMode.Step), State(100) });
        var track = EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", new long[] { 50 }, new[] { channel }, callerDeclaresCompleteCoverage: true);
        var cut = Assert.Single(track.Keyframes, k => k.TimestampMs == 50);
        Assert.Equal(Openlightfx.InterpolationMode.Step, cut.Interpolation);
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", new long[] { 50 },
            new[] { new EncodedSceneChannel("ambient", new[] { State(0), State(50, edge: true, interpolation: InterpolationMode.Linear), State(100) }) }, callerDeclaresCompleteCoverage: true));
    }

    [Fact]
    public void Preserves_manual_and_event_endpoints_and_rejects_duplicate_or_invalid_state()
    {
        var track = EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(), new[] {
            new EncodedSceneChannel("ambient", new[] { State(0), State(20, edge: true), State(40, manual: true), State(60, edge: true), State(100) }) }, callerDeclaresCompleteCoverage: true);
        Assert.Equal(new ulong[] { 0, 20, 40, 60, 100 }, track.Keyframes.Select(k => k.TimestampMs));
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(), new[] {
            new EncodedSceneChannel("ambient", new[] { State(0), State(0) }) }, callerDeclaresCompleteCoverage: true));
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(), new[] {
            new EncodedSceneChannel("ambient", new[] { State(0), State(50, r: 256), State(100) }) }, callerDeclaresCompleteCoverage: true));
    }

    [Fact]
    public void Encoding_is_deterministic_and_unrepresented_empty_channel_is_rejected()
    {
        var input = new[] { new EncodedSceneChannel("ambient", new[] { State(0), State(100) }) };
        Assert.Equal(EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(), input, callerDeclaresCompleteCoverage: true).ToByteArray(),
            EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(), input, callerDeclaresCompleteCoverage: true).ToByteArray());
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(),
            new[] { new EncodedSceneChannel("ambient", Array.Empty<EncodedSceneState>()) }, callerDeclaresCompleteCoverage: true));
    }

    [Fact]
    public void Linear_fade_endpoint_and_step_cut_sample_with_playback_semantics()
    {
        var fade = new EncodedSceneChannel("ambient", new[] {
            State(0, r: 0), State(40, r: 0), State(60, edge: true, r: 100, transitionMs: 20), State(100, r: 100) });
        var baked = EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(), new[] { fade }, callerDeclaresCompleteCoverage: true);
        var keyframes = baked.Keyframes.ToArray();
        Assert.Equal(0d, InterpolationEngine.SampleChannel(keyframes, 39).R);
        Assert.InRange(InterpolationEngine.SampleChannel(keyframes, 50).R, 49d, 51d);
        Assert.Equal(100d, InterpolationEngine.SampleChannel(keyframes, 60).R);
        Assert.Equal(100d, InterpolationEngine.SampleChannel(keyframes, 61).R);

        var cutTrack = EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", new long[] { 50 }, new[] {
            new EncodedSceneChannel("ambient", new[] { State(0, r: 0), State(50, edge: true, r: 100, interpolation: InterpolationMode.Step), State(100, r: 100) }) }, callerDeclaresCompleteCoverage: true);
        var cutFrames = cutTrack.Keyframes.ToArray();
        Assert.Equal(0d, InterpolationEngine.SampleChannel(cutFrames, 49).R);
        Assert.Equal(100d, InterpolationEngine.SampleChannel(cutFrames, 50).R);
        Assert.Equal(100d, InterpolationEngine.SampleChannel(cutFrames, 51).R);
    }

    [Fact]
    public void Transition_starting_before_cut_is_rejected_to_preserve_cut_state()
    {
        var invalid = new EncodedSceneChannel("ambient", new[] {
            State(0, r: 0), State(50, edge: true, r: 40, interpolation: InterpolationMode.Step),
            State(60, edge: true, r: 100, transitionMs: 30), State(100, r: 100) });
        // SampleChannel before the cut still targets the cut keyframe. At the exact cut,
        // however, that cut becomes previous and the already-started next transition blends it away.
        var unsafeTrack = EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(),
            new[] { invalid }, callerDeclaresCompleteCoverage: true);
        var unsafeFrames = unsafeTrack.Keyframes.ToArray();
        Assert.Equal(0d, InterpolationEngine.SampleChannel(unsafeFrames, 49).R);
        Assert.InRange(InterpolationEngine.SampleChannel(unsafeFrames, 50).R, 79d, 81d);
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", new long[] { 50 },
            new[] { invalid }, callerDeclaresCompleteCoverage: true));
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(),
            new[] { new EncodedSceneChannel("ambient", new[] { State(0), State(20, transitionMs: 21), State(100) }) }, callerDeclaresCompleteCoverage: true));

        var valid = new EncodedSceneChannel("ambient", new[] {
            State(0, r: 0), State(50, edge: true, r: 40, interpolation: InterpolationMode.Step),
            State(60, edge: true, r: 100, transitionMs: 10), State(100, r: 100) });
        var baked = EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", new long[] { 50 },
            new[] { valid }, callerDeclaresCompleteCoverage: true);
        var frames = baked.Keyframes.ToArray();
        Assert.Equal(0d, InterpolationEngine.SampleChannel(frames, 49).R);
        Assert.Equal(40d, InterpolationEngine.SampleChannel(frames, 50).R);
        Assert.InRange(InterpolationEngine.SampleChannel(frames, 55).R, 69d, 71d);
        Assert.Equal(100d, InterpolationEngine.SampleChannel(frames, 60).R);
        Assert.Equal(100d, InterpolationEngine.SampleChannel(frames, 61).R);
    }

    [Fact]
    public void Removes_only_exact_interior_redundancy_and_preserves_samples_when_next_fade_starts_early()
    {
        var channel = new EncodedSceneChannel("ambient", new[] {
            State(0, r: 7), State(25, r: 7), State(50, r: 7), State(80, r: 90, transitionMs: 40), State(100, r: 90) });
        var reduced = EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(), new[] { channel }, callerDeclaresCompleteCoverage: true);
        Assert.Equal(new ulong[] { 0, 50, 80, 100 }, reduced.Keyframes.Select(k => k.TimestampMs));
        var unreduced = BuildReferenceFrames(channel);
        for (ulong t = 0; t <= 100; t++)
            Assert.Equal(InterpolationEngine.SampleChannel(unreduced, t), InterpolationEngine.SampleChannel(reduced.Keyframes.ToArray(), t));
        Assert.Equal(reduced.ToByteArray(), EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(), new[] { channel }, callerDeclaresCompleteCoverage: true).ToByteArray());
    }

    [Fact]
    public void Identical_states_around_markers_and_cuts_are_not_removed_and_multichannel_samples_match()
    {
        var channels = new[] {
            new EncodedSceneChannel("left", new[] { State(0, r: 3), State(20, r: 3, manual: true), State(40, r: 3), State(60, r: 3, edge: true, interpolation: InterpolationMode.Step), State(100, r: 3) }),
            new EncodedSceneChannel("right", new[] { State(0, r: 8), State(30, r: 8), State(60, r: 8, edge: true, interpolation: InterpolationMode.Step), State(100, r: 8) }) };
        var result = EncodedSceneTrackPrototype.Create(100, "LAYOUT_2_0", new long[] { 60 }, channels, callerDeclaresCompleteCoverage: true);
        Assert.Contains(result.Keyframes, k => k.TimestampMs == 20);
        Assert.Contains(result.Keyframes, k => k.TimestampMs == 60);
        foreach (var channel in channels)
        {
            var actual = result.Keyframes.Where(k => k.ChannelId == channel.ChannelId).ToArray();
            var original = BuildReferenceFrames(channel);
            for (ulong t = 0; t <= 100; t++)
                Assert.Equal(InterpolationEngine.SampleChannel(original, t), InterpolationEngine.SampleChannel(actual, t));
        }
    }

    private static Keyframe[] BuildReferenceFrames(EncodedSceneChannel channel) => channel.States.Select(s => new Keyframe {
        Id = $"{channel.ChannelId}-{s.TimestampMs}", ChannelId = channel.ChannelId, TimestampMs = (ulong)s.TimestampMs,
        ColorMode = ColorMode.Rgb, Color = new RGBColor { R = s.R, G = s.G, B = s.B }, Brightness = s.Brightness,
        PowerOn = true, TransitionMs = s.TransitionMs, Interpolation = s.Interpolation
    }).ToArray();

    [Fact]
    public void Invalid_redundant_input_is_rejected_before_reduction()
    {
        var unsupported = (InterpolationMode)999;
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(), new[] {
            new EncodedSceneChannel("ambient", new[] { State(0, r: 7), State(25, r: 7, interpolation: unsupported), State(100, r: 7) }) }, callerDeclaresCompleteCoverage: true));
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(), new[] {
            new EncodedSceneChannel("ambient", new[] { State(0, r: 7), State(25, r: 7, brightness: 101), State(100, r: 7) }) }, callerDeclaresCompleteCoverage: true));
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(), new[] {
            new EncodedSceneChannel("ambient", new[] { State(0, r: 7), State(25, r: 7, g: 256), State(100, r: 7) }) }, callerDeclaresCompleteCoverage: true));
    }

    [Fact]
    public void Null_entries_and_missing_coverage_assertion_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(),
            new EncodedSceneChannel[] { null! }, callerDeclaresCompleteCoverage: true));
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(),
            new[] { new EncodedSceneChannel("ambient", new EncodedSceneState[] { null! }) }, callerDeclaresCompleteCoverage: true));
        Assert.Throws<ArgumentException>(() => EncodedSceneTrackPrototype.Create(100, "LAYOUT_AMBIENT", Array.Empty<long>(),
            new[] { new EncodedSceneChannel("ambient", new[] { State(0), State(100) }) }));
    }

    private static EncodedSceneState State(long time, bool edge = false, bool manual = false, uint r = 1, uint g = 2, uint brightness = 50,
        InterpolationMode interpolation = InterpolationMode.Linear, uint transitionMs = 0) =>
        new(time, r, g, 3, brightness, interpolation, transitionMs, edge, manual);
}
