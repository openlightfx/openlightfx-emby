using OpenLightFX.Emby.Studio;

internal static partial class Program
{
    private static async Task RunActualWorkerGpuFenceAdmissionAsync(string statePath, string pluginData,
        SceneIlluminationWorkerCredentials credentials, SceneIlluminationHttpWorkerClient workerClient,
        SceneIlluminationWorkerCapabilities capabilities, SceneIlluminationSelection scene,
        IReadOnlyList<SceneIlluminationWorkerFrame> frames)
    {
        await ConfirmWorkerIdleAdmissionAsync(credentials).ConfigureAwait(false);
        var jobId = Guid.NewGuid().ToString("N");
        var submissionNamespace = Guid.NewGuid().ToString("N");
        var manifest = Manifest("gpu-fenced-unsent", submissionNamespace + "-gpu-fenced-unsent-key", scene, frames);
        var manifestJson = SceneIlluminationHttpWorkerClient.BuildManifestJson(manifest);
        var idempotencyKey = manifest.IdempotencyKey;
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
            StartMs = scene.StartMs, EndMs = scene.EndMs,
            IdempotencyKey = idempotencyKey, ManifestJson = manifestJson,
            WorkerSubmissionNamespace = submissionNamespace, Status = "preparing"
        };
        var job = new SceneIlluminationJob
        {
            Id = jobId, ItemId = "gpu-fenced-integration", RequestItemKey = "gpu-fenced-integration",
            IdempotencyKey = "gpu-fenced-integration-job", WorkerSubmissionNamespace = submissionNamespace,
            Status = "preparing", PlanPrepared = true, ExpectedSubmissionManifestDigest = capabilities.ConfiguredManifestDigest ?? "",
            WorkerTasks = new() { task }
        };
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        var store = new SceneIlluminationJobStore(pluginData);
        store.Create(job);

        // Simulate another local coordinator admitting a playback fence after this process confirmed idle.
        var submitsBeforeFence = ReadCount(statePath, "job-submit-request-count");
        var yielded = await workerClient.YieldGpuAsync(CancellationToken.None).ConfigureAwait(false);
        if (!yielded.Confirmed) throw new InvalidOperationException("Actual worker did not confirm the external GPU fence.");
        var typedRejection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(
            pluginData, credentials, job, task, workerClient, manifestJson, capabilities.ConfiguredManifestDigest,
            () => store.TryMarkWorkerSubmission(job.Id, task, capabilities.ConfiguredManifestDigest),
            markedHere => store.TryDeferWorkerSubmissionForPlayback(job.Id, task, markedHere),
            () =>
            {
                var deferred = store.TryDeferWorkerSubmissionAfterGpuFenced(job.Id, task);
                if (deferred) typedRejection.TrySetResult();
                return deferred;
            }, CancellationToken.None);
        await typedRejection.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var waiting = store.Find(job.Id)!.WorkerTasks.Single();
        if (waiting.Status != "waiting_for_playback" || waiting.WorkerJobId != null
            || waiting.SubmissionAttemptCount != 1 || waiting.DefinitelyUnadmittedSubmissionCount != 1)
            throw new InvalidOperationException("Actual worker gpu_fenced rejection did not persist a unique, definitely-unadmitted wait state.");
        var lookupBeforeResume = await workerClient.LookupJobByManifestAsync(manifestJson,
            capabilities.ConfiguredManifestDigest, CancellationToken.None).ConfigureAwait(false);
        if (!lookupBeforeResume.Supported || lookupBeforeResume.Found)
            throw new InvalidOperationException("gpu_fenced inserted or exposed a receipt before admission.");

        var resumed = await workerClient.ResumeGpuAsync(yielded.FenceGeneration, CancellationToken.None).ConfigureAwait(false);
        var afterResume = await workerClient.GetCapabilitiesAsync(CancellationToken.None).ConfigureAwait(false);
        if (!resumed.Confirmed || afterResume.GpuState != "available"
            || afterResume.GpuFenceGeneration != yielded.FenceGeneration || afterResume.GpuFenceDurable != true
            || !SceneIlluminationPlaybackFence.ConfirmWorkerIdle())
            throw new InvalidOperationException("Worker generation-aware idle confirmation did not release the deferred unsent task.");

        var receipt = await submitted.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        if (receipt == null || string.IsNullOrEmpty(receipt.JobId))
            throw new InvalidOperationException("The explicitly unadmitted task did not resume after confirmed idle.");
        if (!store.TryRecordWorkerSubmissionResponse(job.Id, task, receipt))
            throw new InvalidOperationException("The resumed task receipt was not durably recorded.");
        var completed = await PollUntilAsync(workerClient, receipt.JobId, "completed", TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var lookupAfterResume = await workerClient.LookupJobByManifestAsync(manifestJson,
            capabilities.ConfiguredManifestDigest, CancellationToken.None).ConfigureAwait(false);
        if (completed.Status != "completed" || !lookupAfterResume.Found || lookupAfterResume.Job?.JobId != receipt.JobId
            || ReadCount(statePath, "job-submit-request-count") != submitsBeforeFence + 2)
            throw new InvalidOperationException("The typed pre-admission refusal did not produce exactly one retained receipt after safe retry.");
        Console.WriteLine("GPU fence admission: actual worker returned typed pre-admission rejection without receipt; plugin persisted unsent state and submitted only after durable resume.");
    }
}
