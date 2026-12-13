using System.Text.Json;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>ILLUM-004 @unit: provisional interval planner only; no detector or lighting-quality claim.</summary>
public sealed class SceneIntervalPlannerTests
{
    [Fact]
    public void Normalizes_boundaries_and_never_plans_empty_or_cross_boundary_intervals()
    {
        var plan = Plan(10_000, new long[] { 0, 5_000, 5_000, 10_000 }, 2_000);
        Assert.Equal(new long[] { 0, 5_000 }, plan.Windows.Select(x => x.ProposedRangeStartMs));
        Assert.Equal(new long[] { 5_000, 10_000 }, plan.Windows.Select(x => x.ProposedRangeEndMs));
        Assert.All(plan.Windows, x => Assert.InRange(x.ObservedStartMs, 0, 10_000));
        Assert.Empty(plan.UnresolvedRanges);
        Assert.Contains("illum-001-selection-policy-not-supplied", plan.SelectionUnresolvedReason);
        Assert.All(plan.Windows, window => Assert.True(window.IsUnvalidatedProposal));
    }

    [Fact]
    public void Long_and_short_stable_scenes_each_get_one_window_independent_of_duration()
    {
        var shortPlan = Plan(4_000, Array.Empty<long>(), 2_000);
        var longPlan = Plan(400_000, Array.Empty<long>(), 2_000);
        Assert.Single(shortPlan.Windows);
        Assert.Single(longPlan.Windows);
        Assert.Equal(199_000, longPlan.Windows[0].ObservedStartMs);
        Assert.Equal(201_000, longPlan.Windows[0].ObservedEndMs);
    }

    [Fact]
    public void Translation_of_movie_timeline_translates_window_without_grid_effect()
    {
        var first = Plan(20_000, new long[] { 1_000, 9_000 }, 2_000,
            new[] { new SceneChangeEvidence(3_000, 5_000, "observed-change") }, 1);
        var second = Plan(30_000, new long[] { 11_000, 19_000 }, 2_000,
            new[] { new SceneChangeEvidence(13_000, 15_000, "observed-change") }, 1);
        var firstRefinement = first.Windows.Single(x => x.Kind == "evidence-refinement");
        var translatedRefinement = second.Windows.Single(x => x.Kind == "evidence-refinement");
        Assert.Equal((firstRefinement.ObservedStartMs, firstRefinement.ObservedEndMs),
            (translatedRefinement.ObservedStartMs - 10_000, translatedRefinement.ObservedEndMs - 10_000));
    }

    [Fact]
    public void Short_scene_reports_only_in_scene_observation_and_padding_separately()
    {
        var plan = Plan(700, Array.Empty<long>(), 2_000);
        var window = Assert.Single(plan.Windows);
        Assert.Equal((0L, 700L), (window.ObservedStartMs, window.ObservedEndMs));
        Assert.Equal((650L, 650L), (window.PaddingBeforeMs, window.PaddingAfterMs));
        Assert.True(window.PaddingMaskRequired);
        Assert.Equal(0, window.ObservedStartMs);
    }

    [Fact]
    public void Explicit_evidence_adds_refinement_and_budget_exhaustion_preserves_unresolved_range()
    {
        var evidence = new[] { new SceneChangeEvidence(2_000, 3_000, "caller-observed-lighting-change") };
        var refined = Plan(10_000, Array.Empty<long>(), 1_000, evidence, 1);
        Assert.Equal(2, refined.Windows.Count);
        var refinement = refined.Windows.Single(x => x.Kind == "evidence-refinement");
        Assert.Equal(evidence[0].Reason, Assert.Single(refinement.Reasons));
        Assert.True(refinement.IsUnvalidatedProposal);
        Assert.True(refinement.OverlapsAnotherProposal);
        Assert.Empty(refined.UnresolvedRanges);

        var exhausted = Plan(10_000, Array.Empty<long>(), 1_000, evidence, 0);
        Assert.Single(exhausted.Windows);
        Assert.Equal(new UnresolvedSceneRange(2_000, 3_000, evidence[0].Reason), Assert.Single(exhausted.UnresolvedRanges));
    }

