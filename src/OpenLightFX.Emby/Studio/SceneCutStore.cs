using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenLightFX.Emby.Studio;

/// <summary>
/// One scene marker on a movie's timeline. <c>kind</c> is <c>detected</c> (from ContentDetector;
/// a re-run replaces these) or <c>manual</c> (placed by a person; kept across re-runs).
/// Times are whole milliseconds. Detected ids begin with <c>d{originalMs}</c> (a suffix avoids
/// collisions with legacy manual ids), manual ids are normally <c>m{random}</c>.
/// </summary>
public sealed class SceneMarkerEntry
{
    public const string Detected = "detected";
    public const string Manual = "manual";

    public string Id { get; set; } = "";
    public long TimeMs { get; set; }
    public string Kind { get; set; } = Detected;
    public string Label { get; set; } = "";

    public bool IsDetected => !string.Equals(Kind, Manual, StringComparison.Ordinal);

    public static SceneMarkerEntry FromDetection(long timeMs) =>
        new() { Id = "d" + timeMs.ToString(CultureInfo.InvariantCulture), TimeMs = timeMs, Kind = Detected };

    public static SceneMarkerEntry CreateManual(long timeMs, string label) =>
        new() { Id = "m" + Guid.NewGuid().ToString("N")[..12], TimeMs = timeMs, Kind = Manual, Label = label };
}

/// <summary>
/// The one store of a movie's scene markers: ContentDetector cuts plus markers a person added,
/// moved, renamed, or deleted. The file is <c>{plugin data}/OpenLightFX/scene-cuts/{itemId}.json</c>.
/// <c>source</c> is the completed edit proxy's path, size, and UTC mtime so a later open can tell
/// the detection is stale. <c>detector.version</c> is <see cref="ContentDetector.PersistenceVersion"/>.
/// Re-running detection replaces only <c>detected</c> markers (see <see cref="WithManualFrom"/>).
/// </summary>
public sealed class SceneCutDocument
{
    public string ItemId { get; set; } = "";
    public SceneCutSource Source { get; set; } = new();
    public SceneCutDetectorSettings Detector { get; set; } = new();
    public double DurationSeconds { get; set; }
    public List<SceneMarkerEntry> Markers { get; set; } = new();
    public string UpdatedAt { get; set; } = "";
    public string DetectionGeneration { get; set; } = "";
    public List<SceneMarkerValue> DetectedHistory { get; set; } = new();
    public List<SceneMarkerValue> UnverifiedDetectedHistory { get; set; } = new();
    public int? DetectedHistorySchema { get; set; }
    public List<SceneMarkerValue> LegacyManualHistory { get; set; } = new();
    public List<SceneMarkerOperationReceipt> OperationReceipts { get; set; } = new();
    public Dictionary<string, long> MarkerVersions { get; set; } = new(StringComparer.Ordinal);
    public int? MarkerVersionSchema { get; set; }

