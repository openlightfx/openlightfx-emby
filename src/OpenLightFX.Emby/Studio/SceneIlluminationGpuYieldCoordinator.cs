namespace OpenLightFX.Emby.Studio;

/// <summary>Best-effort GPU arbitration. It never participates in playback's critical path.</summary>
public sealed class SceneIlluminationGpuYieldCoordinator : IAsyncDisposable
{
    private readonly Func<SceneIlluminationWorkerCredentials?> _credentials;
    private readonly Func<SceneIlluminationWorkerCredentials, SceneIlluminationHttpWorkerClient> _clientFactory;
    private readonly Action<Exception>? _onError;
    private readonly TimeSpan _retryInterval;
    private readonly object _stateGate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private HashSet<string> _activeSessions = new(StringComparer.Ordinal);
    private Task? _workTask;
    private Task? _forcedYieldTask;
    private Task? _pairingMonitorTask;
    private CancellationTokenSource? _resumeCts;
    private string? _pairingKey;
    private long _latestObservationVersion = -1;
    private long _generatedObservationVersion;
    private long? _fenceGeneration;
    private long? _lastFenceGeneration;
    private long _operationEpoch;
    private DateTimeOffset _lastYieldAttempt;
    private DateTimeOffset _lastResumeAttempt;
    private DateTimeOffset _lastPairingCheck;
    private DateTimeOffset _lastGpuStateCheck;
    private bool _workRequested;
    private bool _hasConfirmedYield;
    private bool _hasConfirmedIdle;
    private bool _needsYield = true;
    private bool _mustAdvanceFenceGeneration;
    private bool _forceYield;
    private bool _resumeInFlight;
    private bool _disposed;