    [Fact]
    public void Evidence_crossing_existing_cut_splits_at_boundary()
    {
        var plan = Plan(10_000, new long[] { 5_000 }, 1_000,
            new[] { new SceneChangeEvidence(4_000, 6_000, "explicit-event") }, 2);
        var refinements = plan.Windows.Where(x => x.Kind == "evidence-refinement").ToArray();
        Assert.Equal(2, refinements.Length);
        Assert.Equal((4_000L, 5_000L), (refinements[0].ProposedRangeStartMs, refinements[0].ProposedRangeEndMs));
        Assert.Equal((5_000L, 6_000L), (refinements[1].ProposedRangeStartMs, refinements[1].ProposedRangeEndMs));
        Assert.Equal((4_000L, 5_000L), (refinements[0].ObservedStartMs, refinements[0].ObservedEndMs));
        Assert.Equal((5_000L, 6_000L), (refinements[1].ObservedStartMs, refinements[1].ObservedEndMs));
    }

    [Fact]
    public void Identical_and_overlapping_evidence_merge_without_duplicate_work_and_keep_distinct_reasons()
    {
        var evidence = new[]
        {
            new SceneChangeEvidence(1_000, 2_000, "change-a"),
            new SceneChangeEvidence(1_000, 2_000, "change-a"),
            new SceneChangeEvidence(1_500, 2_500, "change-b")
        };
        var plan = Plan(10_000, Array.Empty<long>(), 1_000, evidence, 1);
        var refinement = Assert.Single(plan.Windows, x => x.Kind == "evidence-refinement");
        Assert.Equal((1_000L, 2_500L), (refinement.ProposedRangeStartMs, refinement.ProposedRangeEndMs));
        Assert.Equal(new[] { "change-a", "change-b" }, refinement.Reasons);
        Assert.Equal(1, plan.Windows.Count(x => x.Kind == "evidence-refinement"));
        Assert.Equal(1_250, refinement.ObservedStartMs);
        Assert.Equal(2_250, refinement.ObservedEndMs);
        Assert.True(refinement.IsUnvalidatedProposal);
        Assert.True(refinement.OverlapsAnotherProposal);
    }

    [Fact]
    public void Evidence_order_does_not_change_plan_or_which_unique_work_exhausts_budget()
    {
        var evidence = new[]
        {
            new SceneChangeEvidence(1_000, 2_000, "a"),
            new SceneChangeEvidence(5_000, 6_000, "b"),
            new SceneChangeEvidence(8_000, 9_000, "c")
        };
        var first = Plan(10_000, Array.Empty<long>(), 1_000, evidence, 1);
        var reversed = Plan(10_000, Array.Empty<long>(), 1_000, evidence.Reverse().ToArray(), 1);
        Assert.Equal(
            first.Windows.Select(x => (x.ProposedRangeStartMs, x.ProposedRangeEndMs, x.ObservedStartMs, x.ObservedEndMs,
                x.Kind, string.Join("|", x.Reasons), x.IsUnvalidatedProposal, x.OverlapsAnotherProposal)),
            reversed.Windows.Select(x => (x.ProposedRangeStartMs, x.ProposedRangeEndMs, x.ObservedStartMs, x.ObservedEndMs,
                x.Kind, string.Join("|", x.Reasons), x.IsUnvalidatedProposal, x.OverlapsAnotherProposal)));
        Assert.Equal(first.UnresolvedRanges, reversed.UnresolvedRanges);
        Assert.Equal(new[] { "b", "c" }, first.UnresolvedRanges.Select(x => x.Reason));
    }

    [Fact]
    public void Per_scene_budget_does_not_let_an_earlier_scene_starve_later_scenes()
    {
        var evidence = new[]
        {
            new SceneChangeEvidence(1_000, 2_000, "scene-one-a"),
            new SceneChangeEvidence(3_000, 4_000, "scene-one-b"),
            new SceneChangeEvidence(6_000, 7_000, "scene-two-a"),
            new SceneChangeEvidence(8_000, 9_000, "scene-two-b")
        };
        var plan = Plan(10_000, new long[] { 5_000 }, 1_000, evidence, 1);

        Assert.Equal(new[] { (1_000L, 2_000L), (6_000L, 7_000L) },
            plan.Windows.Where(x => x.Kind == "evidence-refinement")
                .Select(x => (x.ProposedRangeStartMs, x.ProposedRangeEndMs)));
        Assert.Equal(new[] { "scene-one-b", "scene-two-b" }, plan.UnresolvedRanges.Select(x => x.Reason));
    }

    [Fact]
    public void Split_evidence_receives_a_separate_budget_in_each_scene()
    {
        var plan = Plan(10_000, new long[] { 5_000 }, 1_000,
            new[] { new SceneChangeEvidence(4_000, 6_000, "cross-cut") }, 1);

        Assert.Equal(new[] { (4_000L, 5_000L), (5_000L, 6_000L) },
            plan.Windows.Where(x => x.Kind == "evidence-refinement")
                .Select(x => (x.ProposedRangeStartMs, x.ProposedRangeEndMs)));
        Assert.Empty(plan.UnresolvedRanges);
    }

