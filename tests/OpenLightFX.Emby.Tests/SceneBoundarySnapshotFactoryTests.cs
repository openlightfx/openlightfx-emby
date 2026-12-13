using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>ILLUM boundary bridge: consumes visible current markers only; no detection or identity claims.</summary>
public sealed class SceneBoundarySnapshotFactoryTests
{
    private static SceneCutSource Source() => new() { Path = "/proxy.mp4", Size = 42, MtimeUtc = "2025-01-01T00:00:00.0000000Z" };
    private static SceneCutDocument Ready(params SceneMarkerEntry[] markers) => new()
    {
        ItemId = "item", Source = Source(), DurationSeconds = 120,
        Detector = new SceneCutDetectorSettings(), Markers = markers.ToList()
    };

    [Fact]
    public void Uses_live_duration_and_current_visible_manual_moves_and_detected_markers()
    {
        var snapshot = SceneBoundarySnapshotFactory.Create(Ready(
            new() { Id = "d1", Kind = SceneMarkerEntry.Detected, TimeMs = 20_000 },
            new() { Id = "m1", Kind = SceneMarkerEntry.Manual, TimeMs = 30_000 }), Source(), false, 90.125);
        Assert.Equal(90_125, snapshot.DurationMs);
        Assert.Equal(new long[] { 20_000, 30_000 }, snapshot.BoundaryTimesMs);
        var plan = SceneIntervalPlanner.Plan(snapshot, 2_000);
        Assert.Equal(new long[] { 0, 20_000, 30_000 }, plan.Windows.Select(window => window.ProposedRangeStartMs));
        Assert.Equal(new long[] { 20_000, 30_000, 90_125 }, plan.Windows.Select(window => window.ProposedRangeEndMs));
    }

    [Fact]
    public void Deleted_detected_markers_are_not_recovered_and_duplicates_and_endpoints_normalize_in_planner()
    {
        var snapshot = SceneBoundarySnapshotFactory.Create(Ready(
            new() { Id = "manual", Kind = SceneMarkerEntry.Manual, TimeMs = 0 },
            new() { Id = "d1", Kind = SceneMarkerEntry.Detected, TimeMs = 5_000 },
            new() { Id = "d2", Kind = SceneMarkerEntry.Detected, TimeMs = 5_000 },
            new() { Id = "end", Kind = SceneMarkerEntry.Manual, TimeMs = 10_000 }), Source(), false, 10);
        var plan = SceneIntervalPlanner.Plan(snapshot, 1_000);
        Assert.Equal(new long[] { 0, 5_000 }, plan.Windows.Select(window => window.ProposedRangeStartMs));
        Assert.Equal(new long[] { 5_000, 10_000 }, plan.Windows.Select(window => window.ProposedRangeEndMs));
    }

    [Fact]
    public void Empty_visible_marker_set_plans_one_whole_movie_scene()
    {
        var snapshot = SceneBoundarySnapshotFactory.Create(Ready(), Source(), false, 60);
        var plan = SceneIntervalPlanner.Plan(snapshot, 1_000);
        Assert.Equal((0L, 60_000L), (Assert.Single(plan.Windows).ProposedRangeStartMs, plan.Windows[0].ProposedRangeEndMs));
    }

    [Theory]
    [InlineData(true, "running")]
    [InlineData(false, "stale")]
    public void Rejects_running_or_stale_documents(bool running, string status)
    {
        var current = running ? Source() : new SceneCutSource { Path = "/changed.mp4", Size = 42, MtimeUtc = Source().MtimeUtc };
        var error = Assert.Throws<InvalidOperationException>(() => SceneBoundarySnapshotFactory.Create(Ready(), current, running, 60));
        Assert.Contains(status, error.Message);
    }

    [Fact]
    public void Rejects_missing_document_and_requires_live_duration()
    {
        Assert.Throws<InvalidOperationException>(() => SceneBoundarySnapshotFactory.Create(null, Source(), false, 60));
        Assert.Throws<ArgumentOutOfRangeException>(() => SceneBoundarySnapshotFactory.Create(Ready(), Source(), false, double.NaN));
    }
}
