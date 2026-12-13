using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace OpenLightFX.Emby.Studio;

/// <summary>
/// INTERNAL/UNINTEGRATED ILLUM-004 → ILLUM-002 seam prototype. This is an in-memory identity
/// and opaque artifact-metadata validation model, not a public endpoint, selected radiance format,
/// finalized worker protocol, or durable ledger. Per-item self-reported pass caps do not enforce a
/// scene-total budget or constrain retries; a future durable shared ledger is required. Opaque bytes
/// are never inspected or physically validated.
/// </summary>
public static class SceneWorkContractPrototype
{
    public const string Version = "internal-scene-work-prototype-1";
    // Defensive prototype caps only; the 64-frame schedule cap is provisional. VFR schedules above
    // it are rejected, never silently sampled. Mapping millisecond padding to a frame schedule/profile
    // remains unvalidated; no media or production behavior is verified.
    public const long MaxArtifactBytes = 64L * 1024 * 1024;
    public const int MaxDimensionCount = 8;
    public const int MaxDimensionValue = 1_000_000;
    public const int MaxScheduledWindows = 1_024;
    public const int MaxCoverageIntervals = 1_024;
    public const int MaxDirections = 256;
    public const int MaxEncodingTextLength = 128;
    public const int MaxReasonLength = 512;
    public const int MaxCoordinateConventionLength = 128;
    public const int MaxUncertaintyLength = 512;
    public const int MaxIdentityTextLength = 256;

