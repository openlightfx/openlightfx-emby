using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class SceneIlluminationInputExtractorTests
{
    [Fact(DisplayName = "ILLUM-005 @unit scene evidence selects stable in-boundary model windows")]
    public void RepresentativeWindowUsesStableInteriorAndNeverCrossesSelectedSceneBounds()
    {
        var observations = Enumerable.Range(0, 10).Select(index => Solid((byte)(index == 4 ? 240 : 70))).ToArray();

        var window = SceneRepresentativeWindowSelector.Select(10_000, 20_000, observations);

        Assert.Equal(21, window.FrameTimestampsMs.Count);
        Assert.All(window.FrameTimestampsMs, time => Assert.InRange(time, 10_000, 19_999));
        Assert.Equal(window.FrameTimestampsMs.Order(), window.FrameTimestampsMs);
        Assert.Equal(window.FrameTimestampsMs.Count, window.FrameTimestampsMs.Distinct().Count());
        Assert.Contains("stability/median-representativeness", window.SelectionReason);
        Assert.InRange(window.StartMs, 10_000, 19_159);
        Assert.InRange(window.EndMs, window.StartMs + 1, 20_000);
    }

    [Fact(DisplayName = "ILLUM-005 @unit evidence-driven feature changes create bounded stable-state jobs")]
    public void SustainedLowResolutionChangeSplitsStableStatesAndKeepsTransitionGapUnresolved()
    {
        var observations = Enumerable.Range(0, 8).Select(index => Solid((byte)(index < 4 ? 70 : 150))).ToArray();
        var boundaries = new SceneBoundarySnapshot(8_000, Array.Empty<long>());

        var plan = SceneRepresentativeWindowSelector.PlanEvidenceWindows(boundaries, 0, 8_000, observations);

        Assert.Equal(2, plan.Windows.Count);
        Assert.All(plan.Windows, window => Assert.All(window.FrameTimestampsMs,
            timestamp => Assert.InRange(timestamp, window.ApplicableStartMs, window.ApplicableEndMs - 1)));
        Assert.Contains(plan.UnresolvedRanges, range => range.StartMs == 3_001 && range.EndMs == 4_000
            && range.Reason == "observed-low-resolution-change-transition-not-inferred");
        Assert.Contains(plan.UnresolvedRanges, range => range.StartMs == 7_001 && range.EndMs == 8_000
            && range.Reason == "scene-tail-outside-observation-evidence");
    }

    [Fact(DisplayName = "ILLUM-005 @unit per-scene refinement budget leaves excess states unresolved")]
    public void EvidenceBudgetExhaustionDoesNotScheduleAClockGridFallback()
    {
        var observations = Enumerable.Range(0, 8).Select(index => Solid((byte)(index < 4 ? 70 : 150))).ToArray();

        var plan = SceneRepresentativeWindowSelector.PlanEvidenceWindows(new SceneBoundarySnapshot(8_000, Array.Empty<long>()),
            0, 8_000, observations, maximumWindowsPerScene: 1);

        Assert.Single(plan.Windows);
        Assert.Contains(plan.UnresolvedRanges, range => range.StartMs == 3_001 && range.EndMs == 4_000);
        Assert.Contains(plan.UnresolvedRanges, range => range.Reason.Contains("scene-refinement-budget-exhausted", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "ILLUM-005 @unit inference windows enforce consecutive 24 fps VFR timestamps")]
    public void InputCadenceRequiresConsecutiveApproximate24FpsVfrTimestamps()
    {
        var vfr = Enumerable.Range(0, 21).Select(index => 1000L + (long)Math.Round(index * 1000d / 24)).ToArray();
        SceneRepresentativeWindowSelector.ValidateInferenceCadence(vfr);

        Assert.Throws<InvalidDataException>(() => SceneRepresentativeWindowSelector.ValidateInferenceCadence(new long[] { 0, 1000, 2000 }));
        var jitter = vfr.ToArray();
        jitter[10] += 3;
        Assert.Throws<InvalidDataException>(() => SceneRepresentativeWindowSelector.ValidateInferenceCadence(jitter));
        Assert.Throws<InvalidDataException>(() => SceneRepresentativeWindowSelector.ValidateInferenceCadence(new long[] { 500, 300 }));
    }

    [Fact(DisplayName = "ILLUM-005 @unit unsupported black or clipped scene does not invent inputs")]
    public void BlackOrClippedOnlySceneIsRejectedInsteadOfInventingModelInputs()
    {
        Assert.Throws<InvalidDataException>(() => SceneRepresentativeWindowSelector.Select(0, 5000,
            Enumerable.Range(0, 5).Select(_ => Solid(0)).ToArray()));
        Assert.Throws<InvalidDataException>(() => SceneRepresentativeWindowSelector.Select(0, 5000,
            Enumerable.Range(0, 5).Select(_ => Solid(255)).ToArray()));
    }

    [Fact(DisplayName = "ILLUM-005 @unit malformed and overlong scene inputs fail closed")]
    public void MalformedFramesAndOverlongScenesAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => SceneRepresentativeWindowSelector.Select(0, 5000, new[] { new byte[1] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => SceneRepresentativeWindowSelector.Select(0,
            SceneIlluminationHttpWorkerClient.MaxSceneDurationMs + 1, new[] { Solid(80) }));
    }

    private static byte[] Solid(byte value)
    {
        var frame = new byte[SceneRepresentativeWindowSelector.ObservationBytes];
        Array.Fill(frame, value);
        return frame;
    }
}
