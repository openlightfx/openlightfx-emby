using System.Text.Json;
using System.Text.Json.Nodes;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class SceneIlluminationArtifactValidatorTests
{
    private const string ProfileId = SceneIlluminationHttpWorkerClient.PreviewProfileId;
    private const string ModelDigest = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    [Fact(DisplayName = "ILLUM-005 @unit actual radiance schema projects scoped apply-ready keyframes")]
    public void ActualWorkerSchemaProjectsScopedKeyframesAndRetainsEveryUnsupportedTemporalGap()
    {
        using var result = ValidResult();
        var validated = SceneIlluminationArtifactValidator.Validate(result.RootElement, new long[] { 100 },
            new[] { new SceneIlluminationInputSize(512, 288) }, 0, 1000, ProfileId, ModelDigest);
        var draft = SceneIlluminationReviewDraftBuilder.Build("movie-id", "track-id", "track-revision-1", "private", "LAYOUT_2_0", new SceneBoundarySnapshot(1000, Array.Empty<long>()),
            new string('a', 64), new string('b', 64), ProfileId, false, "", "none", validated,
            new SceneIlluminationSelection(0, 1000), new SceneIlluminationSelection(0, 1000), "fixture-selected-stable-window");

        Assert.Equal("scene-evidence", draft.ReviewState);
        Assert.False(draft.ApplyEligible);
        Assert.False(draft.ApplyAllowed);
        Assert.True(draft.PartialOptInRequired);
        Assert.Equal("partial", Assert.Single(draft.Coverage).Status);
        Assert.Equal("movie-id", draft.ItemId);
        Assert.Equal("track-id", draft.TrackId);
        Assert.Equal("track-revision-1", draft.TrackRevision);
        Assert.Equal("LAYOUT_2_0", draft.Layout);
        Assert.Equal(new[] { "left", "right" }, draft.GeneratedKeyframes.Select(frame => frame.ChannelId));
        Assert.All(draft.GeneratedKeyframes, keyframe => Assert.InRange(keyframe.Brightness, 0, 100));
        Assert.Equal(new[] { (0L, 100L), (101L, 1000L) },
            draft.UnresolvedRanges.Select(range => (range.StartMs, range.EndMs)));
        Assert.Equal(new[] { (100L, 101L) }, draft.SupportedRanges.Select(range => (range.StartMs, range.EndMs)));
        Assert.Equal(512, Assert.Single(draft.InputTransforms).InputWidth);
        Assert.Equal(20, draft.Provenance.Steps);
        Assert.Equal("mirror-reflection-equirect-bilinear-v1", draft.Provenance.Reconstruction);
        Assert.NotEmpty(draft.ResultRevision);
        Assert.Contains("Directional radiance", draft.Warning);
    }

    [Fact(DisplayName = "ILLUM-005 @unit partial directional coverage remains unresolved and opt-in gated")]
    public void PartialDirectionalCoverageIsPreservedAndCannotBecomeFalseSceneCoverage()
    {
        var node = ValidNode();
        node["applicabilityRangeMs"]![1] = 400;
        node["supportedRangesMs"]![0]![1] = 101;
        node["unresolvedRangesMs"]![1]![1] = 400;
        node["coverage"]![1] = false;
        node["channelCoverage"]![3] = false;
        node["channelCoverage"]![4] = false;
        node["channelCoverage"]![5] = false;
        node["samples"]![0]!["coverage"]![1] = false;
        node["samples"]![0]!["channelCoverage"]![3] = false;
        node["samples"]![0]!["channelCoverage"]![4] = false;
        node["samples"]![0]!["channelCoverage"]![5] = false;
        node["samples"]![0]!["radiance"]![3] = 0;
        node["samples"]![0]!["radiance"]![4] = 0;
        node["samples"]![0]!["radiance"]![5] = 0;
        Rehash(node);
        using var result = JsonDocument.Parse(node.ToJsonString());
        var validated = SceneIlluminationArtifactValidator.Validate(result.RootElement, new long[] { 100 },
            new[] { new SceneIlluminationInputSize(512, 288) }, 0, 400, ProfileId, ModelDigest);
        var draft = SceneIlluminationReviewDraftBuilder.Build("movie", "track", "rev", "private",
            "LAYOUT_2_0", new SceneBoundarySnapshot(1000, Array.Empty<long>()), new string('a', 64), new string('b', 64),
            ProfileId, false, "", "none", validated, new SceneIlluminationSelection(0, 1000), new SceneIlluminationSelection(0, 400), "stable window");

        Assert.Contains(draft.UnresolvedRanges, range => range.StartMs == 0 && range.EndMs == 100);
        Assert.Contains(draft.UnresolvedRanges, range => range.StartMs == 101 && range.EndMs == 1000);
        Assert.Contains(draft.UnresolvedRanges, range => range.StartMs == 100 && range.EndMs == 101
            && range.Reason.Contains("Directional support", StringComparison.Ordinal));
        Assert.All(draft.ChannelSamples, sample => Assert.Equal(2, sample.DirectionCoverage.Count));
        Assert.True(draft.PartialOptInRequired);
        Assert.False(draft.ApplyEligible);
        Assert.False(draft.ApplyAllowed);
    }

    [Fact(DisplayName = "ILLUM-005 @unit tampered worker artifacts and manifest mismatch fail closed")]
    public void CorruptDigestAndManifestMismatchFailClosed()
    {
        using var original = ValidResult();
        var tampered = JsonNode.Parse(original.RootElement.GetRawText())!.AsObject();
        tampered["samples"]![0]!["radiance"]![0] = 999;
        using var tamperedDocument = JsonDocument.Parse(tampered.ToJsonString());
        var integrity = Assert.Throws<InvalidDataException>(() => SceneIlluminationArtifactValidator.Validate(
            tamperedDocument.RootElement, new long[] { 100 }, new[] { new SceneIlluminationInputSize(512, 288) }, 0, 1000, ProfileId, ModelDigest));
        Assert.Equal("worker_artifact_integrity_invalid", integrity.Message);

        var mismatch = ValidNode();
        Rehash(mismatch);
        using var mismatchDocument = JsonDocument.Parse(mismatch.ToJsonString());
        var model = Assert.Throws<InvalidDataException>(() => SceneIlluminationArtifactValidator.Validate(
            mismatchDocument.RootElement, new long[] { 100 }, new[] { new SceneIlluminationInputSize(512, 288) }, 0, 1000, ProfileId, new string('d', 64)));
        Assert.Equal("worker_artifact_model_manifest_mismatch", model.Message);

        var inputMismatch = Assert.Throws<InvalidDataException>(() => SceneIlluminationArtifactValidator.Validate(
            original.RootElement, new long[] { 100 }, new[] { new SceneIlluminationInputSize(640, 360) },
            0, 1000, ProfileId, ModelDigest));
        Assert.Equal("worker_artifact_input_identity_invalid", inputMismatch.Message);
    }

    [Fact(DisplayName = "ILLUM-005 @unit worker identity strings cannot leak through artifact errors")]
    public void WorkerStringsAndUnknownSchemaFieldsCannotPassThroughAsPublicCoverageOrErrors()
    {
        var node = ValidNode();
        node["provenance"]!["upstream"] = "private-worker-token-value";
        Rehash(node);
        using var document = JsonDocument.Parse(node.ToJsonString());
        var error = Assert.Throws<InvalidDataException>(() => SceneIlluminationArtifactValidator.Validate(
            document.RootElement, new long[] { 100 }, new[] { new SceneIlluminationInputSize(512, 288) }, 0, 1000, ProfileId, ModelDigest));
        Assert.Equal("worker_artifact_provenance_invalid", error.Message);
        Assert.DoesNotContain("private-worker-token-value", error.Message);
    }

    private static JsonDocument ValidResult() => JsonDocument.Parse(ValidNode().ToJsonString());

    private static JsonObject ValidNode()
    {
        var transform = new JsonObject
        {
            ["inputWidth"] = 512, ["inputHeight"] = 288, ["decodeWidth"] = 512, ["decodeHeight"] = 288,
            ["decodeScaleX"] = 1, ["decodeScaleY"] = 1, ["contentWidth"] = 512, ["contentHeight"] = 288,
            ["padLeft"] = 0, ["padRight"] = 0, ["padTop"] = 0, ["padBottom"] = 0,
            ["modelWidth"] = 512, ["modelHeight"] = 288, ["modelScaleX"] = 1, ["modelScaleY"] = 1,
            ["scaleX"] = 1, ["scaleY"] = 1, ["method"] = "limo-aspect-preserve-center-pad-grid32"
        };
        var provenance = new JsonObject
        {
            ["upstream"] = "cf6a1fa84c808dfa810ca4acffabcec4c1de187d",
            ["moge"] = "9642cf99a13fd829a4f7934fd8dab17e7091da9d",
            ["exposuresEV"] = new JsonArray(JsonValue.Create(0), JsonValue.Create(-3)),
            ["steps"] = 20, ["sphereTypes"] = new JsonArray(JsonValue.Create("sphere_0")),
            ["temporalPaddingFrames"] = 0, ["reconstruction"] = "mirror-reflection-equirect-bilinear-v1"
        };
        var sample = new JsonObject
        {
            ["timestampMs"] = 100,
            ["radiance"] = new JsonArray(JsonValue.Create(0.1), JsonValue.Create(0.2), JsonValue.Create(0.3),
                JsonValue.Create(0.4), JsonValue.Create(0.5), JsonValue.Create(0.6)),
            ["coverage"] = new JsonArray(JsonValue.Create(true), JsonValue.Create(true)),
            ["channelCoverage"] = new JsonArray(Enumerable.Range(0, 6).Select(_ => JsonValue.Create(true)).ToArray()),
            ["geometryValidFraction"] = 0.8, ["visibleProbeFraction"] = 0.5
        };
        var node = new JsonObject
        {
            ["contractVersion"] = "radiance-v1", ["orientation"] = "olfx-camera-v1", ["colorSpace"] = "linear-srgb",
            ["projection"] = "equirectangular", ["profileId"] = ProfileId, ["modelManifestDigest"] = ModelDigest,
            ["applicabilityRangeMs"] = new JsonArray(JsonValue.Create(0), JsonValue.Create(1000)),
            ["supportedRangesMs"] = new JsonArray(new JsonArray(JsonValue.Create(100), JsonValue.Create(101))),
            ["unresolvedRangesMs"] = new JsonArray(new JsonArray(JsonValue.Create(0), JsonValue.Create(100)),
                new JsonArray(JsonValue.Create(101), JsonValue.Create(1000))),
            ["observedFrameTimestampsMs"] = new JsonArray(JsonValue.Create(100)),
            ["inputTransforms"] = new JsonArray(transform),
            ["resolution"] = new JsonObject { ["width"] = 2, ["height"] = 1 },
            ["coverage"] = new JsonArray(JsonValue.Create(true), JsonValue.Create(true)),
            ["channelCoverage"] = new JsonArray(Enumerable.Range(0, 6).Select(_ => JsonValue.Create(true)).ToArray()),
            ["samples"] = new JsonArray(sample), ["provenance"] = provenance
        };
        Rehash(node);
        return node;
    }

    private static void Rehash(JsonObject node)
    {
        node.Remove("artifactSha256");
        using var document = JsonDocument.Parse(node.ToJsonString());
        node["artifactSha256"] = SceneIlluminationArtifactValidator.ComputeArtifactSha256(document.RootElement);
    }
}
