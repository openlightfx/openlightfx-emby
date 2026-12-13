using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>ILLUM-004 → 002 @unit: INTERNAL/UNINTEGRATED identity prototype, not a worker protocol.</summary>
public sealed class SceneWorkContractPrototypeTests
{
    private const string SourceA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SourceB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string TransformA = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string TransformB = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";

    [Fact]
    public void Candidate_decision_binds_full_proposal_scene_boundary_and_policy_provenance()
    {
        var baseline = Work();
        var evidence = Assert.Single(baseline.EvidenceWindows);
        var boundaries = new SceneBoundarySnapshot(10_000, new long[] { 5_000 });
        var decision = SceneWorkContractPrototype.CreateCandidateProvenanceAssertion(boundaries, baseline.SceneIdentity,
            baseline.SceneStartMs, baseline.SceneEndMs, evidence, "policy-v1", "assertion-1", "reviewed-candidate");
        var changed = new[]
        {
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs, evidence.ApplicableStartMs, evidence.ApplicableEndMs,
                evidence.Reason, evidence.InputTimestampsMs, evidence.ValidInputIndices, evidence.PaddingConvention,
                evidence.ObservedStartMs + 1, evidence.ObservedEndMs, evidence.ProposalKind, evidence.ProposalReasons,
                evidence.PaddingBeforeMs, evidence.PaddingAfterMs, evidence.PaddingMaskRequired),
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs, evidence.ApplicableStartMs + 1, evidence.ApplicableEndMs,
                evidence.Reason, evidence.InputTimestampsMs, evidence.ValidInputIndices, evidence.PaddingConvention,
                evidence.ObservedStartMs, evidence.ObservedEndMs, evidence.ProposalKind, evidence.ProposalReasons,
                evidence.PaddingBeforeMs, evidence.PaddingAfterMs, evidence.PaddingMaskRequired),
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs, evidence.ApplicableStartMs, evidence.ApplicableEndMs,
                evidence.Reason, evidence.InputTimestampsMs, evidence.ValidInputIndices, evidence.PaddingConvention,
                evidence.ObservedStartMs, evidence.ObservedEndMs, "different-kind", evidence.ProposalReasons,
                evidence.PaddingBeforeMs, evidence.PaddingAfterMs, evidence.PaddingMaskRequired),
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs, evidence.ApplicableStartMs, evidence.ApplicableEndMs,
                evidence.Reason, evidence.InputTimestampsMs, evidence.ValidInputIndices, evidence.PaddingConvention,
                evidence.ObservedStartMs, evidence.ObservedEndMs, evidence.ProposalKind, new[] { "different-reason" },
                evidence.PaddingBeforeMs, evidence.PaddingAfterMs, evidence.PaddingMaskRequired),
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs, evidence.ApplicableStartMs, evidence.ApplicableEndMs + 1,
                evidence.Reason, evidence.InputTimestampsMs, evidence.ValidInputIndices, evidence.PaddingConvention,
                evidence.ObservedStartMs, evidence.ObservedEndMs, evidence.ProposalKind, evidence.ProposalReasons,
                evidence.PaddingBeforeMs, evidence.PaddingAfterMs, evidence.PaddingMaskRequired),
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs + 1, evidence.ApplicableStartMs, evidence.ApplicableEndMs,
                evidence.Reason, evidence.InputTimestampsMs, evidence.ValidInputIndices, evidence.PaddingConvention,
                evidence.ObservedStartMs, evidence.ObservedEndMs, evidence.ProposalKind, evidence.ProposalReasons,
                evidence.PaddingBeforeMs, evidence.PaddingAfterMs, evidence.PaddingMaskRequired),
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs, evidence.ApplicableStartMs, evidence.ApplicableEndMs,
                "different-singular-reason", evidence.InputTimestampsMs, evidence.ValidInputIndices, evidence.PaddingConvention,
                evidence.ObservedStartMs, evidence.ObservedEndMs, evidence.ProposalKind, evidence.ProposalReasons,
                evidence.PaddingBeforeMs, evidence.PaddingAfterMs, evidence.PaddingMaskRequired),
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs, evidence.ApplicableStartMs, evidence.ApplicableEndMs,
                evidence.Reason, evidence.InputTimestampsMs.Append(evidence.ObservationTimeMs + 1).ToArray(),
                evidence.ValidInputIndices.Append(1).ToArray(), evidence.PaddingConvention,
                evidence.ObservedStartMs, evidence.ObservedEndMs, evidence.ProposalKind, evidence.ProposalReasons,
                evidence.PaddingBeforeMs, evidence.PaddingAfterMs, evidence.PaddingMaskRequired),
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs, evidence.ApplicableStartMs, evidence.ApplicableEndMs,
                evidence.Reason, evidence.InputTimestampsMs, Array.Empty<int>(), evidence.PaddingConvention,
                evidence.ObservedStartMs, evidence.ObservedEndMs, evidence.ProposalKind, evidence.ProposalReasons,
                evidence.PaddingBeforeMs, evidence.PaddingAfterMs, evidence.PaddingMaskRequired),
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs, evidence.ApplicableStartMs, evidence.ApplicableEndMs,
                evidence.Reason, evidence.InputTimestampsMs, evidence.ValidInputIndices, "repeat-edge",
                evidence.ObservedStartMs, evidence.ObservedEndMs, evidence.ProposalKind, evidence.ProposalReasons,
                evidence.PaddingBeforeMs, evidence.PaddingAfterMs, evidence.PaddingMaskRequired),
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs, evidence.ApplicableStartMs, evidence.ApplicableEndMs,
                evidence.Reason, evidence.InputTimestampsMs, evidence.ValidInputIndices, evidence.PaddingConvention,
                evidence.ObservedStartMs, evidence.ObservedEndMs, evidence.ProposalKind, evidence.ProposalReasons,
                evidence.PaddingBeforeMs, evidence.PaddingAfterMs + 1, true),
            new SceneWorkEvidenceWindow(evidence.ObservationTimeMs, evidence.ApplicableStartMs, evidence.ApplicableEndMs,
                evidence.Reason, evidence.InputTimestampsMs, evidence.ValidInputIndices, evidence.PaddingConvention,
                evidence.ObservedStartMs, evidence.ObservedEndMs, evidence.ProposalKind, evidence.ProposalReasons,
                evidence.PaddingBeforeMs + 1, evidence.PaddingAfterMs, evidence.PaddingMaskRequired)
        };
        foreach (var changedProposal in changed)
        {
            var changedAssertion = SceneWorkContractPrototype.CreateCandidateProvenanceAssertion(boundaries,
                baseline.SceneIdentity, baseline.SceneStartMs, baseline.SceneEndMs, changedProposal,
                "policy-v1", "assertion-1", "reviewed-candidate");
            Assert.NotEqual(decision.ProposalFingerprint, changedAssertion.ProposalFingerprint);
            Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.CreateWork(boundaries,
                SourceA, TransformA, "profile-1", "projection-1", baseline.SceneIdentity, baseline.StateIdentity,
                baseline.SceneStartMs, baseline.SceneEndMs, new[] { changedProposal }, "explicit-scene-analysis", 2, 3, decision));
        }

        var otherBoundarySnapshot = new SceneBoundarySnapshot(15_000, new long[] { 5_000, 10_000 });
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.CreateWork(otherBoundarySnapshot,
            SourceA, TransformA, "profile-1", "projection-1", baseline.SceneIdentity, baseline.StateIdentity,
            baseline.SceneStartMs, baseline.SceneEndMs, new[] { evidence }, "explicit-scene-analysis", 2, 3, decision));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.CreateWork(boundaries,
            SourceA, TransformA, "profile-1", "projection-1", "another-scene", baseline.StateIdentity,
            baseline.SceneStartMs, baseline.SceneEndMs, new[] { evidence }, "explicit-scene-analysis", 2, 3, decision));
        Assert.Throws<ArgumentNullException>(() => SceneWorkContractPrototype.CreateWork(boundaries,
            SourceA, TransformA, "profile-1", "projection-1", baseline.SceneIdentity, baseline.StateIdentity,
            baseline.SceneStartMs, baseline.SceneEndMs, new[] { evidence }, "explicit-scene-analysis", 2, 3, null!));

        var changedPolicy = Work(policyVersion: "policy-v2");
        Assert.NotEqual(baseline.WorkIdentity, changedPolicy.WorkIdentity);
        var changedAssertionId = Work(assertionId: "assertion-2");
        Assert.NotEqual(baseline.WorkIdentity, changedAssertionId.WorkIdentity);
        var changedProvenanceReason = Work(validationReason: "different-validation-reason");
        Assert.NotEqual(baseline.WorkIdentity, changedProvenanceReason.WorkIdentity);
        Assert.Equal("test-policy-v1", baseline.ProvenancePolicyVersion);
        Assert.Equal("explicit-test-validation", baseline.ProvenanceReason);
    }

    [Fact]
    public void Identity_is_deterministic_and_boundary_labels_duplicates_and_endpoints_do_not_change_it()
    {
        var canonical = Work();
        var equivalent = Work(boundaries: new SceneBoundarySnapshot(10_000, new long[] { 0, 5_000, 5_000, 10_000 }));
        Assert.Equal(canonical.BoundaryFingerprint, equivalent.BoundaryFingerprint);
        Assert.Equal(canonical.WorkIdentity, equivalent.WorkIdentity);
        Assert.Equal(canonical.WorkIdentity, Work().WorkIdentity);

        // The snapshot contains boundaries, not labels; changes to external scene labels are
        // intentionally absent from this identity, while the normalized boundary times remain bound.
        var sameBoundariesWithDifferentExternalLabels = Work(boundaries: new SceneBoundarySnapshot(10_000, new long[] { 5_000 }));
        Assert.Equal(canonical.WorkIdentity, sameBoundariesWithDifferentExternalLabels.WorkIdentity);
    }

    [Fact]
    public void Observed_time_and_applicability_are_distinct_identity_bound_fields()
    {
        var first = Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, "captured-frame") });
        var laterObservation = Work(windows: new[] { new SceneWorkEvidenceWindow(5_200, 5_000, 6_000, "captured-frame") });
        var changedApplicability = Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_100, 6_100, "captured-frame") });
        Assert.NotEqual(first.WorkIdentity, laterObservation.WorkIdentity);
        Assert.NotEqual(first.WorkIdentity, changedApplicability.WorkIdentity);
        Assert.Equal((5_100L, 5_000L, 6_000L), (first.EvidenceWindows[0].ObservationTimeMs,
            first.EvidenceWindows[0].ApplicableStartMs, first.EvidenceWindows[0].ApplicableEndMs));
        var canonical = Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, "captured-frame",
            ProposalKind: "scene-representative", Reasons: new[] { "b", "a" }, InputTimestamps: new long[] { 5_100, 5_100, 5_200 }, ValidInputIndices: new[] { 1, 2 }, PaddingConvention: "repeat-edge", PaddingBefore: 10, PaddingMask: true) });
        Assert.NotEqual(canonical.WorkIdentity, Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, "captured-frame",
            ProposalKind: "evidence-refinement", Reasons: new[] { "a", "b" }, InputTimestamps: new long[] { 5_100, 5_100, 5_200 }, ValidInputIndices: new[] { 1, 2 }, PaddingConvention: "repeat-edge", PaddingBefore: 10, PaddingMask: true) }).WorkIdentity);
        Assert.NotEqual(canonical.WorkIdentity, Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, "captured-frame",
            ProposalKind: "scene-representative", Reasons: new[] { "a", "c" }, InputTimestamps: new long[] { 5_100, 5_100, 5_200 }, ValidInputIndices: new[] { 1, 2 }, PaddingConvention: "repeat-edge", PaddingBefore: 10, PaddingMask: true) }).WorkIdentity);
        Assert.NotEqual(canonical.WorkIdentity, Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, "captured-frame",
            ProposalKind: "scene-representative", Reasons: new[] { "a", "b" }, InputTimestamps: new long[] { 5_100, 5_200, 5_200 }, ValidInputIndices: new[] { 0, 1 }, PaddingConvention: "repeat-edge", PaddingAfter: 10, PaddingMask: true) }).WorkIdentity);
    }

    [Fact]
    public void One_inference_pass_returns_many_timestamped_frames_and_input_map_is_identity_bound()
    {
        var timestamps = Enumerable.Range(0, 21).Select(index => 5_000L + index * 10).ToArray();
        var window = new SceneWorkEvidenceWindow(timestamps[0], 5_000, 5_300, "vfr-window", timestamps, Enumerable.Range(0, timestamps.Length).ToArray());
        var work = Work(windows: new[] { window });
        var changedMap = Work(windows: new[] { new SceneWorkEvidenceWindow(timestamps[0] + 1, 5_000, 5_300,
            "vfr-window", timestamps.Select(time => time + 1).ToArray(), Enumerable.Range(0, timestamps.Length).ToArray()) });
        Assert.NotEqual(work.WorkIdentity, changedMap.WorkIdentity);
        var result = Result(work) with
        {
            Samples = timestamps.Select(time => ArtifactSample(time, 5_000, 5_300)).ToArray()
        };
        Assert.Equal(21, result.Samples.Count);
        SceneWorkContractPrototype.ValidateResult(work, result);
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work,
            result with { Samples = result.Samples.Append(ArtifactSample(5_000, 5_000, 5_300)).ToArray() }));
        var invented = result with { Samples = result.Samples.Append(ArtifactSample(5_250, 5_000, 5_300)).ToArray(),
            FrameOutcomes = result.FrameOutcomes.Append(new SceneWorkFrameOutcome(5_250, "artifact")).ToArray() };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, invented));

        var mixed = result with
        {
            Samples = result.Samples.Where(sample => sample.ObservationTimeMs != timestamps[10]).ToArray(),
            FrameOutcomes = result.FrameOutcomes.Select(outcome => outcome.ObservationTimeMs == timestamps[10]
                ? new SceneWorkFrameOutcome(outcome.ObservationTimeMs, "unresolved", "frame-not-produced") : outcome).ToArray(),
            Coverage = new[] { new SceneWorkCoverageInterval(5_000, 5_300, "partial", "some-valid-frames-unresolved") }
        };
        SceneWorkContractPrototype.ValidateResult(work, mixed);
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work,
            mixed with { Coverage = new[] { new SceneWorkCoverageInterval(5_000, 5_300, "covered", "done") } }));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work,
            mixed with { Coverage = new[] { new SceneWorkCoverageInterval(5_000, 5_300, "unresolved", "budget-exhausted") } }));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work,
            mixed with { FrameOutcomes = mixed.FrameOutcomes.Where(outcome => outcome.ObservationTimeMs != timestamps[10]).ToArray() }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 5_300,
            "bad-padding", new long[] { 5_100, 5_100 }, new[] { 0, 1 }) }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 5_300,
            "inconsistent-valid-mask", new long[] { 5_100, 5_100 }, new[] { 0, 1 }, "repeat-first") }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 5_300,
            "unsupported-padding", new long[] { 5_100, 5_100 }, new[] { 1 }, "nearest-neighbor") }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 5_300,
            "interior-padding", new long[] { 5_100, 5_100, 5_200 }, new[] { 0, 2 }, "repeat-edge") }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 5_300,
            "misaligned-edge", new long[] { 5_000, 5_100, 5_200 }, new[] { 1, 2 }, "repeat-edge") }));
    }

    [Fact]
    public void Padding_metadata_requires_matching_repeat_edge_slots_on_each_declared_side()
    {
        var before = new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, "before-padding",
            new long[] { 5_000, 5_000, 5_100, 5_200 }, new[] { 1, 2, 3 }, "repeat-edge",
            5_000, 5_201, PaddingBefore: 10, PaddingMask: true);
        var after = new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, "after-padding",
            new long[] { 5_100, 5_200, 5_200 }, new[] { 0, 1 }, "repeat-edge",
            5_100, 5_201, PaddingAfter: 10, PaddingMask: true);
        var both = new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, "both-padding",
            new long[] { 5_000, 5_000, 5_100, 5_200, 5_200 }, new[] { 1, 2, 3 }, "repeat-edge",
            5_000, 5_201, PaddingBefore: 10, PaddingAfter: 10, PaddingMask: true);
        Assert.NotNull(Work(windows: new[] { before }));
        Assert.NotNull(Work(windows: new[] { after }));
        Assert.NotNull(Work(windows: new[] { both }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000,
            "positive-padding-with-none", new long[] { 5_000, 5_000, 5_100, 5_200 }, new[] { 1, 2, 3 }, "none",
            5_000, 5_201, PaddingBefore: 10, PaddingMask: true) }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000,
            "zero-before-with-slot", new long[] { 5_000, 5_000, 5_100, 5_200 }, new[] { 1, 2, 3 }, "repeat-edge",
            5_000, 5_201) }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000,
            "missing-after-slot", new long[] { 5_100, 5_200 }, new[] { 0, 1 }, "repeat-edge",
            5_100, 5_201, PaddingAfter: 10, PaddingMask: true) }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000,
            "extra-after-slot", new long[] { 5_100, 5_200, 5_200 }, new[] { 0, 1 }, "repeat-edge",
            5_100, 5_201) }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000,
            "padding-overflow", new long[] { 5_000, 5_000, 5_100, 5_200 }, new[] { 1, 2, 3 }, "repeat-edge",
            5_000, 5_201, PaddingBefore: long.MaxValue, PaddingMask: true) }));
    }

    [Fact]
    public void Variable_rate_input_schedule_is_preserved_and_provisional_64_frame_cap_rejects_65()
    {
        var timestamps = Enumerable.Range(0, 64).Select(index => 5_000L + index * index + index).ToArray();
        var frames = new SceneWorkEvidenceWindow(timestamps[0], 5_000, 6_000, "vfr-cap",
            timestamps, Enumerable.Range(0, timestamps.Length).ToArray(), "none", timestamps[0], timestamps[^1] + 1);
        var work = Work(windows: new[] { frames });
        Assert.Equal(timestamps, work.EvidenceWindows[0].InputTimestampsMs);
        var tooMany = timestamps.Append(timestamps[^1] + 1).ToArray();
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(tooMany[0], 5_000, 6_000,
            "over-cap", tooMany, Enumerable.Range(0, tooMany.Length).ToArray(), "none", tooMany[0], tooMany[^1] + 1) }));
    }

    [Fact]
    public void Short_scene_padding_repeats_a_source_edge_time_only_in_invalid_slots()
    {
        var timestamps = new long[] { 0, 0, 100, 200 };
        var window = new SceneWorkEvidenceWindow(0, 0, 500, "short-scene", timestamps,
            new[] { 1, 2, 3 }, "repeat-edge", PaddingBefore: 1, PaddingMask: true);
        var boundaries = new SceneBoundarySnapshot(1_000, new long[] { 500 });
        var work = SceneWorkContractPrototype.CreateWork(boundaries,
            SourceA, TransformA, "profile-1", "projection-1", "scene-short", "state-short", 0, 500,
            new[] { window }, "short-scene-analysis", 1, 0,
            SceneWorkContractPrototype.CreateCandidateProvenanceAssertion(boundaries, "scene-short", 0, 500,
                window, "test-policy-v1", "assertion-1", "explicit-test-validation"));
        var result = Result(work) with
        {
            Samples = new[] { ArtifactSample(0, 0, 500), ArtifactSample(100, 0, 500), ArtifactSample(200, 0, 500) }
        };
        SceneWorkContractPrototype.ValidateResult(work, result);
        var oneFrameBoundarySnapshot = new SceneBoundarySnapshot(1_000, new long[] { 500 });
        var oneFrameWindow = new SceneWorkEvidenceWindow(100, 0, 500, "one-source-frame", new long[] { 100, 100, 100 }, new[] { 1 }, "repeat-edge", PaddingBefore: 1, PaddingAfter: 1, PaddingMask: true);
        var oneFrameWork = SceneWorkContractPrototype.CreateWork(oneFrameBoundarySnapshot,
            SourceA, TransformA, "profile-1", "projection-1", "scene-one", "state-one", 0, 500,
            new[] { oneFrameWindow }, "short-scene-analysis", 1, 0,
            SceneWorkContractPrototype.CreateCandidateProvenanceAssertion(oneFrameBoundarySnapshot, "scene-one", 0, 500,
                oneFrameWindow, "test-policy-v1", "assertion-1", "explicit-test-validation"));
        var oneFrameResult = Result(oneFrameWork) with { Samples = new[] { ArtifactSample(100, 0, 500) } };
        SceneWorkContractPrototype.ValidateResult(oneFrameWork, oneFrameResult);
        var invalidWindow = new SceneWorkEvidenceWindow(0, 0, 500, "short-scene", timestamps,
            new[] { 0, 1, 2, 3 }, "repeat-first-source-frame");
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.CreateWork(boundaries,
            SourceA, TransformA, "profile-1", "projection-1", "scene-short", "state-short", 0, 500,
            new[] { invalidWindow }, "short-scene-analysis", 1, 0,
            SceneWorkContractPrototype.CreateCandidateProvenanceAssertion(boundaries, "scene-short", 0, 500,
                invalidWindow, "test-policy-v1", "assertion-1", "explicit-test-validation")));
    }

    [Fact]
    public void Result_validation_rejects_old_source_time_map_boundary_and_profile_dependencies()
    {
        var work = Work();
        var valid = Result(work);
        SceneWorkContractPrototype.ValidateResult(work, valid);
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, valid with { SourceDigest = SourceB }));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, valid with { SourceTimeTransformDigest = TransformB }));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, valid with { BoundaryFingerprint = new string('e', 64) }));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, valid with { ProfileVersion = "older-profile" }));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, valid with { ProjectionVersion = "older-projection" }));
    }

    [Fact]
    public void Reported_cumulative_pass_counters_are_bounded_without_equating_passes_to_returned_frames()
    {
        var work = Work(inferenceBudget: 2, refinementBudget: 3);
        SceneWorkContractPrototype.ValidateResult(work, Result(work, inferencePasses: 2, refinementPasses: 3));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work,
            Result(work, inferencePasses: 3, refinementPasses: 0)));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work,
            Result(work, inferencePasses: -1, refinementPasses: 0)));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work,
            Result(work, inferencePasses: long.MaxValue, refinementPasses: 0)));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work,
            Result(work, inferencePasses: 0, refinementPasses: 0)));

        var noPassWork = Work(inferenceBudget: 0, refinementBudget: 0);
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(noPassWork, Result(noPassWork)));
        var unresolvedOnly = Result(noPassWork, inferencePasses: 0, refinementPasses: 0) with
        {
            Samples = Array.Empty<SceneWorkResultSample>(),
            Coverage = noPassWork.EvidenceWindows.Select(window => new SceneWorkCoverageInterval(
                window.ApplicableStartMs, window.ApplicableEndMs, "unresolved", "no-pass-budget")).ToArray(),
            FrameOutcomes = noPassWork.EvidenceWindows.SelectMany(window => window.ValidInputIndices
                .Select(index => new SceneWorkFrameOutcome(window.InputTimestampsMs[index], "unresolved", "no-pass-budget"))).ToArray()
        };
        SceneWorkContractPrototype.ValidateResult(noPassWork, unresolvedOnly);

        Assert.Throws<ArgumentException>(() => Work(windows: new[]
        {
            new SceneWorkEvidenceWindow(5_100, 5_000, 5_200, "frame-window-a"),
            new SceneWorkEvidenceWindow(5_300, 5_200, 5_400, "frame-window-b")
        }));
        // Pass accounting describes model passes, not the number of returned timestamped artifacts.
    }

    [Fact]
    public void Work_must_match_exact_current_scene_range_and_boundary_changes_rebind_identity()
    {
        Assert.Throws<ArgumentException>(() => Work(sceneStart: 4_999, sceneEnd: 10_000));
        var current = Work(boundaries: new SceneBoundarySnapshot(10_000, new long[] { 5_000 }));
        var edited = Work(boundaries: new SceneBoundarySnapshot(10_000, new long[] { 4_000 }), sceneStart: 4_000);
        Assert.NotEqual(current.BoundaryFingerprint, edited.BoundaryFingerprint);
        Assert.NotEqual(current.WorkIdentity, edited.WorkIdentity);
    }

    [Fact]
    public void Rejects_wrong_result_scene_ranges_and_duplicate_result_identity()
    {
        var work = Work();
        var result = Result(work);
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, result with { SceneStartMs = 4_000 }));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, result with { SceneEndMs = 9_000 }));
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateUniqueResultIdentities(new[] { result, result }));
        SceneWorkContractPrototype.ValidateUniqueResultIdentities(new[] { result, result with { WorkIdentity = new string('f', 64) } });
    }

    [Fact]
    public void Rejects_malformed_work_artifacts_dimensions_coverage_ranges_and_timestamps()
    {
        Assert.Throws<ArgumentException>(() => Work(source: "not-a-digest"));
        var callerAssertedOnly = Work();
        Assert.Equal("test-policy-v1", callerAssertedOnly.ProvenancePolicyVersion);
        Assert.Equal("assertion-1", callerAssertedOnly.ProvenanceAssertionId);
        Assert.Throws<ArgumentException>(() => Work(profile: " "));
        Assert.Throws<ArgumentOutOfRangeException>(() => Work(inferenceBudget: -1));
        Assert.Throws<ArgumentException>(() => Work(windows: Array.Empty<SceneWorkEvidenceWindow>()));
        var oversizedSchedule = Enumerable.Range(0, SceneWorkContractPrototype.MaxScheduledWindows + 1)
            .Select(index => new SceneWorkEvidenceWindow(index * 2L, index * 2L, index * 2L + 1, "scheduled"))
            .ToArray();
        var oversizedBoundaries = new SceneBoundarySnapshot(100_000, Array.Empty<long>());
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.CreateWork(
            oversizedBoundaries, SourceA, TransformA, "profile-1", "projection-1",
            "scene", "state", 0, 100_000, oversizedSchedule, "reason", 1, 1,
            SceneWorkContractPrototype.CreateCandidateProvenanceAssertion(oversizedBoundaries, "scene", 0, 100_000,
                oversizedSchedule[0], "test-policy-v1", "assertion-1", "explicit-test-validation")));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, "a"), new SceneWorkEvidenceWindow(5_200, 5_500, 6_500, "b") }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(4_999, 5_000, 6_000, "outside-observation") }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, " ") }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000,
            "observed-bounds", new[] { 4_999L, 5_100L }, new[] { 0, 1 }, "none", 5_000, 6_000) }));
        Assert.Throws<ArgumentException>(() => Work(windows: new[] { new SceneWorkEvidenceWindow(5_150, 5_000, 6_000,
            "observation-not-a-frame", new[] { 5_100L }, new[] { 0 }) }));

        var work = Work();
        var valid = Result(work);
        SceneWorkContractPrototype.ValidateResult(work, valid);
        var declaredDirectionalCoverage = Assert.Single(valid.Samples).Artifact.DirectionalCoverage;
        Assert.Equal("partial", declaredDirectionalCoverage.Status);
        Assert.Single(declaredDirectionalCoverage.UnresolvedDirections!);
        var wrongRange = valid with { Samples = new[] { ArtifactSample(5_100, 5_100, 6_000) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, wrongRange));
        var malformedHash = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference("bad-hash", 16, "opaque", "format-v1", DirectionalCoverage())) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, malformedHash));
        var malformedDimensions = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), 16, "opaque", "format-v1", DirectionalCoverage(), new[] { 4, 0 })) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, malformedDimensions));
        var emptyDimensions = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), 16, "opaque", "format-v1", DirectionalCoverage(), Array.Empty<int>())) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, emptyDimensions));
        var malformedLength = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), 0, "opaque", "format-v1", DirectionalCoverage())) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, malformedLength));
        var oversizedLength = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), SceneWorkContractPrototype.MaxArtifactBytes + 1, "opaque", "format-v1", DirectionalCoverage())) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, oversizedLength));
        var oversizedDimension = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), 16, "opaque", "format-v1", DirectionalCoverage(), new[] { SceneWorkContractPrototype.MaxDimensionValue + 1 })) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, oversizedDimension));
        var tooManyDimensions = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), 16, "opaque", "format-v1", DirectionalCoverage(), Enumerable.Repeat(1, SceneWorkContractPrototype.MaxDimensionCount + 1).ToArray())) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, tooManyDimensions));
        var oversizedEncoding = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), 16, new string('x', SceneWorkContractPrototype.MaxEncodingTextLength + 1), "format-v1", DirectionalCoverage())) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, oversizedEncoding));
        var missingDirectionalCoverage = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), 16, "opaque", "format-v1", null!)) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, missingDirectionalCoverage));
        var malformedMask = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), 16, "opaque", "format-v1",
                new SceneDirectionalCoverage(new SceneDirectionalCoverageMask("bad-hash", 16, "mask", "v1"), "coord-v1", "complete", "unknown", Array.Empty<SceneUnresolvedDirection>()))) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, malformedMask));
        var contradictoryDirectionStatus = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), 16, "opaque", "format-v1", DirectionalCoverage("complete"))) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, contradictoryDirectionStatus));
        var tooManyUnresolvedDirections = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), 16, "opaque", "format-v1", DirectionalCoverage("partial",
                Enumerable.Range(0, SceneWorkContractPrototype.MaxDirections + 1).Select(index => new SceneUnresolvedDirection($"d{index}", "unresolved")).ToArray()))) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, tooManyUnresolvedDirections));
        var atDefensiveLimits = valid with { Samples = new[] { ArtifactSample(5_100, 5_000, 6_000,
            new SceneRadianceArtifactReference(new string('e', 64), SceneWorkContractPrototype.MaxArtifactBytes,
                new string('x', SceneWorkContractPrototype.MaxEncodingTextLength), new string('v', SceneWorkContractPrototype.MaxEncodingTextLength),
                DirectionalCoverage("complete", Array.Empty<SceneUnresolvedDirection>()),
                Enumerable.Repeat(SceneWorkContractPrototype.MaxDimensionValue, SceneWorkContractPrototype.MaxDimensionCount).ToArray())) } };
        SceneWorkContractPrototype.ValidateResult(work, atDefensiveLimits);
        var wrongTimestamp = valid with { Samples = new[] { ArtifactSample(5_200, 5_000, 6_000) } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, wrongTimestamp));
        var missingCoverage = valid with { Coverage = Array.Empty<SceneWorkCoverageInterval>() };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, missingCoverage));
        var tooManyCoverageIntervals = valid with { Coverage = Enumerable.Repeat(
            new SceneWorkCoverageInterval(5_000, 6_000, "covered", "done"),
            SceneWorkContractPrototype.MaxCoverageIntervals + 1).ToArray() };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, tooManyCoverageIntervals));
        var invalidCoverage = valid with { Coverage = new[] { new SceneWorkCoverageInterval(4_999, 6_000, "covered", "done") } };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, invalidCoverage));
        var unresolvedWindow = valid with
        {
            Samples = Array.Empty<SceneWorkResultSample>(),
            Coverage = new[] { new SceneWorkCoverageInterval(5_000, 6_000, "unresolved", "budget-exhausted") },
            FrameOutcomes = new[] { new SceneWorkFrameOutcome(5_100, "unresolved", "budget-exhausted") }
        };
        SceneWorkContractPrototype.ValidateResult(work, unresolvedWindow);
        var unreportedWindow = valid with
        {
            Samples = Array.Empty<SceneWorkResultSample>(),
            Coverage = Array.Empty<SceneWorkCoverageInterval>()
        };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, unreportedWindow));
        var emptySuccess = Result(work) with { Samples = Array.Empty<SceneWorkResultSample>(), Coverage = Array.Empty<SceneWorkCoverageInterval>() };
        Assert.Throws<ArgumentException>(() => SceneWorkContractPrototype.ValidateResult(work, emptySuccess));
    }

    private static SceneWorkItem Work(SceneBoundarySnapshot? boundaries = null, string source = SourceA,
        string transform = TransformA, string profile = "profile-1", string projection = "projection-1",
        long sceneStart = 5_000, long sceneEnd = 10_000, int inferenceBudget = 2, int refinementBudget = 3,
        IReadOnlyList<SceneWorkEvidenceWindow>? windows = null, string policyVersion = "test-policy-v1",
        string validationReason = "explicit-test-validation", string assertionId = "assertion-1") =>
        CreateWork(boundaries ?? new SceneBoundarySnapshot(10_000, new long[] { 5_000 }), source, transform,
            profile, projection, sceneStart, sceneEnd, inferenceBudget, refinementBudget, windows, policyVersion, validationReason, assertionId);

    private static SceneWorkItem CreateWork(SceneBoundarySnapshot boundaries, string source, string transform,
        string profile, string projection, long sceneStart, long sceneEnd, int inferenceBudget, int refinementBudget,
        IReadOnlyList<SceneWorkEvidenceWindow>? windows, string policyVersion = "test-policy-v1",
        string validationReason = "explicit-test-validation", string assertionId = "assertion-1")
    {
        var selectedWindows = windows ?? new[] { new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, "representative-observation") };
        var decisionProposal = selectedWindows.Count == 0
            ? new SceneWorkEvidenceWindow(5_100, 5_000, 6_000, "representative-observation")
            : selectedWindows[0];
        return SceneWorkContractPrototype.CreateWork(boundaries, source, transform, profile, projection,
            "scene-1", "state-1", sceneStart, sceneEnd, selectedWindows, "explicit-scene-analysis",
            inferenceBudget, refinementBudget,
            SceneWorkContractPrototype.CreateCandidateProvenanceAssertion(boundaries, "scene-1", sceneStart,
                sceneEnd, decisionProposal, policyVersion, assertionId, validationReason));
    }

    private static SceneWorkResult Result(SceneWorkItem work, long inferencePasses = 1, long refinementPasses = 0) => new(
        work.ContractVersion, work.WorkIdentity, work.SourceDigest, work.SourceTimeTransformDigest,
        work.BoundaryFingerprint, work.ProfileVersion, work.ProjectionVersion, work.SceneIdentity,
        work.StateIdentity, work.SceneStartMs, work.SceneEndMs, inferencePasses, refinementPasses,
        work.EvidenceWindows.Select(window => ArtifactSample(window.ObservationTimeMs,
            window.ApplicableStartMs, window.ApplicableEndMs)).ToArray(),
        work.EvidenceWindows.Select(window => new SceneWorkCoverageInterval(window.ApplicableStartMs,
            window.ApplicableEndMs, "covered", "applicability-declared")).ToArray())
        {
            FrameOutcomes = work.EvidenceWindows.SelectMany(window => window.ValidInputIndices
                .Select(index => new SceneWorkFrameOutcome(window.InputTimestampsMs[index], "artifact"))).ToArray()
        };

    private static SceneWorkResultSample ArtifactSample(long observed, long start, long end,
        SceneRadianceArtifactReference? artifact = null) => new(observed, start, end,
            artifact ?? new SceneRadianceArtifactReference(new string('a', 64), 128, "opaque-radiance", "prototype-v1", DirectionalCoverage(), new[] { 32, 16 }));

    private static SceneDirectionalCoverage DirectionalCoverage(string status = "partial",
        IReadOnlyList<SceneUnresolvedDirection>? unresolved = null) => new(
        new SceneDirectionalCoverageMask(new string('b', 64), 64, "opaque-mask", "mask-v1", new[] { 8, 4 }),
        "canonical-x-right-y-up-z-front", status, "uncalibrated-metadata-only",
        unresolved ?? new[] { new SceneUnresolvedDirection("direction-token-1", "not-sampled") });
}
