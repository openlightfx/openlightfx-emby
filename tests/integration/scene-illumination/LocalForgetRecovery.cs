using System.Runtime.CompilerServices;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;

internal static partial class Program
{
    private static async Task RunLocalForgetReplacementAsync(string workerSource, string tempRoot)
    {
        var oldState = Path.Combine(tempRoot, "local-forget-old-worker-state");
        var newState = Path.Combine(tempRoot, "local-forget-new-worker-state");
        Directory.CreateDirectory(oldState);
        Directory.CreateDirectory(newState);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(oldState, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(newState, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var oldWorker = await WorkerProcess.StartAsync(workerSource, oldState, FindFreeLoopbackPort(),
            "LOCAL-FORGET-OLD-WORKER-CODE", false, false, false, false, false, 0).ConfigureAwait(false);
        WorkerProcess? replacementWorker = null;
        var pluginData = Path.Combine(tempRoot, "local-forget-plugin-data");
        Directory.CreateDirectory(pluginData);
        object? previousPlugin = InstallPluginForDirectServiceRouteCalls(pluginData);
        TaskCompletionSource<bool>? releasePreparation = null;
        Task<SceneIlluminationWorkerStatus?>? heldPreparation = null;
        try
        {
            var studio = (StudioService)RuntimeHelpers.GetUninitializedObject(typeof(StudioService));
            var store = new SceneIlluminationWorkerConfigurationStore(pluginData);
            var originalPluginId = store.GetOrCreatePluginId();
            var oldPair = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = oldWorker.BaseUrl, BootstrapCode = oldWorker.BootstrapCode
            }).ConfigureAwait(false);
            var oldConfirmed = (SceneIlluminationWorkerConfirmResponse)await studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = oldPair.PairingId, WorkerId = oldPair.WorkerId,
                WorkerFingerprint = oldPair.WorkerFingerprint
            }).ConfigureAwait(false);
            if (!oldConfirmed.Paired) throw new InvalidOperationException("Original worker setup did not confirm.");
            var oldCredential = store.Load() ?? throw new InvalidOperationException("Original confirmed worker secret was not persisted.");
            await ConfirmWorkerIdleAdmissionAsync(oldCredential).ConfigureAwait(false);
            await using var oldClient = new SceneIlluminationHttpWorkerClient(oldCredential);
            var dispatchReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            releasePreparation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var countedOldWorker = new CountingSubmissionTransport(oldClient);
            var submissionMarkCalls = 0;
            var dispatchTask = new SceneIlluminationWorkerTask
            {
                ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
                IdempotencyKey = "forget-gated-dispatch-task", ManifestJson = "{}", Status = "preparing"
            };
            var dispatchJob = new SceneIlluminationJob
            {
                Id = Guid.NewGuid().ToString("N"), RequestItemKey = "forget-gated-item",
                IdempotencyKey = "forget-gated-job", Status = "preparing", WorkerTasks = new() { dispatchTask }
            };
            SceneIlluminationJobStore.BindToPairing(dispatchJob, oldCredential);
            var dispatchJobStore = new SceneIlluminationJobStore(pluginData);
            dispatchJobStore.Create(dispatchJob);
            heldPreparation = Task.Run(async () =>
            {
                dispatchReady.TrySetResult(true);
                await releasePreparation.Task.ConfigureAwait(false);
                return await SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(pluginData, oldCredential,
                    dispatchJob, dispatchTask, countedOldWorker, "{}", null,
                    () => { Interlocked.Increment(ref submissionMarkCalls); return dispatchJobStore.TryMarkWorkerSubmission(dispatchJob.Id, dispatchTask); },
                    markedHere => dispatchJobStore.TryDeferWorkerSubmissionForPlayback(dispatchJob.Id, dispatchTask, markedHere),
                    () => dispatchJobStore.TryDeferWorkerSubmissionAfterGpuFenced(dispatchJob.Id, dispatchTask),
                    CancellationToken.None).ConfigureAwait(false);
            });
            await dispatchReady.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            await ExpectFailureAsync(studio.Post(new PostSceneIlluminationWorkerForget { Confirm = false }),
                "local forget without explicit confirmation must be rejected").ConfigureAwait(false);
            if (store.Load() == null) throw new InvalidOperationException("Unconfirmed local forget cleared the paired local credential.");