    /// <summary>Pre-marker files stored detected cuts as seconds. Read once, then written as markers.</summary>
    [JsonPropertyName("cuts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<double>? LegacyCuts { get; set; }

    /// <summary>False for a document that only holds manual markers (detection never finished).</summary>
    [JsonIgnore]
    public bool HasDetection => !string.IsNullOrEmpty(Source.Path);

    /// <summary>Markers a consumer should see: detected ones only while the detection is current.</summary>
    public IReadOnlyList<SceneMarkerEntry> VisibleMarkers(bool includeDetected) =>
        Markers.Where(marker => includeDetected || !marker.IsDetected)
            .OrderBy(marker => marker.TimeMs)
            .ThenBy(marker => marker.Id, StringComparer.Ordinal)
            .ToList();

    /// <summary>All current scene marker times in seconds, ascending and distinct.</summary>
    public IReadOnlyList<double> CutSeconds(bool includeDetected = true) =>
        VisibleMarkers(includeDetected).Select(marker => marker.TimeMs / 1000.0).Distinct().ToList();

    /// <summary>This detection result plus <paramref name="existing"/>'s manual markers.</summary>
    public SceneCutDocument WithManualFrom(SceneCutDocument? existing)
    {
        if (existing == null) return this;
        var detected = Markers.Where(marker => marker.IsDetected).ToList();
        var manual = existing.Markers.Where(marker => !marker.IsDetected).ToList();
        // Reserve every original id before allocating, so a suffix cannot steal another cut's id.
        var reserved = detected.Select(marker => marker.Id).Concat(manual.Select(marker => marker.Id))
            .ToHashSet(StringComparer.Ordinal);
        var used = manual.Select(marker => marker.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var marker in detected)
        {
            if (used.Add(marker.Id)) continue;
            var baseId = marker.Id;
            var suffix = 1;
            string candidate;
            do { candidate = baseId + "_" + (suffix++).ToString(CultureInfo.InvariantCulture); }
            while (!reserved.Add(candidate));
            marker.Id = candidate;
            used.Add(candidate);
        }
        Markers = detected.Concat(manual).ToList();
        if (string.CompareOrdinal(existing.UpdatedAt, UpdatedAt) > 0)
            UpdatedAt = existing.UpdatedAt;
        return this;
    }

    public void Touch() => UpdatedAt = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);

    public double EffectiveDuration(double liveDurationSeconds) =>
        double.IsFinite(liveDurationSeconds) && liveDurationSeconds > 0 ? liveDurationSeconds
        : double.IsFinite(DurationSeconds) && DurationSeconds > 0 ? DurationSeconds : 0;

    public static SceneCutDocument Create(string itemId, SceneCutSource source, double threshold, int width, double durationSeconds, IReadOnlyList<int> cutFrames)
    {
        var markers = cutFrames
            .Distinct()
            .OrderBy(frame => frame)
            .Select(frame => SceneMarkerEntry.FromDetection((long)Math.Round(frame * 1000 / AiTrackAnalysis.DetectionFps)))
            .ToList();
        return new SceneCutDocument
        {
            ItemId = itemId,
            Source = source,
            Detector = new SceneCutDetectorSettings
            {
                Name = ContentDetector.Name,
                Version = ContentDetector.PersistenceVersion,
                Threshold = threshold,
                Fps = AiTrackAnalysis.DetectionFps,
                Width = width,
                MinSceneLen = ContentDetector.DefaultMinSceneLength
            },
            DurationSeconds = durationSeconds,
            Markers = markers,
            UpdatedAt = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture)
        };
    }

    /// <summary>
    /// <c>running</c> while a job is in progress, otherwise <c>ready</c> when this document still
    /// describes <paramref name="current"/>, otherwise <c>stale</c>. A missing document is <c>none</c>
    /// and is decided by the caller.
    /// </summary>
    public string Status(SceneCutSource? current, bool running)
    {
        if (running) return "running";
        if (current == null || !Source.Matches(current)) return "stale";
        if (!string.Equals(Detector.Name, ContentDetector.Name, StringComparison.Ordinal)) return "stale";
        if (!string.Equals(Detector.Version, ContentDetector.PersistenceVersion, StringComparison.Ordinal)) return "stale";
        if (Math.Abs(Detector.Fps - AiTrackAnalysis.DetectionFps) > 0.001) return "stale";
        if (Detector.MinSceneLen != ContentDetector.DefaultMinSceneLength) return "stale";
        return "ready";
    }
}

public sealed class SceneCutSource
{
    public string Path { get; set; } = "";
    public long Size { get; set; } = -1;
    public string MtimeUtc { get; set; } = "";

