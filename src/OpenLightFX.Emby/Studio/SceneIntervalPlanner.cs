namespace OpenLightFX.Emby.Studio;

/// <summary>
/// Provisional, pure ILLUM-001/004 planning seam. It emits illustrative candidate inputs only;
/// it does not select a representative, detect changes, estimate lighting, or establish coverage.
/// Candidates remain unresolved until a separately supplied validation decision promotes them;
/// this prototype does not implement the required ILLUM-001 selection policy.
/// </summary>
public static class SceneIntervalPlanner
{
    public const string Version = "prototype-1";

    public static ScenePlan Plan(SceneBoundarySnapshot snapshot, long modelWindowMs,
        IReadOnlyList<SceneChangeEvidence>? evidence = null, int refinementBudget = 0)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.DurationMs <= 0) throw new ArgumentOutOfRangeException(nameof(snapshot.DurationMs));
        if (modelWindowMs <= 0) throw new ArgumentOutOfRangeException(nameof(modelWindowMs));
        if (refinementBudget < 0) throw new ArgumentOutOfRangeException(nameof(refinementBudget));

        var boundaries = new SortedSet<long> { 0, snapshot.DurationMs };
        foreach (var time in snapshot.BoundaryTimesMs ?? Array.Empty<long>())
        {
            if (time < 0 || time > snapshot.DurationMs) throw new ArgumentOutOfRangeException(nameof(snapshot.BoundaryTimesMs));
            boundaries.Add(time);
        }
        var ordered = boundaries.ToArray();
        var scenes = new List<(long Start, long End)>();
        for (var i = 0; i < ordered.Length - 1; i++)
            if (ordered[i] < ordered[i + 1]) scenes.Add((ordered[i], ordered[i + 1]));

        var inputs = evidence ?? Array.Empty<SceneChangeEvidence>();
        foreach (var item in inputs)
            if (item == null || item.StartMs < 0 || item.EndMs <= item.StartMs || item.EndMs > snapshot.DurationMs || string.IsNullOrWhiteSpace(item.Reason))
                throw new ArgumentException("Evidence must have a non-empty in-movie range and explicit reason.", nameof(evidence));

        var windows = scenes.Select(scene => CreateWindow(scene.Start, scene.End, scene.Start, scene.End, modelWindowMs,
            "scene-representative", Array.Empty<string>())).ToList();
        var unresolved = new List<UnresolvedSceneRange>();

        // The budget is available independently to each authoritative scene. Within a scene,
        // deterministic range ordering chooses which proposals are refined; exhaustion in one
        // scene cannot starve later scenes. Each merged evidence interval consumes one unit.
        foreach (var scene in scenes)
        {
            var remaining = refinementBudget;
            var pieces = inputs
                .Where(item => item.StartMs < scene.End && item.EndMs > scene.Start)
                .Select(item => new EvidencePiece(Math.Max(item.StartMs, scene.Start), Math.Min(item.EndMs, scene.End), item.Reason))
                .OrderBy(piece => piece.Start).ThenBy(piece => piece.End).ThenBy(piece => piece.Reason, StringComparer.Ordinal)
                .ToArray();
            foreach (var group in MergeOverlapping(pieces))
            {
                var reasons = group.Pieces.Select(piece => piece.Reason).Distinct(StringComparer.Ordinal)
                    .OrderBy(reason => reason, StringComparer.Ordinal).ToArray();
                if (remaining > 0)
                {
                    windows.Add(CreateWindow(group.Start, group.End, scene.Start, scene.End, modelWindowMs,
                        "evidence-refinement", reasons));
                    remaining--;
                }
                else
                {
                    foreach (var reason in reasons)
                        unresolved.Add(new UnresolvedSceneRange(group.Start, group.End, reason));
                }
            }
        }

        windows = windows.OrderBy(window => window.ProposedRangeStartMs)
            .ThenBy(window => window.ProposedRangeEndMs).ThenBy(window => window.Kind, StringComparer.Ordinal)
            .ThenBy(window => string.Join("\u001f", window.Reasons), StringComparer.Ordinal).ToList();
        windows = windows.Select((window, index) => window with
        {
            OverlapsAnotherProposal = windows.Where((_, otherIndex) => otherIndex != index)
                .Any(other => window.ProposedRangeStartMs < other.ProposedRangeEndMs
                    && window.ProposedRangeEndMs > other.ProposedRangeStartMs)
        }).ToList();

        unresolved = unresolved.OrderBy(range => range.StartMs).ThenBy(range => range.EndMs)
            .ThenBy(range => range.Reason, StringComparer.Ordinal).ToList();
        return new ScenePlan(Version, windows, unresolved);
    }

    private static IEnumerable<EvidenceGroup> MergeOverlapping(IReadOnlyList<EvidencePiece> pieces)
    {
        List<EvidencePiece>? group = null;
        long start = 0;
        long end = -1;
        foreach (var piece in pieces)
        {
            if (group == null || piece.Start >= end)
            {
                if (group != null) yield return new EvidenceGroup(start, end, group);
                group = new List<EvidencePiece>();
                start = piece.Start;
                end = piece.End;
            }
            else end = Math.Max(end, piece.End);
            group.Add(piece);
        }
        if (group != null) yield return new EvidenceGroup(start, end, group);
    }

    private static ScenePlanWindow CreateWindow(long rangeStart, long rangeEnd, long sceneStart, long sceneEnd,
        long length, string kind, IReadOnlyList<string> reasons)
    {
        var sceneLength = sceneEnd - sceneStart;
        var observedLength = Math.Min(sceneLength, length);
        long observedStart;
        if (sceneLength < length)
        {
            observedStart = sceneStart;
        }
        else
        {
            // This centered placement is illustrative only; it is not a calibrated or ready selection policy.
            var center = rangeStart + (rangeEnd - rangeStart) / 2;
            var halfWindow = length / 2;
            var earliestStart = sceneStart;
            var latestStart = sceneEnd - length;
            var centeredStart = center >= halfWindow ? center - halfWindow : 0;
            observedStart = Math.Clamp(centeredStart, earliestStart, latestStart);
        }
        var observedEnd = observedStart + observedLength;
        var paddingBefore = observedLength < length ? (length - observedLength) / 2 : 0;
        var paddingAfter = observedLength < length ? length - observedLength - paddingBefore : 0;
        return new ScenePlanWindow(rangeStart, rangeEnd, observedStart, observedEnd, paddingBefore, paddingAfter,
            paddingBefore > 0 || paddingAfter > 0, kind, reasons, IsUnvalidatedProposal: true,
            OverlapsAnotherProposal: false);
    }

    private sealed record EvidencePiece(long Start, long End, string Reason);
    private sealed record EvidenceGroup(long Start, long End, IReadOnlyList<EvidencePiece> Pieces);
}

