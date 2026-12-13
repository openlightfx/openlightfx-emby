using System.Net;
using System.Runtime.CompilerServices;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;

internal static partial class Program
{
    private static async Task RunCrossGenerationJobRecoveryAsync(string workerSource, string tempRoot)
    {
        var oldState = Path.Combine(tempRoot, "generation-a-state");
        var newState = Path.Combine(tempRoot, "generation-b-state");
        var pluginData = Path.Combine(tempRoot, "generation-plugin-data");
        Directory.CreateDirectory(oldState);
        Directory.CreateDirectory(newState);
        Directory.CreateDirectory(pluginData);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(oldState, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(newState, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var workerA = await WorkerProcess.StartAsync(workerSource, oldState, FindFreeLoopbackPort(),
            "GENERATION-A-BOOTSTRAP-CODE", false, false, false, false, false, 0).ConfigureAwait(false);
        WorkerProcess? workerB = null;
        object? previousPlugin = InstallPluginForDirectServiceRouteCalls(pluginData);
        try
        {
            var studio = (StudioService)RuntimeHelpers.GetUninitializedObject(typeof(StudioService));
            var pairingStore = new SceneIlluminationWorkerConfigurationStore(pluginData);
            var pairA = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = workerA.BaseUrl, BootstrapCode = workerA.BootstrapCode
            }).ConfigureAwait(false);
            var confirmedA = (SceneIlluminationWorkerConfirmResponse)await studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = pairA.PairingId, WorkerId = pairA.WorkerId, WorkerFingerprint = pairA.WorkerFingerprint
            }).ConfigureAwait(false);
            if (!confirmedA.Paired) throw new InvalidOperationException("Generation A worker pairing was not confirmed.");
            var credentialsA = pairingStore.Load() ?? throw new InvalidOperationException("Confirmed generation A credential was not persisted.");
            await using var workerClientA = new SceneIlluminationHttpWorkerClient(credentialsA);
            await ConfirmWorkerIdleAdmissionAsync(credentialsA).ConfigureAwait(false);
            var video = await CreateSyntheticVideoAsync(tempRoot).ConfigureAwait(false);
            var scene = new SceneIlluminationSelection(0, 1100);
            var frames = await ExtractThreeFramesAsync(video, 125, scene, Path.Combine(tempRoot, "generation-a-frames")).ConfigureAwait(false);
            var lostManifest = Manifest("generation-a-lost", "generation-a-lost-idem", scene, frames);
            var lostManifestJson = SceneIlluminationHttpWorkerClient.BuildManifestJson(lostManifest);
            var jobs = new SceneIlluminationJobStore(pluginData);
            var lostTask = MakeTask(scene, "generation-a-lost-task", lostManifestJson, frames);
            var lostJob = MakeJob("generation-a-lost-job", "preparing", lostTask, workerA.ModelManifestDigest);
            SceneIlluminationJobStore.BindToPairing(lostJob, credentialsA);
            jobs.Create(lostJob);

