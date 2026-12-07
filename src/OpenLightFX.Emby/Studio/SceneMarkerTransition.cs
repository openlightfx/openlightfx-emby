using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace OpenLightFX.Emby.Studio;

/// <summary>A complete marker value. Detected values include the detection generation.</summary>
[DataContract]
public sealed class SceneMarkerValue
{
    [DataMember(Name = "id"), JsonPropertyName("id")] public string? Id { get; set; }
    [DataMember(Name = "timeMs"), JsonPropertyName("timeMs")] public long? TimeMs { get; set; }
    [DataMember(Name = "kind"), JsonPropertyName("kind")] public string? Kind { get; set; }
    [DataMember(Name = "label"), JsonPropertyName("label")] public string? Label { get; set; }
    [DataMember(Name = "detectionGeneration"), JsonPropertyName("detectionGeneration")] public string? DetectionGeneration { get; set; }

    public static SceneMarkerValue From(SceneMarkerEntry marker, string generation) => new()
    {
        Id = marker.Id, TimeMs = marker.TimeMs, Kind = marker.Kind, Label = marker.Label,
        DetectionGeneration = marker.IsDetected ? generation : null
    };

    public bool SameAs(SceneMarkerValue? other) => other != null && Id == other.Id && TimeMs == other.TimeMs
        && Kind == other.Kind && Label == other.Label && DetectionGeneration == other.DetectionGeneration;
}

/// <summary>Persisted with the marker document so a retry has the original outcome.</summary>
[DataContract]
public sealed class SceneMarkerOperationReceipt
{
    [DataMember(Name = "operationId"), JsonPropertyName("operationId")] public string OperationId { get; set; } = "";
    [DataMember(Name = "markerId"), JsonPropertyName("markerId")] public string MarkerId { get; set; } = "";
    [DataMember(Name = "expected"), JsonPropertyName("expected")] public SceneMarkerValue? Expected { get; set; }
    [DataMember(Name = "desired"), JsonPropertyName("desired")] public SceneMarkerValue? Desired { get; set; }
    [DataMember(Name = "expectedVersion"), JsonPropertyName("expectedVersion")] public long? ExpectedVersion { get; set; }
    [DataMember(Name = "resultVersion"), JsonPropertyName("resultVersion")] public long? ResultVersion { get; set; }
    [DataMember(Name = "result"), JsonPropertyName("result")] public string Result { get; set; } = "";
    [DataMember(Name = "reason"), JsonPropertyName("reason")] public string Reason { get; set; } = "";
    [DataMember(Name = "message"), JsonPropertyName("message")] public string Message { get; set; } = "";

    public bool SameRequest(string markerId, SceneMarkerValue? expected, SceneMarkerValue? desired, long? expectedVersion) =>
        MarkerId == markerId && Same(Expected, expected) && Same(Desired, desired) && ExpectedVersion == expectedVersion;

    private static bool Same(SceneMarkerValue? a, SceneMarkerValue? b) => a == null ? b == null : a.SameAs(b);
}

public sealed class SceneMarkerOperationIdConflictException : InvalidOperationException
{
    public SceneMarkerOperationIdConflictException() : base("This operation ID belongs to a different transition.") { }
}