    public SceneIlluminationGpuYieldCoordinator(Func<SceneIlluminationWorkerCredentials?> credentials,
        Func<SceneIlluminationWorkerCredentials, SceneIlluminationHttpWorkerClient>? clientFactory = null,
        Action<Exception>? onError = null, TimeSpan? retryInterval = null)
    {
        _credentials = credentials;
        _clientFactory = clientFactory ?? (value => new SceneIlluminationHttpWorkerClient(value));
        _onError = onError;
        _retryInterval = retryInterval ?? TimeSpan.FromSeconds(5);
        if (_retryInterval < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retryInterval));
    }

    public Task ReconcileAsync(IEnumerable<string> activeSessionIds, CancellationToken cancellationToken = default) =>
        ReconcileAsync(activeSessionIds, Interlocked.Increment(ref _generatedObservationVersion), cancellationToken);

    public Task ReconcileAsync(IEnumerable<string> activeSessionIds, long observationVersion,
        CancellationToken cancellationToken = default)
    {
        var observedSessionIds = activeSessionIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToArray();
        if (observedSessionIds.Length > 0) SceneIlluminationPlaybackFence.SetWorkerBusy();
        lock (_stateGate)
        {
            if (_disposed || observationVersion <= _latestObservationVersion) return Task.CompletedTask;
            _latestObservationVersion = observationVersion;
            var next = new HashSet<string>(observedSessionIds, StringComparer.Ordinal);
            var wasActive = _activeSessions.Count > 0;
            _activeSessions = next;
            if (wasActive != (next.Count > 0) || next.Count > 0 && _resumeInFlight)
                _operationEpoch++;
            if (next.Count > 0 && (!wasActive || _resumeInFlight))
            {
                // Invalidate pending/ambiguous idle work locally and dispatch a fresh worker fence.
                // A distributed no-window guarantee begins only after the worker acknowledges it.
                if (_lastFenceGeneration.HasValue && (_resumeInFlight || !_hasConfirmedYield))
                    _mustAdvanceFenceGeneration = true;
                _needsYield = true;
                _forceYield = true;
                _hasConfirmedYield = false;
                _hasConfirmedIdle = false;
                _fenceGeneration = null;
                _resumeInFlight = false;
                _resumeCts?.Cancel();
            }
            _workRequested = true;
            if (_workTask == null || _workTask.IsCompleted)
                _workTask = Task.Run(() => ProcessPendingAsync(cancellationToken));
            if (next.Count > 0 && _forceYield && (_forcedYieldTask == null || _forcedYieldTask.IsCompleted))
                _forcedYieldTask = Task.Run(() => ForceYieldAsync(cancellationToken));
            if ((_pairingMonitorTask == null || _pairingMonitorTask.IsCompleted)
                && (DateTimeOffset.UtcNow - _lastPairingCheck >= TimeSpan.FromSeconds(1) || _resumeInFlight))
            {
                _lastPairingCheck = DateTimeOffset.UtcNow;
                _pairingMonitorTask = Task.Run(() => RefreshPairingAsync(cancellationToken));
            }
            var worker = _workTask ?? Task.CompletedTask;
            return _forcedYieldTask is { IsCompleted: false } forced
                ? Task.WhenAll(worker, forced) : worker;
        }
    }

    private async Task ProcessPendingAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            HashSet<string> active;
            lock (_stateGate)
            {
                if (_disposed || !_workRequested)
                {
                    _workTask = null;
                    return;
                }
                _workRequested = false;
                active = new HashSet<string>(_activeSessions, StringComparer.Ordinal);
            }
            try { await ReconcileWorkerAsync(active, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex) { _onError?.Invoke(ex); }
        }
    }

    private async Task ReconcileWorkerAsync(HashSet<string> active, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        cancellationToken = linked.Token;
        var pairing = SafeCredentials();
        if (pairing == null) return;
        var key = PairingKey(pairing);
        lock (_stateGate)
        {
            if (_disposed) return;
            if (_activeSessions.Count == 0 && !SceneIlluminationPlaybackFence.HasReliableSessionSnapshot)
            {
                _hasConfirmedIdle = false;
                SceneIlluminationPlaybackFence.SetWorkerBusy();
                return; // A failed/unknown session snapshot cannot authorize resume or new work.
            }
            if (_pairingKey != key)
            {
                _pairingKey = key;
                _hasConfirmedYield = false;
                _hasConfirmedIdle = false;
                _fenceGeneration = null;
                _lastFenceGeneration = null;
                _mustAdvanceFenceGeneration = false;
                _operationEpoch++;
                _needsYield = true;
                if (active.Count > 0) _forceYield = true;
                _lastYieldAttempt = DateTimeOffset.MinValue;
                _lastResumeAttempt = DateTimeOffset.MinValue;
                _lastGpuStateCheck = DateTimeOffset.MinValue;
                SceneIlluminationPlaybackFence.SetWorkerBusy();
                SceneIlluminationPlaybackFence.NotifyPairingChanged();
            }
        }

        bool initialIdleCheck;
        long initialIdleEpoch;
        lock (_stateGate)
        {
            if (_disposed || _pairingKey != key) return;
            if (_hasConfirmedIdle && !SceneIlluminationPlaybackFence.IsWorkerAdmissionReady)
            {
                _hasConfirmedIdle = false;
                _lastGpuStateCheck = DateTimeOffset.MinValue;
            }
            initialIdleCheck = _activeSessions.Count == 0 && !SceneIlluminationPlaybackFence.IsPlaybackActive
                && !_hasConfirmedIdle && !_hasConfirmedYield;
            initialIdleEpoch = _operationEpoch;
        }
        if (initialIdleCheck)
        {
            if (SceneIlluminationPlaybackFence.IsPlaybackActive) return;
            lock (_stateGate)
            {
                var now = DateTimeOffset.UtcNow;
                if (now - _lastGpuStateCheck < _retryInterval) return;
                _lastGpuStateCheck = now;
            }
            SceneIlluminationWorkerCapabilities? capabilities;
            try { capabilities = await ReadCapabilitiesAsync(pairing, initialIdleEpoch, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) { _onError?.Invoke(ex); return; }
            if (capabilities?.GpuState == "available" && capabilities.GpuFenceGeneration is { } availableGeneration
                && capabilities.GpuFenceDurable == true)
            {
                lock (_stateGate)
                {
                    if (_disposed || _pairingKey != key || _activeSessions.Count != 0) return;
                    if (!SceneIlluminationPlaybackFence.ConfirmWorkerIdle()) return;
                    _hasConfirmedIdle = true;
                    _lastFenceGeneration = availableGeneration;
                    _fenceGeneration = null;
                    _needsYield = false;
                }
                return;
            }
            if (capabilities?.GpuState == "yielded" && capabilities.GpuFenceGeneration is { } yieldedGeneration
                && capabilities.GpuFenceDurable == true)
            {
                lock (_stateGate)
                {
                    if (_disposed || _pairingKey != key || _activeSessions.Count != 0
                        || SceneIlluminationPlaybackFence.IsPlaybackActive) return;
                    _hasConfirmedYield = true;
                    _hasConfirmedIdle = false;
                    _fenceGeneration = yieldedGeneration;
                    _lastFenceGeneration = yieldedGeneration;
                    _mustAdvanceFenceGeneration = false;
                    _needsYield = false;
                }
            }
            else if (capabilities?.GpuState == "release_failed")
            {
                lock (_stateGate)
                {
                    if (_disposed || _pairingKey != key || _activeSessions.Count != 0) return;
                    _needsYield = true; // Retry release only after capabilities confirms the worker is already fenced.
                }
            }
            else return; // yielding/resuming/unknown or nondurable state never authorizes resume or submission.
        }

        bool needsYield, forceYield, hasConfirmedYield;
        long? generation;
        long operationEpoch;
        lock (_stateGate)
        {
            if (_disposed || _pairingKey != key) return;
            needsYield = _activeSessions.Count > 0
                ? _needsYield || !_hasConfirmedYield
                : _needsYield && !_hasConfirmedIdle;
            forceYield = _forceYield;
            hasConfirmedYield = _hasConfirmedYield;
            generation = _fenceGeneration;
            operationEpoch = _operationEpoch;
        }
        if (needsYield)
        {
            Task? forcedYield;
            lock (_stateGate) forcedYield = _forcedYieldTask;
            if (forcedYield != null && forceYield)
            {
                if (!forcedYield.IsCompleted) await forcedYield.ConfigureAwait(false);
                return; // A just-attempted forced yield is reconciled on the next poll, not duplicated here.
            }
            if (forcedYield is { IsCompleted: false })
            {
                await forcedYield.ConfigureAwait(false);
                return;
            }
            lock (_stateGate)
            {
                if (_disposed || _pairingKey != key) return;
                var now = DateTimeOffset.UtcNow;
                if (!forceYield && now - _lastYieldAttempt < _retryInterval) return;
                _forceYield = false;
                _lastYieldAttempt = now;
            }
            SceneIlluminationGpuYieldResult result;
            try
            {
                using var yieldCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
                var dispatched = await DispatchYieldAsync(pairing, operationEpoch, yieldCts.Token, priority: forceYield).ConfigureAwait(false);
                if (dispatched == null) return;
                result = dispatched;
            }
            catch (Exception ex)
            {
                lock (_stateGate)
                {
                    if (!_disposed && _pairingKey == key && _operationEpoch == operationEpoch)
                    {
                        _needsYield = true;
                        _hasConfirmedYield = false;
                        _fenceGeneration = null;
                    }
                }
                _onError?.Invoke(ex);
                return;
            }
            if (result.Confirmed)
            {
                try
                {
                    var verified = await ReadCapabilitiesAsync(pairing, operationEpoch, cancellationToken, priority: forceYield).ConfigureAwait(false);
                    result = result with
                    {
                        Confirmed = verified?.GpuState == "yielded" && verified.GpuFenceGeneration == result.FenceGeneration
                            && verified.GpuFenceDurable == true
                    };
                }
                catch (Exception ex)
                {
                    result = result with { Confirmed = false };
                    if (!_lifetime.IsCancellationRequested) _onError?.Invoke(ex);
                }
            }
            var currentPairing = SafeCredentials();
            lock (_stateGate)
            {
                if (_disposed || currentPairing == null || PairingKey(currentPairing) != key
                    || _pairingKey != key || _operationEpoch != operationEpoch) return;
                var resultIsCurrent = result.Confirmed
                    && (_lastFenceGeneration == null || result.FenceGeneration >= _lastFenceGeneration.Value)
                    && (!_mustAdvanceFenceGeneration || _lastFenceGeneration == null
                        || result.FenceGeneration > _lastFenceGeneration.Value);
                if (!resultIsCurrent)
                {
                    _needsYield = true;
                    _hasConfirmedYield = false;
                    _fenceGeneration = null;
                    return;
                }
                _lastFenceGeneration = result.FenceGeneration;
                _mustAdvanceFenceGeneration = false;
                _hasConfirmedYield = true;
                _fenceGeneration = result.FenceGeneration;
                _needsYield = false;
                _forceYield = false;
            }
            hasConfirmedYield = true;
            generation = result.FenceGeneration;
        }

        if (!hasConfirmedYield || generation is null) return;
        lock (_stateGate)
        {
            if (_disposed || _pairingKey != key || _activeSessions.Count > 0 || !_hasConfirmedYield
                || _fenceGeneration != generation) return;
            if (DateTimeOffset.UtcNow - _lastResumeAttempt < _retryInterval) return;
            _lastResumeAttempt = DateTimeOffset.UtcNow;
            _resumeInFlight = true;
            _resumeCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        }
        SceneIlluminationGpuResumeResult resume;
        CancellationTokenSource resumeCts;
        lock (_stateGate) resumeCts = _resumeCts!;
        try
        {
            var dispatched = await DispatchResumeAsync(pairing, generation.Value, operationEpoch, resumeCts.Token).ConfigureAwait(false);
            if (dispatched == null)
            {
                lock (_stateGate)
                {
                    _resumeInFlight = false;
                    if (ReferenceEquals(_resumeCts, resumeCts)) _resumeCts = null;
                }
                resumeCts.Dispose();
                return;
            }
            resume = dispatched;
        }
        catch (Exception ex)
        {
            lock (_stateGate)
            {
                _resumeInFlight = false;
                if (ReferenceEquals(_resumeCts, resumeCts)) _resumeCts = null;
                if (_operationEpoch == operationEpoch && _pairingKey == key)
                {
                    _hasConfirmedYield = false;
                    _fenceGeneration = null;
                    _mustAdvanceFenceGeneration = _lastFenceGeneration.HasValue;
                    _needsYield = true;
                }
            }
            resumeCts.Dispose();
            if (!_lifetime.IsCancellationRequested) _onError?.Invoke(ex);
            return;
        }
        if (resume.Confirmed)
        {
            try
            {
                var verified = await ReadCapabilitiesAsync(pairing, operationEpoch, resumeCts.Token).ConfigureAwait(false);
                resume = resume with
                {
                    Confirmed = verified?.GpuState == "available" && verified.GpuFenceGeneration == generation
                        && verified.GpuFenceDurable == true
                };
            }
            catch (Exception ex)
            {
                resume = resume with { Confirmed = false };
                if (!_lifetime.IsCancellationRequested) _onError?.Invoke(ex);
            }
        }
        var pairingAfterResume = SafeCredentials();
        lock (_stateGate)
        {
            _resumeInFlight = false;
            if (ReferenceEquals(_resumeCts, resumeCts)) _resumeCts = null;
            if (_disposed || pairingAfterResume == null || PairingKey(pairingAfterResume) != key
                || _pairingKey != key || _operationEpoch != operationEpoch) { resumeCts.Dispose(); return; }
            var newerYieldAlreadyConfirmed = _activeSessions.Count > 0 && _hasConfirmedYield
                && _fenceGeneration is { } currentGeneration
                && (!resume.Confirmed || currentGeneration > resume.FenceGeneration);
            if (newerYieldAlreadyConfirmed)
            {
                // A forced yield advanced the persisted worker fence while this older resume was in flight.
            }
            else if (resume.Confirmed && _activeSessions.Count == 0 && _fenceGeneration == generation
                && SceneIlluminationPlaybackFence.ConfirmWorkerIdle())
            {
                _hasConfirmedYield = false;
                _hasConfirmedIdle = true;
                _needsYield = false;
                _mustAdvanceFenceGeneration = true;
                _fenceGeneration = null;
            }
            else
            {
                _hasConfirmedYield = false;
                _needsYield = true;
                _mustAdvanceFenceGeneration = _lastFenceGeneration.HasValue;
                _fenceGeneration = null;
                if (_activeSessions.Count > 0) _forceYield = true;
                _workRequested = true;
            }
        }
        resumeCts.Dispose();
    }

    private async Task<SceneIlluminationWorkerCapabilities?> ReadCapabilitiesAsync(
        SceneIlluminationWorkerCredentials pairing, long operationEpoch, CancellationToken cancellationToken, bool priority = false)
    {
        using var operationLease = priority
            ? await SceneIlluminationWorkerOperationFence.AcquirePriorityReadAsync(cancellationToken).ConfigureAwait(false)
            : await SceneIlluminationWorkerOperationFence.AcquireReadAsync(cancellationToken).ConfigureAwait(false);
        await SceneIlluminationWorkerSubmissionGate.Lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        SceneIlluminationHttpWorkerClient? client = null;
        Task<SceneIlluminationWorkerCapabilities>? request = null;
        try
        {
            var current = SafeCredentials();
            if (current == null || PairingKey(current) != PairingKey(pairing)) return null;
            lock (_stateGate)
            {
                if (_disposed || _pairingKey != PairingKey(pairing) || _operationEpoch != operationEpoch) return null;
                client = _clientFactory(pairing);
                request = client.GetCapabilitiesAsync(cancellationToken);
            }
        }
        finally { SceneIlluminationWorkerSubmissionGate.Lifecycle.Release(); }
        try { return await request!.ConfigureAwait(false); }
        finally { await client!.DisposeAsync().ConfigureAwait(false); }
    }

    private async Task RefreshPairingAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        SceneIlluminationWorkerCredentials? current;
        try
        {
            await SceneIlluminationWorkerSubmissionGate.Lifecycle.WaitAsync(linked.Token).ConfigureAwait(false);
            try { current = SafeCredentials(); }
            finally { SceneIlluminationWorkerSubmissionGate.Lifecycle.Release(); }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested) { return; }

        var key = current == null ? null : PairingKey(current);
        lock (_stateGate)
        {
            if (_disposed || _pairingKey == key) return;
            _pairingKey = key;
            _operationEpoch++;
            _hasConfirmedYield = false;
            _hasConfirmedIdle = false;
            _fenceGeneration = null;
            _lastFenceGeneration = null;
            _mustAdvanceFenceGeneration = false;
            _needsYield = current != null;
            _forceYield = current != null && _activeSessions.Count > 0;
            _lastYieldAttempt = DateTimeOffset.MinValue;
            _lastResumeAttempt = DateTimeOffset.MinValue;
            _resumeInFlight = false;
            _resumeCts?.Cancel();
            SceneIlluminationPlaybackFence.SetWorkerBusy();
            SceneIlluminationPlaybackFence.NotifyPairingChanged();
            if (current == null) return; // A forgotten pairing's credential is never retained or reused.
            _workRequested = true;
            if (_workTask == null || _workTask.IsCompleted)
                _workTask = Task.Run(() => ProcessPendingAsync(_lifetime.Token));
            if (_activeSessions.Count > 0 && (_forcedYieldTask == null || _forcedYieldTask.IsCompleted))
                _forcedYieldTask = Task.Run(() => ForceYieldAsync(_lifetime.Token));
        }
    }

    private async Task ForceYieldAsync(CancellationToken cancellationToken)
    {
        var pairing = SafeCredentials();
        if (pairing == null) return;
        var key = PairingKey(pairing);
        long operationEpoch;
        lock (_stateGate)
        {
            if (_disposed || _activeSessions.Count == 0) return;
            if (_pairingKey != key)
            {
                _pairingKey = key;
                _hasConfirmedYield = false;
                _hasConfirmedIdle = false;
                _fenceGeneration = null;
                _lastFenceGeneration = null;
                _mustAdvanceFenceGeneration = false;
                _operationEpoch++;
                SceneIlluminationPlaybackFence.SetWorkerBusy();
                SceneIlluminationPlaybackFence.NotifyPairingChanged();
            }
            operationEpoch = _operationEpoch;
            _forceYield = false;
            _needsYield = true;
            _hasConfirmedIdle = false;
            _lastYieldAttempt = DateTimeOffset.UtcNow;
            SceneIlluminationPlaybackFence.SetWorkerBusy();
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
            var result = await DispatchYieldAsync(pairing, operationEpoch, linked.Token, priority: true).ConfigureAwait(false);
            if (result == null) return;
            if (result.Confirmed)
            {
                try
                {
                    var verified = await ReadCapabilitiesAsync(pairing, operationEpoch, linked.Token, priority: true).ConfigureAwait(false);
                    result = result with
                    {
                        Confirmed = verified?.GpuState == "yielded" && verified.GpuFenceGeneration == result.FenceGeneration
                            && verified.GpuFenceDurable == true
                    };
                }
                catch (Exception ex)
                {
                    result = result with { Confirmed = false };
                    if (!_lifetime.IsCancellationRequested) _onError?.Invoke(ex);
                }
            }
            var current = SafeCredentials();
            lock (_stateGate)
            {
                if (_disposed || current == null || PairingKey(current) != key || _pairingKey != key
                    || _operationEpoch != operationEpoch) return;
                var resultIsCurrent = result.Confirmed
                    && (_lastFenceGeneration == null || result.FenceGeneration >= _lastFenceGeneration.Value)
                    && (!_mustAdvanceFenceGeneration || _lastFenceGeneration == null
                        || result.FenceGeneration > _lastFenceGeneration.Value);
                if (resultIsCurrent)
                {
                    _lastFenceGeneration = result.FenceGeneration;
                    _mustAdvanceFenceGeneration = false;
                }
                _hasConfirmedYield = resultIsCurrent;
                _fenceGeneration = resultIsCurrent ? result.FenceGeneration : null;
                _needsYield = !resultIsCurrent;
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_stateGate)
            {
                if (!_disposed && _pairingKey == key && _operationEpoch == operationEpoch)
                {
                    _hasConfirmedYield = false;
                    _fenceGeneration = null;
                    _mustAdvanceFenceGeneration = _lastFenceGeneration.HasValue;
                    _needsYield = true;
                }
            }
            if (!_lifetime.IsCancellationRequested) _onError?.Invoke(ex);
        }
    }

    private async Task<SceneIlluminationGpuYieldResult?> DispatchYieldAsync(
        SceneIlluminationWorkerCredentials pairing, long operationEpoch, CancellationToken cancellationToken, bool priority = false)
    {
        using var operationLease = priority
            ? await SceneIlluminationWorkerOperationFence.AcquirePriorityReadAsync(cancellationToken).ConfigureAwait(false)
            : await SceneIlluminationWorkerOperationFence.AcquireReadAsync(cancellationToken).ConfigureAwait(false);
        await SceneIlluminationWorkerSubmissionGate.Lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        SceneIlluminationHttpWorkerClient? client = null;
        Task<SceneIlluminationGpuYieldResult>? request = null;
        try
        {
            var current = SafeCredentials();
            if (current == null || PairingKey(current) != PairingKey(pairing)) return null;
            lock (_stateGate)
            {
                if (_disposed || _pairingKey != PairingKey(pairing) || _operationEpoch != operationEpoch) return null;
                client = _clientFactory(pairing);
                request = client.YieldGpuAsync(cancellationToken); // Start HTTP while local observations are fenced.
            }
        }
        finally { SceneIlluminationWorkerSubmissionGate.Lifecycle.Release(); }
        try { return await request!.ConfigureAwait(false); }
        finally { await client!.DisposeAsync().ConfigureAwait(false); }
    }

    private async Task<SceneIlluminationGpuResumeResult?> DispatchResumeAsync(
        SceneIlluminationWorkerCredentials pairing, long generation, long operationEpoch, CancellationToken cancellationToken)
    {
        using var operationLease = await SceneIlluminationWorkerOperationFence.AcquireReadAsync(cancellationToken).ConfigureAwait(false);
        SceneIlluminationHttpWorkerClient? client = null;
        SceneIlluminationPlaybackFence.DispatchLease? admission = null;
        try
        {
            await SceneIlluminationWorkerSubmissionGate.Lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
            Task<SceneIlluminationGpuResumeResult>? request = null;
            try
            {
                var current = SafeCredentials();
                if (current == null || PairingKey(current) != PairingKey(pairing)) return null;
                lock (_stateGate)
                {
                    if (_disposed || _pairingKey != PairingKey(pairing) || _operationEpoch != operationEpoch
                        || _activeSessions.Count > 0 || !_hasConfirmedYield || _fenceGeneration != generation) return null;
                }
                admission = SceneIlluminationPlaybackFence.TryReserveResume(cancellationToken);
                if (admission == null) return null;
                client = _clientFactory(pairing);
                if (!SceneIlluminationPlaybackFence.TryAdmitResume(admission)) return null;
            }
            finally { SceneIlluminationWorkerSubmissionGate.Lifecycle.Release(); }
            if (!SceneIlluminationPlaybackFence.TryBeginResumeStart(admission!)) return null;
            if (admission.ResumeStartToken.IsCancellationRequested) return null;
            // Playback can asynchronously cancel this lease token until HttpClient initiation. Once SendAsync
            // has started, the worker's expected-generation compare-and-swap remains the authoritative fence.
            request = client!.ResumeGpuAsync(generation, admission.ResumeStartToken);
            _ = admission.MarkResumeRequestStarted();
            return await request.ConfigureAwait(false);
        }
        finally
        {
            admission?.Dispose();
            if (client != null) await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private SceneIlluminationWorkerCredentials? SafeCredentials()
    {
        try { return _credentials(); }
        catch (Exception ex) { _onError?.Invoke(ex); return null; }
    }

    private static string PairingKey(SceneIlluminationWorkerCredentials value) =>
        $"{value.BaseUrl}\n{value.PluginId}\n{value.WorkerId}\n{value.PairingGeneration}";

    public ValueTask DisposeAsync()
    {
        Task? pending;
        Task? forced;
        Task? pairingMonitor;
        lock (_stateGate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            _operationEpoch++;
            _workRequested = false;
            pending = _workTask;
            forced = _forcedYieldTask;
            pairingMonitor = _pairingMonitorTask;
            _resumeCts?.Cancel();
            // Preserve observed activity; shutdown is not an idle transition and cannot authorize resume.
        }
        _lifetime.Cancel();
        var tasks = new[] { pending, forced, pairingMonitor }.Where(task => task != null).Cast<Task>().ToArray();
        if (tasks.Length == 0) _lifetime.Dispose();
        else _ = Task.WhenAll(tasks).ContinueWith(_ => _lifetime.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return ValueTask.CompletedTask;
    }
}
