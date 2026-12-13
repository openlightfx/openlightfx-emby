using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenLightFX.Emby.Studio;

public sealed record SceneIlluminationInputTransform(int InputWidth, int InputHeight, int DecodeWidth, int DecodeHeight,
    int ContentWidth, int ContentHeight, int PadLeft, int PadRight, int PadTop, int PadBottom,
    int ModelWidth, int ModelHeight, double ScaleX, double ScaleY, double DecodeScaleX, double DecodeScaleY,
    double ModelScaleX, double ModelScaleY, string Method);
public sealed record SceneIlluminationWorkerProvenance(string Upstream, string Moge, IReadOnlyList<int> ExposuresEv,
    int Steps, IReadOnlyList<string> SphereTypes, int TemporalPaddingFrames, string Reconstruction);
public sealed record SceneIlluminationSupportedRange(long StartMs, long EndMs);
public sealed record SceneIlluminationValidatedSample(long TimestampMs, int Width, int Height,
    IReadOnlyList<LinearRgb> Pixels, IReadOnlyList<bool> DirectionCoverage, IReadOnlyList<bool> ChannelCoverage,
    double GeometryValidFraction, double VisibleProbeFraction);
public sealed record SceneIlluminationValidatedArtifact(string ProfileId, string ModelManifestDigest,
    string ArtifactSha256, int Width, int Height, IReadOnlyList<bool> Coverage,
    IReadOnlyList<bool> ChannelCoverage, IReadOnlyList<SceneIlluminationSupportedRange> SupportedRanges,
    IReadOnlyList<SceneIlluminationSupportedRange> UnresolvedRanges,
    IReadOnlyList<SceneIlluminationInputTransform> InputTransforms,
    SceneIlluminationWorkerProvenance Provenance, IReadOnlyList<SceneIlluminationValidatedSample> Samples);

/// <summary>Strict plugin validation of the worker radiance-v1 schema before projection or preview.</summary>
public static class SceneIlluminationArtifactValidator
{
    private const string UpstreamRevision = "cf6a1fa84c808dfa810ca4acffabcec4c1de187d";
    private const string MogeRevision = "9642cf99a13fd829a4f7934fd8dab17e7091da9d";
    private const string TransformMethod = "limo-aspect-preserve-center-pad-grid32";
    private const string Reconstruction = "mirror-reflection-equirect-bilinear-v1";
    private static readonly HashSet<string> RootFields = new(StringComparer.Ordinal)
    {
        "contractVersion", "orientation", "colorSpace", "projection", "profileId", "modelManifestDigest",
        "applicabilityRangeMs", "supportedRangesMs", "unresolvedRangesMs", "observedFrameTimestampsMs",
        "inputTransforms", "resolution", "coverage", "channelCoverage", "samples", "provenance", "artifactSha256"
    };
    private static readonly HashSet<string> SampleFields = new(StringComparer.Ordinal)
    {
        "timestampMs", "radiance", "coverage", "channelCoverage", "geometryValidFraction", "visibleProbeFraction"
    };