    public static SceneCutSource Capture(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            return new SceneCutSource { Path = path, Size = -1, MtimeUtc = "" };
        return new SceneCutSource
        {
            Path = path,
            Size = info.Length,
            MtimeUtc = info.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture)
        };
    }

    public bool Matches(SceneCutSource? current) =>
        current != null
        && Size >= 0
        && current.Size == Size
        && string.Equals(Path, current.Path, StringComparison.Ordinal)
        && string.Equals(MtimeUtc, current.MtimeUtc, StringComparison.Ordinal);
}

public sealed class SceneCutDetectorSettings
{
    public string Name { get; set; } = ContentDetector.Name;
    public string Version { get; set; } = ContentDetector.PersistenceVersion;
    public double Threshold { get; set; } = ContentDetector.DefaultThreshold;
    public double Fps { get; set; } = AiTrackAnalysis.DetectionFps;
    public int Width { get; set; }
    public int MinSceneLen { get; set; } = ContentDetector.DefaultMinSceneLength;
}

/// <summary>JSON files keyed by Emby item id under the plugin data directory.</summary>
public sealed class SceneCutStore
{
    internal static readonly object IoGate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    [ThreadStatic] private static bool _insideStoreCallback;
    private readonly string _directory;

    public SceneCutStore(string pluginDataPath)
    {
        _directory = Path.Combine(pluginDataPath, "OpenLightFX", "scene-cuts");
        Directory.CreateDirectory(_directory);
    }

