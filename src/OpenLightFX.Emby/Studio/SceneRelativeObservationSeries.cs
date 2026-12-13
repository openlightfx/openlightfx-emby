namespace OpenLightFX.Emby.Studio;

/// <summary>Maps caller-selected movie-time observations into one authoritative scene, without detecting events.</summary>
public static class SceneRelativeObservationSeries
{
    public const string Version = "scene-relative-observation-series-1";

    public static SceneRelativeObservationResult Create(SceneBoundarySnapshot snapshot, long sceneStartMs, long sceneEndMs,
        IReadOnlyList<TimestampedLinearRgbObservation> samples)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(samples);
        if (snapshot.DurationMs <= 0) throw new ArgumentOutOfRangeException(nameof(snapshot));
        var boundaries = new SortedSet<long> { 0, snapshot.DurationMs };
        foreach (var boundary in snapshot.BoundaryTimesMs ?? throw new ArgumentException("Boundary list is required.", nameof(snapshot)))
        {
            if (boundary < 0 || boundary > snapshot.DurationMs) throw new ArgumentException("Boundary is outside the movie.", nameof(snapshot));
            boundaries.Add(boundary);
        }
        if (!boundaries.Contains(sceneStartMs) || !boundaries.Contains(sceneEndMs) || sceneStartMs >= sceneEndMs ||
            boundaries.GetViewBetween(sceneStartMs, sceneEndMs).Count != 2)
            throw new ArgumentException("Interval must be one exact scene from the authoritative snapshot.");

        var output = new List<SceneRelativeObservation>(samples.Count);
        long? previous = null;
        foreach (var sample in samples)
        {
            if (sample is null || sample.Observation is null) throw new ArgumentException("Samples and observations must be non-null.", nameof(samples));
            if (previous.HasValue && sample.MovieTimeMs <= previous.Value) throw new ArgumentException("Sample times must be strictly increasing and unique.", nameof(samples));
            if (sample.MovieTimeMs < sceneStartMs || sample.MovieTimeMs >= sceneEndMs)
                throw new ArgumentOutOfRangeException(nameof(samples), "Samples belong to the half-open scene interval [start, end).");
            var observation = Snapshot(sample.Observation);
            _ = LinearRgbObservation.Compare(observation, observation);
            previous = sample.MovieTimeMs;
            output.Add(new SceneRelativeObservation(sample.MovieTimeMs, checked(sample.MovieTimeMs - sceneStartMs), observation));
        }
        var comparisons = new List<SceneRelativeObservationPair>(Math.Max(0, output.Count - 1));
        for (var i = 1; i < output.Count; i++)
        {
            var comparison = LinearRgbObservation.Compare(output[i - 1].Observation, output[i].Observation);
            comparison = comparison with { CellChanges = Array.AsReadOnly(comparison.CellChanges.ToArray()) };
            comparisons.Add(new SceneRelativeObservationPair(output[i - 1], output[i], comparison));
        }
        return new SceneRelativeObservationResult(sceneStartMs, sceneEndMs, output.AsReadOnly(), comparisons.AsReadOnly());
    }

    private static Observation Snapshot(Observation observation)
    {
        if (observation.Cells is null) throw new ArgumentException("Observation cells are required.", nameof(observation));
        return observation with { Cells = Array.AsReadOnly(observation.Cells.ToArray()) };
    }
}

public sealed record TimestampedLinearRgbObservation(long MovieTimeMs, Observation Observation);
public sealed record SceneRelativeObservation(long MovieTimeMs, long SceneRelativeTimeMs, Observation Observation);
public sealed record SceneRelativeObservationPair(SceneRelativeObservation First, SceneRelativeObservation Second, Comparison Comparison);
public sealed record SceneRelativeObservationResult(long SceneStartMs, long SceneEndMs, IReadOnlyList<SceneRelativeObservation> Observations, IReadOnlyList<SceneRelativeObservationPair> Comparisons);
