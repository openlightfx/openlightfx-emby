using System.Net;
using System.Runtime.CompilerServices;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;

internal static partial class Program
{
    private static async Task RunReceiptLookupEvictionRecoveryAsync(string workerSource, string tempRoot)
    {
        var statePath = Path.Combine(tempRoot, "receipt-lookup-eviction-state");
        var pluginData = Path.Combine(tempRoot, "receipt-lookup-eviction-plugin-data");
        Directory.CreateDirectory(statePath);
        Directory.CreateDirectory(pluginData);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(statePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var port = FindFreeLoopbackPort();
        var worker = await WorkerProcess.StartAsync(workerSource, statePath, port, "RECEIPT-LOOKUP-OLD-CODE",
            false, false, false, false, false, 0).ConfigureAwait(false);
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
            if (!confirmed.Paired) throw new InvalidOperationException("Receipt-lookup worker pairing was not confirmed.");
            var credentials = pairingStore.Load() ?? throw new InvalidOperationException("Receipt-lookup credentials were not persisted.");
            await ConfirmWorkerIdleAdmissionAsync(credentials).ConfigureAwait(false);
            await using var workerClient = new SceneIlluminationHttpWorkerClient(credentials);
            var workerCapabilities = await workerClient.GetCapabilitiesAsync(CancellationToken.None).ConfigureAwait(false);
            if (!workerCapabilities.NonSubmittingLookup)
            {
                Console.WriteLine("UNAVAILABLE: actual worker checkout does not advertise authenticated non-submitting receipt lookup; no ambiguous POST retry was attempted.");
                return;
            }
            if (!workerCapabilities.Ready) throw new InvalidOperationException("Receipt-lookup worker was not ready for the deterministic process test.");

            var video = await CreateSyntheticVideoAsync(tempRoot).ConfigureAwait(false);
            var scene = new SceneIlluminationSelection(0, 1100);
            var frames = await ExtractThreeFramesAsync(video, 125, scene, Path.Combine(tempRoot, "receipt-lookup-frames")).ConfigureAwait(false);
            var store = new SceneIlluminationJobStore(pluginData);
            var firstManifest = Manifest("receipt-lookup-found", "receipt-lookup-found-key", scene, frames);
            var firstJob = MakeAmbiguousJob("receipt-lookup-found-job", firstManifest, frames, worker.ModelManifestDigest);
            SceneIlluminationJobStore.BindToPairing(firstJob, credentials);
            store.Create(firstJob);
            await DropNextSubmitResponseAsync(statePath, pluginData, credentials, workerCapabilities.ConfiguredManifestDigest, store, firstJob,
                SceneIlluminationHttpWorkerClient.BuildManifestJson(firstManifest)).ConfigureAwait(false);
            var firstAcceptedId = (await File.ReadAllTextAsync(Path.Combine(statePath, "job-submit-response-dropped")).ConfigureAwait(false)).Trim();
            if (string.IsNullOrEmpty(firstAcceptedId)) throw new InvalidOperationException("Worker did not record the first lost submission receipt.");
            var originalManifestDigest = workerCapabilities.ConfiguredManifestDigest;
            if (string.IsNullOrEmpty(originalManifestDigest))
                throw new InvalidOperationException("Actual worker omitted the configured manifest digest required by the process fixture.");
            File.WriteAllText(Path.Combine(statePath, "configured-manifest-digest"), new string('b', 64));
            var changedRuntime = await workerClient.GetCapabilitiesAsync(CancellationToken.None).ConfigureAwait(false);
            if (changedRuntime.ConfiguredManifestDigest == originalManifestDigest)
                throw new InvalidOperationException("Process fixture failed to change the current runtime manifest identity.");

            // A transient lookup response failure stays unconfirmed. The next refresh retries lookup
            // with the same original header despite the current manifest having changed.
            File.WriteAllText(Path.Combine(statePath, "control-fail-next-job-lookup-response"), "transient");
            _ = await studio.Get(new GetSceneIllumination { JobId = firstJob.Id }).ConfigureAwait(false);
            await WaitForJobStatusAsync(store, firstJob.Id, "submission_unconfirmed", TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            var afterTransientLookup = store.Find(firstJob.Id)!.WorkerTasks.Single();
            if (afterTransientLookup.Status != "submitting" || afterTransientLookup.WorkerJobId != null
                || ReadCount(statePath, "job-submit-request-count") != 1)
                throw new InvalidOperationException("Transient lookup failure resubmitted or forgot the ambiguous original manifest.");
            var lookupRecoveryDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
            SceneIlluminationWorkerTask firstRecovered;
            do
            {
                _ = await studio.Get(new GetSceneIllumination { JobId = firstJob.Id }).ConfigureAwait(false);
                firstRecovered = store.Find(firstJob.Id)!.WorkerTasks.Single();
                if (firstRecovered.WorkerJobId != null) break;
                await Task.Delay(20).ConfigureAwait(false);
            } while (DateTime.UtcNow < lookupRecoveryDeadline);
            if (firstRecovered.WorkerJobId == null)
                throw new TimeoutException("Repeated GET did not reclaim the submission_unconfirmed lookup after its preparation lease released.");
            if (firstRecovered.WorkerJobId != firstAcceptedId
                || firstRecovered.ExpectedManifestDigest != originalManifestDigest)
                throw new InvalidOperationException("Non-submitting lookup failed to recover the retained original receipt with its original expected-manifest identity.");
            _ = await PollUntilAsync(workerClient, firstAcceptedId, "completed", TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var submitCountBeforeEviction = ReadCount(statePath, "job-submit-request-count");
            if (submitCountBeforeEviction != 1)
                throw new InvalidOperationException("Found-receipt reconciliation caused an additional worker job POST.");
            File.Delete(Path.Combine(statePath, "configured-manifest-digest"));

            // The second accepted POST loses its response. Its exact receipt is then displaced by
            // more than the worker's 32-terminal-receipt retention window.
            var secondManifest = Manifest("receipt-lookup-evicted", "receipt-lookup-evicted-key", scene, frames);
            var secondJob = MakeAmbiguousJob("receipt-lookup-evicted-job", secondManifest, frames, worker.ModelManifestDigest);
            SceneIlluminationJobStore.BindToPairing(secondJob, credentials);
            store.Create(secondJob);
            await DropNextSubmitResponseAsync(statePath, pluginData, credentials, workerCapabilities.ConfiguredManifestDigest, store, secondJob,
                SceneIlluminationHttpWorkerClient.BuildManifestJson(secondManifest)).ConfigureAwait(false);
            var secondAcceptedId = (await File.ReadAllTextAsync(Path.Combine(statePath, "job-submit-response-dropped")).ConfigureAwait(false)).Trim();
            if (string.IsNullOrEmpty(secondAcceptedId)) throw new InvalidOperationException("Worker did not accept the second ambiguous submission.");
            var secondExpectedManifestDigest = store.Find(secondJob.Id)!.WorkerTasks.Single().ExpectedManifestDigest;
            _ = await PollUntilAsync(workerClient, secondAcceptedId, "completed", TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            for (var index = 0; index < 32; index++)
            {
                var receiptManifest = Manifest($"receipt-eviction-{index}", $"receipt-eviction-key-{index}", scene, frames);
                var receipt = await workerClient.SubmitAsync(receiptManifest, CancellationToken.None).ConfigureAwait(false);
                _ = await PollUntilAsync(workerClient, receipt.JobId, "completed", TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            var lookupBeforeRestart = await workerClient.LookupJobByManifestAsync(
                SceneIlluminationHttpWorkerClient.BuildManifestJson(secondManifest), secondExpectedManifestDigest,
                CancellationToken.None).ConfigureAwait(false);
            if (!lookupBeforeRestart.Supported || lookupBeforeRestart.Found
                || lookupBeforeRestart.Reason != "not_found_or_evicted")
                throw new InvalidOperationException("More than 32 terminal receipts did not evict the ambiguous submission receipt as expected.");

            await worker.DisposeAsync().ConfigureAwait(false);
            worker = await WorkerProcess.StartAsync(workerSource, statePath, port, "RECEIPT-LOOKUP-RESTARTED-CODE",
                false, false, false, false, false, 0).ConfigureAwait(false);
            await using var restartedClient = new SceneIlluminationHttpWorkerClient(credentials);
            var restartedCapability = await restartedClient.GetCapabilitiesAsync(CancellationToken.None).ConfigureAwait(false);
            if (restartedCapability.WorkerId != pair.WorkerId || !restartedCapability.NonSubmittingLookup)
                throw new InvalidOperationException("Receipt lookup or worker identity did not survive process restart.");
            var lookupAfterRestart = await restartedClient.LookupJobByManifestAsync(
                SceneIlluminationHttpWorkerClient.BuildManifestJson(secondManifest), secondExpectedManifestDigest,
                CancellationToken.None).ConfigureAwait(false);
            if (!lookupAfterRestart.Supported || lookupAfterRestart.Found
                || lookupAfterRestart.Reason != "not_found_or_evicted")
                throw new InvalidOperationException("Evicted receipt was not a stable non-submitting miss after restart.");

            var beforeAmbiguousRecovery = ReadCount(statePath, "job-submit-request-count");
            var beforeAmbiguousCancel = ReadCount(statePath, "job-cancel-request-count");
            _ = await studio.Get(new GetSceneIllumination { JobId = secondJob.Id }).ConfigureAwait(false);
            var unresolved = await WaitForJobStatusAsync(store, secondJob.Id, "submission_unconfirmed", TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            if (unresolved.ErrorCode != "worker_receipt_unconfirmed"
                || unresolved.WorkerTasks.Single().WorkerJobId != null
                || unresolved.WorkerTasks.Single().Status != "submitting")
                throw new InvalidOperationException("An evicted receipt was not left explicitly ambiguous after restart.");
            if (ReadCount(statePath, "job-submit-request-count") != beforeAmbiguousRecovery)
                throw new InvalidOperationException("Plugin retried POST /v1/jobs after a non-submitting lookup miss.");

            var cancel = (SceneIlluminationResponse)await studio.Delete(new DeleteSceneIllumination { JobId = secondJob.Id }).ConfigureAwait(false);
            if (cancel.Job.CancellationAcknowledged || cancel.Job.ErrorCode != "worker_receipt_unconfirmed")
                throw new InvalidOperationException("An evicted receipt was incorrectly acknowledged as canceled.");
            if (ReadCount(statePath, "job-submit-request-count") != beforeAmbiguousRecovery
                || ReadCount(statePath, "job-cancel-request-count") != beforeAmbiguousCancel)
                throw new InvalidOperationException("Evicted receipt recovery resubmitted the manifest or sent a cancellation without a receipt.");

            // Legacy jobs may have submitted without the optional header; cancellation lookup must omit it, not send an empty value.
            var legacyManifest = Manifest("cancel-block-legacy-header", "legacy-header-idem", scene, frames);
            var legacyJob = MakeAmbiguousJob("legacy-header-ambiguous-job", legacyManifest, frames, worker.ModelManifestDigest);
            SceneIlluminationJobStore.BindToPairing(legacyJob, credentials);
            store.Create(legacyJob);
            var postsBeforeLegacy = ReadCount(statePath, "job-submit-request-count");
            await DropNextSubmitResponseAsync(statePath, pluginData, credentials, null, store, legacyJob,
                SceneIlluminationHttpWorkerClient.BuildManifestJson(legacyManifest)).ConfigureAwait(false);
            var legacyTask = store.Find(legacyJob.Id)!.WorkerTasks.Single();
            if (legacyTask.ExpectedManifestDigest.Length != 0 || legacyTask.Status != "submitting")
                throw new InvalidOperationException("Legacy absent manifest header was not preserved as absent on the ambiguous task.");
            var legacyCancel = (SceneIlluminationResponse)await studio.Delete(
                new DeleteSceneIllumination { JobId = legacyJob.Id }).ConfigureAwait(false);
            var legacyCancelDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!legacyCancel.Job.CancellationAcknowledged && DateTime.UtcNow < legacyCancelDeadline)
            {
                await Task.Delay(20).ConfigureAwait(false);
                legacyCancel = (SceneIlluminationResponse)await studio.Delete(
                    new DeleteSceneIllumination { JobId = legacyJob.Id }).ConfigureAwait(false);
            }
            if (!legacyCancel.Job.CancellationAcknowledged || legacyCancel.Job.Status != "canceled"
                || ReadCount(statePath, "job-submit-request-count") != postsBeforeLegacy + 1)
                throw new InvalidOperationException("Legacy absent-header receipt lookup did not cancel its exact job without duplicate submission.");

            var malformedManifest = Manifest("cancel-block-malformed-receipt", "malformed-receipt-idem", scene, frames);
            var malformedJob = MakeAmbiguousJob("malformed-accepted-response-job", malformedManifest, frames, worker.ModelManifestDigest);
            SceneIlluminationJobStore.BindToPairing(malformedJob, credentials);
            store.Create(malformedJob);
            var postsBeforeMalformed = ReadCount(statePath, "job-submit-request-count");
            File.WriteAllText(Path.Combine(statePath, "control-malform-next-job-response"), "malform after accepted receipt");
            var malformedTask = malformedJob.WorkerTasks.Single();
            try
            {
                _ = await SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(pluginData, credentials,
                    malformedJob, malformedTask, workerClient, SceneIlluminationHttpWorkerClient.BuildManifestJson(malformedManifest),
                    workerCapabilities.ConfiguredManifestDigest,
                    () => store.TryMarkWorkerSubmission(malformedJob.Id, malformedTask, workerCapabilities.ConfiguredManifestDigest),
                    markedHere => store.TryDeferWorkerSubmissionForPlayback(malformedJob.Id, malformedTask, markedHere),
                    () => store.TryDeferWorkerSubmissionAfterGpuFenced(malformedJob.Id, malformedTask),
                    CancellationToken.None).ConfigureAwait(false);
                throw new InvalidOperationException("Worker unexpectedly returned a well-formed submission response.");
            }
            catch (InvalidDataException) { }
            await WaitForFileAsync(Path.Combine(statePath, "job-submit-response-malformed"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var acceptedMalformedId = (await File.ReadAllTextAsync(Path.Combine(statePath, "job-submit-response-malformed")).ConfigureAwait(false)).Trim();
            store.Update(malformedJob.Id, value =>
            {
                value.Invalidated = true;
                value.Status = "failed";
                value.ErrorCode = "scene_preparation_invalid";
                value.Message = "Malformed receipt response; results are invalidated, but cancellation may still reconcile the exact accepted job.";
            });
            var malformedCancel = (SceneIlluminationResponse)await studio.Delete(
                new DeleteSceneIllumination { JobId = malformedJob.Id }).ConfigureAwait(false);
            var malformedCancelDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!malformedCancel.Job.CancellationAcknowledged && DateTime.UtcNow < malformedCancelDeadline)
            {
                await Task.Delay(20).ConfigureAwait(false);
                malformedCancel = (SceneIlluminationResponse)await studio.Delete(
                    new DeleteSceneIllumination { JobId = malformedJob.Id }).ConfigureAwait(false);
            }
            var malformedStored = store.Find(malformedJob.Id)!;
            if (string.IsNullOrEmpty(acceptedMalformedId) || !malformedCancel.Job.CancellationAcknowledged
                || malformedStored.WorkerTasks.Single().WorkerJobId != acceptedMalformedId
                || malformedStored.WorkerTasks.Single().Status != "canceled"
                || !malformedStored.Invalidated || malformedStored.ErrorCode != "scene_preparation_invalid"
                || ReadCount(statePath, "job-submit-request-count") != postsBeforeMalformed + 1)
                throw new InvalidOperationException("Invalidated accepted work could not recover its receipt for exact cancellation without a duplicate POST.");

            // A failed/ambiguous first task must not cause cancellation of a separate active task to be abandoned.
            var ambiguousMultiManifest = Manifest("cancel-block-multi-ambiguous", "multi-ambiguous-idem", scene, frames);
            var activeMultiManifest = Manifest("cancel-block-multi-active", "multi-active-idem", scene, frames);
            var activeMultiSubmission = await workerClient.SubmitAsync(activeMultiManifest, CancellationToken.None).ConfigureAwait(false);
            await PollForStatusAsync(workerClient, activeMultiSubmission.JobId, "inference", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var ambiguousMultiTask = MakeTask(scene, "multi-ambiguous-task",
                SceneIlluminationHttpWorkerClient.BuildManifestJson(ambiguousMultiManifest), frames);
            var activeMultiTask = MakeTask(scene, "multi-active-task",
                SceneIlluminationHttpWorkerClient.BuildManifestJson(activeMultiManifest), frames);
            activeMultiTask.WorkerJobId = activeMultiSubmission.JobId;
            activeMultiTask.Status = activeMultiSubmission.Status;
            var multiCancelJob = new SceneIlluminationJob
            {
                Id = Guid.NewGuid().ToString("N"), ItemId = "multi-cancel-item", RequestItemKey = "multi-cancel-item",
                IdempotencyKey = "multi-cancel-job", Status = "preparing", PlanPrepared = true,
                SelectedScenes = new() { scene }, PlannedScenes = new() { scene },
                WorkerTasks = new() { ambiguousMultiTask, activeMultiTask }
            };
            SceneIlluminationJobStore.BindToPairing(multiCancelJob, credentials);
            store.Create(multiCancelJob);
            File.WriteAllText(Path.Combine(statePath, "control-drop-next-job-response"), "drop ambiguous task response");
            try
            {
                _ = await SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(pluginData, credentials,
                    multiCancelJob, ambiguousMultiTask, workerClient,
                    SceneIlluminationHttpWorkerClient.BuildManifestJson(ambiguousMultiManifest),
                    workerCapabilities.ConfiguredManifestDigest,
                    () => store.TryMarkWorkerSubmission(multiCancelJob.Id, ambiguousMultiTask, workerCapabilities.ConfiguredManifestDigest),
                    markedHere => store.TryDeferWorkerSubmissionForPlayback(multiCancelJob.Id, ambiguousMultiTask, markedHere),
                    () => store.TryDeferWorkerSubmissionAfterGpuFenced(multiCancelJob.Id, ambiguousMultiTask),
                    CancellationToken.None).ConfigureAwait(false);
                throw new InvalidOperationException("Worker unexpectedly returned the ambiguous multi-task submission receipt.");
            }
            catch (HttpRequestException) { }
            await WaitForFileAsync(Path.Combine(statePath, "job-submit-response-dropped"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            File.WriteAllText(Path.Combine(statePath, "control-fail-next-job-lookup-response"), "fail ambiguous lookup once");
            var cancelsBeforeMulti = ReadCount(statePath, "job-cancel-request-count");
            var multiCancelResponse = (SceneIlluminationResponse)await studio.Delete(
                new DeleteSceneIllumination { JobId = multiCancelJob.Id }).ConfigureAwait(false);
            var multiAfter = store.Find(multiCancelJob.Id)!;
            if (multiCancelResponse.Job.CancellationAcknowledged || multiAfter.WorkerTasks.Single(task => task.IdempotencyKey == "multi-ambiguous-task").Status != "submitting"
                || multiAfter.WorkerTasks.Single(task => task.IdempotencyKey == "multi-ambiguous-task").WorkerJobId != null
                || !SceneIlluminationJobStore.IsWorkerActiveStatus(multiAfter.WorkerTasks.Single(task => task.IdempotencyKey == "multi-active-task").Status)
                    && multiAfter.WorkerTasks.Single(task => task.IdempotencyKey == "multi-active-task").Status != "canceled"
                || ReadCount(statePath, "job-cancel-request-count") <= cancelsBeforeMulti)
                throw new InvalidOperationException("An ambiguous task abandoned cancellation of another active worker task or falsely acknowledged cancellation.");

            Console.WriteLine("Receipt lookup: transient failure retried lookup-only; expected-manifest header survived runtime change; >32 receipts evicted safely; legacy and invalidated submissions reconciled; one failed ambiguous task did not abandon cancellation of another task.");
        }
        finally
        {
            SetPluginInstance(previousPlugin);
            await worker.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static SceneIlluminationJob MakeAmbiguousJob(string key, SceneIlluminationWorkerManifest manifest,
        IReadOnlyList<SceneIlluminationWorkerFrame> frames, string modelDigest)
    {
        var scene = new SceneIlluminationSelection(manifest.StartMs, manifest.EndMs);
        var task = MakeTask(scene, key + "-task", SceneIlluminationHttpWorkerClient.BuildManifestJson(manifest), frames);
        return MakeJob(key, "preparing", task, modelDigest);
    }

    private static async Task DropNextSubmitResponseAsync(string statePath, string pluginData,
        SceneIlluminationWorkerCredentials credentials, string? expectedManifestDigest, SceneIlluminationJobStore store,
        SceneIlluminationJob job, string manifestJson)
    {
        var responseMarker = Path.Combine(statePath, "job-submit-response-dropped");
        if (File.Exists(responseMarker)) File.Delete(responseMarker);
        File.WriteAllText(Path.Combine(statePath, "control-drop-next-job-response"), "drop after durable receipt");
        await ConfirmWorkerIdleAdmissionAsync(credentials).ConfigureAwait(false);
        await using var client = new SceneIlluminationHttpWorkerClient(credentials);
        var task = job.WorkerTasks.Single();
        try
        {
            _ = await SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(pluginData, credentials,
                job, task, client, manifestJson, expectedManifestDigest,
                () => store.TryMarkWorkerSubmission(job.Id, task, expectedManifestDigest),
                markedHere => store.TryDeferWorkerSubmissionForPlayback(job.Id, task, markedHere),
                () => store.TryDeferWorkerSubmissionAfterGpuFenced(job.Id, task), CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException("Worker unexpectedly returned the deliberately dropped submission response.");
        }
        catch (HttpRequestException) { }
        await WaitForFileAsync(responseMarker, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

}