    public static SceneIlluminationValidatedArtifact Validate(JsonElement result, IReadOnlyCollection<long> expectedInputTimestamps,
        IReadOnlyList<SceneIlluminationInputSize> expectedInputSizes, long sceneStartMs, long sceneEndMs,
        string expectedProfile, string expectedModelManifestDigest)
    {
        if (result.ValueKind != JsonValueKind.Object || !HasOnlyFields(result, RootFields) || !DigestMatches(result))
            throw new InvalidDataException("worker_artifact_integrity_invalid");
        if (String(result, "contractVersion") != "radiance-v1" || String(result, "orientation") != "olfx-camera-v1"
            || String(result, "colorSpace") != "linear-srgb" || String(result, "projection") != "equirectangular")
            throw new InvalidDataException("worker_artifact_contract_invalid");
        var modelManifestDigest = String(result, "modelManifestDigest");
        if (String(result, "profileId") != expectedProfile || !IsDigest(modelManifestDigest))
            throw new InvalidDataException("worker_artifact_provenance_missing");
        if (!IsDigest(expectedModelManifestDigest) || modelManifestDigest != expectedModelManifestDigest)
            throw new InvalidDataException("worker_artifact_model_manifest_mismatch");
        if (sceneStartMs < 0 || sceneEndMs <= sceneStartMs)
            throw new InvalidDataException("worker_artifact_applicability_invalid");

        var expectedTimes = expectedInputTimestamps.ToArray();
        if (expectedTimes.Length is < 1 or > SceneIlluminationHttpWorkerClient.MaxFrames
            || !expectedTimes.SequenceEqual(expectedTimes.Order()) || expectedTimes.Distinct().Count() != expectedTimes.Length
            || expectedTimes.Any(time => time < sceneStartMs || time >= sceneEndMs))
            throw new InvalidDataException("worker_artifact_input_identity_invalid");
        var scope = Required(result, "applicabilityRangeMs", JsonValueKind.Array);
        if (scope.GetArrayLength() != 2 || IntegerAt(scope, 0) != sceneStartMs || IntegerAt(scope, 1) != sceneEndMs)
            throw new InvalidDataException("worker_artifact_applicability_invalid");
        var observed = ReadIntegers(Required(result, "observedFrameTimestampsMs", JsonValueKind.Array), SceneIlluminationHttpWorkerClient.MaxFrames);
        if (!observed.SequenceEqual(expectedTimes)) throw new InvalidDataException("worker_artifact_timestamps_invalid");
        var (expectedSupported, expectedUnresolved) = TemporalSupport(sceneStartMs, sceneEndMs, expectedTimes);
        var supported = ReadRanges(Required(result, "supportedRangesMs", JsonValueKind.Array), expectedTimes.Length);
        var unresolved = ReadRanges(Required(result, "unresolvedRangesMs", JsonValueKind.Array), expectedTimes.Length + 1);
        if (!supported.SequenceEqual(expectedSupported) || !unresolved.SequenceEqual(expectedUnresolved))
            throw new InvalidDataException("worker_artifact_temporal_support_invalid");

        if (expectedInputSizes.Count != expectedTimes.Length) throw new InvalidDataException("worker_artifact_input_identity_invalid");
        var transforms = ReadTransforms(Required(result, "inputTransforms", JsonValueKind.Array), expectedInputSizes);
        var provenance = ReadProvenance(Required(result, "provenance", JsonValueKind.Object));
        var resolution = Required(result, "resolution", JsonValueKind.Object);
        var width = (int)Integer(resolution, "width");
        var height = (int)Integer(resolution, "height");
        if (width is < 1 or > 256 || height is < 1 or > 128 || width != height * 2)
            throw new InvalidDataException("worker_artifact_dimensions_invalid");
        var directions = checked(width * height);
        var globalCoverage = ReadBooleans(Required(result, "coverage", JsonValueKind.Array), directions);
        var globalChannelCoverage = ReadBooleans(Required(result, "channelCoverage", JsonValueKind.Array), directions * 3);
        RequireCoverageUnion(globalCoverage, globalChannelCoverage);
        if (!globalCoverage.Any(covered => covered)) throw new InvalidDataException("worker_artifact_coverage_invalid");

        var sampleJson = Required(result, "samples", JsonValueKind.Array);
        if (sampleJson.GetArrayLength() != expectedTimes.Length)
            throw new InvalidDataException("worker_artifact_sample_count_invalid");
        var samples = new List<SceneIlluminationValidatedSample>(expectedTimes.Length);
        var sampleCoverageUnion = new bool[directions];
        var sampleChannelUnion = new bool[directions * 3];
        var sampleIndex = 0;
        foreach (var sample in sampleJson.EnumerateArray())
        {
            if (sample.ValueKind != JsonValueKind.Object || !HasOnlyFields(sample, SampleFields))
                throw new InvalidDataException("worker_artifact_sample_invalid");
            var timestamp = Integer(sample, "timestampMs");
            if (timestamp != expectedTimes[sampleIndex]) throw new InvalidDataException("worker_artifact_timestamps_invalid");
            var geometry = FiniteFraction(sample, "geometryValidFraction");
            var probe = FiniteFraction(sample, "visibleProbeFraction");
            var radiance = Required(sample, "radiance", JsonValueKind.Array);
            if (radiance.GetArrayLength() != directions * 3) throw new InvalidDataException("worker_artifact_dimensions_invalid");
            var sampleCoverage = ReadBooleans(Required(sample, "coverage", JsonValueKind.Array), directions);
            var sampleChannelCoverage = ReadBooleans(Required(sample, "channelCoverage", JsonValueKind.Array), directions * 3);
            RequireCoverageUnion(sampleCoverage, sampleChannelCoverage);
            if (!sampleCoverage.Any(covered => covered)) throw new InvalidDataException("worker_artifact_coverage_invalid");
            var pixels = new LinearRgb[directions];
            var component = 0;
            for (var direction = 0; direction < directions; direction++)
            {
                var rgb = new double[3];
                for (var channel = 0; channel < 3; channel++)
                {
                    var value = radiance[component++];
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number)
                        || !double.IsFinite(number) || number < 0 || (!sampleChannelCoverage[direction * 3 + channel] && number != 0))
                        throw new InvalidDataException("worker_artifact_radiance_invalid");
                    rgb[channel] = number;
                    sampleChannelUnion[direction * 3 + channel] |= sampleChannelCoverage[direction * 3 + channel];
                }
                sampleCoverageUnion[direction] |= sampleCoverage[direction];
                pixels[direction] = new LinearRgb(rgb[0], rgb[1], rgb[2]);
            }
            samples.Add(new SceneIlluminationValidatedSample(timestamp, width, height, pixels,
                sampleCoverage, sampleChannelCoverage, geometry, probe));
            sampleIndex++;
        }
        if (!sampleCoverageUnion.SequenceEqual(globalCoverage) || !sampleChannelUnion.SequenceEqual(globalChannelCoverage))
            throw new InvalidDataException("worker_artifact_coverage_invalid");
        return new SceneIlluminationValidatedArtifact(expectedProfile, modelManifestDigest,
            String(result, "artifactSha256"), width, height, globalCoverage, globalChannelCoverage,
            supported, unresolved, transforms, provenance, samples);
    }

    public static string ComputeArtifactSha256(JsonElement result)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) WriteCanonical(result, writer, excludeDigest: true);
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant();
    }

    private static (IReadOnlyList<SceneIlluminationSupportedRange> Supported,
        IReadOnlyList<SceneIlluminationSupportedRange> Unresolved) TemporalSupport(long start, long end, IReadOnlyList<long> timestamps)
    {
        var supported = timestamps.Select(time => new SceneIlluminationSupportedRange(time, Math.Min(time + 1, end))).ToArray();
        var unresolved = new List<SceneIlluminationSupportedRange>();
        var cursor = start;
        foreach (var time in timestamps)
        {
            if (cursor < time) unresolved.Add(new SceneIlluminationSupportedRange(cursor, time));
            cursor = time + 1;
        }
        if (cursor < end) unresolved.Add(new SceneIlluminationSupportedRange(cursor, end));
        return (supported, unresolved);
    }

    private static IReadOnlyList<SceneIlluminationInputTransform> ReadTransforms(JsonElement array, IReadOnlyList<SceneIlluminationInputSize> expectedSizes)
    {
        if (array.GetArrayLength() != expectedSizes.Count) throw new InvalidDataException("worker_artifact_input_transform_invalid");
        var result = new List<SceneIlluminationInputTransform>(expectedSizes.Count);
        var transformIndex = 0;
        foreach (var transform in array.EnumerateArray())
        {
            if (transform.ValueKind != JsonValueKind.Object) throw new InvalidDataException("worker_artifact_input_transform_invalid");
            var inputWidth = PositiveDimension(transform, "inputWidth");
            var inputHeight = PositiveDimension(transform, "inputHeight");
            if (inputWidth != expectedSizes[transformIndex].Width || inputHeight != expectedSizes[transformIndex].Height)
                throw new InvalidDataException("worker_artifact_input_identity_invalid");
            var decodeWidth = PositiveDimension(transform, "decodeWidth");
            var decodeHeight = PositiveDimension(transform, "decodeHeight");
            var contentWidth = PositiveDimension(transform, "contentWidth");
            var contentHeight = PositiveDimension(transform, "contentHeight");
            var padLeft = Padding(transform, "padLeft"); var padRight = Padding(transform, "padRight");
            var padTop = Padding(transform, "padTop"); var padBottom = Padding(transform, "padBottom");
            var modelWidth = PositiveDimension(transform, "modelWidth");
            var modelHeight = PositiveDimension(transform, "modelHeight");
            var scaleX = Number(transform, "scaleX"); var scaleY = Number(transform, "scaleY");
            var decodeScaleX = Number(transform, "decodeScaleX"); var decodeScaleY = Number(transform, "decodeScaleY");
            var modelScaleX = Number(transform, "modelScaleX"); var modelScaleY = Number(transform, "modelScaleY");
            if (modelWidth != contentWidth + padLeft + padRight || modelHeight != contentHeight + padTop + padBottom
                || padLeft + padRight > 31 || padTop + padBottom > 31 || Math.Abs(padLeft - padRight) > 1 || Math.Abs(padTop - padBottom) > 1
                || !Near(decodeScaleX, decodeWidth / (double)inputWidth) || !Near(decodeScaleY, decodeHeight / (double)inputHeight)
                || !Near(modelScaleX, contentWidth / (double)decodeWidth) || !Near(modelScaleY, contentHeight / (double)decodeHeight)
                || !Near(scaleX, decodeScaleX * modelScaleX) || !Near(scaleY, decodeScaleY * modelScaleY)
                || String(transform, "method") != TransformMethod)
                throw new InvalidDataException("worker_artifact_input_transform_invalid");
            result.Add(new SceneIlluminationInputTransform(inputWidth, inputHeight, decodeWidth, decodeHeight,
                contentWidth, contentHeight, padLeft, padRight, padTop, padBottom,
                modelWidth, modelHeight, scaleX, scaleY, decodeScaleX, decodeScaleY, modelScaleX, modelScaleY, TransformMethod));
            transformIndex++;
        }
        return result;
    }

    private static SceneIlluminationWorkerProvenance ReadProvenance(JsonElement value)
    {
        if (String(value, "upstream") != "cf6a1fa84c808dfa810ca4acffabcec4c1de187d"
            || String(value, "moge") != "9642cf99a13fd829a4f7934fd8dab17e7091da9d")
            throw new InvalidDataException("worker_artifact_provenance_invalid");
        var exposureValues = ReadIntegers(Required(value, "exposuresEV", JsonValueKind.Array), 8);
        if (exposureValues.Count == 0 || exposureValues.Any(ev => ev is < -24 or > 12))
            throw new InvalidDataException("worker_artifact_provenance_invalid");
        var steps = (int)Integer(value, "steps");
        var spheresJson = Required(value, "sphereTypes", JsonValueKind.Array);
        var spheres = spheresJson.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : "").ToArray();
        if (steps is < 1 or > 100 || spheres.Length == 0 || spheres.Any(sphere => sphere != "sphere_0"))
            throw new InvalidDataException("worker_artifact_provenance_invalid");
        var padding = (int)Integer(value, "temporalPaddingFrames");
        if (padding is < 0 or > 3 || String(value, "reconstruction") != "mirror-reflection-equirect-bilinear-v1")
            throw new InvalidDataException("worker_artifact_provenance_invalid");
        return new SceneIlluminationWorkerProvenance(UpstreamRevision, MogeRevision,
            exposureValues.Select(value => (int)value).ToArray(), steps, spheres, padding, Reconstruction);
    }

    private static void RequireCoverageUnion(IReadOnlyList<bool> coverage, IReadOnlyList<bool> channelCoverage)
    {
        if (channelCoverage.Count != coverage.Count * 3
            || coverage.Where((covered, index) => covered != channelCoverage.Skip(index * 3).Take(3).Any(value => value)).Any())
            throw new InvalidDataException("worker_artifact_coverage_invalid");
    }

    private static IReadOnlyList<bool> ReadBooleans(JsonElement array, int count)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != count)
            throw new InvalidDataException("worker_artifact_coverage_invalid");
        var result = new bool[count];
        var index = 0;
        foreach (var value in array.EnumerateArray())
        {
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("worker_artifact_coverage_invalid");
            result[index++] = value.GetBoolean();
        }
        return result;
    }

    private static IReadOnlyList<long> ReadIntegers(JsonElement array, int maxCount)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > maxCount)
            throw new InvalidDataException("worker_artifact_schema_invalid");
        var result = new List<long>(array.GetArrayLength());
        foreach (var value in array.EnumerateArray())
        {
            if (!value.TryGetInt64(out var number)) throw new InvalidDataException("worker_artifact_schema_invalid");
            result.Add(number);
        }
        return result;
    }

    private static IReadOnlyList<SceneIlluminationSupportedRange> ReadRanges(JsonElement array, int maxCount)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > maxCount)
            throw new InvalidDataException("worker_artifact_temporal_support_invalid");
        var ranges = new List<SceneIlluminationSupportedRange>(array.GetArrayLength());
        foreach (var range in array.EnumerateArray())
        {
            if (range.ValueKind != JsonValueKind.Array || range.GetArrayLength() != 2)
                throw new InvalidDataException("worker_artifact_temporal_support_invalid");
            ranges.Add(new SceneIlluminationSupportedRange(IntegerAt(range, 0), IntegerAt(range, 1)));
        }
        return ranges;
    }

    private static bool HasOnlyFields(JsonElement value, HashSet<string> allowed) =>
        value.EnumerateObject().All(property => allowed.Contains(property.Name));

    private static bool HasUniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
                if (!names.Add(property.Name) || !HasUniqueProperties(property.Value)) return false;
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) if (!HasUniqueProperties(item)) return false;
        }
        return true;
    }

    private static bool DigestMatches(JsonElement result)
    {
        var expected = String(result, "artifactSha256");
        if (!IsDigest(expected)) return false;
        var actual = ComputeArtifactSha256(result);
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual), Convert.FromHexString(expected));
    }

    private static void WriteCanonical(JsonElement element, Utf8JsonWriter writer, bool excludeDigest = false)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().Where(property => !excludeDigest || property.Name != "artifactSha256")
                             .OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(property.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteCanonical(item, writer);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String: writer.WriteStringValue(element.GetString()); break;
            case JsonValueKind.Number: writer.WriteRawValue(element.GetRawText(), skipInputValidation: false); break;
            case JsonValueKind.True: writer.WriteBooleanValue(true); break;
            case JsonValueKind.False: writer.WriteBooleanValue(false); break;
            case JsonValueKind.Null: writer.WriteNullValue(); break;
            default: throw new InvalidDataException("worker_artifact_json_invalid");
        }
    }

    private static JsonElement Required(JsonElement parent, string name, JsonValueKind kind)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != kind)
            throw new InvalidDataException("worker_artifact_field_missing");
        return value;
    }

    private static long Integer(JsonElement parent, string name)
    {
        var value = Required(parent, name, JsonValueKind.Number);
        if (!value.TryGetInt64(out var number)) throw new InvalidDataException("worker_artifact_integer_invalid");
        return number;
    }

    private static long IntegerAt(JsonElement array, int index)
    {
        var value = array[index];
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
            throw new InvalidDataException("worker_artifact_temporal_support_invalid");
        return number;
    }

    private static int PositiveDimension(JsonElement value, string name)
    {
        var result = Integer(value, name);
        if (result is < 1 or > 8192) throw new InvalidDataException("worker_artifact_input_transform_invalid");
        return (int)result;
    }

    private static int Padding(JsonElement value, string name)
    {
        var result = Integer(value, name);
        if (result is < 0 or > 31) throw new InvalidDataException("worker_artifact_input_transform_invalid");
        return (int)result;
    }

    private static double Number(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.Number
            || !item.TryGetDouble(out var result) || !double.IsFinite(result) || result <= 0)
            throw new InvalidDataException("worker_artifact_input_transform_invalid");
        return result;
    }

    private static double FiniteFraction(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.Number
            || !item.TryGetDouble(out var result) || !double.IsFinite(result) || result <= 0 || result > 1)
            throw new InvalidDataException("worker_artifact_geometry_invalid");
        return result;
    }

    private static bool Near(double left, double right) => Math.Abs(left - right) <= 1e-6 * Math.Max(1, Math.Abs(right));

    private static string String(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
