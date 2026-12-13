using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenLightFX.Emby.Studio;

/// <summary>Durable metadata for selected-scene LiMo work. This does not claim inference or results.</summary>
public sealed class SceneIlluminationJob
{
    public string Id { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string RequestItemKey { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public string WorkerSubmissionNamespace { get; set; } = "";
    // Immutable, non-secret origin pairing identity; recovery must never rebind this job to a replacement worker.
    public string WorkerPairingGeneration { get; set; } = "";
    public string WorkerPluginId { get; set; } = "";
    public string WorkerId { get; set; } = "";
    public string WorkerFingerprint { get; set; } = "";
    public string ExpectedSubmissionManifestDigest { get; set; } = "";
    public string Status { get; set; } = "failed";
    public string ErrorCode { get; set; } = "worker_unavailable";
    public string Message { get; set; } = "No paired scene-illumination worker is configured; no inference was submitted.";
    public string BoundaryFingerprint { get; set; } = "";
    public string ExpectedSourceRevision { get; set; } = "";
    public string ExpectedBoundaryRevision { get; set; } = "";
    public string SourceRevision { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public long SourceSize { get; set; }
    public long DurationMs { get; set; }
    public bool SourceHdr { get; set; }
    public string SourceColorTransfer { get; set; } = "";
    public bool UseZscale { get; set; }
    public string InputToneMap { get; set; } = "none";
    public long EventCursor { get; set; }
    public bool CancelRequested { get; set; }
    public bool Invalidated { get; set; }
    public bool LateCompletionObserved { get; set; }
    public bool CancellationAcknowledged { get; set; }
    public string PreparationLeaseOwner { get; set; } = "";
    public DateTimeOffset? PreparationLeaseUntil { get; set; }
    public string SourceMtimeUtc { get; set; } = "";
    public string PlannerVersion { get; set; } = "";
    public string Layout { get; set; } = "";
    public string TrackId { get; set; } = "";
    public string TrackRevision { get; set; } = "";
    public string Intent { get; set; } = "private";
    public string ProfileId { get; set; } = SceneIlluminationHttpWorkerClient.PreviewProfileId;
    public string ExpectedModelManifestDigest { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public List<SceneIlluminationSelection> SelectedScenes { get; set; } = new();
    public List<SceneIlluminationSelection> PlannedScenes { get; set; } = new();
    public bool PlanPrepared { get; set; }
    public List<SceneUnresolvedInterval> PlannerUnresolvedRanges { get; set; } = new();
    public List<SceneIlluminationWorkerTask> WorkerTasks { get; set; } = new();
}

public sealed class SceneIlluminationWorkerTask
{
    public long ParentSceneStartMs { get; set; }
    public long ParentSceneEndMs { get; set; }
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    public long ObservedStartMs { get; set; }
    public long ObservedEndMs { get; set; }
    public List<long> PlannedInputTimestampsMs { get; set; } = new();
    public string IdempotencyKey { get; set; } = "";
    public string WorkerSubmissionNamespace { get; set; } = "";
    public int SubmissionAttemptCount { get; set; }
    public int DefinitelyUnadmittedSubmissionCount { get; set; }
    public string WorkerPairingGeneration { get; set; } = "";
    public string WorkerPluginId { get; set; } = "";
    public string WorkerId { get; set; } = "";
    public string WorkerFingerprint { get; set; } = "";
    public string ExpectedManifestDigest { get; set; } = "";
    public string? WorkerJobId { get; set; }
    public string Status { get; set; } = "preparing";
    public long Cursor { get; set; }
    public string? ManifestJson { get; set; }
    public List<long> InputTimestampsMs { get; set; } = new();
    public List<SceneIlluminationInputSize> InputSizes { get; set; } = new();
    public string? ResultJson { get; set; }
    public string? DraftJson { get; set; }
    public string SelectionReason { get; set; } = "";
    public string? ErrorCode { get; set; }
}

[DataContract]
public sealed record SceneIlluminationSelection(
    [property: DataMember(Name = "startMs")] long StartMs,
    [property: DataMember(Name = "endMs")] long EndMs);

public sealed record SceneIlluminationInputSize(int Width, int Height);

/// <summary>Transport boundary for a separately installed inference worker; never forwards Emby credentials.</summary>
public interface ISceneIlluminationWorkerTransport
{
    Task<SceneIlluminationWorkerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken);
    Task<SceneIlluminationWorkerStatus> SubmitAsync(SceneIlluminationWorkerManifest manifest, CancellationToken cancellationToken);
    Task<SceneIlluminationWorkerStatus> SubmitSerializedAsync(string manifestJson, string? expectedManifestDigest, CancellationToken cancellationToken);
    Func<Task<SceneIlluminationWorkerStatus>> PrepareSerializedSubmission(string manifestJson,
        string? expectedManifestDigest, CancellationToken cancellationToken) =>
        () => SubmitSerializedAsync(manifestJson, expectedManifestDigest, cancellationToken);
    Task<SceneIlluminationWorkerStatus> GetJobAsync(string workerJobId, CancellationToken cancellationToken);
    Task<SceneIlluminationWorkerStatus> CancelAsync(string workerJobId, CancellationToken cancellationToken);
}

public sealed class UnconfiguredSceneIlluminationWorkerTransport : ISceneIlluminationWorkerTransport
{
    private static InvalidOperationException Unavailable() => new("No paired scene-illumination worker is configured.");
    public Task<SceneIlluminationWorkerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) => Task.FromException<SceneIlluminationWorkerCapabilities>(Unavailable());
    public Task<SceneIlluminationWorkerStatus> SubmitAsync(SceneIlluminationWorkerManifest manifest, CancellationToken cancellationToken) => Task.FromException<SceneIlluminationWorkerStatus>(Unavailable());
    public Task<SceneIlluminationWorkerStatus> SubmitSerializedAsync(string manifestJson, string? expectedManifestDigest, CancellationToken cancellationToken) => Task.FromException<SceneIlluminationWorkerStatus>(Unavailable());
    public Task<SceneIlluminationWorkerStatus> GetJobAsync(string workerJobId, CancellationToken cancellationToken) => Task.FromException<SceneIlluminationWorkerStatus>(Unavailable());
    public Task<SceneIlluminationWorkerStatus> CancelAsync(string workerJobId, CancellationToken cancellationToken) => Task.FromException<SceneIlluminationWorkerStatus>(Unavailable());
}

/// <summary>Atomic file-backed job ledger, independent of process memory and the existing zone-generation jobs.</summary>
public sealed class SceneIlluminationJobStore
{
    private static readonly object Gate = new();
    public static bool IsWorkerActiveStatus(string status) => status is "preparing" or "submitting" or "queued" or "geometry" or "inference" or "reconstructing" or "cancel_requested";

    public static void BindToPairing(SceneIlluminationJob job, SceneIlluminationWorkerCredentials credentials)
    {
        job.WorkerPairingGeneration = credentials.PairingGeneration;
        job.WorkerPluginId = credentials.PluginId;
        job.WorkerId = credentials.WorkerId;
        job.WorkerFingerprint = credentials.WorkerFingerprint;
        foreach (var task in job.WorkerTasks)
        {
            task.WorkerPairingGeneration = credentials.PairingGeneration;
            task.WorkerPluginId = credentials.PluginId;
            task.WorkerId = credentials.WorkerId;
            task.WorkerFingerprint = credentials.WorkerFingerprint;
        }
    }

    public static bool IsBoundToPairing(SceneIlluminationJob job, SceneIlluminationWorkerCredentials credentials) =>
        PairingIdentityMatches(job.WorkerPairingGeneration, job.WorkerPluginId, job.WorkerId, job.WorkerFingerprint, credentials)
        && job.WorkerTasks.All(task => IsTaskBoundToPairing(job, task));

    public static bool IsTaskBoundToPairing(SceneIlluminationJob job, SceneIlluminationWorkerTask task) =>
        task.WorkerPairingGeneration == job.WorkerPairingGeneration && task.WorkerPluginId == job.WorkerPluginId
        && task.WorkerId == job.WorkerId && task.WorkerFingerprint == job.WorkerFingerprint
        && job.WorkerPairingGeneration.Length == 32 && Guid.TryParseExact(job.WorkerPairingGeneration, "N", out _)
        && job.WorkerPluginId.Length > 0 && job.WorkerId.Length > 0 && job.WorkerFingerprint.Length == 64;

    private static bool PairingIdentityMatches(string generation, string pluginId, string workerId, string fingerprint,
        SceneIlluminationWorkerCredentials credentials) =>
        generation.Length == 32 && Guid.TryParseExact(generation, "N", out _) && generation == credentials.PairingGeneration
        && pluginId.Length > 0 && pluginId == credentials.PluginId
        && workerId.Length > 0 && workerId == credentials.WorkerId
        && fingerprint.Length == 64 && fingerprint == credentials.WorkerFingerprint;
    private const long MaxJobBytes = 128L * 1024 * 1024;
    private const long MaxStoreBytes = 1024L * 1024 * 1024;
    private const int MaxJobCount = 1000;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };
    private readonly string _directory;
    private readonly Action<string>? _faultInjector;
    private readonly Func<DateTimeOffset> _utcNow;

    public SceneIlluminationJobStore(string pluginDataPath) : this(pluginDataPath, null, null) { }

    internal SceneIlluminationJobStore(string pluginDataPath, Action<string>? faultInjector, Func<DateTimeOffset>? utcNow = null)
    {
        _faultInjector = faultInjector;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _directory = Path.Combine(pluginDataPath, "OpenLightFX", "scene-illumination", "jobs");
        Directory.CreateDirectory(_directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public SceneIlluminationJob? FindByIdempotency(string itemId, string key, IReadOnlyList<SceneIlluminationSelection> scenes,
        string expectedSourceRevision, string expectedBoundaryRevision, string layout, string trackId, string trackRevision)
    {
        lock (Gate)
        {
            var existing = Read(PathFor(DeterministicJobId(itemId, key)));
            if (existing == null) return null;
            if (existing.RequestItemKey != itemId || existing.IdempotencyKey != key
                || !SameSelection(existing.SelectedScenes, scenes) || existing.ExpectedSourceRevision != expectedSourceRevision
                || existing.ExpectedBoundaryRevision != expectedBoundaryRevision || existing.Layout != layout
                || existing.TrackId != trackId || existing.TrackRevision != trackRevision)
                throw new InvalidOperationException("Idempotency key was already used for a different scene request.");
            return existing;
        }
    }

    public SceneIlluminationJob CreateOrGet(SceneIlluminationJob job, Func<bool> currentRevisionMatches)
    {
        lock (Gate)
        {
            if (string.IsNullOrWhiteSpace(job.RequestItemKey) || string.IsNullOrWhiteSpace(job.IdempotencyKey)
                || job.RequestItemKey.Length > 256 || job.IdempotencyKey.Length > 128)
                throw new ArgumentException("Job item identity and idempotency key must be bounded.");
            var deterministicId = DeterministicJobId(job.RequestItemKey, job.IdempotencyKey);
            var existing = Read(PathFor(deterministicId));
            if (existing != null)
            {
                if (existing.RequestItemKey != job.RequestItemKey || existing.IdempotencyKey != job.IdempotencyKey
                    || !SameSelection(existing.SelectedScenes, job.SelectedScenes)
                    || existing.ExpectedSourceRevision != job.ExpectedSourceRevision
                    || existing.ExpectedBoundaryRevision != job.ExpectedBoundaryRevision || existing.Layout != job.Layout
                    || existing.TrackId != job.TrackId || existing.TrackRevision != job.TrackRevision)
                    throw new InvalidOperationException("Idempotency key was already used for a different scene request.");
                return existing;
            }
            if (!currentRevisionMatches()) throw new InvalidOperationException("Selected scene source or boundary revision changed before the job was recorded.");
            if (string.IsNullOrEmpty(job.WorkerSubmissionNamespace))
                job.WorkerSubmissionNamespace = Guid.NewGuid().ToString("N");
            else if (!Guid.TryParseExact(job.WorkerSubmissionNamespace, "N", out _))
                throw new InvalidDataException("Worker submission namespace is invalid.");
            if (Directory.EnumerateFiles(_directory, "*.json").Take(MaxJobCount).Count() >= MaxJobCount)
                throw new InvalidOperationException("Scene illumination job retention limit reached; remove old job files before starting more work.");
            job.Id = deterministicId;
            job.EventCursor = 1;
            Write(job);
            return job;
        }
    }

    public SceneIlluminationJob Create(SceneIlluminationJob job) => CreateOrGet(job, () => true);

    private static bool SameSelection(IReadOnlyList<SceneIlluminationSelection> left, IReadOnlyList<SceneIlluminationSelection> right) =>
        left.OrderBy(scene => scene.StartMs).ThenBy(scene => scene.EndMs)
            .SequenceEqual(right.OrderBy(scene => scene.StartMs).ThenBy(scene => scene.EndMs));

    public SceneIlluminationJob? Find(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        lock (Gate) return Read(PathFor(id));
    }

    public SceneIlluminationJob? UpdateWhileCancellationPending(string id, Action<SceneIlluminationJob> update)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        lock (Gate)
        {
            var job = Read(PathFor(id));
            if (job == null || !job.CancelRequested
                || ((job.Status is "canceled" or "failed") && job.CancellationAcknowledged)) return job;
            update(job);
            job.EventCursor = checked(job.EventCursor + 1);
            Write(job);
            return job;
        }
    }

    public SceneIlluminationJob? UpdateWhileNonterminalOrCancellationPending(string id, Action<SceneIlluminationJob> update)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        lock (Gate)
        {
            var job = Read(PathFor(id));
            var cancellationPending = job?.CancelRequested == true && !job.CancellationAcknowledged;
            if (job == null || (job.Status is "completed" or "failed" or "canceled") && !cancellationPending) return job;
            update(job);
            job.EventCursor = checked(job.EventCursor + 1);
            Write(job);
            return job;
        }
    }

    public SceneIlluminationJob? UpdateUnlessAcknowledgedCancellation(string id, Action<SceneIlluminationJob> update)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        lock (Gate)
        {
            var job = Read(PathFor(id));
            if (job == null || ((job.Status is "canceled" or "failed") && job.CancellationAcknowledged)) return job;
            update(job);
            job.EventCursor = checked(job.EventCursor + 1);
            Write(job);
            return job;
        }
    }