            // Commit local forget and deliberately discard the response to exercise refresh/restart recovery.
            _ = await studio.Post(new PostSceneIlluminationWorkerForget { Confirm = true }).ConfigureAwait(false);
            var restartedStore = new SceneIlluminationWorkerConfigurationStore(pluginData);
            var afterLostResponse = (SceneIlluminationWorkerConfigResponse)await studio.Get(new GetSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (!afterLostResponse.WorkerRevocationUnconfirmed
                || afterLostResponse.ErrorCode != "worker_revocation_unconfirmed"
                || string.IsNullOrEmpty(afterLostResponse.WorkerRevocationWarning)
                || !afterLostResponse.WorkerRevocationWarning.Contains("delayed confirmation may still activate", StringComparison.OrdinalIgnoreCase)
                || !restartedStore.GetStatus().WorkerRevocationUnconfirmed
                || restartedStore.Load() != null || restartedStore.GetStatus().PluginId != originalPluginId)
                throw new InvalidOperationException("Lost local-forget response was not recovered as a persistent remote-revocation warning after restart.");

            // The held client proves that local forget did not remotely revoke the confirmed A credential.
            var oldStillActive = await oldClient.GetCapabilitiesAsync(CancellationToken.None).ConfigureAwait(false);
            if (oldStillActive.WorkerId != oldPair.WorkerId)
                throw new InvalidOperationException("Old worker identity did not remain active after local forget.");

            replacementWorker = await WorkerProcess.StartAsync(workerSource, newState, FindFreeLoopbackPort(),
                "LOCAL-FORGET-NEW-WORKER-CODE", false, false, false, false, false, 0).ConfigureAwait(false);
            var replacementPair = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = replacementWorker.BaseUrl, BootstrapCode = replacementWorker.BootstrapCode
            }).ConfigureAwait(false);
            if (replacementPair.WorkerId == oldPair.WorkerId || replacementPair.WorkerFingerprint == oldPair.WorkerFingerprint
                || store.GetStatus().PluginId != originalPluginId)
                throw new InvalidOperationException("Re-pairing to a new worker ledger did not preserve plugin ID or replace worker identity.");
            var replacementConfirm = (SceneIlluminationWorkerConfirmResponse)await studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = replacementPair.PairingId, WorkerId = replacementPair.WorkerId,
                WorkerFingerprint = replacementPair.WorkerFingerprint
            }).ConfigureAwait(false);
            if (!replacementConfirm.Paired) throw new InvalidOperationException("Replacement worker pairing did not confirm.");
            var capabilities = (SceneIlluminationCapabilitiesResponse)await studio.Get(new GetSceneIlluminationCapabilities()).ConfigureAwait(false);
            if (capabilities.Worker?.WorkerId != replacementPair.WorkerId)
                throw new InvalidOperationException("Capabilities did not report the replacement worker identity.");
            var replacementStatus = (SceneIlluminationWorkerConfigResponse)await studio.Get(new GetSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            await ConfirmWorkerIdleAdmissionAsync(store.LoadForGpuOperations() ?? throw new InvalidOperationException("Replacement worker credential is unavailable.")).ConfigureAwait(false);
            if (!replacementStatus.Paired || !replacementStatus.WorkerRevocationUnconfirmed
                || string.IsNullOrEmpty(replacementStatus.WorkerRevocationWarning))
                throw new InvalidOperationException("Replacement pairing incorrectly cleared the prior worker's unconfirmed-revocation warning.");

            // Resume preparation only after forget and replacement pairing; its captured old credential must be refused.
            releasePreparation!.TrySetResult(true);
            SceneIlluminationWorkerPairingChangedException? dispatchDenied = null;
            try { _ = await heldPreparation!.ConfigureAwait(false); }
            catch (SceneIlluminationWorkerPairingChangedException ex) { dispatchDenied = ex; }
            var unsubmittedTask = dispatchJobStore.Find(dispatchJob.Id)!.WorkerTasks.Single();
            if (dispatchDenied == null || countedOldWorker.SubmissionCount != 0 || submissionMarkCalls != 0
                || unsubmittedTask.Status != "preparing" || unsubmittedTask.WorkerJobId != null)
                throw new InvalidOperationException("Gated preparation marked or submitted a new old-worker manifest after local forget completed.");

            var newConfig = (SceneIlluminationWorkerConfigResponse)await studio.Delete(new DeleteSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (newConfig.Paired || store.Load() != null || !newConfig.WorkerRevocationUnconfirmed)
                throw new InvalidOperationException("Replacement worker cleanup lost the prior unconfirmed-revocation warning.");
            Console.WriteLine("Local forget: lost response/restart retained the unconfirmed warning; the old credential remained active, gated old submission was refused after forget, and replacement pairing preserved the warning.");
        }
        finally
        {
            releasePreparation?.TrySetResult(true);
            if (heldPreparation != null)
            {
                try { await heldPreparation.ConfigureAwait(false); } catch { }
            }
            SetPluginInstance(previousPlugin);
            if (replacementWorker != null) await replacementWorker.DisposeAsync().ConfigureAwait(false);
            await oldWorker.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class CountingSubmissionTransport : ISceneIlluminationWorkerTransport
    {
        private readonly ISceneIlluminationWorkerTransport _inner;
        private int _submissionCount;
        public CountingSubmissionTransport(ISceneIlluminationWorkerTransport inner) => _inner = inner;
        public int SubmissionCount => Volatile.Read(ref _submissionCount);

        public Task<SceneIlluminationWorkerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
            _inner.GetCapabilitiesAsync(cancellationToken);
        public Task<SceneIlluminationWorkerStatus> SubmitAsync(SceneIlluminationWorkerManifest manifest, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _submissionCount);
            return _inner.SubmitAsync(manifest, cancellationToken);
        }
        public Task<SceneIlluminationWorkerStatus> SubmitSerializedAsync(string manifestJson, string? expectedManifestDigest, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _submissionCount);
            return _inner.SubmitSerializedAsync(manifestJson, expectedManifestDigest, cancellationToken);
        }
        public Task<SceneIlluminationWorkerStatus> GetJobAsync(string workerJobId, CancellationToken cancellationToken) =>
            _inner.GetJobAsync(workerJobId, cancellationToken);
        public Task<SceneIlluminationWorkerStatus> CancelAsync(string workerJobId, CancellationToken cancellationToken) =>
            _inner.CancelAsync(workerJobId, cancellationToken);
    }
}