    /// <summary>Builds an in-memory identity envelope only. No executable or approval path consumes this result.</summary>
    public static SceneWorkItem CreateWork(SceneBoundarySnapshot boundaries,
        string sourceDigest, string sourceTimeTransformDigest,
        string profileVersion, string projectionVersion,
        string sceneIdentity, string stateIdentity, long sceneStartMs, long sceneEndMs,
        IReadOnlyList<SceneWorkEvidenceWindow> evidenceWindows, string reason,
        int inferenceBudget, int refinementBudget, SceneCandidateProvenanceAssertion provenanceAssertion)
    {
        ArgumentNullException.ThrowIfNull(boundaries);
        ArgumentNullException.ThrowIfNull(evidenceWindows);
        ArgumentNullException.ThrowIfNull(provenanceAssertion);
        if (!IsBoundedText(provenanceAssertion.Reason, MaxReasonLength) ||
            !IsBoundedText(provenanceAssertion.PolicyVersion, MaxIdentityTextLength) ||
            !IsBoundedText(provenanceAssertion.AssertionId, MaxIdentityTextLength))
            throw new ArgumentException("Caller-asserted provenance requires bounded policy-version, assertion-id, and reason labels.", nameof(provenanceAssertion));
        ValidateDigest(sourceDigest, nameof(sourceDigest));
        ValidateDigest(sourceTimeTransformDigest, nameof(sourceTimeTransformDigest));
        RequireBoundedText(profileVersion, MaxIdentityTextLength, nameof(profileVersion));
        RequireBoundedText(projectionVersion, MaxIdentityTextLength, nameof(projectionVersion));
        RequireBoundedText(sceneIdentity, MaxIdentityTextLength, nameof(sceneIdentity));
        RequireBoundedText(stateIdentity, MaxIdentityTextLength, nameof(stateIdentity));
        RequireBoundedText(reason, MaxReasonLength, nameof(reason));
        if (evidenceWindows.Count != 1)
            throw new ArgumentException("Each work item must contain exactly one planner proposal/window.", nameof(evidenceWindows));
        if (inferenceBudget < 0 || refinementBudget < 0)
            throw new ArgumentOutOfRangeException(nameof(inferenceBudget), "Budgets must be nonnegative.");

        var plan = SceneIntervalPlanner.Plan(boundaries, 1);
        if (!plan.Windows.Any(scene => scene.ProposedRangeStartMs == sceneStartMs && scene.ProposedRangeEndMs == sceneEndMs))
            throw new ArgumentException("Work range must exactly match one normalized authoritative scene.", nameof(sceneStartMs));

        var windows = evidenceWindows.OrderBy(window => window?.ApplicableStartMs ?? long.MinValue)
            .ThenBy(window => window?.ApplicableEndMs ?? long.MinValue)
            .ThenBy(window => window?.ObservationTimeMs ?? long.MinValue)
            .ThenBy(window => window?.Reason, StringComparer.Ordinal).ToArray();
        var seenObservationTimes = new HashSet<long>();
        var allValidFrameTimes = new HashSet<long>();
        foreach (var window in windows)
        {
            if (window is null || window.ApplicableStartMs < sceneStartMs || window.ApplicableEndMs <= window.ApplicableStartMs ||
                window.ApplicableEndMs > sceneEndMs ||
                window.ObservedStartMs < sceneStartMs || window.ObservedEndMs <= window.ObservedStartMs || window.ObservedEndMs > sceneEndMs ||
                window.ObservationTimeMs < sceneStartMs || window.ObservationTimeMs >= sceneEndMs ||
                !window.InputTimestampsMs.Select((time, index) => (time, index)).Any(frame =>
                    frame.time == window.ObservationTimeMs && window.ValidInputIndices.Contains(frame.index)) ||
                !IsBoundedText(window.ProposalKind, MaxIdentityTextLength) || window.ProposalReasons.Count > MaxScheduledWindows ||
                window.ProposalReasons.Any(reasonText => !IsBoundedText(reasonText, MaxReasonLength)) ||
                window.PaddingBeforeMs < 0 || window.PaddingAfterMs < 0 ||
                window.PaddingBeforeMs > long.MaxValue - (window.ObservedEndMs - window.ObservedStartMs) ||
                window.PaddingAfterMs != 0 && window.PaddingBeforeMs + (window.ObservedEndMs - window.ObservedStartMs) > long.MaxValue - window.PaddingAfterMs ||
                window.PaddingMaskRequired != (window.PaddingBeforeMs > 0 || window.PaddingAfterMs > 0) ||
                !IsBoundedText(window.Reason, MaxReasonLength) || !seenObservationTimes.Add(window.ObservationTimeMs) ||
                window.InputTimestampsMs is null || window.ValidInputIndices is null || window.InputTimestampsMs.Count == 0 ||
                window.InputTimestampsMs.Count > 64 || window.ValidInputIndices.Count == 0 ||
                window.ValidInputIndices.Any(index => index < 0 || index >= window.InputTimestampsMs.Count) ||
                window.ValidInputIndices.Distinct().Count() != window.ValidInputIndices.Count ||
                window.InputTimestampsMs.Any(time => time < window.ObservedStartMs || time >= window.ObservedEndMs) ||
                window.ValidInputIndices.Any(index => !allValidFrameTimes.Add(window.InputTimestampsMs[index])))
                throw new ArgumentException("Evidence windows must be valid, non-overlapping, uniquely observed, and contained within the scene.", nameof(evidenceWindows));
            if (!HasValidInputSchedule(window) || !PaddingMatchesSchedule(window))
                throw new ArgumentException("Input timestamps and padding metadata must agree: positive padding requires matching repeated invalid edge slots; zero padding permits none.", nameof(evidenceWindows));
        }

        var boundaryFingerprint = FingerprintBoundaries(boundaries);
        if (windows.Length != 1 || !Equal(provenanceAssertion.ProposalFingerprint,
                FingerprintCandidate(sceneIdentity, boundaryFingerprint, sceneStartMs, sceneEndMs, windows[0])))
            throw new ArgumentException("Caller-asserted provenance does not bind this exact scene, boundary snapshot, and complete proposal.", nameof(provenanceAssertion));
        var identityText = new CanonicalFields();
        identityText.Add(Version);
        identityText.Add(sourceDigest.ToLowerInvariant());
        identityText.Add(sourceTimeTransformDigest.ToLowerInvariant());
        identityText.Add(boundaryFingerprint);
        identityText.Add(profileVersion);
        identityText.Add(projectionVersion);
        identityText.Add(sceneIdentity);
        identityText.Add(stateIdentity);
        identityText.Add(sceneStartMs);
        identityText.Add(sceneEndMs);
        identityText.Add(reason);
        identityText.Add(provenanceAssertion.ProposalFingerprint);
        identityText.Add(provenanceAssertion.PolicyVersion);
        identityText.Add(provenanceAssertion.AssertionId);
        identityText.Add(provenanceAssertion.Reason);
        identityText.Add(inferenceBudget);
        identityText.Add(refinementBudget);
        identityText.Add(windows.Length);
        foreach (var window in windows)
        {
            identityText.Add(window.ProposalKind);
            identityText.Add(window.ProposalReasons.Count);
            foreach (var proposalReason in window.ProposalReasons) identityText.Add(proposalReason);
            identityText.Add(window.ObservationTimeMs);
            identityText.Add(window.ObservedStartMs);
            identityText.Add(window.ObservedEndMs);
            identityText.Add(window.ApplicableStartMs);
            identityText.Add(window.ApplicableEndMs);
            identityText.Add(window.PaddingBeforeMs);
            identityText.Add(window.PaddingAfterMs);
            identityText.Add(window.PaddingMaskRequired ? 1 : 0);
            identityText.Add(window.Reason);
            identityText.Add(window.InputTimestampsMs.Count);
            foreach (var timestamp in window.InputTimestampsMs) identityText.Add(timestamp);
            identityText.Add(window.ValidInputIndices.Count);
            foreach (var index in window.ValidInputIndices) identityText.Add(index);
            identityText.Add(window.PaddingConvention);
        }
        var workIdentity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identityText.Value))).ToLowerInvariant();
        return new SceneWorkItem(Version, workIdentity, sourceDigest.ToLowerInvariant(), sourceTimeTransformDigest.ToLowerInvariant(),
            boundaryFingerprint, profileVersion, projectionVersion, sceneIdentity, stateIdentity,
            sceneStartMs, sceneEndMs, windows, reason, inferenceBudget, refinementBudget,
            provenanceAssertion.ProposalFingerprint, provenanceAssertion.PolicyVersion,
            provenanceAssertion.AssertionId, provenanceAssertion.Reason);
    }

    /// <summary>Creates caller-asserted, non-authoritative provenance. It neither validates nor authorizes the candidate.</summary>
    public static SceneCandidateProvenanceAssertion CreateCandidateProvenanceAssertion(
        SceneBoundarySnapshot boundaries, string sceneIdentity, long sceneStartMs, long sceneEndMs,
        SceneWorkEvidenceWindow proposal, string policyVersion, string assertionId, string reason)
    {
        ArgumentNullException.ThrowIfNull(boundaries);
        ArgumentNullException.ThrowIfNull(proposal);
        RequireBoundedText(sceneIdentity, MaxIdentityTextLength, nameof(sceneIdentity));
        RequireBoundedText(policyVersion, MaxIdentityTextLength, nameof(policyVersion));
        RequireBoundedText(assertionId, MaxIdentityTextLength, nameof(assertionId));
        RequireBoundedText(reason, MaxReasonLength, nameof(reason));
        var fingerprint = FingerprintCandidate(sceneIdentity, FingerprintBoundaries(boundaries),
            sceneStartMs, sceneEndMs, proposal);
        return new SceneCandidateProvenanceAssertion(fingerprint, policyVersion, assertionId, reason);
    }

    /// <summary>Normalized boundary identity ignores labels and duplicate/endpoint markers.</summary>
    public static string FingerprintBoundaries(SceneBoundarySnapshot boundaries)
    {
        ArgumentNullException.ThrowIfNull(boundaries);
        var plan = SceneIntervalPlanner.Plan(boundaries, 1);
        var points = new SortedSet<long> { 0, boundaries.DurationMs };
        foreach (var window in plan.Windows)
        {
            points.Add(window.ProposedRangeStartMs);
            points.Add(window.ProposedRangeEndMs);
        }
        var canonical = new CanonicalFields();
        canonical.Add(Version);
        canonical.Add(boundaries.DurationMs);
        canonical.Add(points.Count);
        foreach (var point in points) canonical.Add(point);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.Value))).ToLowerInvariant();
    }

    public static void ValidateResult(SceneWorkItem expectedWork, SceneWorkResult result)
    {
        ArgumentNullException.ThrowIfNull(expectedWork);
        ArgumentNullException.ThrowIfNull(result);
        if (result.ContractVersion != expectedWork.ContractVersion ||
            !Equal(result.WorkIdentity, expectedWork.WorkIdentity) ||
            !EqualDigest(result.SourceDigest, expectedWork.SourceDigest) ||
            !EqualDigest(result.SourceTimeTransformDigest, expectedWork.SourceTimeTransformDigest) ||
            !EqualDigest(result.BoundaryFingerprint, expectedWork.BoundaryFingerprint) ||
            result.ProfileVersion != expectedWork.ProfileVersion || result.ProjectionVersion != expectedWork.ProjectionVersion ||
            result.SceneIdentity != expectedWork.SceneIdentity ||
            result.StateIdentity != expectedWork.StateIdentity || result.SceneStartMs != expectedWork.SceneStartMs ||
            result.SceneEndMs != expectedWork.SceneEndMs)
            throw new ArgumentException("Result dependency identity does not match the expected scene work.", nameof(result));
        if (result.ReportedInferencePassesSpent < 0 || result.ReportedInferencePassesSpent > expectedWork.InferenceBudget ||
            result.ReportedRefinementPassesSpent < 0 || result.ReportedRefinementPassesSpent > expectedWork.RefinementBudget)
            throw new ArgumentException("Reported cumulative pass counts must be nonnegative and no greater than the declared budgets.", nameof(result));
        if (result.Samples is null || result.Coverage is null || result.FrameOutcomes is null || (result.Samples.Count == 0 && result.Coverage.Count == 0))
            throw new ArgumentException("A non-empty result with artifacts or explicit unresolved coverage is required.", nameof(result));
        if (result.Samples.Count > 0 && result.ReportedInferencePassesSpent == 0 && result.ReportedRefinementPassesSpent == 0)
            throw new ArgumentException("Artifact results require at least one reported inference or refinement pass.", nameof(result));
        var expectedFrames = expectedWork.EvidenceWindows.SelectMany(window => window.ValidInputIndices
            .Select(index => (window, Time: window.InputTimestampsMs[index]))).ToArray();
        if (expectedFrames.Length > MaxScheduledWindows * 64 || result.Samples.Count > expectedFrames.Length ||
            result.FrameOutcomes.Count != expectedFrames.Length || result.Coverage.Count > MaxCoverageIntervals)
            throw new ArgumentException("Result exceeds the prototype's defensive item-count limits.", nameof(result));
        var outcomes = result.FrameOutcomes;
        if (outcomes.Any(outcome => outcome is null || (outcome.Status != "artifact" && outcome.Status != "unresolved") ||
                outcome.Status == "unresolved" && !IsBoundedText(outcome.Reason, MaxReasonLength) ||
                outcome.Status == "artifact" && !string.IsNullOrEmpty(outcome.Reason)) ||
            outcomes.Select(outcome => outcome.ObservationTimeMs).Distinct().Count() != outcomes.Count ||
            expectedFrames.Any(frame => outcomes.Count(outcome => outcome.ObservationTimeMs == frame.Time) != 1) ||
            outcomes.Any(outcome => !expectedFrames.Any(frame => frame.Time == outcome.ObservationTimeMs)))
            throw new ArgumentException("Every valid requested input frame must have exactly one artifact or unresolved outcome.", nameof(result));

        var orderedCoverage = result.Coverage.OrderBy(interval => interval?.StartMs ?? long.MinValue)
            .ThenBy(interval => interval?.EndMs ?? long.MinValue).ToArray();
        long previousCoverageEnd = expectedWork.SceneStartMs;
        foreach (var interval in orderedCoverage)
        {
            if (interval is null || interval.StartMs < expectedWork.SceneStartMs || interval.EndMs <= interval.StartMs ||
                interval.EndMs > expectedWork.SceneEndMs || interval.StartMs < previousCoverageEnd ||
                (interval.Status != "covered" && interval.Status != "partial" && interval.Status != "unresolved") || !IsBoundedText(interval.Reason, MaxReasonLength))
                throw new ArgumentException("Coverage intervals must be valid, non-overlapping scene ranges with an explicit status and reason.", nameof(result));
            previousCoverageEnd = interval.EndMs;
        }

        var orderedSamples = result.Samples.OrderBy(sample => sample?.ApplicableStartMs ?? long.MinValue)
            .ThenBy(sample => sample?.ApplicableEndMs ?? long.MinValue).ThenBy(sample => sample?.ObservationTimeMs ?? long.MinValue).ToArray();
        var observations = new HashSet<long>();
        foreach (var sample in orderedSamples)
        {
            if (sample is null || sample.ApplicableStartMs < expectedWork.SceneStartMs ||
                sample.ApplicableEndMs <= sample.ApplicableStartMs || sample.ApplicableEndMs > expectedWork.SceneEndMs ||
                sample.ObservationTimeMs < expectedWork.SceneStartMs ||
                sample.ObservationTimeMs >= expectedWork.SceneEndMs || !observations.Add(sample.ObservationTimeMs) ||
                sample.Artifact is null)
                throw new ArgumentException("Radiance artifact references must have valid, non-overlapping scene applicability and observation times.", nameof(result));
            var requested = expectedWork.EvidenceWindows.SingleOrDefault(window =>
                window.ApplicableStartMs == sample.ApplicableStartMs && window.ApplicableEndMs == sample.ApplicableEndMs &&
                window.ValidInputIndices.Any(index => window.InputTimestampsMs[index] == sample.ObservationTimeMs));
            if (requested is null)
                throw new ArgumentException("Artifact timestamps and applicability must match requested work exactly.", nameof(result));
            ValidateArtifactReference(sample.Artifact, nameof(result));
            if (!orderedCoverage.Any(interval => (interval.Status == "covered" || interval.Status == "partial") && interval.StartMs == sample.ApplicableStartMs && interval.EndMs == sample.ApplicableEndMs))
                throw new ArgumentException("Each artifact must have a matching covered interval.", nameof(result));
        }

        foreach (var outcome in outcomes)
        {
            var hasArtifact = orderedSamples.Any(sample => sample.ObservationTimeMs == outcome.ObservationTimeMs);
            if ((outcome.Status == "artifact") != hasArtifact)
                throw new ArgumentException("Frame outcomes must agree with returned artifact samples.", nameof(result));
        }

        foreach (var window in expectedWork.EvidenceWindows)
        {
            var windowCoverage = orderedCoverage.Where(interval =>
                interval.StartMs == window.ApplicableStartMs && interval.EndMs == window.ApplicableEndMs).ToArray();
            if (windowCoverage.Length != 1)
                throw new ArgumentException("Each requested window requires exactly one applicability coverage declaration.", nameof(result));
            var windowOutcomes = outcomes.Where(outcome => window.ValidInputIndices.Any(index =>
                window.InputTimestampsMs[index] == outcome.ObservationTimeMs)).ToArray();
            var artifactCount = windowOutcomes.Count(outcome => outcome.Status == "artifact");
            var unresolvedCount = windowOutcomes.Length - artifactCount;
            var coverageStatus = windowCoverage[0].Status;
            if (coverageStatus == "covered" && (artifactCount != windowOutcomes.Length || artifactCount == 0) ||
                coverageStatus == "unresolved" && artifactCount != 0 ||
                coverageStatus == "partial" && (artifactCount == 0 || unresolvedCount == 0 ||
                    !IsBoundedText(windowCoverage[0].Reason, MaxReasonLength)))
                throw new ArgumentException("Coverage status must exactly represent artifact and unresolved outcomes for every valid frame in the requested window.", nameof(result));
        }
        if (orderedCoverage.Any(interval => !expectedWork.EvidenceWindows.Any(window =>
                window.ApplicableStartMs == interval.StartMs && window.ApplicableEndMs == interval.EndMs)))
            throw new ArgumentException("Coverage intervals must correspond to requested work windows.", nameof(result));
    }

    public static void ValidateUniqueResultIdentities(IReadOnlyList<SceneWorkResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in results)
            if (result is null || string.IsNullOrWhiteSpace(result.WorkIdentity) || !seen.Add(result.WorkIdentity))
                throw new ArgumentException("Result identities must be present and unique.", nameof(results));
    }

    private static string FingerprintCandidate(string sceneIdentity, string boundaryFingerprint,
        long sceneStartMs, long sceneEndMs, SceneWorkEvidenceWindow proposal)
    {
        var canonical = new CanonicalFields();
        canonical.Add("scene-candidate-provenance-fingerprint-v2");
        canonical.Add(sceneIdentity);
        canonical.Add(boundaryFingerprint);
        canonical.Add(sceneStartMs);
        canonical.Add(sceneEndMs);
        canonical.Add(proposal.ApplicableStartMs);
        canonical.Add(proposal.ApplicableEndMs);
        canonical.Add(proposal.ObservedStartMs);
        canonical.Add(proposal.ObservedEndMs);
        canonical.Add(proposal.PaddingBeforeMs);
        canonical.Add(proposal.PaddingAfterMs);
        canonical.Add(proposal.PaddingMaskRequired ? 1 : 0);
        canonical.Add(proposal.PaddingConvention);
        canonical.Add(proposal.ObservationTimeMs);
        canonical.Add(proposal.Reason);
        canonical.Add(proposal.InputTimestampsMs.Count);
        foreach (var timestamp in proposal.InputTimestampsMs) canonical.Add(timestamp);
        canonical.Add(proposal.ValidInputIndices.Count);
        foreach (var index in proposal.ValidInputIndices) canonical.Add(index);
        canonical.Add(proposal.ProposalKind);
        canonical.Add(proposal.ProposalReasons.Count);
        foreach (var reason in proposal.ProposalReasons) canonical.Add(reason);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.Value))).ToLowerInvariant();
    }

    private static void ValidateArtifactReference(SceneRadianceArtifactReference artifact, string parameterName)
    {
        ValidateDigest(artifact.Sha256, parameterName);
        if (artifact.ByteLength <= 0 || artifact.ByteLength > MaxArtifactBytes ||
            !IsBoundedText(artifact.Encoding, MaxEncodingTextLength) ||
            !IsBoundedText(artifact.EncodingVersion, MaxEncodingTextLength) ||
            (artifact.Dimensions != null && (artifact.Dimensions.Count == 0 || artifact.Dimensions.Count > MaxDimensionCount ||
                artifact.Dimensions.Any(dimension => dimension <= 0 || dimension > MaxDimensionValue))))
            throw new ArgumentException("Opaque radiance artifact metadata is malformed or exceeds prototype defensive limits.", parameterName);
        var direction = artifact.DirectionalCoverage;
        if (direction is null || !IsBoundedText(direction.CoordinateConvention, MaxCoordinateConventionLength) ||
            !IsBoundedText(direction.Uncertainty, MaxUncertaintyLength) || direction.Mask is null ||
            !IsBoundedText(direction.Mask.Encoding, MaxEncodingTextLength) ||
            !IsBoundedText(direction.Mask.EncodingVersion, MaxEncodingTextLength) ||
            direction.Mask.ByteLength <= 0 || direction.Mask.ByteLength > MaxArtifactBytes ||
            direction.Mask.Dimensions is { } maskDimensions &&
                (maskDimensions.Count == 0 || maskDimensions.Count > MaxDimensionCount ||
                    maskDimensions.Any(dimension => dimension <= 0 || dimension > MaxDimensionValue)) ||
            direction.Mask.Sha256 is null || direction.Mask.Sha256.Length != 64 || direction.Mask.Sha256.Any(character => !Uri.IsHexDigit(character)) ||
            direction.UnresolvedDirections is null || direction.UnresolvedDirections.Count > MaxDirections ||
            direction.UnresolvedDirections.Any(entry => entry is null || !IsBoundedText(entry.Direction, MaxCoordinateConventionLength) ||
                !IsBoundedText(entry.Reason, MaxReasonLength)) ||
            direction.UnresolvedDirections.Select(entry => entry.Direction).Distinct(StringComparer.Ordinal).Count() != direction.UnresolvedDirections.Count ||
            direction.Status == "complete" && direction.UnresolvedDirections.Count != 0 ||
            direction.Status == "partial" && direction.UnresolvedDirections.Count == 0 ||
            (direction.Status != "complete" && direction.Status != "partial" && direction.Status != "unknown"))
            throw new ArgumentException("Directional coverage declaration is malformed or exceeds prototype defensive limits.", parameterName);
    }

    private static bool PaddingMatchesSchedule(SceneWorkEvidenceWindow window)
    {
        var beforeSlots = window.ValidInputIndices[0];
        var afterSlots = window.InputTimestampsMs.Count - window.ValidInputIndices[^1] - 1;
        if (window.PaddingBeforeMs > 0 && beforeSlots == 0 || window.PaddingBeforeMs == 0 && beforeSlots != 0 ||
            window.PaddingAfterMs > 0 && afterSlots == 0 || window.PaddingAfterMs == 0 && afterSlots != 0)
            return false;
        if (window.PaddingBeforeMs == 0 && window.PaddingAfterMs == 0)
            return window.PaddingConvention == "none";
        return window.PaddingConvention == "repeat-edge";
    }

    private static bool HasValidInputSchedule(SceneWorkEvidenceWindow window)
    {
        var timestamps = window.InputTimestampsMs;
        var validIndices = window.ValidInputIndices;
        if (window.PaddingConvention is not ("none" or "repeat-edge") || validIndices.Count == 0)
            return false;
        var firstValid = validIndices[0];
        var lastValid = validIndices[^1];
        if (validIndices.Where((index, offset) => index != firstValid + offset).Any())
            return false;
        for (var index = firstValid + 1; index <= lastValid; index++)
            if (timestamps[index] <= timestamps[index - 1]) return false;
        if (window.PaddingConvention == "none")
            return firstValid == 0 && lastValid == timestamps.Count - 1;
        for (var index = 0; index < firstValid; index++)
            if (timestamps[index] != timestamps[firstValid]) return false;
        for (var index = lastValid + 1; index < timestamps.Count; index++)
            if (timestamps[index] != timestamps[lastValid]) return false;
        return true;
    }

    private static bool Equal(string? first, string second) => string.Equals(first, second, StringComparison.Ordinal);
    private static bool EqualDigest(string? first, string second) =>
        first != null && string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static void ValidateDigest(string value, string parameterName)
    {
        if (value is null || value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("Dependency digests must be 64 hexadecimal characters.", parameterName);
    }

    private static bool IsBoundedText(string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength;

    private static void RequireBoundedText(string value, int maximumLength, string parameterName)
    {
        if (!IsBoundedText(value, maximumLength))
            throw new ArgumentException($"A non-empty value of at most {maximumLength} characters is required.", parameterName);
    }

    private sealed class CanonicalFields
    {
        private readonly StringBuilder _builder = new();
        public string Value => _builder.ToString();
        public void Add(string value) => _builder.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        public void Add(long value) => Add(value.ToString(CultureInfo.InvariantCulture));
        public void Add(int value) => Add(value.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>Explicit temporal evidence window; repeat-edge padding is provisional metadata, not a model guarantee.</summary>
/// <summary>One proposal's applicability, observed coordinates, canonical planner provenance, and opaque frame schedule.
/// Padding values are milliseconds from the planner, not frame counts; mapping them to a VFR schedule/profile is unvalidated.
/// </summary>
public sealed record SceneWorkEvidenceWindow(long ObservationTimeMs, long ApplicableStartMs, long ApplicableEndMs, string Reason,
    IReadOnlyList<long>? InputTimestamps = null, IReadOnlyList<int>? ValidInputIndices = null, string PaddingConvention = "none",
    long? ObservedStart = null, long? ObservedEnd = null, string ProposalKind = "unspecified",
    IReadOnlyList<string>? Reasons = null, long PaddingBefore = 0, long PaddingAfter = 0, bool PaddingMask = false)
{
    public long ObservedStartMs { get; } = ObservedStart ?? (InputTimestamps ?? new[] { ObservationTimeMs }).Where((_, index) => (ValidInputIndices ?? new[] { 0 }).Contains(index)).DefaultIfEmpty(ObservationTimeMs).Min();
    public long ObservedEndMs { get; } = ObservedEnd ?? ((InputTimestamps ?? new[] { ObservationTimeMs }).Where((_, index) => (ValidInputIndices ?? new[] { 0 }).Contains(index)).DefaultIfEmpty(ObservationTimeMs).Max() + 1);
    public string ProposalKind { get; } = ProposalKind;
    public IReadOnlyList<string> ProposalReasons { get; } = Array.AsReadOnly((Reasons ?? Array.Empty<string>()).OrderBy(value => value, StringComparer.Ordinal).ToArray());
    public long PaddingBeforeMs { get; } = PaddingBefore;
    public long PaddingAfterMs { get; } = PaddingAfter;
    public bool PaddingMaskRequired { get; } = PaddingMask;
    public IReadOnlyList<long> InputTimestampsMs { get; } = Array.AsReadOnly((InputTimestamps ?? new[] { ObservationTimeMs }).ToArray());
    public IReadOnlyList<int> ValidInputIndices { get; } = Array.AsReadOnly((ValidInputIndices ?? new[] { 0 }).ToArray());
}

/// <summary>Immutable in-memory identity metadata only; not durable storage, approval, or executable work.</summary>
public sealed class SceneWorkItem
{
    internal SceneWorkItem(string contractVersion, string workIdentity, string sourceDigest, string sourceTimeTransformDigest,
        string boundaryFingerprint, string profileVersion, string projectionVersion,
        string sceneIdentity, string stateIdentity, long sceneStartMs, long sceneEndMs,
        SceneWorkEvidenceWindow[] evidenceWindows, string reason, int inferenceBudget, int refinementBudget,
        string validationProposalFingerprint, string validationPolicyVersion, string validationAssertionId,
        string validationReason)
    {
        ContractVersion = contractVersion; WorkIdentity = workIdentity; SourceDigest = sourceDigest;
        SourceTimeTransformDigest = sourceTimeTransformDigest; BoundaryFingerprint = boundaryFingerprint;
        ProfileVersion = profileVersion; ProjectionVersion = projectionVersion;
        SceneIdentity = sceneIdentity; StateIdentity = stateIdentity;
        SceneStartMs = sceneStartMs; SceneEndMs = sceneEndMs;
        EvidenceWindows = Array.AsReadOnly((SceneWorkEvidenceWindow[])evidenceWindows.Clone());
        Reason = reason; InferenceBudget = inferenceBudget; RefinementBudget = refinementBudget;
        ProvenanceProposalFingerprint = validationProposalFingerprint; ProvenancePolicyVersion = validationPolicyVersion;
        ProvenanceAssertionId = validationAssertionId; ProvenanceReason = validationReason;
    }
    public string ContractVersion { get; }
    public string WorkIdentity { get; }
    public string SourceDigest { get; }
    public string SourceTimeTransformDigest { get; }
    public string BoundaryFingerprint { get; }
    public string ProfileVersion { get; }
    public string ProjectionVersion { get; }
    public string SceneIdentity { get; }
    public string StateIdentity { get; }
    public long SceneStartMs { get; }
    public long SceneEndMs { get; }
    public IReadOnlyList<SceneWorkEvidenceWindow> EvidenceWindows { get; }
    public string Reason { get; }
    public int InferenceBudget { get; }
    public int RefinementBudget { get; }
    public string ProvenanceProposalFingerprint { get; }
    public string ProvenancePolicyVersion { get; }
    public string ProvenanceAssertionId { get; }
    public string ProvenanceReason { get; }
}

/// <summary>Opaque artifact reference; metadata checks do not inspect bytes or establish radiance validity.</summary>
public sealed class SceneRadianceArtifactReference
{
    public SceneRadianceArtifactReference(string sha256, long byteLength, string encoding, string encodingVersion,
        SceneDirectionalCoverage directionalCoverage, IReadOnlyList<int>? dimensions = null)
    {
        Sha256 = sha256;
        ByteLength = byteLength;
        Encoding = encoding;
        EncodingVersion = encodingVersion;
        DirectionalCoverage = directionalCoverage;
        Dimensions = dimensions is null ? null : Array.AsReadOnly(dimensions.ToArray());
    }
    public string Sha256 { get; }
    public long ByteLength { get; }
    public string Encoding { get; }
    public string EncodingVersion { get; }
    public IReadOnlyList<int>? Dimensions { get; }
    public SceneDirectionalCoverage DirectionalCoverage { get; }
}

/// <summary>Directional-mask metadata and unresolved direction declarations; contents remain opaque.</summary>
public sealed class SceneDirectionalCoverage
{
    public SceneDirectionalCoverage(SceneDirectionalCoverageMask mask, string coordinateConvention,
        string status, string uncertainty, IReadOnlyList<SceneUnresolvedDirection>? unresolvedDirections)
    {
        Mask = mask;
        CoordinateConvention = coordinateConvention;
        Status = status;
        Uncertainty = uncertainty;
        UnresolvedDirections = unresolvedDirections is null ? null : Array.AsReadOnly(unresolvedDirections.ToArray());
    }
    public SceneDirectionalCoverageMask Mask { get; }
    public string CoordinateConvention { get; }
    public string Status { get; }
    public string Uncertainty { get; }
    public IReadOnlyList<SceneUnresolvedDirection>? UnresolvedDirections { get; }
}

/// <summary>Opaque direction-mask reference; its bytes are not fetched or checked by this prototype.</summary>
public sealed class SceneDirectionalCoverageMask
{
    public SceneDirectionalCoverageMask(string sha256, long byteLength, string encoding, string encodingVersion,
        IReadOnlyList<int>? dimensions = null)
    {
        Sha256 = sha256;
        ByteLength = byteLength;
        Encoding = encoding;
        EncodingVersion = encodingVersion;
        Dimensions = dimensions is null ? null : Array.AsReadOnly(dimensions.ToArray());
    }
    public string Sha256 { get; }
    public long ByteLength { get; }
    public string Encoding { get; }
    public string EncodingVersion { get; }
    public IReadOnlyList<int>? Dimensions { get; }
}

/// <summary>Direction identifier is interpreted only under its declaration's coordinate convention.</summary>
public sealed record SceneUnresolvedDirection(string Direction, string Reason);

/// <summary>Temporal applicability coverage only; directional mask coverage is separate metadata on each artifact.</summary>
public sealed record SceneWorkCoverageInterval(long StartMs, long EndMs, string Status, string Reason);

/// <summary>Caller-asserted, forgeable provenance only; it is not an issuer signature, trusted acceptance, selection validation, or execution authorization.</summary>
public sealed record SceneCandidateProvenanceAssertion(string ProposalFingerprint, string PolicyVersion, string AssertionId, string Reason);

/// <summary>
/// In-memory result envelope for identity and opaque artifact metadata validation only.
/// Pass counters are worker-reported cumulative inference/refinement passes for this work identity,
/// not returned frames. They are not independently trusted or persisted/enforced across retries.
/// </summary>
public sealed record SceneWorkResult(string ContractVersion, string WorkIdentity,
    string SourceDigest, string SourceTimeTransformDigest, string BoundaryFingerprint,
    string ProfileVersion, string ProjectionVersion,
    string SceneIdentity, string StateIdentity, long SceneStartMs, long SceneEndMs,
    long ReportedInferencePassesSpent, long ReportedRefinementPassesSpent,
    IReadOnlyList<SceneWorkResultSample> Samples, IReadOnlyList<SceneWorkCoverageInterval> Coverage)
{
    public IReadOnlyList<SceneWorkFrameOutcome> FrameOutcomes { get; init; } = Array.Empty<SceneWorkFrameOutcome>();
}

/// <summary>Per-valid-input frame outcome; independent of window-level temporal applicability coverage.</summary>
public sealed record SceneWorkFrameOutcome(long ObservationTimeMs, string Status, string Reason = "");

/// <summary>Worker-side opaque coarse-radiance artifact reference, never projected channel values.
/// Encoding and dimensions are declarations only; bytes are not inspected or interpreted here.</summary>
public sealed record SceneWorkResultSample(long ObservationTimeMs, long ApplicableStartMs, long ApplicableEndMs,
    SceneRadianceArtifactReference Artifact);