/// <summary>Caller-provided boundary snapshot; the planner does not perform scene detection.</summary>
public sealed record SceneBoundarySnapshot(long DurationMs, IReadOnlyList<long> BoundaryTimesMs);

/// <summary>Explicit caller-supplied evidence, not inferred by the planner.</summary>
public sealed record SceneChangeEvidence(long StartMs, long EndMs, string Reason);

/// <summary>
/// A proposal for a state range and a distinct observed input window. A single centered input does
/// not establish coverage of its proposed range; callers must treat overlap as requiring resolution.
/// Padding is synthetic and must be masked, never sourced from an adjacent scene.
/// </summary>
public sealed record ScenePlanWindow(long ProposedRangeStartMs, long ProposedRangeEndMs,
    long ObservedStartMs, long ObservedEndMs, long PaddingBeforeMs, long PaddingAfterMs,
    bool PaddingMaskRequired, string Kind, IReadOnlyList<string> Reasons,
    bool IsUnvalidatedProposal, bool OverlapsAnotherProposal);

public sealed record UnresolvedSceneRange(long StartMs, long EndMs, string Reason);
public sealed record ScenePlan(string Version, IReadOnlyList<ScenePlanWindow> Windows,
    IReadOnlyList<UnresolvedSceneRange> UnresolvedRanges)
{
    public string SelectionUnresolvedReason { get; init; } =
        "illum-001-selection-policy-not-supplied; illustrative candidates are not promoted";
}
