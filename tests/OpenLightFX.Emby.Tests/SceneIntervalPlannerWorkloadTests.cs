using System.Text.Json;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>ILLUM-004 workload accounting over synthetic annotations; injected evidence is not detection.</summary>
public sealed class SceneIntervalPlannerWorkloadTests
{
    private const long WindowMs = 500;
    private const long ToleranceMs = 250; // Declared evaluation tolerance, not a production threshold.

    [Fact]
    public void Planner_proposals_become_distinct_work_items_with_shared_context_and_overlapping_applicability()
    {
        var boundaries = new SceneBoundarySnapshot(5_000, Array.Empty<long>());
        var plan = SceneIntervalPlanner.Plan(boundaries, 4_000,
            new[] { new SceneChangeEvidence(2_500, 4_000, "refinement") }, 1);
        var proposals = plan.Windows.ToArray();
        Assert.Equal(2, proposals.Length);
        Assert.All(proposals, proposal => Assert.True(proposal.IsUnvalidatedProposal));
        Assert.All(proposals, proposal => Assert.True(proposal.OverlapsAnotherProposal));

        SceneWorkItem WorkFor(ScenePlanWindow proposal, string state)
        {
            var evidence = new SceneWorkEvidenceWindow(3_500, proposal.ProposedRangeStartMs,
                proposal.ProposedRangeEndMs, proposal.Kind, new[] { 3_000L, 3_500L, 4_000L },
                new[] { 0, 1, 2 }, "none", proposal.ObservedStartMs, proposal.ObservedEndMs,
                proposal.Kind, proposal.Reasons, proposal.PaddingBeforeMs, proposal.PaddingAfterMs,
                proposal.PaddingMaskRequired);
            return SceneWorkContractPrototype.CreateWork(boundaries, new string('a', 64), new string('b', 64),
                "profile", "projection", "scene", state, 0, 5_000, new[] { evidence }, proposal.Kind, 1, 1,
                SceneWorkContractPrototype.CreateCandidateProvenanceAssertion(boundaries, "scene", 0, 5_000,
                    evidence, "test-policy-v1", "assertion-1", "explicit-test-validation"));
        }

        var representative = WorkFor(proposals.Single(window => window.Kind == "scene-representative"), "state-a");
        var refinement = WorkFor(proposals.Single(window => window.Kind == "evidence-refinement"), "state-b");
        Assert.NotEqual(representative.WorkIdentity, refinement.WorkIdentity);
        Assert.Equal("scene-representative", representative.EvidenceWindows[0].ProposalKind);
        Assert.Equal("evidence-refinement", refinement.EvidenceWindows[0].ProposalKind);
        Assert.Equal(new[] { "refinement" }, refinement.EvidenceWindows[0].ProposalReasons);
        Assert.Equal((1, 1), (representative.InferenceBudget, representative.RefinementBudget));
        Assert.Equal((1, 1), (refinement.InferenceBudget, refinement.RefinementBudget));
        Assert.Empty(plan.UnresolvedRanges);
        Assert.Equal(3_500, representative.EvidenceWindows[0].InputTimestampsMs[1]);
        Assert.Equal(3_500, refinement.EvidenceWindows[0].InputTimestampsMs[1]);
        Assert.True(representative.EvidenceWindows[0].ApplicableStartMs < refinement.EvidenceWindows[0].ApplicableEndMs);
        var originalDecision = SceneWorkContractPrototype.CreateCandidateProvenanceAssertion(boundaries, "scene", 0, 5_000,
            representative.EvidenceWindows[0], "test-policy-v1", "assertion-1", "explicit-test-validation");
        var originalWindow = representative.EvidenceWindows[0];
        var shiftedObservation = new SceneWorkEvidenceWindow(originalWindow.ObservationTimeMs,
            originalWindow.ApplicableStartMs, originalWindow.ApplicableEndMs, originalWindow.Reason,
            originalWindow.InputTimestampsMs, originalWindow.ValidInputIndices, originalWindow.PaddingConvention,
            200, 4_600, originalWindow.ProposalKind, originalWindow.ProposalReasons,
            originalWindow.PaddingBeforeMs, originalWindow.PaddingAfterMs, originalWindow.PaddingMaskRequired);
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.CreateWork(boundaries,
            new string('a', 64), new string('b', 64), "profile", "projection", "scene", "state-a",
            0, 5_000, new[] { shiftedObservation }, "scene-representative", 1, 1, originalDecision));
    }

    [Fact]
    public void Synthetic_workload_reports_matches_misses_false_refinements_and_cost()
    {
        using var fixture = Load();
        var root = fixture.RootElement;
        var stableLong = Scene(root, "long-hold");
        var stableShort = Scene(root, "short-hold");
        Assert.Single(Plan(stableLong, Array.Empty<long>(), Array.Empty<SceneChangeEvidence>(), 0).Windows);
        Assert.Single(Plan(stableShort, Array.Empty<long>(), Array.Empty<SceneChangeEvidence>(), 0).Windows);

        // The candidate list below is caller-explicit synthetic evidence; it does not come from a video detector.
        var rotation = Scene(root, "rotation-and-foreground");
        var truth = Times(rotation);
        var candidate = new[] { new SceneChangeEvidence(3_900, 4_100, "injected-camera-rotation") };
        var plan = Plan(rotation, Array.Empty<long>(), candidate, 1);
        var report = Evaluate(truth, candidate, plan.Windows.Count, plan.Windows.Count(x => x.Kind == "evidence-refinement"), ToleranceMs);
        Assert.Equal((1, 0, 0), (report.Matched, report.Missing, report.False));
        Assert.Equal(2, plan.Windows.Count); // one representative + one refinement; one evaluation per proposed window
        Assert.Equal(plan.Windows.Count, report.Evaluations);
        Assert.Equal(1, report.RefinementWork);

        // Foreground-only control has no lighting event: a refinement is measured as false, not credited.
        var falseControl = new[] { new SceneChangeEvidence(900, 1_100, "injected-foreground-only") };
        var falsePlan = Plan(rotation, Array.Empty<long>(), falseControl, 1);
        var falseReport = Evaluate(Array.Empty<long>(), falseControl, falsePlan.Windows.Count, falsePlan.Windows.Count(x => x.Kind == "evidence-refinement"), ToleranceMs);
        Assert.Equal((0, 0, 1), (falseReport.Matched, falseReport.Missing, falseReport.False));
        Assert.Equal(1, falseReport.RefinementWork);
        Assert.Equal(falsePlan.Windows.Count, falseReport.Evaluations);

        // Omitted evidence negative control: actual synthetic events remain missing; planner cannot infer them.
        var omitted = Plan(rotation, Array.Empty<long>(), Array.Empty<SceneChangeEvidence>(), 0);
        var omittedReport = Evaluate(truth, Array.Empty<SceneChangeEvidence>(), omitted.Windows.Count, 0, ToleranceMs);
        Assert.Equal((0, 1, 0), (omittedReport.Matched, omittedReport.Missing, omittedReport.False));
        Assert.Single(omitted.Windows);

        var flash = Scene(root, "brightness-flash-fade");
        var flashEvidence = Observations(flash, "flash", "brightness-change", "fade", "darkness");
        var flashPlan = Plan(flash, Array.Empty<long>(), flashEvidence, 0);
        var flashReport = Evaluate(Times(flash), Array.Empty<SceneChangeEvidence>(), flashPlan.Windows.Count, flashPlan.Windows.Count(x => x.Kind == "evidence-refinement"), ToleranceMs);
        Assert.Equal((0, 4, 0), (flashReport.Matched, flashReport.Missing, flashReport.False));
        Assert.Equal(0, flashReport.RefinementWork);
        Assert.Equal(4, flashPlan.UnresolvedRanges.Count);
        Assert.Single(flashPlan.Windows);

        // Hidden offscreen truth is intentionally absent from caller evidence and stays unresolved/missed.
        var hidden = Scene(root, "visually-unchanged-offscreen-change");
        var hiddenPlan = Plan(hidden, Array.Empty<long>(), Array.Empty<SceneChangeEvidence>(), 0);
        var hiddenReport = Evaluate(Times(hidden), Array.Empty<SceneChangeEvidence>(), hiddenPlan.Windows.Count, 0, ToleranceMs);
        Assert.Equal((0, 1, 0), (hiddenReport.Matched, hiddenReport.Missing, hiddenReport.False));
        // The planner cannot emit an unresolved range from invisible truth it never received. At workload
        // level this truth is explicitly unresolved (not a stable-success); the planner proposes no refinement.
        Assert.Empty(hiddenPlan.UnresolvedRanges);
        Assert.Single(hiddenPlan.Windows);
        Assert.Equal(1, hiddenReport.Missing);

        // Candidate evidence preservation is not event-detection quality; scene-relative timing is evaluated
        // against the same event after translation, and authoritative cuts constrain all proposals.
        var cuts = Scene(root, "cuts-and-lighting");
        var cutTimes = Times(cuts);
        var evidence = Observations(cuts, "hard-cut", "color-change");
        var cutPlan = Plan(cuts, cutTimes, evidence, 1);
        var cutReport = Evaluate(cutTimes, evidence, cutPlan.Windows.Count, cutPlan.Windows.Count(w => w.Kind == "evidence-refinement"), ToleranceMs);
        Assert.Equal((2, 0, 0), (cutReport.Matched, cutReport.Missing, cutReport.False));
        Assert.All(cutPlan.Windows, w => Assert.DoesNotContain(cutTimes, t => w.ProposedRangeStartMs < t && w.ProposedRangeEndMs > t));
        var shifted = evidence.Select(e => new SceneChangeEvidence(e.StartMs + 10_000, e.EndMs + 10_000, e.Reason)).ToArray();
        var shiftedPlan = SceneIntervalPlanner.Plan(new SceneBoundarySnapshot(22_000, new long[] { 14_000, 18_000 }),
            WindowMs, shifted, 1);
        Assert.Equal(cutPlan.Windows.Where(w => w.Kind == "evidence-refinement").Select(w => (w.ObservedStartMs, w.ObservedEndMs)),
            shiftedPlan.Windows.Where(w => w.Kind == "evidence-refinement").Select(w => (w.ObservedStartMs - 10_000, w.ObservedEndMs - 10_000)));
    }

    private sealed record Metrics(int Matched, int Missing, int False, int Evaluations, int RefinementWork);
    private static Metrics Evaluate(long[] truth, SceneChangeEvidence[] evidence, int evaluations, int refinementWork, long toleranceMs)
    {
        var unmatched = new HashSet<int>(Enumerable.Range(0, truth.Length));
        var matched = 0;
        var falseCount = 0;
        foreach (var item in evidence)
        {
            var center = item.StartMs + (item.EndMs - item.StartMs) / 2;
            var nearest = unmatched.OrderBy(i => Math.Abs(truth[i] - center)).FirstOrDefault(-1);
            if (nearest >= 0 && Math.Abs(truth[nearest] - center) <= toleranceMs)
            {
                unmatched.Remove(nearest);
                matched++;
            }
            else falseCount++;
        }
        return new Metrics(matched, unmatched.Count, falseCount, evaluations, refinementWork);
    }

    private static ScenePlan Plan(JsonElement scene, long[] boundaries, SceneChangeEvidence[] evidence, int budget) =>
        SceneIntervalPlanner.Plan(new SceneBoundarySnapshot(scene.GetProperty("durationMs").GetInt64(), boundaries), WindowMs, evidence, budget);
    private static long[] Times(JsonElement scene) => scene.GetProperty("eventTimesMs").EnumerateArray()
        .Select(x => x.GetInt64()).Where(time => time < scene.GetProperty("durationMs").GetInt64()).ToArray();
    private static SceneChangeEvidence[] Observations(JsonElement scene, params string[] included) => scene.GetProperty("observations").EnumerateArray()
        .Where(o => included.Contains(o.GetProperty("kind").GetString(), StringComparer.Ordinal))
        .Select(o => { var time = o.GetProperty("timeMs").GetInt64(); return new SceneChangeEvidence(time, time + 1, "injected-" + o.GetProperty("kind").GetString()); }).ToArray();
    private static JsonElement Scene(JsonElement root, string name) => root.GetProperty("temporalScenes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);
    private static JsonDocument Load() => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "illumination", "ground-truth.json")));
}