    [Fact]
    public void Budget_is_spent_per_merged_interval_and_exhaustion_keeps_every_unresolved_reason()
    {
        var evidence = new[]
        {
            new SceneChangeEvidence(1_000, 2_000, "a"),
            new SceneChangeEvidence(1_500, 2_500, "b"),
            new SceneChangeEvidence(5_000, 6_000, "c"),
            new SceneChangeEvidence(5_000, 6_000, "d")
        };
        var plan = Plan(10_000, Array.Empty<long>(), 1_000, evidence, 1);
        Assert.Single(plan.Windows, x => x.Kind == "evidence-refinement");
        Assert.Equal(new[] { "c", "d" }, plan.UnresolvedRanges.Select(x => x.Reason));
        Assert.All(plan.UnresolvedRanges, x => Assert.Equal((5_000L, 6_000L), (x.StartMs, x.EndMs)));
    }

    [Fact]
    public void Invalid_ranges_and_parameters_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Plan(0, Array.Empty<long>(), 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Plan(1, Array.Empty<long>(), 0));
        Assert.Throws<ArgumentException>(() => Plan(10, Array.Empty<long>(), 1,
            new[] { new SceneChangeEvidence(3, 3, "empty") }, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Plan(10, new long[] { 11 }, 1));
        Assert.Throws<ArgumentException>(() => SceneIntervalPlanner.Plan(
            new SceneBoundarySnapshot(10, Array.Empty<long>()), 1,
            new SceneChangeEvidence[] { null! }, 0));
    }

    [Fact]
    public void Ground_truth_long_and_short_holds_each_propose_one_scene_window()
    {
        using var fixture = LoadGroundTruth();
        var longHold = FindTemporalScene(fixture.RootElement, "long-hold");
        var shortHold = FindTemporalScene(fixture.RootElement, "short-hold");

        var longPlan = Plan(longHold.GetProperty("durationMs").GetInt64(), Array.Empty<long>(), 1_000);
        var shortPlan = Plan(shortHold.GetProperty("durationMs").GetInt64(), Array.Empty<long>(), 1_000);

        Assert.Single(longPlan.Windows);
        Assert.Single(shortPlan.Windows);
        Assert.Equal("scene-representative", longPlan.Windows[0].Kind);
        Assert.Equal("scene-representative", shortPlan.Windows[0].Kind);
    }

    [Fact]
    public void Ground_truth_visible_event_observations_can_supply_explicit_refinement_evidence()
    {
        using var fixture = LoadGroundTruth();
        var temporalScene = FindTemporalScene(fixture.RootElement, "cuts-and-lighting");
        var boundaries = temporalScene.GetProperty("eventTimesMs").EnumerateArray()
            .Select(value => value.GetInt64()).ToArray();
        var evidence = temporalScene.GetProperty("observations").EnumerateArray()
            .Select(observation => new SceneChangeEvidence(
                observation.GetProperty("timeMs").GetInt64(),
                observation.GetProperty("timeMs").GetInt64() + 1,
                observation.GetProperty("kind").GetString()!))
            .ToArray();

        var plan = Plan(temporalScene.GetProperty("durationMs").GetInt64(), boundaries, 500, evidence, 1);

        Assert.Equal(2, plan.Windows.Count(window => window.Kind == "evidence-refinement"));
        Assert.All(plan.Windows.Where(window => window.Kind == "evidence-refinement"), window =>
        {
            Assert.Single(window.Reasons);
            Assert.True(window.IsUnvalidatedProposal);
        });
        Assert.Empty(plan.UnresolvedRanges);
    }

    [Fact]
    public void Ground_truth_flash_and_fade_observations_are_preserved_as_exact_explicit_evidence()
    {
        using var fixture = LoadGroundTruth();
        var temporalScene = FindTemporalScene(fixture.RootElement, "brightness-flash-fade");
        var duration = temporalScene.GetProperty("durationMs").GetInt64();
        var evidence = temporalScene.GetProperty("observations").EnumerateArray()
            .Select(observation => (Time: observation.GetProperty("timeMs").GetInt64(),
                Kind: observation.GetProperty("kind").GetString()!))
            .Where(item => item.Time < duration)
            .Select(item => new SceneChangeEvidence(item.Time, item.Time + 1, item.Kind))
            .ToArray();

        var plan = Plan(duration, Array.Empty<long>(), 500, evidence, evidence.Length);
        var refinements = plan.Windows.Where(window => window.Kind == "evidence-refinement").ToArray();

        Assert.Equal(evidence.Length, refinements.Length);
        Assert.Equal(evidence.Select(item => (item.StartMs, item.EndMs, item.Reason)),
            refinements.Select(window => (window.ProposedRangeStartMs, window.ProposedRangeEndMs, Assert.Single(window.Reasons))));
        Assert.Empty(plan.UnresolvedRanges);
        Assert.All(refinements, window => Assert.Equal(500, window.ObservedEndMs - window.ObservedStartMs));
        // Exact evidence and contextual window placement are provisional, uncalibrated choices;
        // this verifies neither event detection, temporal lighting quality, nor coverage.
    }

