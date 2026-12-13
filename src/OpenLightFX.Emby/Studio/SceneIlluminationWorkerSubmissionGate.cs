using System.Security.Cryptography;
using System.Text;

namespace OpenLightFX.Emby.Studio;

internal sealed class SceneIlluminationWorkerPairingChangedException : InvalidOperationException
{
    public SceneIlluminationWorkerPairingChangedException()
        : base("Worker pairing changed before this manifest could be submitted.") { }
}

/// <summary>Serializes worker submissions with pairing lifecycle changes such as explicit local forget.</summary>
internal static class SceneIlluminationWorkerSubmissionGate
{
    internal static readonly SemaphoreSlim Lifecycle = new(1, 1);

    /// <summary>
    /// Unsent work waits for a confirmed worker-idle signal. Pairing is validated and the HTTP
    /// request is started under short lifecycle/admission gates, but its response is awaited outside
    /// those gates so a playback yield is never queued behind a long submission response.
    /// </summary>
    internal static async Task<SceneIlluminationWorkerStatus?> TrySubmitIfCurrentAsync(
        string pluginDataPath,
        SceneIlluminationWorkerCredentials expected,
        SceneIlluminationJob job,
        SceneIlluminationWorkerTask task,
        ISceneIlluminationWorkerTransport worker,
        string manifestJson,
        string? expectedManifestDigest,
        Func<bool> markSubmitting,
        Func<bool, bool> deferForPlayback,
        Func<bool> deferForGpuFenced,
        CancellationToken cancellationToken)
    {
        using var preparationWait = SceneIlluminationPreparationWaitRegistry.Register(job.Id, cancellationToken);
        cancellationToken = preparationWait.Token;
        var startRequest = worker.PrepareSerializedSubmission(manifestJson, expectedManifestDigest, cancellationToken);
        while (true)
        {
            if (!SceneIlluminationPlaybackFence.IsWorkerAdmissionReady && !deferForPlayback(false)) return null;
            await Lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { AssertCurrentPairingUnderLifecycle(pluginDataPath, expected, job, task); }
            finally { Lifecycle.Release(); }
            if (!await SceneIlluminationPlaybackFence.WaitForWorkerIdleOrSignalAsync(cancellationToken).ConfigureAwait(false))
                continue;
            var admission = SceneIlluminationPlaybackFence.TryReserveDispatch();
            if (admission == null) continue;
            Task<SceneIlluminationWorkerStatus>? pending = null;
            var deferred = false;
            var submissionAttemptMarkedByThisCall = false;
            try
            {
                using var operationLease = await SceneIlluminationWorkerOperationFence.AcquireReadAsync(cancellationToken).ConfigureAwait(false);
                await Lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    AssertCurrentPairingUnderLifecycle(pluginDataPath, expected, job, task);
                    if (!markSubmitting()) return null;
                    submissionAttemptMarkedByThisCall = true;
                    if (!SceneIlluminationPlaybackFence.TryAdmitDispatch(admission))
                        deferred = true;
                }
                finally { Lifecycle.Release(); }
                if (deferred || !SceneIlluminationPlaybackFence.TryCommitDispatchStart(admission))
                {
                    if (!deferForPlayback(submissionAttemptMarkedByThisCall)) return null;
                    continue;
                }
                pending = startRequest(); // May enter a synchronous handler, so it must run outside all playback/pairing locks.
                try { return await pending.ConfigureAwait(false); }
                catch (SceneIlluminationWorkerGpuFencedException)
                {
                    // A worker-fenced response proves only this attempt was not admitted; the durable
                    // attempt history must prove all earlier attempts with this key were unadmitted too.
                    SceneIlluminationPlaybackFence.SetWorkerBusy();
                    if (!submissionAttemptMarkedByThisCall || !deferForGpuFenced()) throw;
                    continue;
                }
            }
            finally { admission.Dispose(); }
        }
    }

    internal static void AssertCurrentPairingUnderLifecycle(string pluginDataPath,
        SceneIlluminationWorkerCredentials expected, SceneIlluminationJob job, SceneIlluminationWorkerTask? task = null)
    {
        var store = new SceneIlluminationWorkerConfigurationStore(pluginDataPath);
        var status = store.GetStatus();
        var current = store.Load();
        if (status.LifecycleState != "paired" || current == null || !Matches(current, expected)
            || !SceneIlluminationJobStore.IsBoundToPairing(job, expected)
            || task != null && !SceneIlluminationJobStore.IsTaskBoundToPairing(job, task))
            throw new SceneIlluminationWorkerPairingChangedException();
    }

    internal static async Task<T> DispatchCurrentPairingRequestAsync<T>(string pluginDataPath,
        SceneIlluminationWorkerCredentials expected, SceneIlluminationJob job, SceneIlluminationWorkerTask? task,
        Func<Task<T>> startRequest, CancellationToken cancellationToken)
    {
        using var operationLease = await SceneIlluminationWorkerOperationFence.AcquireReadAsync(cancellationToken).ConfigureAwait(false);
        return await DispatchCurrentPairingRequestUnderLeaseAsync(pluginDataPath, expected, job, task,
            startRequest, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<T> DispatchCurrentPairingRequestUnderLeaseAsync<T>(string pluginDataPath,
        SceneIlluminationWorkerCredentials expected, SceneIlluminationJob job, SceneIlluminationWorkerTask? task,
        Func<Task<T>> startRequest, CancellationToken cancellationToken)
    {
        await Lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<T> pending;
        try
        {
            AssertCurrentPairingUnderLifecycle(pluginDataPath, expected, job, task);
            pending = startRequest(); // Begin HTTP before releasing the short pairing dispatch gate.
        }
        finally { Lifecycle.Release(); }
        return await pending.ConfigureAwait(false);
    }

    internal static async Task<T> CommitIfCurrentAsync<T>(string pluginDataPath,
        SceneIlluminationWorkerCredentials expected, SceneIlluminationJob job, SceneIlluminationWorkerTask? task,
        Func<T> commit, CancellationToken cancellationToken)
    {
        await Lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            AssertCurrentPairingUnderLifecycle(pluginDataPath, expected, job, task);
            return commit();
        }
        finally { Lifecycle.Release(); }
    }

    private static bool Matches(SceneIlluminationWorkerCredentials current, SceneIlluminationWorkerCredentials expected)
    {
        if (current.BaseUrl != expected.BaseUrl || current.PluginId != expected.PluginId
            || current.WorkerId != expected.WorkerId || current.WorkerFingerprint != expected.WorkerFingerprint
            || current.ProtocolVersion != expected.ProtocolVersion || current.PairingRequestId != expected.PairingRequestId
            || current.PairingGeneration != expected.PairingGeneration)
            return false;
        var currentToken = Encoding.UTF8.GetBytes(current.Token);
        var expectedToken = Encoding.UTF8.GetBytes(expected.Token);
        try
        {
            return currentToken.Length == expectedToken.Length
                && CryptographicOperations.FixedTimeEquals(currentToken, expectedToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(currentToken);
            CryptographicOperations.ZeroMemory(expectedToken);
        }
    }
}

/// <summary>Shared read/write fence for worker operations versus local pairing removal.</summary>
internal static class SceneIlluminationWorkerOperationFence
{
    internal sealed class Lease : IDisposable
    {
        private readonly bool _exclusive;
        private int _disposed;
        internal Lease(bool exclusive) => _exclusive = exclusive;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (Gate)
            {
                if (_exclusive) _writerActive = false;
                else _activeReaders--;
                PulseLocked();
            }
        }
    }

    private static readonly object Gate = new();
    private static TaskCompletionSource Changed = NewSignal();
    private static int _activeReaders;
    private static int _waitingWriters;
    private static bool _writerActive;

    internal static Task<Lease> AcquireReadAsync(CancellationToken cancellationToken) =>
        AcquireReadAsync(cancellationToken, allowQueuedWriter: false);

    internal static Task<Lease> AcquirePriorityReadAsync(CancellationToken cancellationToken) =>
        AcquireReadAsync(cancellationToken, allowQueuedWriter: true);

    private static async Task<Lease> AcquireReadAsync(CancellationToken cancellationToken, bool allowQueuedWriter)
    {
        while (true)
        {
            Task wait;
            lock (Gate)
            {
                if (!_writerActive && (allowQueuedWriter || _waitingWriters == 0))
                {
                    _activeReaders++;
                    return new Lease(exclusive: false);
                }
                wait = Changed.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task<Lease?> TryAcquireExclusiveAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var queued = false;
        try
        {
            while (true)
            {
                Task wait;
                lock (Gate)
                {
                    if (!queued) { _waitingWriters++; queued = true; PulseLocked(); }
                    if (!_writerActive && _activeReaders == 0)
                    {
                        _writerActive = true;
                        _waitingWriters--;
                        queued = false;
                        return new Lease(exclusive: true);
                    }
                    wait = Changed.Task;
                }
                await wait.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (queued) lock (Gate) { _waitingWriters--; PulseLocked(); }
            return null;
        }
        catch
        {
            if (queued) lock (Gate) { _waitingWriters--; PulseLocked(); }
            throw;
        }
    }

    private static void PulseLocked()
    {
        var previous = Changed;
        Changed = NewSignal();
        previous.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Cancellation signals for background preparation and deferred unsent worker submissions.</summary>
internal static class SceneIlluminationPreparationWaitRegistry
{
    internal sealed class WaitState
    {
        internal required string JobId { get; init; }
        internal required CancellationTokenSource Cancellation { get; init; }
        internal TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class Registration : IDisposable
    {
        private WaitState? _state;
        internal Registration(WaitState state) => _state = state;
        internal CancellationToken Token => _state?.Cancellation.Token ?? new CancellationToken(canceled: true);
        public void Dispose()
        {
            var state = Interlocked.Exchange(ref _state, null);
            if (state == null) return;
            lock (Gate)
            {
                if (Waiters.TryGetValue(state.JobId, out var set))
                {
                    set.Remove(state);
                    if (set.Count == 0) Waiters.Remove(state.JobId);
                }
            }
            state.Completed.TrySetResult();
            state.Cancellation.Dispose();
        }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, HashSet<WaitState>> Waiters = new(StringComparer.Ordinal);

    internal static Registration Register(string jobId, CancellationToken cancellationToken)
    {
        var state = new WaitState
        {
            JobId = jobId,
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
        };
        lock (Gate)
        {
            if (!Waiters.TryGetValue(jobId, out var set)) Waiters[jobId] = set = new();
            set.Add(state);
        }
        return new Registration(state);
    }

    internal static async Task<bool> CancelAndWaitAsync(string jobId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        WaitState[] pending;
        lock (Gate) pending = Waiters.TryGetValue(jobId, out var set) ? set.ToArray() : Array.Empty<WaitState>();
        if (pending.Length == 0) return true;
        foreach (var state in pending)
        {
            try { state.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        try
        {
            await Task.WhenAll(pending.Select(state => state.Completed.Task))
                .WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; }
    }
}

/// <summary>Shared, positive-only playback evidence and submission admission fence.</summary>
internal static class SceneIlluminationPlaybackFence
{
    internal sealed record SessionEvidence(string SessionId, string? ItemId, string? PlaySessionId, long Version,
        bool IsEventEvidence = false, bool RequiresManualRecovery = false);

    internal sealed class DispatchLease : IDisposable
    {
        private readonly CancellationTokenSource _resumeStartCancellation;
        private readonly CancellationToken _resumeStartToken;
        private int _state; // 0=reserved, 1=admitted, 2=resume handoff/cancelable, 3=request start committed, 4=canceled
        private int _cancelCleanupStarted;
        internal DispatchLease(long id, bool requiresWorkerIdle, CancellationToken cancellationToken = default)
        {
            Id = id;
            RequiresWorkerIdle = requiresWorkerIdle;
            _resumeStartCancellation = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : new CancellationTokenSource();
            _resumeStartToken = _resumeStartCancellation.Token;
        }
        internal long Id { get; }
        internal bool RequiresWorkerIdle { get; }
        internal CancellationToken ResumeStartToken => _resumeStartToken;
        internal bool TryAdmit() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;
        internal bool TryCommitDispatchStart() => Interlocked.CompareExchange(ref _state, 3, 1) == 1;
        internal bool TryBeginResumeStart() => Interlocked.CompareExchange(ref _state, 2, 1) == 1;
        internal bool MarkResumeRequestStarted() => Interlocked.CompareExchange(ref _state, 3, 2) == 2;
        internal bool CancelBeforeStart()
        {
            while (true)
            {
                var state = Volatile.Read(ref _state);
                if (state >= 3) return false;
                if (Interlocked.CompareExchange(ref _state, 4, state) != state) continue;
                var cancellation = _resumeStartCancellation.CancelAsync();
                Interlocked.Exchange(ref _cancelCleanupStarted, 1);
                _ = cancellation.ContinueWith(task =>
                {
                    _ = task.Exception; // Observe any user-token callback exception without blocking playback events.
                    _resumeStartCancellation.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return true;
            }
        }
        internal bool IsReserved => Volatile.Read(ref _state) == 0;
        public void Dispose()
        {
            CancelBeforeStart();
            lock (Gate) Leases.Remove(Id);
            if (Volatile.Read(ref _state) == 3 && Interlocked.Exchange(ref _cancelCleanupStarted, 1) == 0)
                _resumeStartCancellation.Dispose();
        }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, SessionEvidence> Evidence = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, (string? ItemId, string? PlaySessionId)> ClosedPlayback = new(StringComparer.Ordinal);
    private static readonly Dictionary<long, DispatchLease> Leases = new();
    private static TaskCompletionSource IdleReady = NewSignal();
    private static long _version;
    private static long _leaseId;
    private static bool _workerIdle;
    private static bool _sessionSnapshotReliable;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static long NextVersion() { lock (Gate) return ++_version; }

    internal static void ReportPlaybackStart(string sessionId, string? itemId, string? playSessionId, long version)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        if (string.IsNullOrWhiteSpace(itemId)) itemId = null;
        if (string.IsNullOrWhiteSpace(playSessionId)) playSessionId = null;
        lock (Gate)
        {
            SetBusyLocked();
            if (Evidence.TryGetValue(sessionId, out var unresolved) && unresolved.RequiresManualRecovery) return;
            var hasClosedPlayback = ClosedPlayback.TryGetValue(sessionId, out var closed);
            var sameClosedItem = hasClosedPlayback
                && (closed.ItemId == null || itemId == null || closed.ItemId == itemId);
            if (sameClosedItem && playSessionId != null && playSessionId == closed.PlaySessionId) return;
            var recoveryRequired = sameClosedItem && playSessionId == null;
            var acceptedPlaySessionId = playSessionId;
            if (Evidence.TryGetValue(sessionId, out var previous))
            {
                var itemChanged = previous.ItemId != null && itemId != null && previous.ItemId != itemId;
                if (!itemChanged)
                {
                    var sameKnownPlay = previous.PlaySessionId != null && playSessionId != null
                        && previous.PlaySessionId == playSessionId;
                    recoveryRequired = !sameKnownPlay;
                    if (recoveryRequired) acceptedPlaySessionId = null;
                }
            }
            ClosedPlayback.Remove(sessionId);
            Evidence[sessionId] = new(sessionId, itemId, acceptedPlaySessionId, version, IsEventEvidence: true,
                RequiresManualRecovery: recoveryRequired);
        }
    }

    internal static void ReportPlaybackProgress(string sessionId, string? itemId, string? playSessionId, long version)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        if (string.IsNullOrWhiteSpace(itemId)) itemId = null;
        if (string.IsNullOrWhiteSpace(playSessionId)) playSessionId = null;
        lock (Gate)
        {
            SetBusyLocked();
            if (Evidence.TryGetValue(sessionId, out var unresolved) && unresolved.RequiresManualRecovery) return;
            var hasClosedPlayback = ClosedPlayback.TryGetValue(sessionId, out var closed);
            if (hasClosedPlayback && playSessionId != null && playSessionId == closed.PlaySessionId
                && (closed.ItemId == null || itemId == null || closed.ItemId == itemId)) return;
            var ambiguousAfterClose = hasClosedPlayback
                && (closed.ItemId == null || itemId == null || closed.ItemId == itemId);
            if (hasClosedPlayback) ClosedPlayback.Remove(sessionId);
            if (Evidence.TryGetValue(sessionId, out var previous))
            {
                var nextItemId = itemId ?? previous.ItemId;
                var itemIdentityChanged = previous.ItemId != null && nextItemId != null && nextItemId != previous.ItemId;
                var playIdentityChanged = previous.PlaySessionId != null && playSessionId != null
                    && previous.PlaySessionId != playSessionId;
                if (itemIdentityChanged)
                {
                    Evidence[sessionId] = new(sessionId, nextItemId, null, Math.Max(version, previous.Version),
                        IsEventEvidence: true, RequiresManualRecovery: false);
                    return;
                }
                if (playIdentityChanged || (previous.PlaySessionId == null) != (playSessionId == null))
                {
                    // Progress can be delayed across same-item plays. Discard either side of a token gap
                    // instead of promoting an old token or retaining one over tokenless newer evidence.
                    Evidence[sessionId] = new(sessionId, nextItemId, null, Math.Max(version, previous.Version),
                        IsEventEvidence: true, RequiresManualRecovery: true);
                    return;
                }
                Evidence[sessionId] = new(sessionId, nextItemId, previous.PlaySessionId,
                    Math.Max(version, previous.Version), IsEventEvidence: true,
                    RequiresManualRecovery: previous.RequiresManualRecovery);
            }
            else Evidence[sessionId] = new(sessionId, itemId, null, version, IsEventEvidence: true,
                RequiresManualRecovery: ambiguousAfterClose || playSessionId != null);
        }
    }

    internal static void ObserveSnapshot(IEnumerable<SessionEvidence> sessions)
    {
        lock (Gate)
        {
            _sessionSnapshotReliable = true;
            foreach (var observed in sessions)
            {
                var session = observed with
                {
                    ItemId = string.IsNullOrWhiteSpace(observed.ItemId) ? null : observed.ItemId,
                    PlaySessionId = string.IsNullOrWhiteSpace(observed.PlaySessionId) ? null : observed.PlaySessionId
                };
                if (string.IsNullOrWhiteSpace(session.SessionId)
                    || IsSameClosedSnapshot(session.SessionId, session.PlaySessionId)) continue;
                SetBusyLocked();
                var hasClosedPlayback = ClosedPlayback.TryGetValue(session.SessionId, out var closedPlayback);
                if (!Evidence.TryGetValue(session.SessionId, out var prior))
                {
                    if (hasClosedPlayback)
                    {
                        var ambiguousClosedItem = closedPlayback.ItemId == null || session.ItemId == null
                            || closedPlayback.ItemId == session.ItemId;
                        Evidence[session.SessionId] = new(session.SessionId, session.ItemId, null, session.Version,
                            IsEventEvidence: false, RequiresManualRecovery: ambiguousClosedItem);
                    }
                    else Evidence[session.SessionId] = session;
                    ClosedPlayback.Remove(session.SessionId);
                }
                else if (prior.RequiresManualRecovery)
                {
                    // No snapshot can downgrade or replace unresolved positive playback evidence.
                    continue;
                }
                else if (prior.IsEventEvidence)
                {
                    var itemConflict = prior.ItemId != session.ItemId
                        && (prior.ItemId != null || session.ItemId != null);
                    var tokenConflict = prior.PlaySessionId == null && session.PlaySessionId != null
                        || prior.PlaySessionId != null && session.PlaySessionId != null
                            && prior.PlaySessionId != session.PlaySessionId;
                    if (prior.Version <= session.Version && (itemConflict || tokenConflict))
                        Evidence[session.SessionId] = prior with { RequiresManualRecovery = true };
                    // Uncorrelated snapshots never replace positive event identity or its item.
                }
                else if (prior.Version <= session.Version)
                {
                    var itemChanged = prior.ItemId != null && session.ItemId != null && prior.ItemId != session.ItemId;
                    var tokenMatches = prior.PlaySessionId != null && prior.PlaySessionId == session.PlaySessionId;
                    if (itemChanged)
                        Evidence[session.SessionId] = new(session.SessionId, session.ItemId, null, session.Version,
                            IsEventEvidence: false, RequiresManualRecovery: false);
                    else if (tokenMatches || prior.PlaySessionId == null && session.PlaySessionId == null)
                        Evidence[session.SessionId] = session with
                        { PlaySessionId = tokenMatches ? prior.PlaySessionId : null, RequiresManualRecovery = prior.RequiresManualRecovery };
                    else
                        Evidence[session.SessionId] = prior with
                        {
                            ItemId = session.ItemId ?? prior.ItemId,
                            Version = session.Version,
                            PlaySessionId = null,
                            RequiresManualRecovery = true
                        };
                }
            }
        }
    }

    /// <summary>A stop plus a fresh reliable snapshot can reconcile positive evidence; snapshots alone never clear it.</summary>
    internal static bool ReportPlaybackStop(string sessionId, string? stoppedItemId, string? stoppedPlaySessionId,
        string? currentItemId, string? currentPlaySessionId, bool snapshotReliable, long version,
        bool currentSessionPresent = false)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !snapshotReliable) return false;
        if (string.IsNullOrWhiteSpace(stoppedItemId)) stoppedItemId = null;
        if (string.IsNullOrWhiteSpace(stoppedPlaySessionId)) stoppedPlaySessionId = null;
        if (string.IsNullOrWhiteSpace(currentItemId)) currentItemId = null;
        if (string.IsNullOrWhiteSpace(currentPlaySessionId)) currentPlaySessionId = null;
        lock (Gate)
        {
            if (Evidence.TryGetValue(sessionId, out var current))
            {
                if (current.RequiresManualRecovery) return false;
                if (current.Version > version && current.IsEventEvidence)
                {
                    var sameKnownPlay = current.PlaySessionId != null && stoppedPlaySessionId != null
                        && current.PlaySessionId == stoppedPlaySessionId
                        && (current.ItemId == null || stoppedItemId == null || current.ItemId == stoppedItemId);
                    var knownDifferentPlay = current.ItemId != null && stoppedItemId != null && current.ItemId != stoppedItemId
                        || current.PlaySessionId != null && stoppedPlaySessionId != null
                            && current.PlaySessionId != stoppedPlaySessionId;
                    if (!sameKnownPlay && !knownDifferentPlay)
                    {
                        Evidence[sessionId] = current with { PlaySessionId = null, RequiresManualRecovery = true };
                        return false;
                    }
                }
            }
            var currentDiffers = currentItemId != null && stoppedItemId != null && currentItemId != stoppedItemId
                || currentPlaySessionId != null && stoppedPlaySessionId != null && currentPlaySessionId != stoppedPlaySessionId
                || currentItemId != null && stoppedItemId == null && stoppedPlaySessionId == null;
            if (currentDiffers)
            {
                SetBusyLocked();
                if (Evidence.TryGetValue(sessionId, out var previousEvidence))
                    Evidence[sessionId] = previousEvidence with { RequiresManualRecovery = true };
                else
                    Evidence[sessionId] = new(sessionId, currentItemId, null, version,
                        IsEventEvidence: false, RequiresManualRecovery: true);
                // Preserve positive event/snapshot evidence. The stop may be stale relative to it, and
                // replacing its identity here could make a later old-token stop appear to match.
                return false;
            }
            if (!Evidence.TryGetValue(sessionId, out current))
            {
                ClosedPlayback[sessionId] = (stoppedItemId, stoppedPlaySessionId);
                return true;
            }
            if (currentSessionPresent || current.RequiresManualRecovery) return false;

            var exactPlaySession = current.PlaySessionId != null && stoppedPlaySessionId != null
                && current.PlaySessionId == stoppedPlaySessionId;
            var knownPlaySessionMismatch = current.PlaySessionId != null && stoppedPlaySessionId != null
                && current.PlaySessionId != stoppedPlaySessionId;
            var knownItemMismatch = current.ItemId != null && stoppedItemId != null && current.ItemId != stoppedItemId;
            if (knownPlaySessionMismatch || knownItemMismatch)
            {
                ClosedPlayback[sessionId] = (stoppedItemId, stoppedPlaySessionId);
                return false;
            }
            if (exactPlaySession)
            {
                Evidence.Remove(sessionId);
                ClosedPlayback[sessionId] = (stoppedItemId ?? current.ItemId,
                    stoppedPlaySessionId ?? current.PlaySessionId);
                return true;
            }

            // An empty snapshot alone cannot distinguish a delayed tokenless stop for an earlier same-item
            // play from a newer play. Keep the fence and expose the manual recovery requirement.
            Evidence[sessionId] = current with { PlaySessionId = null, RequiresManualRecovery = true };
            return false;
        }
    }

    internal static string[] ActiveSessionIds { get { lock (Gate) return Evidence.Keys.ToArray(); } }
    internal static bool IsPlaybackActive { get { lock (Gate) return Evidence.Count > 0; } }
    internal static bool HasReliableSessionSnapshot { get { lock (Gate) return _sessionSnapshotReliable; } }

    internal static void MarkSessionSnapshotUnknown()
    {
        lock (Gate)
        {
            _sessionSnapshotReliable = false;
            SetBusyLocked();
        }
    }

    internal static void SetWorkerBusy()
    {
        lock (Gate) SetBusyLocked();
    }

    internal static bool ConfirmWorkerIdle()
    {
        TaskCompletionSource? signal = null;
        lock (Gate)
        {
            if (Evidence.Count != 0 || !_sessionSnapshotReliable) return false;
            _workerIdle = true;
            signal = IdleReady;
        }
        signal.TrySetResult();
        return true;
    }

    internal static bool IsWorkerAdmissionReady { get { lock (Gate) return _workerIdle && Evidence.Count == 0 && _sessionSnapshotReliable; } }

    internal static bool HasUnresolvedPlaybackIdentity
    {
        get { lock (Gate) return Evidence.Values.Any(evidence => evidence.RequiresManualRecovery); }
    }

    internal static bool IsStopKnownStale(string sessionId, string? stoppedItemId, string? stoppedPlaySessionId)
    {
        lock (Gate)
        {
            if (!Evidence.TryGetValue(sessionId, out var evidence) || evidence.RequiresManualRecovery) return false;
            return evidence.ItemId != null && stoppedItemId != null && evidence.ItemId != stoppedItemId
                || evidence.PlaySessionId != null && stoppedPlaySessionId != null
                    && evidence.PlaySessionId != stoppedPlaySessionId;
        }
    }

    internal const string PlaybackIdentityRecoveryReason =
        "Emby did not provide enough play-session identity to distinguish a delayed same-item stop from current playback. "
        + "This can occur with overlapping or repeated playback events. The worker remains fenced. Stop all playback, verify the session list is empty, then restart Emby to reset ambiguous playback evidence before retrying.";

    internal static async Task<bool> WaitForWorkerIdleOrSignalAsync(CancellationToken cancellationToken)
    {
        Task wait;
        lock (Gate)
        {
            if (_workerIdle && Evidence.Count == 0 && _sessionSnapshotReliable) return true;
            wait = IdleReady.Task;
        }
        await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (Gate) return _workerIdle && Evidence.Count == 0;
    }

    internal static void NotifyPairingChanged()
    {
        TaskCompletionSource previous;
        lock (Gate)
        {
            _workerIdle = false;
            CancelNotStartedLeasesLocked();
            previous = IdleReady;
            IdleReady = NewSignal();
        }
        previous.TrySetResult();
    }

    internal static DispatchLease? TryReserveDispatch() => TryReserve(requiresWorkerIdle: true);

    internal static DispatchLease? TryReserveResume(CancellationToken cancellationToken = default) =>
        TryReserve(requiresWorkerIdle: false, cancellationToken);

    private static DispatchLease? TryReserve(bool requiresWorkerIdle, CancellationToken cancellationToken = default)
    {
        lock (Gate)
        {
            if (Evidence.Count != 0 || !_sessionSnapshotReliable || requiresWorkerIdle && !_workerIdle) return null;
            var id = ++_leaseId;
            var lease = new DispatchLease(id, requiresWorkerIdle, cancellationToken);
            Leases.Add(id, lease);
            return lease;
        }
    }

    internal static bool TryAdmitResume(DispatchLease lease) => TryAdmitDispatch(lease);

    /// <summary>Commits a normal dispatch at the local send boundary after playback admission.</summary>
    internal static bool TryCommitDispatchStart(DispatchLease lease)
    {
        lock (Gate)
        {
            return Leases.TryGetValue(lease.Id, out var current) && ReferenceEquals(current, lease)
                && Evidence.Count == 0 && _sessionSnapshotReliable
                && (!lease.RequiresWorkerIdle || _workerIdle) && lease.TryCommitDispatchStart();
        }
    }

    /// <summary>Begins a cancellable resume handoff; playback can cancel its token until HttpClient initiation.</summary>
    internal static bool TryBeginResumeStart(DispatchLease lease)
    {
        lock (Gate)
        {
            return Leases.TryGetValue(lease.Id, out var current) && ReferenceEquals(current, lease)
                && Evidence.Count == 0 && _sessionSnapshotReliable && lease.TryBeginResumeStart();
        }
    }

    /// <summary>Atomically linearizes local dispatch admission against playback evidence; HTTP starts after this short lock.</summary>
    internal static bool TryAdmitDispatch(DispatchLease lease)
    {
        lock (Gate)
        {
            return Leases.TryGetValue(lease.Id, out var current) && ReferenceEquals(current, lease)
                && lease.IsReserved && Evidence.Count == 0 && _sessionSnapshotReliable
                && (!lease.RequiresWorkerIdle || _workerIdle) && lease.TryAdmit();
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Evidence.Clear();
            ClosedPlayback.Clear();
            Leases.Clear();
            _workerIdle = false;
            _sessionSnapshotReliable = true;
            _version = 0;
            IdleReady = NewSignal();
        }
    }

    private static bool IsSameClosedSnapshot(string sessionId, string? playSessionId) =>
        ClosedPlayback.TryGetValue(sessionId, out var closed) && playSessionId != null
        && playSessionId == closed.PlaySessionId;

    private static void SetBusyLocked()
    {
        if (_workerIdle)
        {
            _workerIdle = false;
            IdleReady = NewSignal();
        }
        CancelNotStartedLeasesLocked();
    }

    private static void CancelNotStartedLeasesLocked()
    {
        foreach (var lease in Leases.Values) lease.CancelBeforeStart();
    }
}
