using System.Runtime.CompilerServices;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;

internal static partial class Program
{
    private static async Task RunBackgroundPreparationFinalizationRaceAsync(string workerSource, string tempRoot)
    {
        var statePath = Path.Combine(tempRoot, "background-cancel-forget-worker-state");
        var pluginData = Path.Combine(tempRoot, "background-cancel-forget-plugin-data");
        Directory.CreateDirectory(statePath);
        Directory.CreateDirectory(pluginData);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(statePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var worker = await WorkerProcess.StartAsync(workerSource, statePath, FindFreeLoopbackPort(),
            "BACKGROUND-CANCEL-FORGET-CODE", false, false, false, false, false, 0).ConfigureAwait(false);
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
            if (!confirmed.Paired) throw new InvalidOperationException("Background-cancellation worker pairing was not confirmed.");
            var credentials = pairingStore.Load() ?? throw new InvalidOperationException("Confirmed background-cancellation credential is unavailable.");
            var video = await CreateSyntheticVideoAsync(tempRoot).ConfigureAwait(false);
            await RunExpiredObservationAfterLeaseExpiryAsync(studio, credentials, pluginData, statePath, video, tempRoot).ConfigureAwait(false);
            await using var workerClient = new SceneIlluminationHttpWorkerClient(credentials);
            var scene = new SceneIlluminationSelection(0, 1100);
            var frames = await ExtractThreeFramesAsync(video, 125, scene, Path.Combine(tempRoot, "background-cancel-forget-frames")).ConfigureAwait(false);
            await RunConcurrentCancellationFinalizersAsync(studio, workerClient, credentials, pluginData, scene, frames).ConfigureAwait(false);
            await RunDelayedReceiptFailureAfterTerminalCancellationAsync(studio, workerClient, credentials, pluginData,
                statePath, scene, frames).ConfigureAwait(false);
            await RunDelayedRefreshMissingReceiptAfterTerminalFailureAsync(studio, credentials, pluginData,
                statePath, worker.ModelManifestDigest, scene, frames).ConfigureAwait(false);
            await RunLateWorkerNotReadyAfterDeleteAsync(studio, workerClient, credentials, pluginData, statePath,
                scene, frames).ConfigureAwait(false);
            var submission = await workerClient.SubmitAsync(
                Manifest("cancel-block-background-forget", "background-cancel-forget-idem", scene, frames),
                CancellationToken.None).ConfigureAwait(false);
            await PollForStatusAsync(workerClient, submission.JobId, "inference", TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            var owner = Guid.NewGuid().ToString("N");
            var task = new SceneIlluminationWorkerTask
            {
                ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                StartMs = scene.StartMs, EndMs = scene.EndMs,
                WorkerJobId = submission.JobId, Status = "inference", IdempotencyKey = "background-cancel-forget-task"
            };
            var job = new SceneIlluminationJob
            {
                Id = Guid.NewGuid().ToString("N"), RequestItemKey = "background-cancel-forget-item",
                IdempotencyKey = "background-cancel-forget-job", Status = "preparing",
                PreparationLeaseOwner = owner, PreparationLeaseUntil = DateTimeOffset.UtcNow.AddSeconds(45),
                WorkerTasks = new() { task }
            };
            SceneIlluminationJobStore.BindToPairing(job, credentials);
            var jobs = new SceneIlluminationJobStore(pluginData);
            jobs.Create(job);

            File.WriteAllText(Path.Combine(statePath, "control-hold-next-capabilities"), "hold");
            File.WriteAllText(Path.Combine(statePath, "control-hold-next-job-cancel-response"), "hold");
            var preparation = studio.PrepareAndSubmitSceneIlluminationAsync(job, owner, CancellationToken.None);
            await WaitForFileAsync(Path.Combine(statePath, "capabilities-waiting"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var cancellation = studio.Delete(new DeleteSceneIllumination { JobId = job.Id });
            await WaitForFileAsync(Path.Combine(statePath, "job-cancel-response-waiting"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var forget = studio.Post(new PostSceneIlluminationWorkerForget { Confirm = true });
            if (forget.IsCompleted)
                throw new InvalidOperationException("Forget completed while background preparation held the known-job cancel admission/response gate.");

            // Confirm the actual worker cancellation has reached its terminal receipt before releasing the POST response.
            _ = await PollUntilAsync(workerClient, submission.JobId, "canceled", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            File.WriteAllText(Path.Combine(statePath, "release-job-cancel-response"), "release");
            var deleted = (SceneIlluminationResponse)await cancellation.ConfigureAwait(false);
            var forgotten = (SceneIlluminationWorkerConfigResponse)await forget.ConfigureAwait(false);
            File.WriteAllText(Path.Combine(statePath, "control-not-ready-capabilities-response"), "not ready");
            File.WriteAllText(Path.Combine(statePath, "release-capabilities"), "release");
            var prepared = await preparation.ConfigureAwait(false);
            var lateFailure = StudioService.FailSceneIlluminationJobForPreparation(jobs, job.Id, owner,
                "worker_not_ready", "Late worker readiness failure after DELETE.");
            jobs.ReleasePreparationLease(job.Id, owner);
            var afterForgetGet = (SceneIlluminationResponse)await studio.Get(new GetSceneIllumination { JobId = job.Id }).ConfigureAwait(false);
            if (!forgotten.WorkerRevocationUnconfirmed || deleted.Job.CancellationAcknowledged || prepared.CancellationAcknowledged
                || prepared.Status != "canceling" || lateFailure.Status != "canceling" || !lateFailure.CancelRequested
                || lateFailure.CancellationAcknowledged || afterForgetGet.Job.CancellationAcknowledged
                || afterForgetGet.Job.ErrorCode != "worker_credential_unavailable"
                || jobs.Find(job.Id)!.WorkerTasks.Single().Status != "canceled")
                throw new InvalidOperationException($"Late worker readiness failure cleared DELETE cancellation or GET falsely acknowledged after local credential removal. forgotten={forgotten.WorkerRevocationUnconfirmed}, deletedAck={deleted.Job.CancellationAcknowledged}, preparedStatus={prepared.Status}, preparedAck={prepared.CancellationAcknowledged}, lateStatus={lateFailure.Status}, lateCancel={lateFailure.CancelRequested}, lateAck={lateFailure.CancellationAcknowledged}, getAck={afterForgetGet.Job.CancellationAcknowledged}, getError={afterForgetGet.Job.ErrorCode}, task={jobs.Find(job.Id)!.WorkerTasks.Single().Status}.");
            Console.WriteLine("Background preparation: delayed not-ready capability response after DELETE did not clear cancellation; GET kept cancellation unconfirmed after local credential removal.");
        }
        finally
        {
            var release = Path.Combine(statePath, "release-job-cancel-response");
            if (!File.Exists(release)) File.WriteAllText(release, "cleanup release");
            var releaseCapabilities = Path.Combine(statePath, "release-capabilities");
            if (!File.Exists(releaseCapabilities)) File.WriteAllText(releaseCapabilities, "cleanup release");
            SetPluginInstance(previousPlugin);
            await worker.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task RunConcurrentCancellationFinalizersAsync(StudioService studio,
        SceneIlluminationHttpWorkerClient workerClient, SceneIlluminationWorkerCredentials credentials,
        string pluginData, SceneIlluminationSelection scene, IReadOnlyList<SceneIlluminationWorkerFrame> frames)
    {
        var submitted = await workerClient.SubmitAsync(Manifest("cancel-block-concurrent-finalizer", "concurrent-finalizer-idem", scene, frames),
            CancellationToken.None).ConfigureAwait(false);
        await PollForStatusAsync(workerClient, submitted.JobId, "inference", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var canceled = await workerClient.CancelAsync(submitted.JobId, CancellationToken.None).ConfigureAwait(false);
        if (canceled.Status == "cancel_requested")
            canceled = await PollUntilAsync(workerClient, submitted.JobId, "canceled", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (canceled.Status != "canceled") throw new InvalidOperationException("Actual worker did not acknowledge the finalizer fixture cancellation.");
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), RequestItemKey = "concurrent-finalizer-item",
            IdempotencyKey = "concurrent-finalizer-job", Status = "canceling", CancelRequested = true,
            CancellationAcknowledged = false,
            WorkerTasks = new() { new SceneIlluminationWorkerTask
            {
                ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                StartMs = scene.StartMs, EndMs = scene.EndMs, WorkerJobId = submitted.JobId,
                Status = "canceled", Cursor = canceled.Cursor, IdempotencyKey = "concurrent-finalizer-task"
            } }
        };
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        var store = new SceneIlluminationJobStore(pluginData);
        var saved = store.Create(job);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<SceneIlluminationJob> Reconcile()
        {
            await start.Task.ConfigureAwait(false);
            return await studio.ReconcileSceneIlluminationCancellationAsync(store.Find(saved.Id)!, CancellationToken.None)
                .ConfigureAwait(false);
        }
        var first = Task.Run(Reconcile);
        var second = Task.Run(Reconcile);
        start.SetResult();
        var results = await Task.WhenAll(first, second).ConfigureAwait(false);
        var final = store.Find(saved.Id)!;
        if (results.Any(result => result.Status != "canceled" || !result.CancellationAcknowledged)
            || final.Status != "canceled" || !final.CancellationAcknowledged || final.CancelRequested
            || final.WorkerTasks.Single().Status != "canceled")
            throw new InvalidOperationException("Concurrent cancellation finalizers regressed an acknowledged terminal worker cancellation.");
        Console.WriteLine("Concurrent finalizers: parallel plugin reconciliation against an actual-worker canceled receipt preserved terminal acknowledgment.");

        var activeA = await workerClient.SubmitAsync(Manifest("cancel-block-late-failure-active-a", "late-failure-active-a-idem", scene, frames),
            CancellationToken.None).ConfigureAwait(false);
        var activeB = await workerClient.SubmitAsync(Manifest("cancel-block-late-failure-active-b", "late-failure-active-b-idem", scene, frames),
            CancellationToken.None).ConfigureAwait(false);
        await PollForStatusAsync(workerClient, activeA.JobId, "inference", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (!SceneIlluminationJobStore.IsWorkerActiveStatus(activeB.Status))
            throw new InvalidOperationException("Late-failure companion worker task is not active or queued.");
        var canceledA = await workerClient.CancelAsync(activeA.JobId, CancellationToken.None).ConfigureAwait(false);
        if (canceledA.Status == "cancel_requested")
            canceledA = await PollUntilAsync(workerClient, activeA.JobId, "canceled", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (!SceneIlluminationJobStore.IsWorkerActiveStatus(activeB.Status))
            throw new InvalidOperationException("Late-failure companion worker task is not active.");
        var owner = Guid.NewGuid().ToString("N");
        var lateFailureJob = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), RequestItemKey = "late-failure-active-item",
            IdempotencyKey = "late-failure-active-job", Status = "canceling", CancelRequested = true,
            PreparationLeaseOwner = owner, PreparationLeaseUntil = DateTimeOffset.UtcNow.AddSeconds(45),
            WorkerTasks = new()
            {
                new SceneIlluminationWorkerTask { ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                    StartMs = scene.StartMs, EndMs = scene.EndMs, WorkerJobId = activeA.JobId,
                    Status = "canceled", Cursor = canceledA.Cursor, IdempotencyKey = "late-failure-active-task-a" },
                new SceneIlluminationWorkerTask { ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                    StartMs = scene.StartMs, EndMs = scene.EndMs, WorkerJobId = activeB.JobId,
                    Status = activeB.Status, Cursor = activeB.Cursor, IdempotencyKey = "late-failure-active-task-b" }
            }
        };
        SceneIlluminationJobStore.BindToPairing(lateFailureJob, credentials);
        var lateFailureSaved = store.Create(lateFailureJob);
        var lateFailure = StudioService.FailSceneIlluminationJobForPreparation(store, lateFailureSaved.Id, owner,
            "worker_not_ready", "Late readiness result while a different worker task remains active.");
        if (lateFailure.Status != "canceling" || !lateFailure.CancelRequested || lateFailure.CancellationAcknowledged
            || lateFailure.WorkerTasks.Single(task => task.WorkerJobId == activeB.JobId).Status != activeB.Status)
            throw new InvalidOperationException("Late preparation failure cleared cancellation or altered the other active worker task.");
        var cancelB = await workerClient.CancelAsync(activeB.JobId, CancellationToken.None).ConfigureAwait(false);
        if (cancelB.Status == "cancel_requested")
            _ = await PollUntilAsync(workerClient, activeB.JobId, "canceled", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Console.WriteLine("Late preparation failure: actual-worker second task remained active; failure retained canceling state and did not acknowledge early.");
    }

    private static async Task RunDelayedReceiptFailureAfterTerminalCancellationAsync(StudioService studio,
        SceneIlluminationHttpWorkerClient workerClient, SceneIlluminationWorkerCredentials credentials,
        string pluginData, string statePath, SceneIlluminationSelection scene,
        IReadOnlyList<SceneIlluminationWorkerFrame> frames)
    {
        var manifest = Manifest("cancel-block-delayed-receipt", "delayed-receipt-idem", scene, frames);
        var accepted = await workerClient.SubmitAsync(manifest, CancellationToken.None).ConfigureAwait(false);
        await PollForStatusAsync(workerClient, accepted.JobId, "inference", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
            StartMs = scene.StartMs, EndMs = scene.EndMs, Status = "submitting",
            IdempotencyKey = manifest.IdempotencyKey, ManifestJson = SceneIlluminationHttpWorkerClient.BuildManifestJson(manifest)
        };
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), RequestItemKey = "delayed-receipt-item",
            IdempotencyKey = "delayed-receipt-job", Status = "canceling", CancelRequested = true,
            WorkerTasks = new() { task }
        };
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        var store = new SceneIlluminationJobStore(pluginData);
        var saved = store.Create(job);
        File.WriteAllText(Path.Combine(statePath, "control-hold-next-job-lookup-response"), "hold");
        var delayed = Task.Run(() => studio.ReconcileSceneIlluminationCancellationAsync(saved, CancellationToken.None));
        await WaitForFileAsync(Path.Combine(statePath, "job-lookup-response-waiting"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var concurrent = await studio.ReconcileSceneIlluminationCancellationAsync(store.Find(saved.Id)!, CancellationToken.None)
            .ConfigureAwait(false);
        if (!concurrent.CancellationAcknowledged)
        {
            _ = await PollUntilAsync(workerClient, accepted.JobId, "canceled", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            concurrent = await studio.ReconcileSceneIlluminationCancellationAsync(store.Find(saved.Id)!, CancellationToken.None)
                .ConfigureAwait(false);
        }
        if (concurrent.Status != "canceled" || !concurrent.CancellationAcknowledged || concurrent.CancelRequested)
            throw new InvalidOperationException($"Second reconciliation did not acknowledge the actual worker cancellation while the first receipt lookup was paused (status={concurrent.Status}, ack={concurrent.CancellationAcknowledged}, error={concurrent.ErrorCode}, message={concurrent.Message}, task={store.Find(saved.Id)!.WorkerTasks.Single().Status}).");
        File.WriteAllText(Path.Combine(statePath, "control-fail-next-job-lookup-response"), "transient failure after delayed reconciliation");
        File.WriteAllText(Path.Combine(statePath, "release-job-lookup-response"), "release");
        var delayedResult = await delayed.ConfigureAwait(false);
        var final = store.Find(saved.Id)!;
        if (delayedResult.Status != "canceled" || !delayedResult.CancellationAcknowledged
            || final.Status != "canceled" || !final.CancellationAcknowledged || final.CancelRequested)
            throw new InvalidOperationException("Late ambiguous-receipt persistence/error handling reopened an acknowledged cancellation.");
        Console.WriteLine("Delayed receipt failure: lookup returned 503 after concurrent actual-worker cancellation acknowledgment; error handling preserved terminal state.");
    }

    private static StudioService CreatePreparationStudio(string ffmpegPath)
    {
        var service = (PreparationRevisionStubStudioService)RuntimeHelpers.GetUninitializedObject(typeof(PreparationRevisionStubStudioService));
        service.EncoderPath = ffmpegPath;
        return service;
    }

    private static async Task RunDelayedRefreshMissingReceiptAfterTerminalFailureAsync(StudioService studio,
        SceneIlluminationWorkerCredentials credentials, string pluginData, string statePath, string modelManifestDigest,
        SceneIlluminationSelection scene, IReadOnlyList<SceneIlluminationWorkerFrame> frames)
    {
        var manifest = Manifest("missing-terminal-receipt", "missing-terminal-receipt-idem", scene, frames);
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), RequestItemKey = "missing-terminal-receipt-item",
            IdempotencyKey = "missing-terminal-receipt-job", Status = "inference", ErrorCode = "",
            Message = "This delayed refresh begins from a nonterminal job.", ExpectedModelManifestDigest = modelManifestDigest,
            WorkerTasks = new() { new SceneIlluminationWorkerTask
            {
                ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                StartMs = scene.StartMs, EndMs = scene.EndMs, WorkerJobId = Guid.NewGuid().ToString(),
                Status = "completed", ExpectedManifestDigest = modelManifestDigest,
                ManifestJson = SceneIlluminationHttpWorkerClient.BuildManifestJson(manifest)
            } }
        };
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        var store = new SceneIlluminationJobStore(pluginData);
        var saved = store.Create(job);
        foreach (var marker in new[]
        {
            "job-lookup-response-waiting", "release-job-lookup-response", "job-lookup-response-hold-timeout",
            "control-fail-next-job-lookup-response", "job-lookup-response-failed", "control-hold-next-job-lookup-response"
        })
            File.Delete(Path.Combine(statePath, marker));
        File.WriteAllText(Path.Combine(statePath, "control-hold-next-job-lookup-response"), "hold");
        var refresh = studio.RefreshSceneIlluminationJobAsync(saved, CancellationToken.None);
        await WaitForFileAsync(Path.Combine(statePath, "job-lookup-response-waiting"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        store.Update(saved.Id, value =>
        {
            value.Status = "failed";
            value.ErrorCode = "worker_inference_failed";
            value.Message = "A concurrent refresh committed the terminal failed task.";
            value.WorkerTasks.Single().Status = "failed";
        });
        File.WriteAllText(Path.Combine(statePath, "release-job-lookup-response"), "release");
        var delayedResult = await refresh.ConfigureAwait(false);
        var final = store.Find(saved.Id)!;
        if (delayedResult.Status != "failed" || final.Status != "failed"
            || final.ErrorCode != "worker_inference_failed" || final.WorkerTasks.Single().Status != "failed")
            throw new InvalidOperationException("Delayed missing-receipt refresh reopened an already terminal failed job.");
        Console.WriteLine("Delayed missing receipt: after a concurrent terminal worker failure, stale lookup unconfirmed handling preserved failed state.");
    }

    private static async Task RunExpiredObservationAfterLeaseExpiryAsync(StudioService studio,
        SceneIlluminationWorkerCredentials credentials, string pluginData, string statePath,
        string videoPath, string tempRoot)
    {
        var jobs = new SceneIlluminationJobStore(pluginData);
        var owner = Guid.NewGuid().ToString("N");
        var scene = new SceneIlluminationSelection(0, 1000);
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), RequestItemKey = "expired-observation-item",
            IdempotencyKey = "expired-observation-job", Status = "preparing", ErrorCode = "",
            SourcePath = videoPath, DurationMs = scene.EndMs, SelectedScenes = new() { scene }, PreparationLeaseOwner = owner,
            PreparationLeaseUntil = DateTimeOffset.UtcNow.AddSeconds(45)
        };
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        var created = jobs.Create(job);
        var observationStarted = Path.Combine(tempRoot, "actual-observation-started");
        var releaseObservation = Path.Combine(tempRoot, "release-actual-observation");
        var ffmpegGate = Path.Combine(tempRoot, "ffmpeg-observation-gate.sh");
        File.WriteAllText(ffmpegGate, $"#!/bin/sh\ntouch '{observationStarted}'\nwhile [ ! -f '{releaseObservation}' ]; do sleep 0.01; done\nexec ffmpeg \"$@\"\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(ffmpegGate, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var postsBeforePreparation = ReadCount(statePath, "job-submit-request-count");
        var preparationStudio = CreatePreparationStudio(ffmpegGate);
        var preparation = preparationStudio.PrepareAndSubmitSceneIlluminationAsync(created, owner, CancellationToken.None);
        try { await WaitForFileAsync(observationStarted, TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            var early = await preparation.ConfigureAwait(false);
            throw new InvalidOperationException($"Preparation did not reach actual observation (status={early.Status}, error={early.ErrorCode}, message={early.Message}).");
        }

        jobs.Update(created.Id, value => value.PreparationLeaseUntil = DateTimeOffset.UtcNow.AddSeconds(-1));
        var cancelRequested = jobs.RequestCancel(created.Id)!;
        var acknowledged = await studio.ReconcileSceneIlluminationCancellationAsync(cancelRequested, CancellationToken.None)
            .ConfigureAwait(false);
        if (acknowledged.Status != "canceled" || !acknowledged.CancellationAcknowledged)
            throw new InvalidOperationException("Expired preparation lease did not reconcile local cancellation before observation release.");
        var cursorAfterCancellation = jobs.Find(created.Id)!.EventCursor;

        File.WriteAllText(releaseObservation, "release");
        var prepared = await preparation.ConfigureAwait(false);
        if (prepared.Status != "canceled" || !prepared.CancellationAcknowledged
            || ReadCount(statePath, "job-submit-request-count") != postsBeforePreparation)
            throw new InvalidOperationException("Actual preparation flow submitted work or changed the acknowledged cancellation after its paused observation resumed.");
        var final = jobs.Find(created.Id)!;
        if (final.Status != "canceled" || !final.CancellationAcknowledged || final.CancelRequested
            || final.PlanPrepared || final.PlannedScenes.Count != 0 || final.WorkerTasks.Count != 0
            || final.EventCursor != cursorAfterCancellation)
            throw new InvalidOperationException("Stale observation changed a canceled job or wrote planning state after lease release.");
        Console.WriteLine("Expired observation: gated real ffmpeg observation, lease expiry, DELETE acknowledgment, and release left the canceled plan untouched.");
    }

    private static async Task RunLateWorkerNotReadyAfterDeleteAsync(StudioService studio,
        SceneIlluminationHttpWorkerClient workerClient, SceneIlluminationWorkerCredentials credentials,
        string pluginData, string statePath, SceneIlluminationSelection scene, IReadOnlyList<SceneIlluminationWorkerFrame> frames)
    {
        var activeA = await workerClient.SubmitAsync(Manifest("cancel-block-late-ready-a", "late-ready-a-idem", scene, frames),
            CancellationToken.None).ConfigureAwait(false);
        var activeB = await workerClient.SubmitAsync(Manifest("cancel-block-late-ready-b", "late-ready-b-idem", scene, frames),
            CancellationToken.None).ConfigureAwait(false);
        await PollForStatusAsync(workerClient, activeA.JobId, "inference", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (!SceneIlluminationJobStore.IsWorkerActiveStatus(activeB.Status))
            throw new InvalidOperationException($"Second fixture task was not active or queued for cancellation (status={activeB.Status}).");
        var owner = Guid.NewGuid().ToString("N");
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), RequestItemKey = "late-worker-not-ready-item",
            IdempotencyKey = "late-worker-not-ready-job", Status = "preparing", ErrorCode = "pending-cancel-fence",
            PlanPrepared = true, SelectedScenes = new() { scene }, PlannedScenes = new() { scene },
            PreparationLeaseOwner = owner, PreparationLeaseUntil = DateTimeOffset.UtcNow.AddSeconds(45),
            WorkerTasks = new()
            {
                new SceneIlluminationWorkerTask
                {
                    ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                    StartMs = scene.StartMs, EndMs = scene.EndMs, WorkerJobId = activeA.JobId,
                    Status = "inference", IdempotencyKey = "late-ready-task-a"
                },
                new SceneIlluminationWorkerTask
                {
                    ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                    StartMs = scene.StartMs, EndMs = scene.EndMs, WorkerJobId = activeB.JobId,
                    Status = activeB.Status, IdempotencyKey = "late-ready-task-b"
                },
                new SceneIlluminationWorkerTask
                {
                    ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
                    StartMs = scene.StartMs, EndMs = scene.EndMs, Status = "preparing",
                    IdempotencyKey = "late-ready-unsubmitted-task"
                }
            }
        };
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        var jobs = new SceneIlluminationJobStore(pluginData);
        var jobId = jobs.Create(job).Id;
        var postsBeforePreparation = ReadCount(statePath, "job-submit-request-count");
        File.WriteAllText(Path.Combine(statePath, "control-hold-next-capabilities"), "hold");
        File.WriteAllText(Path.Combine(statePath, "control-not-ready-capabilities-response"), "not ready");
        var preparation = studio.PrepareAndSubmitSceneIlluminationAsync(job, owner, CancellationToken.None);
        await WaitForFileAsync(Path.Combine(statePath, "capabilities-waiting"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        File.WriteAllText(Path.Combine(statePath, "control-hold-next-job-cancel-response"), "hold");
        var deletionTask = studio.Delete(new DeleteSceneIllumination { JobId = jobId });
        await WaitForFileAsync(Path.Combine(statePath, "job-cancel-response-waiting"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var companionBeforeReadinessRelease = await workerClient.GetJobAsync(activeB.JobId, CancellationToken.None).ConfigureAwait(false);
        if (!SceneIlluminationJobStore.IsWorkerActiveStatus(companionBeforeReadinessRelease.Status))
            throw new InvalidOperationException("Companion worker task was not actually active while DELETE held the first cancel response.");

        File.WriteAllText(Path.Combine(statePath, "release-capabilities"), "release");
        var prepared = await preparation.ConfigureAwait(false);
        var companionWhilePreparingReturned = await workerClient.GetJobAsync(activeB.JobId, CancellationToken.None).ConfigureAwait(false);
        var afterPreparation = jobs.Find(jobId)!;
        if (prepared.Status != "canceling" || !prepared.CancelRequested || prepared.CancellationAcknowledged
            || !SceneIlluminationJobStore.IsWorkerActiveStatus(companionWhilePreparingReturned.Status)
            || afterPreparation.Status != "canceling" || !afterPreparation.CancelRequested || afterPreparation.CancellationAcknowledged
            || ReadCount(statePath, "job-submit-request-count") != postsBeforePreparation)
            throw new InvalidOperationException("Capability release during DELETE did not preserve pending cancellation while the companion remained active, or submitted new work.");

        File.WriteAllText(Path.Combine(statePath, "release-job-cancel-response"), "release");
        var deletion = (SceneIlluminationResponse)await deletionTask.ConfigureAwait(false);
        _ = await PollUntilAsync(workerClient, activeA.JobId, "canceled", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        _ = await PollUntilAsync(workerClient, activeB.JobId, "canceled", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        jobs.ReleasePreparationLease(jobId, owner);
        var reconciledResponse = await studio.ReconcileSceneIlluminationCancellationAsync(jobs.Find(jobId)!, CancellationToken.None)
            .ConfigureAwait(false);
        var reconciled = jobs.Find(jobId)!;
        if (deletion.Job.Status != "canceling" || deletion.Job.CancellationAcknowledged
            || reconciledResponse.Status != "canceled" || !reconciledResponse.CancellationAcknowledged
            || reconciled.CancelRequested || !reconciled.CancellationAcknowledged
            || reconciled.WorkerTasks.Single(task => task.WorkerJobId == activeB.JobId).Status != "canceled")
            throw new InvalidOperationException($"Cancellation after the live-companion preparation failure did not preserve the terminal acknowledgment (delete={deletion.Job.Status}/{deletion.Job.CancellationAcknowledged}, saved={reconciled.Status}/{reconciled.CancellationAcknowledged}/{reconciled.CancelRequested}, tasks={string.Join(',', reconciled.WorkerTasks.Select(task => task.Status))}).");
        Console.WriteLine("Delayed readiness: capabilities were released during DELETE while the companion remained active; preparation made no POST and cancellation stayed pending until reconciliation (backend=DETERMINISTIC_MOCK_NOT_LIMO).");
    }
}

internal sealed class PreparationRevisionStubStudioService : StudioService
{
    public PreparationRevisionStubStudioService()
        : base(null!, null!, null!, null!, null!, null!, null!) { }

    public string EncoderPath { get; set; } = "";
    internal override string? FfmpegPath() => EncoderPath;

    internal override bool IsSceneIlluminationRevisionCurrent(SceneIlluminationJob job,
        SceneIlluminationSelection scene, long runtimeMs, out SceneBoundarySnapshot? currentSnapshot)
    {
        currentSnapshot = new SceneBoundarySnapshot(runtimeMs, Array.Empty<long>());
        return true;
    }

    internal override bool IsSceneIlluminationRevisionCurrent(SceneIlluminationJob job,
        SceneIlluminationSelection scene, long runtimeMs) => true;
}