            // The real worker accepts this A submission and commits its job, but the response is dropped.
            File.WriteAllText(Path.Combine(oldState, "control-drop-next-job-response"), "drop after worker acceptance");
            try
            {
                _ = await SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(pluginData, credentialsA,
                    lostJob, lostTask, workerClientA, lostManifestJson, null,
                    () => jobs.TryMarkWorkerSubmission(lostJob.Id, lostTask),
                    markedHere => jobs.TryDeferWorkerSubmissionForPlayback(lostJob.Id, lostTask, markedHere),
                    () => jobs.TryDeferWorkerSubmissionAfterGpuFenced(lostJob.Id, lostTask),
                    CancellationToken.None).ConfigureAwait(false);
                throw new InvalidOperationException("Lost A submission unexpectedly returned a worker receipt.");
            }
            catch (HttpRequestException) { }
            await WaitForFileAsync(Path.Combine(oldState, "job-submit-response-dropped"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var acceptedAJobId = (await File.ReadAllTextAsync(Path.Combine(oldState, "job-submit-response-dropped")).ConfigureAwait(false)).Trim();
            var lostA = jobs.Find(lostJob.Id)!.WorkerTasks.Single();
            if (acceptedAJobId.Length == 0 || lostA.WorkerJobId != null || lostA.Status != "submitting")
                throw new InvalidOperationException("A's accepted-but-response-lost submission was not retained as ambiguous with its original generation.");
            var replayTask = MakeTask(scene, "generation-a-replay-task", lostManifestJson, frames);
            replayTask.Status = "submitting";
            var replayJob = MakeJob("generation-a-replay-job", "preparing", replayTask, workerA.ModelManifestDigest);
            SceneIlluminationJobStore.BindToPairing(replayJob, credentialsA);
            jobs.Create(replayJob);

            // Create a separate known A job and pause its real worker poll across Forget and B pairing.
            var pollManifest = Manifest("generation-a-poll", "generation-a-poll-idem", scene, frames);
            var pollSubmission = await workerClientA.SubmitAsync(pollManifest, CancellationToken.None).ConfigureAwait(false);
            var completedPoll = await PollUntilAsync(workerClientA, pollSubmission.JobId, "completed", TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (completedPoll.Result == null)
                throw new InvalidOperationException("The delayed-poll fixture did not have a genuinely completed worker artifact.");
            var pollTask = MakeTask(scene, "generation-a-poll-task", SceneIlluminationHttpWorkerClient.BuildManifestJson(pollManifest), frames);
            pollTask.WorkerJobId = pollSubmission.JobId;
            pollTask.Status = pollSubmission.Status;
            var pollJob = MakeJob("generation-a-poll-job", "inference", pollTask, workerA.ModelManifestDigest);
            SetValidTestSource(pollJob, video);
            SceneIlluminationJobStore.BindToPairing(pollJob, credentialsA);
            jobs.Create(pollJob);
            var freshPollTask = MakeTask(scene, "generation-a-fresh-poll-task", SceneIlluminationHttpWorkerClient.BuildManifestJson(pollManifest), frames);
            freshPollTask.WorkerJobId = pollSubmission.JobId;
            freshPollTask.Status = "inference";
            var freshPollJob = MakeJob("generation-a-fresh-poll-job", "inference", freshPollTask, workerA.ModelManifestDigest);
            SetValidTestSource(freshPollJob, video);
            SceneIlluminationJobStore.BindToPairing(freshPollJob, credentialsA);
            jobs.Create(freshPollJob);
            File.WriteAllText(Path.Combine(oldState, "control-hold-next-job-get"), "hold");
            var pollRequest = studio.RefreshSceneIlluminationJobAsync(pollJob, CancellationToken.None);
            await WaitForFileAsync(Path.Combine(oldState, "job-get-waiting"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            // Forget and response loss do not remotely revoke/fence A; status remains explicit across reload.
            _ = await studio.Post(new PostSceneIlluminationWorkerForget { Confirm = true }).ConfigureAwait(false);
            var refreshed = (SceneIlluminationWorkerConfigResponse)await studio.Get(new GetSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (!refreshed.WorkerRevocationUnconfirmed || refreshed.ErrorCode != "worker_revocation_unconfirmed")
                throw new InvalidOperationException("Forget warning was not visible while the A poll was delayed.");
            workerB = await WorkerProcess.StartAsync(workerSource, newState, FindFreeLoopbackPort(),
                "GENERATION-B-BOOTSTRAP-CODE", false, false, false, false, false, 0).ConfigureAwait(false);
            var pairB = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = workerB.BaseUrl, BootstrapCode = workerB.BootstrapCode
            }).ConfigureAwait(false);
            var confirmedB = (SceneIlluminationWorkerConfirmResponse)await studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = pairB.PairingId, WorkerId = pairB.WorkerId, WorkerFingerprint = pairB.WorkerFingerprint
            }).ConfigureAwait(false);
            if (!confirmedB.Paired || pairB.WorkerId == pairA.WorkerId)
                throw new InvalidOperationException("Replacement worker B did not establish a distinct pairing generation.");
            await ConfirmWorkerIdleAdmissionAsync(pairingStore.LoadForGpuOperations()
                ?? throw new InvalidOperationException("Replacement worker B credential was not available for idle admission.")).ConfigureAwait(false);

            var freshPollAfterB = await studio.RefreshSceneIlluminationJobAsync(freshPollJob, CancellationToken.None).ConfigureAwait(false);
            if (freshPollAfterB.ErrorCode != "worker_pairing_mismatch" || freshPollAfterB.Status != "failed")
                throw new InvalidOperationException("A fresh A poll after B pairing was not rejected by pairing generation.");

            _ = await studio.Get(new GetSceneIllumination { JobId = replayJob.Id }).ConfigureAwait(false);
            var replayAfterB = await WaitForJobStatusAsync(jobs, replayJob.Id, "failed", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (replayAfterB.ErrorCode != "worker_pairing_mismatch")
                throw new InvalidOperationException("Preparation recovery rebound an ambiguous A manifest to B instead of rejecting its generation.");

            File.WriteAllText(Path.Combine(oldState, "release-job-get"), "release");
            var pollAfterForget = await pollRequest.ConfigureAwait(false);
            var pollResponse = SceneIlluminationResultResponse.From(pollAfterForget, revisionsCurrent: true);
            if (pollAfterForget.ErrorCode != "worker_pairing_mismatch"
                || pollResponse.Available || pollResponse.Result != null || pollAfterForget.Status == "completed"
                || pollAfterForget.WorkerTasks.Single().DraftJson != null || pollAfterForget.WorkerTasks.Single().ResultJson != null)
                throw new InvalidOperationException("Delayed completed A poll did not report pairing change and suppress its artifact after Forget.");

            // Cancellation of ambiguous A work must not replay its manifest or cancel an unrelated B job.
            var cancelA = (SceneIlluminationResponse)await studio.Delete(new DeleteSceneIllumination { JobId = lostJob.Id }).ConfigureAwait(false);
            if (cancelA.Job.Status != "canceling" || cancelA.Job.CancellationAcknowledged
                || cancelA.Job.ErrorCode != "worker_pairing_mismatch")
                throw new InvalidOperationException("A cancellation was acknowledged or rebound to B after replacement pairing.");
            var bSubmitCount = ReadCount(newState, "job-submit-request-count");
            var bCancelCount = ReadCount(newState, "job-cancel-request-count");
            var bGetCount = ReadCount(newState, "job-get-request-count");
            if (bSubmitCount != 0 || bCancelCount != 0 || bGetCount != 0)
                throw new InvalidOperationException($"Cross-generation recovery contacted B's jobs API (submit={bSubmitCount}, cancel={bCancelCount}, get={bGetCount}).");
            var afterPairStatus = (SceneIlluminationWorkerConfigResponse)await studio.Get(new GetSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (!afterPairStatus.WorkerRevocationUnconfirmed)
                throw new InvalidOperationException("Pairing B cleared the persistent unconfirmed A revocation warning.");
            Console.WriteLine("Job generations: lost accepted A submission was not replayed to B, B cancellation was not mistaken for A, a fresh A poll after B was rejected, and a delayed completed A artifact was withheld after forget.");

            var revokeB = (SceneIlluminationWorkerConfigResponse)await studio.Delete(new DeleteSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (revokeB.Paired || !revokeB.WorkerRevocationUnconfirmed)
                throw new InvalidOperationException("B cleanup did not preserve the separate A revocation warning.");
        }
        finally
        {
            SetPluginInstance(previousPlugin);
            if (workerB != null) await workerB.DisposeAsync().ConfigureAwait(false);
            await workerA.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void SetValidTestSource(SceneIlluminationJob job, string sourcePath)
    {
        var source = new FileInfo(sourcePath);
        job.SourcePath = source.FullName;
        job.SourceSize = source.Length;
        job.SourceMtimeUtc = source.LastWriteTimeUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        job.DurationMs = 2200;
        job.TrackId = "generation-test-track";
        job.TrackRevision = "generation-test-track-revision";
        job.Layout = "LAYOUT_2_0";
        job.SourceRevision = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        job.ExpectedBoundaryRevision = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
        job.SelectedScenes = new() { new SceneIlluminationSelection(0, 1100) };
        job.PlannedScenes = new() { new SceneIlluminationSelection(0, 1100) };
    }

    private static SceneIlluminationWorkerTask MakeTask(SceneIlluminationSelection scene, string idempotencyKey,
        string manifestJson, IReadOnlyList<SceneIlluminationWorkerFrame> frames) => new()
    {
        ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
        StartMs = scene.StartMs, EndMs = scene.EndMs,
        IdempotencyKey = idempotencyKey, ManifestJson = manifestJson, Status = "preparing",
        InputTimestampsMs = frames.Select(frame => frame.TimestampMs).ToList(),
        InputSizes = frames.Select(frame => SceneRepresentativeWindowSelector.ReadPngDimensions(frame.Data)).ToList()
    };

    private static SceneIlluminationJob MakeJob(string idempotencyKey, string status,
        SceneIlluminationWorkerTask task, string modelDigest) => new()
    {
        Id = Guid.NewGuid().ToString("N"), ItemId = "generation-test-item", RequestItemKey = "generation-test-item",
        IdempotencyKey = idempotencyKey, Status = status, PlanPrepared = true,
        SelectedScenes = new() { new SceneIlluminationSelection(task.ParentSceneStartMs, task.ParentSceneEndMs) },
        PlannedScenes = new() { new SceneIlluminationSelection(task.ParentSceneStartMs, task.ParentSceneEndMs) },
        ExpectedModelManifestDigest = modelDigest,
        WorkerTasks = new() { task }
    };

    private static async Task<SceneIlluminationJob> WaitForJobStatusAsync(SceneIlluminationJobStore store, string id,
        string status, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        SceneIlluminationJob? job;
        do
        {
            job = store.Find(id);
            if (job?.Status == status) return job;
            await Task.Delay(20).ConfigureAwait(false);
        } while (DateTime.UtcNow < deadline);
        throw new TimeoutException($"Scene job did not reach {status}; last status was {job?.Status ?? "missing"}.");
    }

    private static int ReadCount(string statePath, string filename)
    {
        var path = Path.Combine(statePath, filename);
        return File.Exists(path) ? int.Parse(File.ReadAllText(path), System.Globalization.CultureInfo.InvariantCulture) : 0;
    }
}