    public static SceneCutStore Open()
    {
        var data = OpenLightFX.Emby.Plugin.Instance?.DataFolderPath
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "emby");
        return new SceneCutStore(data);
    }

    [Obsolete("Direct scene document saves are not supported. Use Update or SaveDetection.")]
    public void Save(SceneCutDocument document) =>
        throw new NotSupportedException("Direct scene document saves are not supported");

    private void WriteDocument(SceneCutDocument document)
    {
        if (!Monitor.IsEntered(IoGate) || _insideStoreCallback)
            throw new InvalidOperationException("Scene marker writes must hold the store lock outside a store callback");
        if (string.IsNullOrWhiteSpace(document.ItemId))
            throw new ArgumentException("Scene cuts need an item id");
        document.LegacyCuts = null;
        RequireUniqueMarkers(document.Markers);
        document.Markers = document.Markers
            .OrderBy(marker => marker.TimeMs)
            .ThenBy(marker => marker.Id, StringComparer.Ordinal)
            .ToList();
        var path = PathFor(document.ItemId);
        var json = JsonSerializer.Serialize(document, JsonOptions);
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(json);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, true);
    }

    public SceneCutDocument? TryLoad(string itemId) => Load(itemId, strict: false);

    private SceneCutDocument? Load(string itemId, bool strict)
    {
        var path = PathFor(itemId);
        lock (IoGate)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var document = JsonSerializer.Deserialize<SceneCutDocument>(File.ReadAllText(path), JsonOptions);
                if (document == null)
                {
                    if (strict) throw new InvalidDataException("Scene marker document is empty or invalid");
                    return null;
                }
                document.ItemId = string.IsNullOrWhiteSpace(document.ItemId) ? itemId : document.ItemId;
                document.Markers ??= new List<SceneMarkerEntry>();
                var migrated = document.LegacyCuts != null;
                if (document.Markers.Count == 0 && document.LegacyCuts is { Count: > 0 } legacy)
                {
                    document.Markers = legacy
                        .Where(seconds => double.IsFinite(seconds) && seconds > 0)
                        .Select(seconds => SceneMarkerEntry.FromDetection((long)Math.Round(seconds * 1000)))
                        .GroupBy(marker => marker.Id, StringComparer.Ordinal)
                        .Select(group => group.First())
                        .ToList();
                }
                document.LegacyCuts = null;
                foreach (var marker in document.Markers)
                {
                    var kind = marker.IsDetected ? SceneMarkerEntry.Detected : SceneMarkerEntry.Manual;
                    if (marker.Kind != kind || marker.Label == null) migrated = true;
                    marker.Kind = kind;
                    marker.Label ??= "";
                    if (string.IsNullOrWhiteSpace(marker.Id))
                    {
                        marker.Id = marker.IsDetected
                            ? "d" + marker.TimeMs.ToString(CultureInfo.InvariantCulture)
                            : "m" + Guid.NewGuid().ToString("N")[..12];
                        migrated = true;
                    }
                }
                RequireUniqueMarkers(document.Markers);
                document.Source ??= new SceneCutSource();
                document.Detector ??= new SceneCutDetectorSettings();
                document.DetectedHistory ??= new List<SceneMarkerValue>();
                document.UnverifiedDetectedHistory ??= new List<SceneMarkerValue>();
                document.LegacyManualHistory ??= new List<SceneMarkerValue>();
                document.OperationReceipts ??= new List<SceneMarkerOperationReceipt>();
                document.MarkerVersions = document.MarkerVersions == null
                    ? new Dictionary<string, long>(StringComparer.Ordinal)
                    : new Dictionary<string, long>(document.MarkerVersions, StringComparer.Ordinal);
                if (document.MarkerVersionSchema == null)
                {
                    // Old documents did not record tombstones. Historical IDs are conservatively reserved.
                    var knownIds = document.Markers.Select(marker => marker.Id)
                        .Concat(document.DetectedHistory.Select(value => value.Id))
                        .Concat(document.LegacyManualHistory.Select(value => value.Id))
                        .Concat(document.OperationReceipts.Select(receipt => receipt.MarkerId));
                    foreach (var id in knownIds.Where(id => !string.IsNullOrEmpty(id)))
                        document.MarkerVersions.TryAdd(id!, 1);
                    document.MarkerVersionSchema = 1;
                    migrated = true;
                }
                if (document.MarkerVersionSchema != 1
                    || document.MarkerVersions.Any(pair => string.IsNullOrEmpty(pair.Key) || pair.Value <= 0 || pair.Value > MaxMarkerVersion)
                    || document.Markers.Any(marker => !document.MarkerVersions.ContainsKey(marker.Id)))
                    throw new InvalidDataException("Scene marker versions are invalid");
                // The first reader of an old detected file persists its identity before exposing it.
                if (document.HasDetection && string.IsNullOrEmpty(document.DetectionGeneration))
                {
                    document.DetectionGeneration = Guid.NewGuid().ToString("N");
                    RememberDetected(document);
                    migrated = true;
                }
                if (document.DetectedHistorySchema == null)
                {
                    MigrateDetectedHistory(document);
                    document.DetectedHistorySchema = 1;
                    migrated = true;
                }
                if (document.DetectedHistorySchema != 1)
                    throw new InvalidDataException("Scene marker detected history schema is invalid");
                if (migrated) WriteDocument(document);
                return document;
            }
            catch (JsonException ex)
            {
                if (strict) throw new InvalidDataException("Scene marker document is invalid", ex);
                return null;
            }
        }
    }

    /// <summary>Save a detection result, keeping the movie's manual markers.</summary>
    public void SaveDetection(SceneCutDocument detected)
    {
        EnsureNotInCallback();
        detected = JsonSerializer.Deserialize<SceneCutDocument>(JsonSerializer.Serialize(detected, JsonOptions), JsonOptions)
            ?? throw new ArgumentException("A detection result is required");
        if (detected.Markers.Any(marker => marker == null || !marker.IsDetected || string.IsNullOrWhiteSpace(marker.Id))
            || detected.Markers.Select(marker => marker.Id).Distinct(StringComparer.Ordinal).Count() != detected.Markers.Count)
            throw new ArgumentException("Detection results require unique detected marker IDs");
        lock (IoGate)
        {
            var existing = Load(detected.ItemId, strict: true);
            detected.WithManualFrom(existing);
            detected.OperationReceipts = existing?.OperationReceipts ?? new();
            detected.LegacyManualHistory = existing?.LegacyManualHistory ?? new();
            detected.UnverifiedDetectedHistory = existing?.UnverifiedDetectedHistory ?? new();
            detected.DetectedHistorySchema = 1;
            detected.MarkerVersions = existing?.MarkerVersions ?? new(StringComparer.Ordinal);
            detected.MarkerVersionSchema = 1;
            var replacedIds = (existing?.Markers.Where(marker => marker.IsDetected).Select(marker => marker.Id)
                ?? Enumerable.Empty<string>()).Concat(detected.Markers.Where(marker => marker.IsDetected).Select(marker => marker.Id))
                .Distinct(StringComparer.Ordinal);
            foreach (var id in replacedIds) BumpVersion(detected, id);
            detected.DetectionGeneration = Guid.NewGuid().ToString("N");
            detected.DetectedHistory = new();
            RequireUniqueMarkers(detected.Markers);
            RememberDetected(detected);
            WriteDocument(detected);
        }
    }

    /// <summary>
    /// Read-modify-write one movie's markers under the store lock. <paramref name="edit"/> receives
    /// an isolated copy of the saved document (a manual-only one is created when none exists) and
    /// returns false to skip the write. It must change only markers, cannot change marker kinds or
    /// introduce detected IDs, and must not start another write.
    /// </summary>
    public SceneCutDocument Update(string itemId, double durationSeconds, Func<SceneCutDocument, bool> edit)
    {
        EnsureNotInCallback();
        if (string.IsNullOrWhiteSpace(itemId))
            throw new ArgumentException("Scene cuts need an item id");
        lock (IoGate)
        {
            var document = Load(itemId, strict: true) ?? new SceneCutDocument
            {
                ItemId = itemId,
                Source = new SceneCutSource(),
                DurationSeconds = durationSeconds,
                MarkerVersionSchema = 1,
                DetectedHistorySchema = 1
            };
            var before = MarkerValues(document);
            RememberDetected(document);
            RememberLegacyManual(document);
            // Callbacks can edit only markers; protocol metadata and snapshots remain store-owned.
            var originalJson = JsonSerializer.Serialize(document, JsonOptions);
            var edited = JsonSerializer.Deserialize<SceneCutDocument>(originalJson, JsonOptions)
                ?? throw new InvalidDataException("Scene marker document could not be copied");
            if (!InvokeStoreCallback(() => edit(edited))) return document;
            var editedMarkers = edited.Markers ?? throw new InvalidDataException("Scene markers are required");
            edited.Markers = document.Markers;
            if (JsonSerializer.Serialize(edited, JsonOptions) != originalJson)
                throw new InvalidOperationException("Scene marker edits cannot change store metadata");
            RequireUniqueMarkers(editedMarkers);
            foreach (var marker in editedMarkers)
            {
                if (before.TryGetValue(marker.Id, out var previous))
                {
                    if (!string.Equals(previous.Kind, marker.Kind, StringComparison.Ordinal))
                        throw new InvalidDataException("Scene marker kinds cannot change");
                }
                else if (marker.IsDetected)
                    throw new InvalidDataException("Only scene detection can introduce a detected marker ID");
            }
            document.Markers = editedMarkers.Select(marker => new SceneMarkerEntry
            {
                Id = marker.Id, TimeMs = marker.TimeMs, Kind = marker.Kind, Label = marker.Label
            }).ToList();
            var after = MarkerValues(document);
            foreach (var id in before.Keys.Concat(after.Keys).Distinct(StringComparer.Ordinal))
            {
                before.TryGetValue(id, out var oldValue);
                after.TryGetValue(id, out var newValue);
                if (oldValue == null ? newValue != null : !oldValue.SameAs(newValue)) BumpVersion(document, id);
            }
            RememberDetected(document);
            RememberLegacyManual(document);
            document.Touch();
            WriteDocument(document);
            return document;
        }
    }

    /// <summary>Compare and transition one marker and persist its receipt in the same atomic file replacement.</summary>
    public (SceneCutDocument Document, SceneMarkerOperationReceipt Receipt) Transition(
        string itemId, double durationSeconds, string operationId, string markerId,
        SceneMarkerValue? expected, SceneMarkerValue? desired, Func<SceneCutSource?> currentSource, long? expectedVersion)
    {
        EnsureNotInCallback();
        if (string.IsNullOrWhiteSpace(itemId)) throw new ArgumentException("Scene cuts need an item id");
        if (!Guid.TryParseExact(operationId, "N", out _))
            throw new ArgumentException("operationId must be a 32-character GUID");
        expected = CopyValue(expected);
        desired = CopyValue(desired);
        lock (IoGate)
        {
            var document = Load(itemId, strict: true) ?? new SceneCutDocument
            {
                ItemId = itemId, DurationSeconds = durationSeconds, MarkerVersionSchema = 1, DetectedHistorySchema = 1
            };
            var prior = document.OperationReceipts.FirstOrDefault(r => r.OperationId == operationId);
            if (prior != null)
            {
                if (!prior.SameRequest(markerId, expected, desired, expectedVersion))
                    throw new SceneMarkerOperationIdConflictException();
                return (document, prior);
            }
            if (expectedVersion == null || expectedVersion < 0 || expectedVersion > MaxMarkerVersion)
                throw new ArgumentException("expectedVersion must be a non-negative safe integer");
            ValidateValue(markerId, expected, desired: false, durationSeconds: 0);
            ValidateValue(markerId, desired, desired: true,
                durationSeconds: document.EffectiveDuration(durationSeconds));
            if (expected == null && desired == null) throw new ArgumentException("expected and desired cannot both be null");
            if (expected != null && desired != null && expected.Kind != desired.Kind)
                throw new ArgumentException("A marker's kind cannot change");

            var receipt = new SceneMarkerOperationReceipt
            {
                OperationId = operationId, MarkerId = markerId, Expected = expected, Desired = desired,
                ExpectedVersion = expectedVersion
            };
            var currentVersion = document.MarkerVersions.GetValueOrDefault(markerId);
            var current = document.Markers.FirstOrDefault(m => m.Id == markerId);
            var actual = current == null ? null : SceneMarkerValue.From(current, document.DetectionGeneration);
            var detected = expected?.Kind == SceneMarkerEntry.Detected || desired?.Kind == SceneMarkerEntry.Detected
                || current?.IsDetected == true;
            if (detected && (SceneCutActivity.IsRunning(itemId) || document.Status(InvokeStoreCallback(currentSource), false) != "ready"))
                receipt.Reason = "detection_unavailable";
            else if (detected && ((expected != null && expected.DetectionGeneration != document.DetectionGeneration)
                || (desired != null && desired.DetectionGeneration != document.DetectionGeneration)))
                receipt.Reason = "detection_generation_mismatch";
            else if (expectedVersion != currentVersion)
                receipt.Reason = "version_mismatch";
            else if (!(expected == null ? actual == null : expected.SameAs(actual)))
                receipt.Reason = "expected_mismatch";
            else if (current == null && desired?.Kind == SceneMarkerEntry.Detected
                && !document.DetectedHistory.Any(value => value.SameAs(desired)))
                receipt.Reason = document.UnverifiedDetectedHistory.Any(value => value.SameAs(desired))
                    ? "unverified_detected_marker" : "unknown_detected_marker";
            else
            {
                if (current == null && desired?.Kind == SceneMarkerEntry.Manual
                    && !markerId.StartsWith("m", StringComparison.Ordinal)
                    && !IsKnownLegacyManual(document, desired))
                    throw new ArgumentException("New manual marker IDs must start with m; unknown legacy marker values cannot be restored");
                RememberDetected(document);
                RememberLegacyManual(document);
                if (current != null) document.Markers.Remove(current);
                if (desired != null) document.Markers.Add(new SceneMarkerEntry
                {
                    Id = desired.Id!, TimeMs = desired.TimeMs!.Value, Kind = desired.Kind!, Label = desired.Label!
                });
                RequireUniqueMarkers(document.Markers);
                RememberDetected(document);
                RememberLegacyManual(document);
                BumpVersion(document, markerId);
                document.Touch();
            }
            receipt.ResultVersion = document.MarkerVersions.GetValueOrDefault(markerId);
            receipt.Result = receipt.Reason == "" ? "applied" : "conflict";
            receipt.Message = receipt.Reason switch
            {
                "detection_unavailable" => "Wait for current scene detection to finish.",
                "detection_generation_mismatch" => "Scene detection has changed; reload the markers.",
                "expected_mismatch" => "This marker has changed; reload the markers.",
                "version_mismatch" => "This marker has changed; reload the markers.",
                "unknown_detected_marker" => "This detected marker value is not from the current detection.",
                "unverified_detected_marker" => "This older detected marker value could not be verified and cannot be restored.",
                _ => ""
            };
            document.OperationReceipts.Add(receipt);
            WriteDocument(document);
            return (document, receipt);
        }
    }

    private static void ValidateValue(string markerId, SceneMarkerValue? value, bool desired, double durationSeconds)
    {
        if (string.IsNullOrEmpty(markerId) || markerId.Length > 120)
            throw new ArgumentException("markerId is required and must be at most 120 characters");
        if (value == null) return;
        if (value.Id != markerId || value.Kind is not (SceneMarkerEntry.Manual or SceneMarkerEntry.Detected)
            || value.Label == null || value.TimeMs == null)
            throw new ArgumentException("A marker value must have matching id, valid kind, timeMs and label");
        if (value.Kind == SceneMarkerEntry.Manual)
        {
            if (value.DetectionGeneration != null)
                throw new ArgumentException("Manual markers require null detectionGeneration");
        }
        else if (string.IsNullOrEmpty(value.DetectionGeneration))
            throw new ArgumentException("Detected markers require detectionGeneration");

        // Expected is compared verbatim: legacy markers may no longer fit current creation rules.
        if (!desired) return;
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0)
            throw new ArgumentException("Movie duration must be known before setting a marker time");
        if (value.Label.Length > 200 || value.Label != value.Label.Trim() || value.TimeMs <= 0
            || value.TimeMs > Math.Round(durationSeconds * 1000))
            throw new ArgumentException("A desired marker must have a valid label and timeMs within the movie");
    }

    private static void EnsureNotInCallback()
    {
        if (_insideStoreCallback)
            throw new InvalidOperationException("Scene marker store callbacks cannot start another store write");
    }

    private static T InvokeStoreCallback<T>(Func<T> callback)
    {
        EnsureNotInCallback();
        _insideStoreCallback = true;
        try { return callback(); }
        finally { _insideStoreCallback = false; }
    }

    private static SceneMarkerValue? CopyValue(SceneMarkerValue? value) => value == null ? null : new SceneMarkerValue
    {
        Id = value.Id, TimeMs = value.TimeMs, Kind = value.Kind, Label = value.Label,
        DetectionGeneration = value.DetectionGeneration
    };

    private static void RequireUniqueMarkers(IReadOnlyCollection<SceneMarkerEntry>? markers)
    {
        if (markers == null) throw new InvalidDataException("Scene markers are required");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var marker in markers)
            if (marker == null || string.IsNullOrWhiteSpace(marker.Id) || !ids.Add(marker.Id))
                throw new InvalidDataException("Scene marker IDs must be present and unique");
    }

    private static Dictionary<string, SceneMarkerValue> MarkerValues(SceneCutDocument document) =>
        document.Markers.ToDictionary(marker => marker.Id,
            marker => SceneMarkerValue.From(marker, document.DetectionGeneration), StringComparer.Ordinal);

    private static void MigrateDetectedHistory(SceneCutDocument document)
    {
        var current = document.Markers.Where(marker => marker.IsDetected)
            .Select(marker => SceneMarkerValue.From(marker, document.DetectionGeneration)).ToList();
        var verified = new List<SceneMarkerValue>();
        foreach (var value in document.DetectedHistory)
        {
            var proven = current.Any(candidate => candidate.SameAs(value))
                || document.OperationReceipts.Any(receipt => receipt.Result == "applied" && receipt.MarkerId == value.Id
                    && ((receipt.Expected?.Kind == SceneMarkerEntry.Detected && receipt.Expected.SameAs(value))
                        || (receipt.Desired?.Kind == SceneMarkerEntry.Detected && receipt.Desired.SameAs(value))));
            if (proven) verified.Add(value);
            else document.UnverifiedDetectedHistory.Add(value);
        }
        document.DetectedHistory = verified;
    }

    private const long MaxMarkerVersion = 9007199254740991;

    private static void BumpVersion(SceneCutDocument document, string markerId)
    {
        var previous = document.MarkerVersions.GetValueOrDefault(markerId);
        if (previous < 0 || previous >= MaxMarkerVersion)
            throw new InvalidDataException("Scene marker version is invalid or exhausted");
        document.MarkerVersions[markerId] = previous + 1;
    }

    private static void RememberDetected(SceneCutDocument document)
    {
        foreach (var marker in document.Markers.Where(m => m.IsDetected))
        {
            var value = SceneMarkerValue.From(marker, document.DetectionGeneration);
            if (!document.DetectedHistory.Any(known => known.SameAs(value)))
                document.DetectedHistory.Add(value);
        }
    }

    private static bool IsKnownLegacyManual(SceneCutDocument document, SceneMarkerValue desired) =>
        document.LegacyManualHistory.Any(value => value.SameAs(desired))
        // Earlier transition documents recorded the deleted value in the applied receipt.
        || document.OperationReceipts.Any(receipt => receipt.Result == "applied" && receipt.Desired == null
            && receipt.MarkerId == desired.Id && receipt.Expected?.Kind == SceneMarkerEntry.Manual
            && receipt.Expected.SameAs(desired));

    private static void RememberLegacyManual(SceneCutDocument document)
    {
        foreach (var marker in document.Markers.Where(m => !m.IsDetected && !m.Id.StartsWith("m", StringComparison.Ordinal)))
        {
            var value = SceneMarkerValue.From(marker, document.DetectionGeneration);
            if (!document.LegacyManualHistory.Any(known => known.SameAs(value)))
                document.LegacyManualHistory.Add(value);
        }
    }

    private string PathFor(string itemId) => Path.Combine(_directory, FileToken(itemId) + ".json");

    private static string FileToken(string itemId)
    {
        var chars = itemId.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray();
        var token = new string(chars);
        if (token.Length == 0) return "item";
        return token.Length <= 120 ? token : token[..120];
    }
}

/// <summary>Counts in-flight generation and detection-only jobs per item.</summary>
public static class SceneCutActivity
{
    private static readonly object Gate = SceneCutStore.IoGate;
    private static readonly Dictionary<string, int> Depth = new(StringComparer.Ordinal);

    public static void Enter(string itemId)
    {
        lock (Gate)
            Depth[itemId] = Depth.GetValueOrDefault(itemId) + 1;
    }

    public static void Exit(string itemId)
    {
        lock (Gate)
        {
            if (!Depth.TryGetValue(itemId, out var count)) return;
            if (count <= 1) Depth.Remove(itemId);
            else Depth[itemId] = count - 1;
        }
    }

    public static bool IsRunning(string itemId)
    {
        lock (Gate) return Depth.ContainsKey(itemId);
    }
}