    [Fact]
    public void One_millisecond_flash_gets_context_and_clamps_at_scene_edges_without_crossing_cuts()
    {
        var plan = Plan(10_000, new long[] { 5_000 }, 1_000,
            new[] { new SceneChangeEvidence(0, 1, "start-flash"),
                new SceneChangeEvidence(4_999, 5_000, "cut-edge"),
                new SceneChangeEvidence(9_999, 10_000, "end-flash") }, 3);
        var refinements = plan.Windows.Where(x => x.Kind == "evidence-refinement").ToArray();
        Assert.Equal(new[] { (0L, 1L), (4_999L, 5_000L), (9_999L, 10_000L) },
            refinements.Select(x => (x.ProposedRangeStartMs, x.ProposedRangeEndMs)));
        Assert.Equal(new[] { (0L, 1_000L), (4_000L, 5_000L), (9_000L, 10_000L) },
            refinements.Select(x => (x.ObservedStartMs, x.ObservedEndMs)));
        Assert.All(refinements, x => Assert.Equal((0L, 0L), (x.PaddingBeforeMs, x.PaddingAfterMs)));
    }

    [Fact]
    public void Refinement_padding_occurs_only_when_scene_is_shorter_than_requested_window()
    {
        var plan = Plan(100, Array.Empty<long>(), 1_000,
            new[] { new SceneChangeEvidence(50, 51, "flash") }, 1);
        var refinement = Assert.Single(plan.Windows, x => x.Kind == "evidence-refinement");
        Assert.Equal((50L, 51L), (refinement.ProposedRangeStartMs, refinement.ProposedRangeEndMs));
        Assert.Equal((0L, 100L), (refinement.ObservedStartMs, refinement.ObservedEndMs));
        Assert.Equal((450L, 450L), (refinement.PaddingBeforeMs, refinement.PaddingAfterMs));
    }

    [Fact]
    public void Extreme_duration_and_window_arithmetic_remains_in_scene()
    {
        var duration = long.MaxValue;
        var plan = Plan(duration, Array.Empty<long>(), long.MaxValue,
            new[] { new SceneChangeEvidence(duration - 1, duration, "last-ms") }, 1);
        var refinement = Assert.Single(plan.Windows, x => x.Kind == "evidence-refinement");
        Assert.Equal((0L, duration), (refinement.ObservedStartMs, refinement.ObservedEndMs));
        Assert.Equal((duration - 1, duration), (refinement.ProposedRangeStartMs, refinement.ProposedRangeEndMs));
    }

    [Fact]
    public void Unchanged_visible_observation_does_not_establish_hidden_offscreen_change()
    {
        using var fixture = LoadGroundTruth();
        var temporalScene = FindTemporalScene(fixture.RootElement, "visually-unchanged-offscreen-change");
        var observation = Assert.Single(temporalScene.GetProperty("observations").EnumerateArray().ToArray());
        Assert.Equal("stable", observation.GetProperty("kind").GetString());

        // Deliberately pass only the available visible observation: the fixture's hidden state/event
        // annotations are ground truth, not planner observations and cannot fabricate evidence.
        var plan = Plan(temporalScene.GetProperty("durationMs").GetInt64(), Array.Empty<long>(), 1_000);

        Assert.Single(plan.Windows);
        Assert.DoesNotContain(plan.Windows, window => window.Kind == "evidence-refinement");
        Assert.Empty(plan.UnresolvedRanges);
    }

    private static JsonDocument LoadGroundTruth() => JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "illumination", "ground-truth.json")));

    private static JsonElement FindTemporalScene(JsonElement root, string name) =>
        root.GetProperty("temporalScenes").EnumerateArray()
            .Single(scene => scene.GetProperty("name").GetString() == name);

    private static ScenePlan Plan(long duration, long[] boundaries, long window,
        IReadOnlyList<SceneChangeEvidence>? evidence = null, int budget = 0) =>
        SceneIntervalPlanner.Plan(new SceneBoundarySnapshot(duration, boundaries), window, evidence, budget);
}
