using System.Collections.ObjectModel;

namespace OpenLightFX.Emby.Studio;

/// <summary>Creates an immutable planning input from a ready scene-cut document and live movie metadata.</summary>
public static class SceneBoundarySnapshotFactory
{
    /// <summary>Use current detected and edited markers when available; otherwise use manual markers or the entire movie.</summary>
    public static SceneBoundarySnapshot CreateAvailable(SceneCutDocument? document, SceneCutSource? currentSource,
        bool detectionRunning, double liveDurationSeconds)
    {
        if (detectionRunning) throw new InvalidOperationException("Scene detection is running.");
        if (!double.IsFinite(liveDurationSeconds) || liveDurationSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(liveDurationSeconds));
        var durationMs = checked((long)Math.Round(liveDurationSeconds * 1000, MidpointRounding.AwayFromZero));
        if (durationMs <= 0) throw new ArgumentOutOfRangeException(nameof(liveDurationSeconds));
        var includeDetected = document?.HasDetection == true && document.Status(currentSource, false) == "ready";
        var boundaries = document?.VisibleMarkers(includeDetected).Select(marker => marker.TimeMs).ToArray() ?? Array.Empty<long>();
        if (boundaries.Any(time => time < 0 || time > durationMs))
            throw new InvalidOperationException("A visible scene marker is outside the live movie duration.");
        return new SceneBoundarySnapshot(durationMs, new ReadOnlyCollection<long>(boundaries));
    }

    public static SceneBoundarySnapshot Create(SceneCutDocument? document, SceneCutSource? currentSource,
        bool detectionRunning, double liveDurationSeconds)
    {
        if (document == null) throw new InvalidOperationException("Scene detection document is missing.");
        var status = document.Status(currentSource, detectionRunning);
        if (status != "ready") throw new InvalidOperationException($"Scene detection is {status}.");
        if (!double.IsFinite(liveDurationSeconds) || liveDurationSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(liveDurationSeconds), "A positive live movie duration is required.");
        var durationMs = checked((long)Math.Round(liveDurationSeconds * 1000, MidpointRounding.AwayFromZero));
        if (durationMs <= 0) throw new ArgumentOutOfRangeException(nameof(liveDurationSeconds));
        var boundaries = document.VisibleMarkers(includeDetected: true)
            .Select(marker => marker.TimeMs)
            .ToArray();
        if (boundaries.Any(time => time < 0 || time > durationMs))
            throw new InvalidOperationException("A visible scene marker is outside the live movie duration.");
        return new SceneBoundarySnapshot(durationMs, new ReadOnlyCollection<long>(boundaries));
    }
}
