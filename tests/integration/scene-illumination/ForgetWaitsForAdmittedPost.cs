using System.Runtime.CompilerServices;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;

internal static partial class Program
{
    private static async Task RunForgetWaitsForAdmittedPostAsync(string workerSource, string tempRoot)
    {
        var statePath = Path.Combine(tempRoot, "forget-admitted-post-worker-state");
        var pluginData = Path.Combine(tempRoot, "forget-admitted-post-plugin-data");
        Directory.CreateDirectory(statePath);
        Directory.CreateDirectory(pluginData);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(statePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var worker = await WorkerProcess.StartAsync(workerSource, statePath, FindFreeLoopbackPort(),
            "FORGET-ADMITTED-POST-CODE", false, false, false, false, false, 0).ConfigureAwait(false);
        object? previousPlugin = InstallPluginForDirectServiceRouteCalls(pluginData);
        TaskCompletionSource<bool>? releaseAfterAccept = null;
        try
        {
            var studio = (StudioService)RuntimeHelpers.GetUninitializedObject(typeof(StudioService));
            var pairingStore = new SceneIlluminationWorkerConfigurationStore(pluginData);
            var pair = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }).ConfigureAwait(false);
            var confirmed = (SceneIlluminationWorkerConfirmResponse)await studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = pair.PairingId, WorkerId = pair.WorkerId, WorkerFingerprint = pair.WorkerFingerprint
            }).ConfigureAwait(false);
            if (!confirmed.Paired) throw new InvalidOperationException("Admitted-post worker pairing was not confirmed.");
            var credentials = pairingStore.Load() ?? throw new InvalidOperationException("Confirmed worker credential is unavailable.");
            await ConfirmWorkerIdleAdmissionAsync(credentials).ConfigureAwait(false);
            await using var inner = new SceneIlluminationHttpWorkerClient(credentials);
            var video = await CreateSyntheticVideoAsync(tempRoot).ConfigureAwait(false);
            var scene = new SceneIlluminationSelection(0, 1100);
            var frames = await ExtractThreeFramesAsync(video, 125, scene, Path.Combine(tempRoot, "forget-admitted-post-frames")).ConfigureAwait(false);
            var manifestJson = SceneIlluminationHttpWorkerClient.BuildManifestJson(
                Manifest("forget-admitted-post", "forget-admitted-post-idem", scene, frames));
            var task = new SceneIlluminationWorkerTask
            {
                ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                StartMs = scene.StartMs, EndMs = scene.EndMs,
                IdempotencyKey = "forget-admitted-post-task", ManifestJson = manifestJson, Status = "preparing"
            };
            var job = new SceneIlluminationJob
            {
                Id = Guid.NewGuid().ToString("N"), RequestItemKey = "forget-admitted-post-item",
                IdempotencyKey = "forget-admitted-post-job", Status = "preparing", WorkerTasks = new() { task }
            };
            SceneIlluminationJobStore.BindToPairing(job, credentials);
            var jobs = new SceneIlluminationJobStore(pluginData);
            jobs.Create(job);
            releaseAfterAccept = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockingTransport = new BlockAfterAcceptedTransport(inner, releaseAfterAccept);
            var admittedPost = SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(pluginData, credentials,
                job, task, blockingTransport, manifestJson, null, () => jobs.TryMarkWorkerSubmission(job.Id, task),
                markedHere => jobs.TryDeferWorkerSubmissionForPlayback(job.Id, task, markedHere),
                () => jobs.TryDeferWorkerSubmissionAfterGpuFenced(job.Id, task), CancellationToken.None);
            var receipt = await blockingTransport.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (string.IsNullOrEmpty(receipt.JobId)) throw new InvalidOperationException("Actual worker did not accept the admitted POST.");

            // Calling the Admin forget route queues behind the admitted POST's lifecycle gate.
            var forgetting = studio.Post(new PostSceneIlluminationWorkerForget { Confirm = true });
            if (forgetting.IsCompleted)
                throw new InvalidOperationException("Local forget completed while an admitted old-worker POST was still inside the dispatch gate.");
            releaseAfterAccept.TrySetResult(true);
            var admittedReceipt = await admittedPost.ConfigureAwait(false);
            if (admittedReceipt?.JobId != receipt.JobId)
                throw new InvalidOperationException("Admitted worker POST receipt changed while local forget waited.");
            var forgotten = (SceneIlluminationWorkerConfigResponse)await forgetting.ConfigureAwait(false);
            if (!forgotten.WorkerRevocationUnconfirmed || forgotten.WorkerRevoked != false)
                throw new InvalidOperationException("Forget did not report the old worker's revocation as unconfirmed after the admitted POST completed.");
            Console.WriteLine("Dispatch ordering: Forget waited for an admitted actual-worker POST; subsequent prepared submissions are covered by the forget-before-dispatch refusal test.");
            await RunForgetWaitsForKnownCancellationAsync(workerSource, tempRoot).ConfigureAwait(false);
            await RunForgetRacesNoActiveCancellationFinalizationAsync(workerSource, tempRoot).ConfigureAwait(false);
            await RunBackgroundPreparationFinalizationRaceAsync(workerSource, tempRoot).ConfigureAwait(false);
        }
        finally
        {
            releaseAfterAccept?.TrySetResult(true);
            SetPluginInstance(previousPlugin);
            await worker.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task RunForgetWaitsForKnownCancellationAsync(string workerSource, string tempRoot)
    {
        var statePath = Path.Combine(tempRoot, "forget-admitted-cancel-worker-state");
        var pluginData = Path.Combine(tempRoot, "forget-admitted-cancel-plugin-data");
        Directory.CreateDirectory(statePath);
        Directory.CreateDirectory(pluginData);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(statePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var worker = await WorkerProcess.StartAsync(workerSource, statePath, FindFreeLoopbackPort(),
            "FORGET-ADMITTED-CANCEL-CODE", false, false, false, false, false, 0).ConfigureAwait(false);
        object? previousPlugin = InstallPluginForDirectServiceRouteCalls(pluginData);
        SceneIlluminationGpuYieldCoordinator? gpuCoordinator = null;
        try
        {
            var studio = (StudioService)RuntimeHelpers.GetUninitializedObject(typeof(StudioService));
            var pairingStore = new SceneIlluminationWorkerConfigurationStore(pluginData);
            var pair = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }).ConfigureAwait(false);
            var confirmed = (SceneIlluminationWorkerConfirmResponse)await studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = pair.PairingId, WorkerId = pair.WorkerId, WorkerFingerprint = pair.WorkerFingerprint
            }).ConfigureAwait(false);
            if (!confirmed.Paired) throw new InvalidOperationException("Admitted-cancel worker pairing was not confirmed.");
            var credentials = pairingStore.Load() ?? throw new InvalidOperationException("Confirmed cancellation credential is unavailable.");
            await ConfirmWorkerIdleAdmissionAsync(credentials).ConfigureAwait(false);
            await using var client = new SceneIlluminationHttpWorkerClient(credentials);
            var video = await CreateSyntheticVideoAsync(tempRoot).ConfigureAwait(false);
            var scene = new SceneIlluminationSelection(0, 1100);
            var frames = await ExtractThreeFramesAsync(video, 125, scene, Path.Combine(tempRoot, "forget-admitted-cancel-frames")).ConfigureAwait(false);
            var submission = await client.SubmitAsync(Manifest("cancel-block-forget-race", "cancel-block-forget-race-idem", scene, frames),
                CancellationToken.None).ConfigureAwait(false);
            await PollForStatusAsync(client, submission.JobId, "inference", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var task = new SceneIlluminationWorkerTask
            {
                ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                StartMs = scene.StartMs, EndMs = scene.EndMs,
                WorkerJobId = submission.JobId, Status = "inference", IdempotencyKey = "forget-race-cancel-task"
            };
            var job = new SceneIlluminationJob
            {
                Id = Guid.NewGuid().ToString("N"), RequestItemKey = "forget-race-cancel-item",
                IdempotencyKey = "forget-race-cancel-job", Status = "inference", WorkerTasks = new() { task }
            };
            SceneIlluminationJobStore.BindToPairing(job, credentials);
            var jobs = new SceneIlluminationJobStore(pluginData);
            var jobId = jobs.Create(job).Id;
            File.WriteAllText(Path.Combine(statePath, "control-hold-next-job-cancel-response"), "hold");
            var cancellation = studio.Delete(new DeleteSceneIllumination { JobId = jobId });
            await WaitForFileAsync(Path.Combine(statePath, "job-cancel-response-waiting"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            gpuCoordinator = new SceneIlluminationGpuYieldCoordinator(
                () => new SceneIlluminationWorkerConfigurationStore(pluginData).LoadForGpuOperations());
            SceneIlluminationPlaybackFence.ReportPlaybackStart("held-cancel-playback", "held-cancel-item", "held-cancel-session",
                SceneIlluminationPlaybackFence.NextVersion());
            var forcedYield = gpuCoordinator.ReconcileAsync(SceneIlluminationPlaybackFence.ActiveSessionIds);
            await forcedYield.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var yieldedCapabilities = await client.GetCapabilitiesAsync(CancellationToken.None).ConfigureAwait(false);
            if (yieldedCapabilities.GpuState != "yielded" || yieldedCapabilities.GpuFenceDurable != true)
                throw new InvalidOperationException("Playback-triggered yield did not reach the worker while its cancellation response was held.");
            var forgetting = studio.Post(new PostSceneIlluminationWorkerForget { Confirm = true });
            if (forgetting.IsCompleted)
                throw new InvalidOperationException("Local forget completed while GPU/cancellation operations still held admitted pairing leases.");
            File.WriteAllText(Path.Combine(statePath, "release-job-cancel-response"), "release");
            var forgotten = (SceneIlluminationWorkerConfigResponse)await forgetting.ConfigureAwait(false);
            var cancellationResult = (SceneIlluminationResponse)await cancellation.ConfigureAwait(false);
            if (!forgotten.WorkerRevocationUnconfirmed || cancellationResult.Job.CancellationAcknowledged
                || cancellationResult.Job.ErrorCode != "worker_revocation_unconfirmed")
                throw new InvalidOperationException("Known-job cancellation response was committed as acknowledged after local forget completed.");
            Console.WriteLine("Cancellation ordering: playback-triggered priority GPU yield completed while the actual-worker cancel response was held; Forget then waited for the cancellation receipt and final acknowledgment was withheld after pairing state was forgotten.");
        }
        finally
        {
            if (gpuCoordinator != null) await gpuCoordinator.DisposeAsync().ConfigureAwait(false);
            var release = Path.Combine(statePath, "release-job-cancel-response");
            if (!File.Exists(release)) File.WriteAllText(release, "cleanup release");
            SetPluginInstance(previousPlugin);
            await worker.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task RunForgetRacesNoActiveCancellationFinalizationAsync(string workerSource, string tempRoot)
    {
        var statePath = Path.Combine(tempRoot, "forget-no-active-cancel-worker-state");
        var pluginData = Path.Combine(tempRoot, "forget-no-active-cancel-plugin-data");
        Directory.CreateDirectory(statePath);
        Directory.CreateDirectory(pluginData);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(statePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var worker = await WorkerProcess.StartAsync(workerSource, statePath, FindFreeLoopbackPort(),
            "FORGET-NO-ACTIVE-CANCEL-CODE", false, false, false, false, false, 0).ConfigureAwait(false);
        object? previousPlugin = InstallPluginForDirectServiceRouteCalls(pluginData);
        try
        {
            var studio = (StudioService)RuntimeHelpers.GetUninitializedObject(typeof(StudioService));
            var pairingStore = new SceneIlluminationWorkerConfigurationStore(pluginData);
            var pair = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }).ConfigureAwait(false);
            var confirmed = (SceneIlluminationWorkerConfirmResponse)await studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = pair.PairingId, WorkerId = pair.WorkerId, WorkerFingerprint = pair.WorkerFingerprint
            }).ConfigureAwait(false);
            if (!confirmed.Paired) throw new InvalidOperationException("No-active cancellation worker pairing was not confirmed.");
            var credentials = pairingStore.Load() ?? throw new InvalidOperationException("Confirmed no-active cancellation credential is unavailable.");
            await using var workerClient = new SceneIlluminationHttpWorkerClient(credentials);
            var video = await CreateSyntheticVideoAsync(tempRoot).ConfigureAwait(false);
            var scene = new SceneIlluminationSelection(0, 1100);
            var frames = await ExtractThreeFramesAsync(video, 125, scene, Path.Combine(tempRoot, "no-active-cancel-frames")).ConfigureAwait(false);
            var submitted = await workerClient.SubmitAsync(
                Manifest("cancel-block-no-active-finalize", "no-active-finalize-idem", scene, frames),
                CancellationToken.None).ConfigureAwait(false);
            await PollForStatusAsync(workerClient, submitted.JobId, "inference", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var terminal = await workerClient.CancelAsync(submitted.JobId, CancellationToken.None).ConfigureAwait(false);
            if (terminal.Status == "cancel_requested")
                terminal = await PollUntilAsync(workerClient, submitted.JobId, "canceled", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (terminal.Status != "canceled") throw new InvalidOperationException("Actual worker did not leave the fixture in a terminal canceled state.");

            var owner = Guid.NewGuid().ToString("N");
            var terminalTask = new SceneIlluminationWorkerTask
            {
                ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                StartMs = scene.StartMs, EndMs = scene.EndMs,
                WorkerJobId = submitted.JobId, Status = "canceled", IdempotencyKey = "no-active-remote-history"
            };
            var job = new SceneIlluminationJob
            {
                Id = Guid.NewGuid().ToString("N"), RequestItemKey = "no-active-cancel-item",
                IdempotencyKey = "no-active-cancel-job", Status = "canceling", CancelRequested = true,
                PreparationLeaseOwner = owner, PreparationLeaseUntil = DateTimeOffset.UtcNow.AddSeconds(45),
                WorkerTasks = new() { terminalTask }
            };
            SceneIlluminationJobStore.BindToPairing(job, credentials);
            var jobs = new SceneIlluminationJobStore(pluginData);
            var jobId = jobs.Create(job).Id;
            SceneIlluminationWorkerConfigResponse? forgotten = null;

            var cancellation = await studio.ReconcileSceneIlluminationCancellationAsync(job, CancellationToken.None,
                beforeFinalStateReload: () =>
                {
                    jobs.ReleasePreparationLease(jobId, owner);
                    forgotten = (SceneIlluminationWorkerConfigResponse)studio.Post(
                        new PostSceneIlluminationWorkerForget { Confirm = true }).GetAwaiter().GetResult();
                }).ConfigureAwait(false);
            if (forgotten?.WorkerRevocationUnconfirmed != true || cancellation.CancellationAcknowledged
                || cancellation.Status != "canceling" || cancellation.ErrorCode != "worker_revocation_unconfirmed")
                throw new InvalidOperationException("Lease release between the no-active snapshot and reload bypassed pairing-gated cancellation finalization.");
            Console.WriteLine("No-active cancellation: preparation lease was released between snapshot and reload; Forget then won, and finalization remained unconfirmed.");
        }
        finally
        {
            SetPluginInstance(previousPlugin);
            await worker.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class BlockAfterAcceptedTransport : ISceneIlluminationWorkerTransport
    {
        private readonly ISceneIlluminationWorkerTransport _inner;
        private readonly TaskCompletionSource<bool> _release;
        public TaskCompletionSource<SceneIlluminationWorkerStatus> Accepted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockAfterAcceptedTransport(ISceneIlluminationWorkerTransport inner, TaskCompletionSource<bool> release)
        {
            _inner = inner;
            _release = release;
        }

        public Task<SceneIlluminationWorkerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
            _inner.GetCapabilitiesAsync(cancellationToken);
        public Task<SceneIlluminationWorkerStatus> SubmitAsync(SceneIlluminationWorkerManifest manifest, CancellationToken cancellationToken) =>
            BlockAsync(_inner.SubmitAsync(manifest, cancellationToken));
        public Task<SceneIlluminationWorkerStatus> SubmitSerializedAsync(string manifestJson, string? expectedManifestDigest, CancellationToken cancellationToken) =>
            BlockAsync(_inner.SubmitSerializedAsync(manifestJson, expectedManifestDigest, cancellationToken));
        public Task<SceneIlluminationWorkerStatus> GetJobAsync(string workerJobId, CancellationToken cancellationToken) =>
            _inner.GetJobAsync(workerJobId, cancellationToken);
        public Task<SceneIlluminationWorkerStatus> CancelAsync(string workerJobId, CancellationToken cancellationToken) =>
            _inner.CancelAsync(workerJobId, cancellationToken);

        private async Task<SceneIlluminationWorkerStatus> BlockAsync(Task<SceneIlluminationWorkerStatus> response)
        {
            var accepted = await response.ConfigureAwait(false);
            Accepted.TrySetResult(accepted);
            await _release.Task.ConfigureAwait(false);
            return accepted;
        }
    }
}