    public SceneIlluminationJob? UpdateUnlessTerminalOrCancelRequested(string id, Action<SceneIlluminationJob> update)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        lock (Gate)
        {
            var job = Read(PathFor(id));
            if (job == null || job.CancelRequested || job.Status is "completed" or "failed" or "canceled") return job;
            update(job);
            job.EventCursor = checked(job.EventCursor + 1);
            Write(job);
            return job;
        }
    }

    public SceneIlluminationJob? Update(string id, Action<SceneIlluminationJob> update)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        lock (Gate)
        {
            var job = Read(PathFor(id));
            if (job == null) return null;
            update(job);
            job.EventCursor = checked(job.EventCursor + 1);
            Write(job);
            _faultInjector?.Invoke("job.update.after-commit");
            return job;
        }
    }

    public SceneIlluminationJob? PinWorkerManifestIdentity(string id, string configuredManifestDigest, string modelManifestDigest)
    {
        ValidateManifestDigests(configuredManifestDigest, modelManifestDigest);
        return Update(id, job => ApplyPinnedManifestIdentity(job, configuredManifestDigest, modelManifestDigest));
    }

    public bool TryPinWorkerManifestIdentityForPreparation(string id, string owner, DateTimeOffset now,
        string configuredManifestDigest, string modelManifestDigest)
    {
        ValidateManifestDigests(configuredManifestDigest, modelManifestDigest);
        return TryUpdatePreparation(id, owner, now,
            job => ApplyPinnedManifestIdentity(job, configuredManifestDigest, modelManifestDigest));
    }

    private static void ValidateManifestDigests(string configuredManifestDigest, string modelManifestDigest)
    {
        if (configuredManifestDigest.Length != 64 || configuredManifestDigest.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
            || modelManifestDigest.Length != 64 || modelManifestDigest.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Configured and model manifest identities must be lowercase SHA-256 values.");
    }

    private static void ApplyPinnedManifestIdentity(SceneIlluminationJob job, string configuredManifestDigest, string modelManifestDigest)
    {
        if (job.ExpectedSubmissionManifestDigest.Length > 0 && job.ExpectedSubmissionManifestDigest != configuredManifestDigest)
            throw new InvalidOperationException("Scene job is already pinned to another configured worker manifest.");
        if (job.ExpectedModelManifestDigest.Length > 0 && job.ExpectedModelManifestDigest != modelManifestDigest)
            throw new InvalidOperationException("Scene job is already pinned to another worker model manifest.");
        job.ExpectedSubmissionManifestDigest = configuredManifestDigest;
        job.ExpectedModelManifestDigest = modelManifestDigest;
    }

    private static bool HasLivePreparationLease(SceneIlluminationJob job, string owner, DateTimeOffset now) =>
        job.PreparationLeaseOwner == owner && job.PreparationLeaseUntil is DateTimeOffset until && until > now
        && job.Status is not ("completed" or "failed" or "canceled" or "canceling") && !job.CancelRequested && !job.Invalidated;

    // `now` is retained for existing call sites only; lease validity is always sampled after entering Gate.
    public bool OwnsLivePreparationLease(string id, string owner, DateTimeOffset now)
    {
        lock (Gate)
        {
            var job = Guid.TryParseExact(id, "N", out _) ? Read(PathFor(id)) : null;
            return job != null && HasLivePreparationLease(job, owner, _utcNow());
        }
    }

    // `now` is not trusted: the current clock is sampled while Gate is held so lock wait cannot stale a lease check.
    public bool TryUpdatePreparation(string id, string owner, DateTimeOffset now, Action<SceneIlluminationJob> update)
    {
        lock (Gate)
        {
            var job = Guid.TryParseExact(id, "N", out _) ? Read(PathFor(id)) : null;
            if (job == null || !HasLivePreparationLease(job, owner, _utcNow())) return false;
            update(job);
            job.EventCursor = checked(job.EventCursor + 1);
            Write(job);
            _faultInjector?.Invoke("job.preparation-update.after-commit");
            return true;
        }
    }

    // A caller timestamp is retained for compatibility only; ownership is always checked with the locked clock.
    public bool TryMarkWorkerSubmission(string id, SceneIlluminationWorkerTask identity, string? expectedManifestDigest = null,
        string? preparationOwner = null, DateTimeOffset? now = null)
    {
        lock (Gate)
        {
            var job = Guid.TryParseExact(id, "N", out _) ? Read(PathFor(id)) : null;
            if (job == null || job.Invalidated || job.CancelRequested || job.Status is "completed" or "failed" or "canceled"
                || preparationOwner != null && !HasLivePreparationLease(job, preparationOwner, _utcNow())) return false;
            var task = job.WorkerTasks.FirstOrDefault(candidate => candidate.ParentSceneStartMs == identity.ParentSceneStartMs
                && candidate.ParentSceneEndMs == identity.ParentSceneEndMs && candidate.StartMs == identity.StartMs && candidate.EndMs == identity.EndMs);
            if (task == null || task.WorkerJobId != null || string.IsNullOrEmpty(task.ManifestJson)
                || task.Status is not ("preparing" or "waiting_for_playback")
                || task.SubmissionAttemptCount < 0 || task.DefinitelyUnadmittedSubmissionCount < 0
                || task.DefinitelyUnadmittedSubmissionCount > task.SubmissionAttemptCount
                || task.SubmissionAttemptCount != task.DefinitelyUnadmittedSubmissionCount) return false;
            if (expectedManifestDigest != null && (expectedManifestDigest.Length != 64
                || expectedManifestDigest.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))))
                throw new InvalidDataException("Expected worker manifest digest is invalid.");
            if (task.ExpectedManifestDigest.Length > 0 && task.ExpectedManifestDigest != (expectedManifestDigest ?? ""))
                throw new InvalidDataException("Expected worker manifest digest cannot change after task planning.");
            task.ExpectedManifestDigest = expectedManifestDigest ?? "";
            task.SubmissionAttemptCount = checked(task.SubmissionAttemptCount + 1);
            task.Status = "submitting";
            job.EventCursor = checked(job.EventCursor + 1);
            Write(job);
            return true;
        }
    }

    /// <summary>Persist a definitely-unsent task while playback owns the shared GPU.</summary>
    public bool TryDeferWorkerSubmissionForPlayback(string id, SceneIlluminationWorkerTask identity,
        bool submissionAttemptMarkedByThisCall = false, string? preparationOwner = null)
    {
        lock (Gate)
        {
            var job = Guid.TryParseExact(id, "N", out _) ? Read(PathFor(id)) : null;
            if (job == null || job.Invalidated || job.CancelRequested || job.Status is "completed" or "failed" or "canceled"
                || preparationOwner != null && !HasLivePreparationLease(job, preparationOwner, _utcNow())) return false;
            var task = job.WorkerTasks.FirstOrDefault(candidate => candidate.ParentSceneStartMs == identity.ParentSceneStartMs
                && candidate.ParentSceneEndMs == identity.ParentSceneEndMs && candidate.StartMs == identity.StartMs && candidate.EndMs == identity.EndMs);
            if (task == null || task.WorkerJobId != null || task.SubmissionAttemptCount < 0
                || task.DefinitelyUnadmittedSubmissionCount < 0
                || task.DefinitelyUnadmittedSubmissionCount > task.SubmissionAttemptCount) return false;
            if (task.Status == "submitting")
            {
                if (!submissionAttemptMarkedByThisCall
                    || task.SubmissionAttemptCount != task.DefinitelyUnadmittedSubmissionCount + 1) return false;
                task.DefinitelyUnadmittedSubmissionCount = task.SubmissionAttemptCount;
            }
            else if (task.Status is "preparing" or "waiting_for_playback")
            {
                if (submissionAttemptMarkedByThisCall
                    || task.SubmissionAttemptCount != task.DefinitelyUnadmittedSubmissionCount) return false;
            }
            else return false;
            task.Status = "waiting_for_playback";
            task.ErrorCode = null;
            job.Message = "Scene work is prepared and waiting for playback to be idle and the paired worker to confirm GPU availability.";
            job.EventCursor = checked(job.EventCursor + 1);
            Write(job);
            return true;
        }
    }

    /// <summary>Rollback only a unique, durably marked attempt that the worker explicitly refused before admission.</summary>
    public bool TryDeferWorkerSubmissionAfterGpuFenced(string id, SceneIlluminationWorkerTask identity,
        string? preparationOwner = null)
    {
        lock (Gate)
        {
            var job = Guid.TryParseExact(id, "N", out _) ? Read(PathFor(id)) : null;
            if (job == null || job.Invalidated || job.CancelRequested || job.Status is "completed" or "failed" or "canceled"
                || string.IsNullOrEmpty(job.WorkerSubmissionNamespace) || !Guid.TryParseExact(job.WorkerSubmissionNamespace, "N", out _)
                || preparationOwner != null && !HasLivePreparationLease(job, preparationOwner, _utcNow())) return false;
            var task = job.WorkerTasks.FirstOrDefault(candidate => candidate.ParentSceneStartMs == identity.ParentSceneStartMs
                && candidate.ParentSceneEndMs == identity.ParentSceneEndMs && candidate.StartMs == identity.StartMs && candidate.EndMs == identity.EndMs);
            if (task == null || task.WorkerJobId != null || task.Status != "submitting"
                || task.WorkerSubmissionNamespace != job.WorkerSubmissionNamespace
                || !IsNamespaceBoundManifest(job, task)
                || task.SubmissionAttemptCount < 1 || task.DefinitelyUnadmittedSubmissionCount < 0
                || task.DefinitelyUnadmittedSubmissionCount >= task.SubmissionAttemptCount
                || task.SubmissionAttemptCount != task.DefinitelyUnadmittedSubmissionCount + 1) return false;
            task.DefinitelyUnadmittedSubmissionCount = task.SubmissionAttemptCount;
            task.Status = "waiting_for_playback";
            task.ErrorCode = "gpu_fenced";
            job.Message = "The worker explicitly rejected an unadmitted job while its GPU fence is active; it will be retried after worker-idle confirmation.";
            job.EventCursor = checked(job.EventCursor + 1);
            Write(job);
            return true;
        }
    }

    private static bool IsNamespaceBoundManifest(SceneIlluminationJob job, SceneIlluminationWorkerTask task)
    {
        var prefix = job.WorkerSubmissionNamespace + "-";
        if (job.WorkerSubmissionNamespace.Length != 32 || !task.IdempotencyKey.StartsWith(prefix, StringComparison.Ordinal)) return false;
        try
        {
            using var document = JsonDocument.Parse(task.ManifestJson ?? "");
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("idempotencyKey", out var key)
                && key.ValueKind == JsonValueKind.String && key.GetString() == task.IdempotencyKey;
        }
        catch (JsonException) { return false; }
    }

    // A caller timestamp is retained for compatibility only; ownership is always checked with the locked clock.
    public bool TryRecordWorkerSubmissionResponse(string id, SceneIlluminationWorkerTask identity,
        SceneIlluminationWorkerStatus submission, string? preparationOwner = null, DateTimeOffset? now = null)
    {
        lock (Gate)
        {
            var job = Guid.TryParseExact(id, "N", out _) ? Read(PathFor(id)) : null;
            if (job == null || job.Invalidated && !job.CancelRequested
                || job.Status is "completed" or "failed" or "canceled"
                || preparationOwner != null && !HasLivePreparationLease(job, preparationOwner, _utcNow())) return false;
            var task = job.WorkerTasks.FirstOrDefault(candidate => candidate.ParentSceneStartMs == identity.ParentSceneStartMs
                && candidate.ParentSceneEndMs == identity.ParentSceneEndMs && candidate.StartMs == identity.StartMs && candidate.EndMs == identity.EndMs);
            if (task == null || task.Status is "completed" or "failed" or "canceled") return false;
            if (task.WorkerJobId != null) return task.WorkerJobId == submission.JobId;
            if (task.Status != "submitting" || string.IsNullOrEmpty(submission.JobId)) return false;
            task.WorkerJobId = submission.JobId;
            task.Cursor = submission.Cursor;
            task.Status = job.CancelRequested
                ? submission.Status is "canceled" or "failed" ? submission.Status : "cancel_requested"
                : submission.Status;
            if (job.CancelRequested)
            {
                job.Status = "canceling";
                job.CancellationAcknowledged = false;
            }
            else if (submission.Status == "failed")
            {
                job.Status = "failed";
                job.ErrorCode = "worker_inference_failed";
            }
            else if (submission.Status == "canceled")
            {
                // A receipt status is not a final cancellation acknowledgment until the caller
                // rechecks the original pairing generation under the lifecycle gate.
                job.Status = "canceling";
                job.CancelRequested = true;
                job.CancellationAcknowledged = false;
            }
            else
            {
                job.Status = job.PlanPrepared && job.WorkerTasks.Count > 0
                    && job.WorkerTasks.All(candidate => candidate.WorkerJobId != null) ? "queued" : "preparing";
            }
            job.EventCursor = checked(job.EventCursor + 1);
            Write(job);
            return true;
        }
    }

    // `now` is retained for compatibility; both expiry validation and the new deadline use the locked clock.
    public bool TryClaimPreparation(string id, string owner, DateTimeOffset now, TimeSpan lease)
    {
        lock (Gate)
        {
            var job = Guid.TryParseExact(id, "N", out _) ? Read(PathFor(id)) : null;
            var currentTime = _utcNow();
            if (job == null || job.CancelRequested || job.Invalidated
                || job.Status is "completed" or "failed" or "canceled" or "canceling"
                || job.PreparationLeaseUntil is DateTimeOffset until && until > currentTime) return false;
            job.PreparationLeaseOwner = owner;
            job.PreparationLeaseUntil = currentTime + lease;
            Write(job);
            return true;
        }
    }

    public bool RenewPreparationLease(string id, string owner, TimeSpan lease)
    {
        lock (Gate)
        {
            var currentTime = _utcNow();
            var job = Guid.TryParseExact(id, "N", out _) ? Read(PathFor(id)) : null;
            if (job == null || job.CancelRequested || job.Invalidated
                || job.Status is "completed" or "failed" or "canceled" or "canceling"
                || job.PreparationLeaseOwner != owner
                || job.PreparationLeaseUntil is not DateTimeOffset until || until <= currentTime) return false;
            job.PreparationLeaseUntil = currentTime + lease;
            Write(job);
            return true;
        }
    }

    public void ReleasePreparationLease(string id, string owner)
    {
        Update(id, job =>
        {
            if (job.PreparationLeaseOwner != owner) return;
            job.PreparationLeaseOwner = "";
            job.PreparationLeaseUntil = null;
        });
    }

    public bool ReleaseExpiredPreparationLease(string id)
    {
        lock (Gate)
        {
            var job = Guid.TryParseExact(id, "N", out _) ? Read(PathFor(id)) : null;
            if (job?.PreparationLeaseUntil is not DateTimeOffset until || until > _utcNow()) return false;
            job.PreparationLeaseOwner = "";
            job.PreparationLeaseUntil = null;
            job.EventCursor = checked(job.EventCursor + 1);
            Write(job);
            return true;
        }
    }

    public SceneIlluminationJob? RequestCancel(string id)
    {
        return Update(id, job =>
        {
            if (job.Status is "preparing" or "queued" or "inference" or "reconstructing"
                || job.WorkerTasks.Any(task => IsWorkerActiveStatus(task.Status)))
            {
                job.CancelRequested = true;
                job.CancellationAcknowledged = false;
                job.Status = "canceling";
            }
        });
    }

    private static string DeterministicJobId(string itemId, string idempotencyKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(itemId + "\n" + idempotencyKey))).ToLowerInvariant()[..32];

    private SceneIlluminationJob? Read(string path)
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<SceneIlluminationJob>(File.ReadAllText(path), JsonOptions); }
        catch (JsonException) { return null; }
    }

    private void Write(SceneIlluminationJob job)
    {
        var privateBytes = job.WorkerTasks.Sum(task => (long)(task.ManifestJson == null ? 0 : Encoding.UTF8.GetByteCount(task.ManifestJson))
            + (task.ResultJson == null ? 0 : Encoding.UTF8.GetByteCount(task.ResultJson))
            + (task.DraftJson == null ? 0 : Encoding.UTF8.GetByteCount(task.DraftJson)));
        if (privateBytes > MaxJobBytes) throw new InvalidOperationException("Scene illumination input retention limit exceeded.");
        var path = PathFor(job.Id);
        var existingLength = File.Exists(path) ? new FileInfo(path).Length : 0;
        var currentTotal = Directory.EnumerateFiles(_directory, "*.json").Sum(file => new FileInfo(file).Length);
        if (currentTotal - existingLength + privateBytes > MaxStoreBytes)
            throw new InvalidOperationException("Scene illumination storage limit reached.");
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            JsonSerializer.Serialize(stream, job, JsonOptions);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, true);
    }

    private string PathFor(string id) => Path.Combine(_directory, id + ".json");
}

