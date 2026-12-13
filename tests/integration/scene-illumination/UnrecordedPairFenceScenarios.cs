using System.Runtime.CompilerServices;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;

internal static partial class Program
{
    private static async Task RunUnrecordedPairFenceWithRecoveryAsync(string workerSource, string tempRoot)
    {
        var statePath = Path.Combine(tempRoot, "unrecorded-fence-state");
        Directory.CreateDirectory(statePath);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(statePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var port = FindFreeLoopbackPort();
        var worker = await WorkerProcess.StartAsync(workerSource, statePath, port, "UNRECORDED-BOOTSTRAP-GENERATION-0001",
            dropPairResponse: false, dropConfirmBeforeActivation: false, dropConfirmResponse: false,
            dropPairCancelResponse: false, dropRevokeResponse: false, pairResponseDelayMs: 0).ConfigureAwait(false);
        var pluginData = Path.Combine(tempRoot, "unrecorded-fence-plugin-data");
        Directory.CreateDirectory(pluginData);
        object? previousPlugin = InstallPluginForDirectServiceRouteCalls(pluginData);
        try
        {
            var studio = (StudioService)RuntimeHelpers.GetUninitializedObject(typeof(StudioService));
            var store = new SceneIlluminationWorkerConfigurationStore(pluginData);

            // A typed invalid-pairing-code response on the first attempt is definitive and
            // clears only that request; a new request can use the current code immediately.
            await ExpectFailureAsync(studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = "WRONG-BOOTSTRAP-1234"
            }), "wrong bootstrap code should be rejected").ConfigureAwait(false);
            if (store.GetStatus().PairingPending || store.LoadPending() != null)
                throw new InvalidOperationException("Definitive first-attempt invalid-pairing-code response retained an unrecorded reservation.");
            var firstValid = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }).ConfigureAwait(false);
            if (store.BeginPairCancellation(firstValid.PairingId) == null)
                throw new InvalidOperationException("Could not durably mark the recorded pair as canceling.");
            await ExpectFailureAsync(studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }), "canceling-pair lifecycle must not shortcut to a cached pending challenge").ConfigureAwait(false);
            var recordedCancel = (SceneIlluminationWorkerCancelResponse)await studio.Delete(
                new DeleteSceneIlluminationWorkerPair { PairingId = firstValid.PairingId }).ConfigureAwait(false);
            if (!recordedCancel.Canceled || store.LoadPending() != null)
                throw new InvalidOperationException("Recorded pending request did not cancel before worker restart.");

            await worker.DisposeAsync().ConfigureAwait(false);
            worker = await WorkerProcess.StartAsync(workerSource, statePath, port, "UNRECORDED-BOOTSTRAP-GENERATION-0002",
                dropPairResponse: false, dropConfirmBeforeActivation: false, dropConfirmResponse: false,
                dropPairCancelResponse: false, dropRevokeResponse: false, pairResponseDelayMs: 0).ConfigureAwait(false);

            // Drop Pair before the worker records it. A later wrong-code retry is ambiguous
            // and cannot erase the earlier possibly-in-flight submission.
            File.WriteAllText(Path.Combine(statePath, "control-drop-next-pair-before-recording"), "drop");
            await ExpectFailureAsync(studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }), "Pair request dropped before worker dispatch should remain durably reserved").ConfigureAwait(false);
            await WaitForFileAsync(Path.Combine(statePath, "pair-dropped-before-worker"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var dropped = store.LoadPending() ?? throw new InvalidOperationException("Dropped Pair lost its protected reservation.");
            var droppedId = dropped.PairingRequestId;
            await ExpectFailureAsync(studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = "WRONG-RETRY-CODE-0000"
            }), "wrong code on an ambiguous retry must not erase the earlier uncertain submission").ConfigureAwait(false);
            if (store.LoadPending() == null || store.GetStatus().PairingId != droppedId)
                throw new InvalidOperationException("Wrong-code retry erased a reservation after an ambiguous Pair POST.");
            var missingProof = (SceneIlluminationWorkerCancelResponse)await studio.Delete(
                new DeleteSceneIlluminationWorkerPair { PairingId = droppedId }).ConfigureAwait(false);
            if (missingProof.Canceled || missingProof.ErrorCode != "bootstrap_proof_required"
                || store.LoadPending() == null)
                throw new InvalidOperationException("Missing/stale cancel proof was falsely treated as successful cancellation.");
            var droppedCanceled = (SceneIlluminationWorkerCancelResponse)await studio.Post(new PostSceneIlluminationWorkerPairCancel
            {
                PairingId = droppedId, BootstrapCode = worker.BootstrapCode
            }).ConfigureAwait(false);
            if (!droppedCanceled.Canceled || store.LoadPending() != null)
                throw new InvalidOperationException("Current-code re-entry did not fence the dropped request.");

            // Delay the next Pair before PairingService/ledger dispatch. A separate client
            // resumes cancellation from the durably stored plugin reservation while the
            // original request is still in flight.
            File.WriteAllText(Path.Combine(statePath, "control-delay-next-pair-before-recording-ms"), "700");
            var delayedPair = studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            });
            await WaitForFileAsync(Path.Combine(statePath, "pair-waiting-before-recording"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var delayed = store.LoadPending() ?? throw new InvalidOperationException("Delayed Pair lost its protected reservation.");
            var delayedId = delayed.PairingRequestId;
            var cancelReservation = store.BeginPairCancellation(delayedId)
                ?? throw new InvalidOperationException("Could not durably save cancellation of the delayed Pair.");
            await using (var cancellationClient = new SceneIlluminationHttpWorkerClient(cancelReservation))
            {
                var canceled = await cancellationClient.CancelPairAsync(delayedId,
                    cancelReservation.BootstrapCode, CancellationToken.None).ConfigureAwait(false);
                if (!canceled.Canceled) throw new InvalidOperationException("Worker did not fence the in-flight pre-ledger Pair.");
            }
            store.CompletePairCancellation(delayedId);
            await ExpectFailureAsync(delayedPair, "delayed Pair must not create a request after its durable fence").ConfigureAwait(false);
            if (store.GetStatus().PairingPending || store.LoadPending() != null)
                throw new InvalidOperationException("Delayed Pair response recreated a locally canceled credential.");

            await worker.DisposeAsync().ConfigureAwait(false);
            worker = await WorkerProcess.StartAsync(workerSource, statePath, port, "UNRECORDED-BOOTSTRAP-GENERATION-0003",
                dropPairResponse: false, dropConfirmBeforeActivation: false, dropConfirmResponse: false,
                dropPairCancelResponse: false, dropRevokeResponse: false, pairResponseDelayMs: 0).ConfigureAwait(false);
            await ExpectPairFenceRejectionAsync(worker.BaseUrl, worker.BootstrapCode,
                dropped.PluginId, droppedId, dropped.Token).ConfigureAwait(false);
            await ExpectPairFenceRejectionAsync(worker.BaseUrl, worker.BootstrapCode,
                delayed.PluginId, delayedId, delayed.Token).ConfigureAwait(false);

            var fresh = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }).ConfigureAwait(false);
            var confirmed = (SceneIlluminationWorkerConfirmResponse)await studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = fresh.PairingId, WorkerId = fresh.WorkerId, WorkerFingerprint = fresh.WorkerFingerprint
            }).ConfigureAwait(false);
            if (!confirmed.Paired) throw new InvalidOperationException("Immediate fresh pairing after durable fences did not confirm.");
            var revoked = (SceneIlluminationWorkerConfigResponse)await studio.Delete(new DeleteSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (revoked.Paired || store.Load() != null)
                throw new InvalidOperationException("Fresh pair could not be revoked after fence scenarios.");
            Console.WriteLine("Unrecorded fence process tests passed: first wrong-code cleanup, ambiguous retry retention, current-code re-entry, dropped-before-worker, delayed Pair, cross-generation replay rejection, and immediate fresh pair.");
        }
        finally
        {
            SetPluginInstance(previousPlugin);
            await worker.DisposeAsync().ConfigureAwait(false);
        }
    }
}