public static class SceneIlluminationBoundaryIdentity
{
    public static string SourceRevision(SceneCutSource? currentSource, SceneCutDocument? document, string? originalMediaPath = null)
    {
        if (currentSource == null || currentSource.Size < 0) return "";
        string mediaIdentity = "";
        if (!string.IsNullOrWhiteSpace(originalMediaPath))
        {
            try
            {
                var media = new FileInfo(Path.GetFullPath(originalMediaPath));
                mediaIdentity = string.Join("|", media.FullName, media.Exists ? media.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) : "missing",
                    media.Exists ? media.LastWriteTimeUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture) : "");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return ""; }
        }
        var canonical = string.Join("\n", new[] { currentSource.Path, currentSource.Size.ToString(System.Globalization.CultureInfo.InvariantCulture),
            currentSource.MtimeUtc, mediaIdentity, document?.Detector.Name ?? "", document?.Detector.Version ?? "",
            document?.Detector.Threshold.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "" });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static string MarkerRevision(double durationSeconds, IEnumerable<long> times)
    {
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0) return "";
        try
        {
            var durationMs = checked((long)Math.Round(durationSeconds * 1000, MidpointRounding.AwayFromZero));
            var boundaries = times.ToArray();
            if (durationMs <= 0 || boundaries.Any(time => time < 0 || time > durationMs)) return "";
            return SceneWorkContractPrototype.FingerprintBoundaries(new SceneBoundarySnapshot(durationMs, boundaries));
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException) { return ""; }
    }

    public static string Fingerprint(string itemId, SceneCutDocument? document, SceneCutSource currentSource, SceneBoundarySnapshot snapshot, string? originalMediaPath = null)
    {
        var canonical = string.Join("\n", new[]
        {
            itemId, SourceRevision(currentSource, document, originalMediaPath),
            MarkerRevision(snapshot.DurationMs / 1000d, snapshot.BoundaryTimesMs)
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}
