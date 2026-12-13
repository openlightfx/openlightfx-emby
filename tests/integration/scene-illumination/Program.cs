using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenLightFX.Emby;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;

internal static partial class Program
{
    private const string BootstrapCode = "ABCDEFG234567";
    private const string SourceRevision = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string BoundaryRevision = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
    private const string TrackRevision = "integration-saved-revision";

    private static async Task ConfirmWorkerIdleAdmissionAsync(SceneIlluminationWorkerCredentials credentials)
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        await using var worker = new SceneIlluminationHttpWorkerClient(credentials);
        var state = await worker.GetCapabilitiesAsync(CancellationToken.None).ConfigureAwait(false);
        if (state.GpuState != "available" || state.GpuFenceGeneration == null || state.GpuFenceDurable != true
            || !SceneIlluminationPlaybackFence.ConfirmWorkerIdle())
            throw new InvalidOperationException("Integration submission requires an actual worker-confirmed durable idle GPU state and an empty playback observation set.");
    }

    public static async Task<int> Main(string[] args)
    {
        if (args.Length is < 1 or > 2 || args.Length == 2 && args[1] != "--worker-cancel-fence-v2")
        {
            Console.Error.WriteLine("Usage: WorkerProcessIntegration <explicit-worker-source-path> [--worker-cancel-fence-v2]");
            return 2;
        }
        var workerSource = Path.GetFullPath(args[0]);
        if (!File.Exists(Path.Combine(workerSource, "src", "olfx_worker", "server.py")))
            throw new InvalidOperationException("The explicit worker source path is not a worker checkout.");
        if (!CommandExists("python3") || !CommandExists("ffmpeg"))
        {
            Console.Error.WriteLine("UNAVAILABLE: this integration target requires python3 and ffmpeg on PATH.");
            return 77;
        }

        using var temp = new TempDirectory();
        var workerPort = FindFreeLoopbackPort();
        var statePath = Path.Combine(temp.Path, "worker-state");
        Directory.CreateDirectory(statePath);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(statePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var worker = await WorkerProcess.StartAsync(workerSource, statePath, workerPort, BootstrapCode,
            dropPairResponse: true, dropConfirmBeforeActivation: true, dropConfirmResponse: false,
            dropPairCancelResponse: true, dropRevokeResponse: false, pairResponseDelayMs: 350).ConfigureAwait(false);
        object? priorPlugin = null;
        try
        {
            if (worker.Backend != "DETERMINISTIC_MOCK_NOT_LIMO")
                throw new InvalidOperationException("Test server did not identify its explicit deterministic MOCK backend.");
            Console.WriteLine("Worker process: actual worker HTTP/PairingService/JobService/JobLedger; backend=DETERMINISTIC_MOCK_NOT_LIMO (not LiMo).");

            var pluginData = Path.Combine(temp.Path, "plugin-data");
            Directory.CreateDirectory(pluginData);
            priorPlugin = InstallPluginForDirectServiceRouteCalls(pluginData);
            var studio = (StudioService)RuntimeHelpers.GetUninitializedObject(typeof(StudioService));
            var credentialStore = new SceneIlluminationWorkerConfigurationStore(pluginData);

            // The first worker pairing is durably reserved, then its HTTP response is intentionally dropped.
            // A concurrent endpoint reconfiguration must wait and fail against the now-pending captured URL.
            var pairResponseMarker = Path.Combine(statePath, "pair-response-received");
            var firstPair = studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            });
            await WaitForFileAsync(pairResponseMarker, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var endpointChange = studio.Put(new PutSceneIlluminationWorkerConfig { BaseUrl = "http://127.0.0.1:8766" });
            await ExpectFailureAsync(firstPair, "first pair response should be lost after the durable worker reservation").ConfigureAwait(false);
            await ExpectFailureAsync(endpointChange, "concurrent endpoint change must not rebind the reserved credential").ConfigureAwait(false);

            var pairStatus = (SceneIlluminationWorkerConfigResponse)await studio.Get(new GetSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (!pairStatus.PairingPending || pairStatus.BaseUrl != worker.BaseUrl || string.IsNullOrEmpty(pairStatus.PairingId)
                || !pairStatus.BootstrapCodeAvailable)
                throw new InvalidOperationException("Pair reservation and protected bootstrap proof did not survive the lost response with its captured endpoint.");
            var pair = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }).ConfigureAwait(false);
            if (pair.PairingId != pairStatus.PairingId || pair.WorkerFingerprint.Length != 64)
                throw new InvalidOperationException("Idempotent v2 pair retry did not recover the same worker request identity.");
            var recordedPairStatus = (SceneIlluminationWorkerConfigResponse)await studio.Get(new GetSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (recordedPairStatus.BootstrapCodeAvailable)
                throw new InvalidOperationException("Worker bootstrap code was retained after its durable reservation was confirmed.");
            if (JsonSerializer.Serialize(pair).Contains("olfxw_", StringComparison.Ordinal))
                throw new InvalidOperationException("Pair response leaked the plugin-generated credential.");

            // Drop the confirmation request before it reaches PairingService, then use
            // the credential-bound cancel endpoint, restart the worker, and immediately re-pair.
            var beforeActivationConfirm = studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = pair.PairingId, WorkerId = pair.WorkerId, WorkerFingerprint = pair.WorkerFingerprint
            });
            await WaitForFileAsync(Path.Combine(statePath, "drop-confirm-before-activation"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await ExpectFailureAsync(beforeActivationConfirm, "confirmation request should be dropped before worker activation").ConfigureAwait(false);
            var pendingAfterConfirmDrop = (SceneIlluminationWorkerConfigResponse)await studio.Get(new GetSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (pendingAfterConfirmDrop.PairingState != "confirming")
                throw new InvalidOperationException("Ambiguous pre-activation confirmation was not durably recorded as confirming.");
            var beforeRestartCancel = studio.Delete(new DeleteSceneIlluminationWorkerPair { PairingId = pair.PairingId });
            await WaitForFileAsync(Path.Combine(statePath, "drop-cancel"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await ExpectFailureAsync(beforeRestartCancel, "first pending-cancel response should be lost after worker tombstone commit").ConfigureAwait(false);
            if (credentialStore.LoadPending() == null || !credentialStore.GetStatus().PairingPending
                || credentialStore.GetStatus().WorkerCredentialState != "canceling")
                throw new InvalidOperationException("Ambiguous pending cancellation discarded the reserved credential instead of retaining it for retry.");
            await ExpectFailureAsync(studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }), "canceling-pair state must not return a stale pending challenge").ConfigureAwait(false);
            if (credentialStore.GetStatus().LifecycleState != "canceling-pair" || credentialStore.LoadPending() == null)
                throw new InvalidOperationException("Pending challenge shortcut changed or cleared the canceling reservation.");
            var oldWorkerId = pair.WorkerId;
            var oldWorkerFingerprint = pair.WorkerFingerprint;
            await worker.DisposeAsync().ConfigureAwait(false);
            worker = await WorkerProcess.StartAsync(workerSource, statePath, workerPort, "SECOND-BOOTSTRAP-GENERATION-0002",
                dropPairResponse: false, dropConfirmBeforeActivation: false, dropConfirmResponse: true,
                dropPairCancelResponse: false, dropRevokeResponse: true, pairResponseDelayMs: 0).ConfigureAwait(false);
            var canceledPending = (SceneIlluminationWorkerCancelResponse)await studio.Delete(
                new DeleteSceneIlluminationWorkerPair { PairingId = pair.PairingId }).ConfigureAwait(false);
            if (!canceledPending.Canceled || !canceledPending.WorkerRevoked
                || credentialStore.LoadPending() != null || credentialStore.GetStatus().PairingPending)
                throw new InvalidOperationException("Worker tombstone retry did not cancel the pending request across restart.");
            var pairAfterRestart = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }).ConfigureAwait(false);
            if (pairAfterRestart.PairingId == pair.PairingId || pairAfterRestart.WorkerId != oldWorkerId
                || pairAfterRestart.WorkerFingerprint != oldWorkerFingerprint)
                throw new InvalidOperationException("Immediate post-restart re-pair did not use a fresh request while preserving the worker identity.");
            pair = pairAfterRestart;
            Console.WriteLine("Pending cancel: confirmation request was dropped before activation; the cancel tombstone survived worker restart and immediate re-pair succeeded.");

            // This confirmation reaches the worker, which activates the credential before its response is dropped.
            var afterActivationConfirm = studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = pair.PairingId, WorkerId = pair.WorkerId, WorkerFingerprint = pair.WorkerFingerprint
            });
            await WaitForFileAsync(Path.Combine(statePath, "drop-confirm"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await ExpectFailureAsync(afterActivationConfirm, "post-activation confirmation response should be lost").ConfigureAwait(false);
            var pendingAfterActivationDrop = (SceneIlluminationWorkerConfigResponse)await studio.Get(new GetSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (pendingAfterActivationDrop.PairingState != "confirming")
                throw new InvalidOperationException("Ambiguous post-activation confirmation was not durably retained.");
            var canceledConfirmed = (SceneIlluminationWorkerCancelResponse)await studio.Delete(
                new DeleteSceneIlluminationWorkerPair { PairingId = pair.PairingId }).ConfigureAwait(false);
            if (!canceledConfirmed.Canceled || !canceledConfirmed.WorkerRevoked
                || credentialStore.LoadPending() != null || credentialStore.GetStatus().PairingPending)
                throw new InvalidOperationException("Worker cancellation did not atomically revoke the exact already-confirmed credential.");
            await worker.DisposeAsync().ConfigureAwait(false);
            File.Delete(Path.Combine(statePath, "drop-confirm"));
            worker = await WorkerProcess.StartAsync(workerSource, statePath, workerPort, "THIRD-BOOTSTRAP-GENERATION-0003",
                dropPairResponse: false, dropConfirmBeforeActivation: false, dropConfirmResponse: true,
                dropPairCancelResponse: false, dropRevokeResponse: true, pairResponseDelayMs: 0).ConfigureAwait(false);
            var finalPair = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }).ConfigureAwait(false);
            if (finalPair.PairingId == pair.PairingId || finalPair.WorkerId != oldWorkerId)
                throw new InvalidOperationException("Re-pair after confirming-state cancellation did not bind a fresh request to the same worker.");
            pair = finalPair;
            var finalConfirm = studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = pair.PairingId, WorkerId = pair.WorkerId, WorkerFingerprint = pair.WorkerFingerprint
            });
            await WaitForFileAsync(Path.Combine(statePath, "drop-confirm"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await ExpectFailureAsync(finalConfirm, "final confirmation response should be lost after activation").ConfigureAwait(false);
            var settingsPath = Path.Combine(pluginData, "OpenLightFX", "scene-illumination", "worker-settings.json");
            var settings = JsonNode.Parse(await File.ReadAllTextAsync(settingsPath).ConfigureAwait(false))!.AsObject();
            settings["credentialExpiresAt"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O", CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(settingsPath, settings.ToJsonString()).ConfigureAwait(false);
            var recoveredConfig = (SceneIlluminationWorkerConfigResponse)await studio.Get(new GetSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (!recoveredConfig.Paired || recoveredConfig.PairingPending || recoveredConfig.PairingLifecycleState != "paired"
                || credentialStore.Load() == null)
                throw new InvalidOperationException("Configuration GET after pending expiry canceled an already-confirmed worker credential instead of reconciling confirmation.");
            Console.WriteLine("Config recovery: expired local pending deadline was reconciled to the worker's already-confirmed credential, not canceled.");

            var capabilities = (SceneIlluminationCapabilitiesResponse)await studio.Get(new GetSceneIlluminationCapabilities()).ConfigureAwait(false);
            if (capabilities.EngineState != "ready" || capabilities.Worker?.WorkerId != pair.WorkerId
                || capabilities.Worker.WorkerFingerprint != pair.WorkerFingerprint)
                throw new InvalidOperationException("Plugin capabilities did not verify the paired worker identity.");
            var credentials = credentialStore.Load() ?? throw new InvalidOperationException("Confirmed plugin credential was not persisted.");
            if (credentials.Token.Length < 40) throw new InvalidOperationException("Plugin credential is outside the worker v2 format.");

            var video = await CreateSyntheticVideoAsync(temp.Path).ConfigureAwait(false);
            var sceneA = new SceneIlluminationSelection(0, 1100);
            var sceneB = new SceneIlluminationSelection(1100, 2200);
            var framesA = await ExtractThreeFramesAsync(video, 125, sceneA, Path.Combine(temp.Path, "frames-a")).ConfigureAwait(false);
            var framesB = await ExtractThreeFramesAsync(video, 1225, sceneB, Path.Combine(temp.Path, "frames-b")).ConfigureAwait(false);
            AssertRealCadence(framesA);
            AssertRealCadence(framesB);

            await using var client = new SceneIlluminationHttpWorkerClient(credentials);
            var workerCapabilities = await client.GetCapabilitiesAsync(CancellationToken.None).ConfigureAwait(false);
            if (!workerCapabilities.Ready || workerCapabilities.ModelManifestDigest != worker.ModelManifestDigest
                || workerCapabilities.WorkerId != pair.WorkerId || workerCapabilities.WorkerFingerprint != pair.WorkerFingerprint)
                throw new InvalidOperationException("Authenticated worker capability identity/digest did not match the confirmed pairing.");
            await RunActualWorkerGpuFenceAdmissionAsync(statePath, pluginData, credentials, client, workerCapabilities,
                sceneA, framesA).ConfigureAwait(false);

            var submitA = await client.SubmitAsync(Manifest("scene-a", "scene-a-key", sceneA, framesA), CancellationToken.None).ConfigureAwait(false);
            var submitB = await client.SubmitAsync(Manifest("scene-b", "scene-b-key", sceneB, framesB), CancellationToken.None).ConfigureAwait(false);
            var completedA = await PollUntilAsync(client, submitA.JobId, "completed", TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            var completedB = await PollUntilAsync(client, submitB.JobId, "completed", TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            var artifactA = ValidateArtifact(completedA, framesA, sceneA, workerCapabilities.ModelManifestDigest!);
            var artifactB = ValidateArtifact(completedB, framesB, sceneB, workerCapabilities.ModelManifestDigest!);
            var boundaries = new SceneBoundarySnapshot(2200, new long[] { 1100 });
            var draftA = BuildDraft("scene-a", sceneA, boundaries, artifactA);
            var draftB = BuildDraft("scene-b", sceneB, boundaries, artifactB);
            var reviewJob = new SceneIlluminationJob
            {
                Id = Guid.NewGuid().ToString("N"), ItemId = "integration-movie", RequestItemKey = "integration-movie",
                Status = "completed", PlanPrepared = true, SelectedScenes = new() { sceneA, sceneB }, PlannedScenes = new() { sceneA, sceneB },
                TrackId = "integration-track", TrackRevision = TrackRevision, Intent = "private", Layout = "LAYOUT_2_0",
                SourceRevision = SourceRevision, ExpectedBoundaryRevision = BoundaryRevision,
                ProfileId = SceneIlluminationHttpWorkerClient.PreviewProfileId,
                ExpectedModelManifestDigest = workerCapabilities.ModelManifestDigest!
            };
            reviewJob.WorkerTasks.AddRange(new[]
            {
                TaskRecord(sceneA, draftA), TaskRecord(sceneB, draftB)
            });
            var aggregate = SceneIlluminationReviewResultBuilder.Build(reviewJob, new[] { draftA, draftB });
            if (aggregate.SelectedScenes.Count != 2 || aggregate.Coverage.Count != 2
                || aggregate.Coverage.Any(coverage => coverage.Status != "partial")
                || aggregate.GeneratedKeyframes.Count == 0 || aggregate.SupportedRanges.Count == 0
                || !aggregate.PartialOptInRequired || !aggregate.ApplyEligible || !aggregate.ApplyAllowed
                || aggregate.ModelManifestDigest != worker.ModelManifestDigest)
                throw new InvalidOperationException("Two-scene validated aggregate has unexpected keyframe/coverage/apply shape.");
            Console.WriteLine($"Worker jobs: sceneA={completedA.Status}, sceneB={completedB.Status}; validated digests={artifactA.ArtifactSha256[..12]},{artifactB.ArtifactSha256[..12]}; keyframes={aggregate.GeneratedKeyframes.Count}; coverage=partial+explicit ranges.");

            // Exercise the real plugin job DELETE route against an active worker job, not only the raw client cancel method.
            var cancelScene = new SceneIlluminationSelection(0, 2200);
            var cancelFrames = await ExtractThreeFramesAsync(video, 2025, cancelScene, Path.Combine(temp.Path, "frames-cancel")).ConfigureAwait(false);
            var cancelManifest = Manifest("cancel-block-integration", "cancel-block-integration-key", cancelScene, cancelFrames);
            var cancelSubmission = await client.SubmitAsync(cancelManifest, CancellationToken.None).ConfigureAwait(false);
            await PollForStatusAsync(client, cancelSubmission.JobId, "inference", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var cancelStore = new SceneIlluminationJobStore(pluginData);
            var cancelJob = new SceneIlluminationJob
            {
                Id = Guid.NewGuid().ToString("N"), ItemId = "integration-movie", RequestItemKey = "integration-movie",
                IdempotencyKey = "cancel-integration", Status = "queued", TrackId = "integration-track",
                TrackRevision = TrackRevision, Layout = "LAYOUT_2_0", SelectedScenes = new() { cancelScene },
                WorkerTasks = new() { new SceneIlluminationWorkerTask
                {
                    ParentSceneStartMs = 0, ParentSceneEndMs = 2200, StartMs = 0, EndMs = 2200,
                    WorkerJobId = cancelSubmission.JobId, Status = "inference", ManifestJson = "cancel manifest retained"
                } }
            };
            SceneIlluminationJobStore.BindToPairing(cancelJob, credentials);
            var cancelJobId = cancelStore.Create(cancelJob).Id;
            SceneIlluminationResponse cancelResponse;
            var cancelDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            do
            {
                cancelResponse = (SceneIlluminationResponse)await studio.Delete(new DeleteSceneIllumination { JobId = cancelJobId }).ConfigureAwait(false);
                if (cancelResponse.Job.CancellationAcknowledged) break;
                await Task.Delay(30).ConfigureAwait(false);
            } while (DateTime.UtcNow < cancelDeadline);
            if (!cancelResponse.Job.CancellationAcknowledged || cancelResponse.Job.Status != "canceled")
            {
                var savedCancellation = cancelStore.Find(cancelJobId)!;
                var savedTask = savedCancellation.WorkerTasks.Single();
                throw new InvalidOperationException($"Plugin job cancellation did not reconcile with the actual worker cancellation receipt (status={cancelResponse.Job.Status}, error={cancelResponse.Job.ErrorCode}, acknowledged={cancelResponse.Job.CancellationAcknowledged}, workerStatus={cancelResponse.Job.WorkerStatus}, taskStatus={savedTask.Status}, workerJob={savedTask.WorkerJobId}, cancelRequested={savedCancellation.CancelRequested}, late={savedCancellation.LateCompletionObserved}, invalidated={savedCancellation.Invalidated}).");
            }
            Console.WriteLine("Cancellation: plugin durable DELETE reconciled to worker canceled receipt.");

            // A worker may finish just before DELETE reaches it. That response must invalidate/suppress the draft.
            var lateCancelJob = new SceneIlluminationJob
            {
                Id = Guid.NewGuid().ToString("N"), ItemId = "integration-movie", RequestItemKey = "integration-movie",
                IdempotencyKey = "late-cancel-integration", Status = "inference", PlanPrepared = true,
                SelectedScenes = new() { sceneA }, PlannedScenes = new() { sceneA },
                TrackId = "integration-track", TrackRevision = TrackRevision, Layout = "LAYOUT_2_0",
                SourceRevision = SourceRevision, ExpectedBoundaryRevision = BoundaryRevision,
                ProfileId = SceneIlluminationHttpWorkerClient.PreviewProfileId, ExpectedModelManifestDigest = worker.ModelManifestDigest,
                WorkerTasks = new() { new SceneIlluminationWorkerTask
                {
                    ParentSceneStartMs = sceneA.StartMs, ParentSceneEndMs = sceneA.EndMs,
                    StartMs = sceneA.StartMs, EndMs = sceneA.EndMs, WorkerJobId = submitA.JobId, Status = "inference",
                    DraftJson = JsonSerializer.Serialize(draftA, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
                } }
            };
            SceneIlluminationJobStore.BindToPairing(lateCancelJob, credentials);
            var lateCancelId = new SceneIlluminationJobStore(pluginData).Create(lateCancelJob).Id;
            SceneIlluminationResponse lateCancelResponse;
            var lateCancelDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            do
            {
                lateCancelResponse = (SceneIlluminationResponse)await studio.Delete(new DeleteSceneIllumination { JobId = lateCancelId }).ConfigureAwait(false);
                if (lateCancelResponse.Job.Status != "canceling") break;
                await Task.Delay(20).ConfigureAwait(false);
            } while (DateTime.UtcNow < lateCancelDeadline);
            if (lateCancelResponse.Job.Status != "failed" || lateCancelResponse.Job.ErrorCode != "cancel_too_late"
                || lateCancelResponse.Job.CancellationAcknowledged)
                throw new InvalidOperationException("Late completed worker response was not invalidated and left unacknowledged after a cancellation request.");
            var lateCancelStore = new SceneIlluminationJobStore(pluginData);
            if (!lateCancelStore.Find(lateCancelId)!.LateCompletionObserved)
                throw new InvalidOperationException("Late completion was not persisted independently of its transient error code.");
            lateCancelStore.Update(lateCancelId, value => value.ErrorCode = "worker_offline");
            var repeatedLateGet = (SceneIlluminationResponse)await studio.Get(new GetSceneIllumination { JobId = lateCancelId }).ConfigureAwait(false);
            var repeatedLateDelete = (SceneIlluminationResponse)await studio.Delete(new DeleteSceneIllumination { JobId = lateCancelId }).ConfigureAwait(false);
            if (repeatedLateGet.Job.CancellationAcknowledged || repeatedLateDelete.Job.CancellationAcknowledged
                || !lateCancelStore.Find(lateCancelId)!.LateCompletionObserved
                || repeatedLateDelete.Job.ErrorCode != "worker_offline")
                throw new InvalidOperationException("Later GET/DELETE incorrectly converted late-completed work into an acknowledged cancellation after ErrorCode changed.");
            var lateResult = (SceneIlluminationResultResponse)await studio.Get(new GetSceneIlluminationResult { JobId = lateCancelId }).ConfigureAwait(false);
            if (lateResult.Available || lateResult.Result != null || lateResult.Scenes.Count != 0)
                throw new InvalidOperationException("Canceled/late-completed job leaked actionable scene drafts.");

            // A 401 from an unknown credential is not proof of revocation; retain settings and bearer for retry.
            var credentialPath = Path.Combine(pluginData, "OpenLightFX", "scene-illumination", "worker.credential");
            var confirmedCredential = credentials.Token;
            File.WriteAllText(credentialPath, "olfxw_" + new string('z', 48) + "\n");
            await ExpectFailureAsync(studio.Delete(new DeleteSceneIlluminationWorkerConfig()),
                "unknown credential 401 must not be interpreted as successful revocation").ConfigureAwait(false);
            if (credentialStore.Load() == null || !credentialStore.GetStatus().Paired)
                throw new InvalidOperationException("Plugin cleared the local credential after an untrusted 401 response.");
            File.WriteAllText(credentialPath, confirmedCredential + "\n");

            // Worker response is dropped after durable revocation; plugin retains the same credential and retries via tombstone.
            var firstRevoke = studio.Delete(new DeleteSceneIlluminationWorkerConfig());
            await WaitForFileAsync(Path.Combine(statePath, "drop-revoke"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            try { _ = await firstRevoke.ConfigureAwait(false); }
            catch { /* A truncated 200 is ambiguous; the credential must remain for an explicit retry. */ }
            var revokeCountPath = Path.Combine(statePath, "pair-revoke-response-count");
            var revokeAttempts = int.Parse(await File.ReadAllTextAsync(revokeCountPath).ConfigureAwait(false));
            if (credentialStore.Load() != null)
            {
                if (!credentialStore.GetStatus().Paired)
                    throw new InvalidOperationException("Lost revoke response incorrectly cleared confirmed pairing state.");
                var revoked = (SceneIlluminationWorkerConfigResponse)await studio.Delete(new DeleteSceneIlluminationWorkerConfig()).ConfigureAwait(false);
                if (revoked.Paired || credentialStore.Load() != null)
                    throw new InvalidOperationException("Worker tombstone retry did not complete local revocation.");
                revokeAttempts = int.Parse(await File.ReadAllTextAsync(revokeCountPath).ConfigureAwait(false));
            }
            if (revokeAttempts < 2) throw new InvalidOperationException("Lost revoke response was not retried through the worker's durable tombstone.");
            Console.WriteLine("Pair/revoke recovery: lost v2 pair/confirm/revoke replies were reconciled using stable reservation and worker tombstone.");
            if (args.Length == 2)
                await RunUnrecordedPairFenceWithRecoveryAsync(workerSource, temp.Path).ConfigureAwait(false);
            else
                Console.WriteLine("UNAVAILABLE: unrecorded-request cancellation-fence scenarios skipped because this worker source lacks the coordinated bootstrap-proof cancel schema.");
            await RunLocalForgetReplacementAsync(workerSource, temp.Path).ConfigureAwait(false);
            await RunCrossGenerationJobRecoveryAsync(workerSource, temp.Path).ConfigureAwait(false);
            await RunForgetWaitsForAdmittedPostAsync(workerSource, temp.Path).ConfigureAwait(false);
            await RunReceiptLookupEvictionRecoveryAsync(workerSource, temp.Path).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            SetPluginInstance(priorPlugin);
            await worker.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task RunLegacyUnrecordedPairFenceScenariosAsync(string workerSource, string tempRoot)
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

            // A valid 401 invalid_pairing_code on the very first send is definitive: it creates
            // no worker request, so the plugin clears its local reservation without claiming a cancel.
            await ExpectFailureAsync(studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = "WRONG-BOOTSTRAP-1234"
            }), "wrong bootstrap code should be rejected").ConfigureAwait(false);
            if (store.GetStatus().PairingPending || store.LoadPending() != null)
                throw new InvalidOperationException("Definitive first-attempt invalid-pairing-code response retained an unrecorded reservation.");
            var recordedPair = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }).ConfigureAwait(false);
            var recordedCancel = (SceneIlluminationWorkerCancelResponse)await studio.Delete(
                new DeleteSceneIlluminationWorkerPair { PairingId = recordedPair.PairingId }).ConfigureAwait(false);
            if (!recordedCancel.Canceled || store.LoadPending() != null)
                throw new InvalidOperationException("Recorded pending request did not cancel before resetting the worker code.");

            await worker.DisposeAsync().ConfigureAwait(false);
            worker = await WorkerProcess.StartAsync(workerSource, statePath, port, "UNRECORDED-BOOTSTRAP-GENERATION-0002",
                dropPairResponse: false, dropConfirmBeforeActivation: false, dropConfirmResponse: false,
                dropPairCancelResponse: false, dropRevokeResponse: false, pairResponseDelayMs: 0).ConfigureAwait(false);
            var newGenerationCode = worker.BootstrapCode;
            var oldReservations = new List<(SceneIlluminationWorkerCredentials Credentials, string RequestId)>();

            // Drop the HTTP pair request before it reaches the actual worker handler; cancellation must fence it.
            File.WriteAllText(Path.Combine(statePath, "control-drop-next-pair-before-recording"), "drop");
            await ExpectFailureAsync(studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = newGenerationCode
            }), "pair request dropped before worker dispatch should remain durably reserved").ConfigureAwait(false);
            await WaitForFileAsync(Path.Combine(statePath, "pair-dropped-before-worker"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var droppedCredential = store.LoadPending() ?? throw new InvalidOperationException("Dropped pair lost its protected reservation.");
            var droppedId = droppedCredential.PairingRequestId;
            await ExpectFailureAsync(studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = "WRONG-RETRY-CODE-0000"
            }), "wrong code on an ambiguous retry must not erase the earlier uncertain reservation").ConfigureAwait(false);
            if (store.LoadPending() == null || store.GetStatus().PairingId != droppedId)
                throw new InvalidOperationException("A wrong-code retry erased a reservation after an earlier ambiguous pair POST.");
            var missingProof = (SceneIlluminationWorkerCancelResponse)await studio.Delete(
                new DeleteSceneIlluminationWorkerPair { PairingId = droppedId }).ConfigureAwait(false);
            if (missingProof.Canceled || missingProof.ErrorCode != "bootstrap_proof_required"
                || store.LoadPending() == null)
                throw new InvalidOperationException("Missing/stale cancel proof was falsely treated as successful cancellation.");
            var droppedCancel = (SceneIlluminationWorkerCancelResponse)await studio.Post(
                new PostSceneIlluminationWorkerPairCancel
                { PairingId = droppedId, BootstrapCode = worker.BootstrapCode }).ConfigureAwait(false);
            if (!droppedCancel.Canceled || store.LoadPending() != null)
                throw new InvalidOperationException("Worker did not acknowledge a credential-bound fence for the dropped request after proof re-entry.");
            oldReservations.Add((droppedCredential, droppedId));

            // A real handler holds the pair packet before PairingService/ledger dispatch. A fresh
            // plugin-process view of the durable reservation fences it before the delayed pair resumes.
            File.WriteAllText(Path.Combine(statePath, "control-delay-next-pair-before-recording-ms"), "600");
            var delayedPair = studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = newGenerationCode
            });
            await WaitForFileAsync(Path.Combine(statePath, "pair-waiting-before-recording"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var delayedCredential = store.LoadPending() ?? throw new InvalidOperationException("Delayed pair lost its protected reservation.");
            var delayedId = delayedCredential.PairingRequestId;
            var cancelReservation = store.BeginPairCancellation(delayedId)
                ?? throw new InvalidOperationException("Could not persist cancellation of the delayed pair reservation.");
            await using (var cancellationClient = new SceneIlluminationHttpWorkerClient(cancelReservation))
            {
                var canceled = await cancellationClient.CancelPairAsync(delayedId, cancelReservation.BootstrapCode,
                    CancellationToken.None).ConfigureAwait(false);
                if (!canceled.Canceled) throw new InvalidOperationException("Worker did not fence the in-flight request before reservation.");
            }
            store.CompletePairCancellation(delayedId);
            await ExpectFailureAsync(delayedPair, "pair request delayed before ledger dispatch must lose to its cancellation fence").ConfigureAwait(false);
            if (store.GetStatus().PairingPending || store.LoadPending() != null)
                throw new InvalidOperationException("Delayed pair response recreated a locally canceled reservation.");
            oldReservations.Add((delayedCredential, delayedId));

            await worker.DisposeAsync().ConfigureAwait(false);
            worker = await WorkerProcess.StartAsync(workerSource, statePath, port, "UNRECORDED-BOOTSTRAP-GENERATION-0003",
                dropPairResponse: false, dropConfirmBeforeActivation: false, dropConfirmResponse: false,
                dropPairCancelResponse: false, dropRevokeResponse: false, pairResponseDelayMs: 0).ConfigureAwait(false);
            foreach (var (old, oldId) in oldReservations)
                await ExpectPairFenceRejectionAsync(worker.BaseUrl, worker.BootstrapCode,
                    old.PluginId, oldId, old.Token).ConfigureAwait(false);

            var immediatePair = (SceneIlluminationWorkerPairResponse)await studio.Post(new PostSceneIlluminationWorkerPair
            {
                BaseUrl = worker.BaseUrl, BootstrapCode = worker.BootstrapCode
            }).ConfigureAwait(false);
            var confirmed = (SceneIlluminationWorkerConfirmResponse)await studio.Post(new PostSceneIlluminationWorkerConfirm
            {
                PairingId = immediatePair.PairingId, WorkerId = immediatePair.WorkerId,
                WorkerFingerprint = immediatePair.WorkerFingerprint
            }).ConfigureAwait(false);
            if (!confirmed.Paired) throw new InvalidOperationException("Immediate fresh pairing after cancellation fences did not confirm.");
            var activeRevoked = (SceneIlluminationWorkerConfigResponse)await studio.Delete(new DeleteSceneIlluminationWorkerConfig()).ConfigureAwait(false);
            if (activeRevoked.Paired || store.Load() != null)
                throw new InvalidOperationException("Fresh confirmed worker credential could not be revoked after fence tests.");
            Console.WriteLine("Unrecorded fences: wrong-code rejection, drop-before-worker, delayed pre-ledger pair, cross-generation replay rejection, and immediate fresh pair passed against the actual worker process.");
        }
        finally
        {
            SetPluginInstance(previousPlugin);
            await worker.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task ExpectPairFenceRejectionAsync(string baseUrl, string bootstrapCode, string pluginId,
        string requestId, string credential)
    {
        await using var worker = SceneIlluminationHttpWorkerClient.CreateUnpaired(baseUrl);
        try
        {
            _ = await worker.PairAsync(bootstrapCode, pluginId, requestId, credential, CancellationToken.None).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Gone or HttpStatusCode.Conflict)
        {
            return;
        }
        throw new InvalidOperationException("A late/replayed pair request passed its durable cancellation fence.");
    }

    private static SceneIlluminationWorkerManifest Manifest(string sceneKey, string idempotency,
        SceneIlluminationSelection scene, IReadOnlyList<SceneIlluminationWorkerFrame> frames) =>
        new(idempotency, sceneKey, BoundaryRevision, scene.StartMs, scene.EndMs, frames,
            SceneIlluminationHttpWorkerClient.PreviewProfileId);

    private static SceneIlluminationValidatedArtifact ValidateArtifact(SceneIlluminationWorkerStatus status,
        IReadOnlyList<SceneIlluminationWorkerFrame> frames, SceneIlluminationSelection scene, string modelDigest)
    {
        if (status.Result is not JsonElement result) throw new InvalidOperationException("Completed worker receipt omitted its artifact.");
        if (result.GetProperty("provenance").GetProperty("testBackend").GetString() != "DETERMINISTIC_MOCK_NOT_LIMO")
            throw new InvalidOperationException("Integration artifact did not explicitly identify its non-LiMo mock provenance.");
        var expectedTimes = frames.Select(frame => frame.TimestampMs).ToArray();
        var expectedSizes = frames.Select(frame => SceneRepresentativeWindowSelector.ReadPngDimensions(frame.Data)).ToArray();
        var validated = SceneIlluminationArtifactValidator.Validate(result, expectedTimes, expectedSizes,
            scene.StartMs, scene.EndMs, SceneIlluminationHttpWorkerClient.PreviewProfileId, modelDigest);
        var digest = SceneIlluminationArtifactValidator.ComputeArtifactSha256(result);
        if (digest != validated.ArtifactSha256) throw new InvalidOperationException("Worker artifact digest did not recompute identically.");
        return validated;
    }

    private static SceneIlluminationReviewDraft BuildDraft(string label, SceneIlluminationSelection scene,
        SceneBoundarySnapshot boundaries, SceneIlluminationValidatedArtifact artifact) =>
        SceneIlluminationReviewDraftBuilder.Build("integration-movie", "integration-track", TrackRevision,
            "private", "LAYOUT_2_0", boundaries, SourceRevision, BoundaryRevision,
            SceneIlluminationHttpWorkerClient.PreviewProfileId, inputHdr: false, inputColorTransfer: "", inputToneMap: "none",
            artifact, scene, scene, $"{label}: deterministic MOCK protocol backend over genuine FFmpeg 24fps PNGs; not LiMo.");

    private static SceneIlluminationWorkerTask TaskRecord(SceneIlluminationSelection scene, SceneIlluminationReviewDraft draft) => new()
    {
        ParentSceneStartMs = scene.StartMs, ParentSceneEndMs = scene.EndMs,
        StartMs = scene.StartMs, EndMs = scene.EndMs, Status = "completed",
        DraftJson = JsonSerializer.Serialize(draft, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
    };

    private static async Task<SceneIlluminationWorkerStatus> PollUntilAsync(SceneIlluminationHttpWorkerClient client,
        string jobId, string target, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        SceneIlluminationWorkerStatus latest;
        do
        {
            latest = await client.GetJobAsync(jobId, CancellationToken.None).ConfigureAwait(false);
            if (latest.Status == target) return latest;
            if (latest.Status is "failed" or "canceled")
                throw new InvalidOperationException($"Worker job reached {latest.Status}: {latest.Error}");
            await Task.Delay(25).ConfigureAwait(false);
        } while (DateTime.UtcNow < deadline);
        throw new TimeoutException($"Worker job {jobId} did not reach {target}; last status was {latest.Status}.");
    }

    private static async Task PollForStatusAsync(SceneIlluminationHttpWorkerClient client, string jobId,
        string target, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var current = await client.GetJobAsync(jobId, CancellationToken.None).ConfigureAwait(false);
            if (current.Status == target) return;
            if (current.Status is "failed" or "canceled") throw new InvalidOperationException($"Expected {target}; worker reached {current.Status}.");
            await Task.Delay(15).ConfigureAwait(false);
        }
        throw new TimeoutException($"Worker job did not reach {target}.");
    }

    private static async Task<IReadOnlyList<SceneIlluminationWorkerFrame>> ExtractThreeFramesAsync(string video,
        long startMs, SceneIlluminationSelection scene, string privateRoot)
    {
        var timestamps = Enumerable.Range(0, 3).Select(index => startMs
            + (long)Math.Round(index * 1000d / 24, MidpointRounding.AwayFromZero)).ToArray();
        var window = new SceneInputWindow(startMs, startMs + 125, scene.StartMs, scene.EndMs, timestamps,
            "integration-test exact FFmpeg cadence window; no inference schedule claimed");
        var frames = await SceneRepresentativeWindowSelector.ExtractWindowAsync("ffmpeg", video, window,
            scene.StartMs, scene.EndMs, privateRoot, CancellationToken.None).ConfigureAwait(false);
        if (frames.Count != 3) throw new InvalidOperationException($"Expected three actual decoded 24fps frames, found {frames.Count}.");
        AssertRealCadence(frames);
        return frames;
    }

    private static void AssertRealCadence(IReadOnlyList<SceneIlluminationWorkerFrame> frames)
    {
        SceneRepresentativeWindowSelector.ValidateInferenceCadence(frames.Select(frame => frame.TimestampMs).ToArray());
        foreach (var frame in frames)
        {
            if (frame.Data.Length < 32 || !frame.Data.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw new InvalidOperationException("Integration input was not a real decoded PNG frame.");
        }
    }

    private static async Task<string> CreateSyntheticVideoAsync(string root)
    {
        var output = Path.Combine(root, "actual-24fps-source.mp4");
        await RunProcessAsync("ffmpeg", new[]
        {
            "-hide_banner", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24:duration=2.2",
            "-t", "2.2", "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "12", "-movflags", "+faststart", "-y", output
        }).ConfigureAwait(false);
        return output;
    }

    private static async Task RunProcessAsync(string executable, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException($"{executable} failed: {await stderr.ConfigureAwait(false)}\n{await stdout.ConfigureAwait(false)}");
    }

    private static async Task WaitForFileAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!File.Exists(path) && DateTime.UtcNow < deadline) await Task.Delay(10).ConfigureAwait(false);
        if (!File.Exists(path)) throw new TimeoutException($"Worker did not reach expected delayed-response boundary: {Path.GetFileName(path)}.");
    }

    private static async Task ExpectFailureAsync(Task<object> task, string context)
    {
        try { _ = await task.ConfigureAwait(false); }
        catch { return; }
        throw new InvalidOperationException(context + "; request unexpectedly returned successfully.");
    }

    private static int FindFreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool CommandExists(string command)
    {
        try
        {
            var versionArgument = command == "ffmpeg" ? "-version" : "--version";
            using var process = Process.Start(new ProcessStartInfo(command, versionArgument)
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            if (process == null) return false;
            _ = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(3000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
            return process.ExitCode == 0;
        }
        catch { return false; }
    }

    private static object? InstallPluginForDirectServiceRouteCalls(string dataFolderPath)
    {
        var instanceProperty = typeof(Plugin).GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Plugin.Instance was not found.");
        var previous = instanceProperty.GetValue(null);
        var plugin = RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        var found = false;
        for (var type = typeof(Plugin); type != null; type = type.BaseType)
        {
            var property = type.GetProperty("DataFolderPath", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (property?.GetSetMethod(nonPublic: true) is { } setter)
            {
                setter.Invoke(plugin, new object[] { dataFolderPath });
                found = true;
                break;
            }
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                         .Where(field => field.FieldType == typeof(string)
                             && field.Name.Contains("datafolder", StringComparison.OrdinalIgnoreCase)))
            {
                field.SetValue(plugin, dataFolderPath);
                found = true;
            }
        }
        if (!found || ((Plugin)plugin).DataFolderPath != dataFolderPath)
            throw new InvalidOperationException("Could not bind an isolated plugin data folder for actual StudioService route-method integration.");
        instanceProperty.SetValue(null, plugin);
        return previous;
    }

    private static void SetPluginInstance(object? instance)
    {
        var property = typeof(Plugin).GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Plugin.Instance was not found.");
        property.SetValue(null, instance);
    }

    private sealed class WorkerProcess : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly Task _stdoutDrain;
        private readonly Task<string> _stderr;
        private bool _disposed;
        public string BaseUrl { get; }
        public string Backend { get; }
        public string ModelManifestDigest { get; }
        public string BootstrapCode { get; }

        private WorkerProcess(Process process, string baseUrl, string backend, string modelManifestDigest, string bootstrapCode)
        {
            _process = process;
            BaseUrl = baseUrl;
            Backend = backend;
            ModelManifestDigest = modelManifestDigest;
            BootstrapCode = bootstrapCode;
            _stdoutDrain = Task.Run(async () => { while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is not null) { } });
            _stderr = process.StandardError.ReadToEndAsync();
        }

        public static async Task<WorkerProcess> StartAsync(string workerSource, string stateDir, int port, string bootstrapCode,
            bool dropPairResponse, bool dropConfirmBeforeActivation, bool dropConfirmResponse,
            bool dropPairCancelResponse, bool dropRevokeResponse, int pairResponseDelayMs)
        {
            var harness = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "integration", "scene-illumination", "mock_worker_server.py");
            harness = Path.GetFullPath(harness);
            if (!File.Exists(harness))
            {
                var cwdCandidate = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory,
                    "tests", "integration", "scene-illumination", "mock_worker_server.py"));
                if (!File.Exists(cwdCandidate)) throw new FileNotFoundException("Checked-in test-only worker harness not found.", harness);
                harness = cwdCandidate;
            }
            var info = new ProcessStartInfo("python3") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            info.ArgumentList.Add(harness);
            info.ArgumentList.Add("--worker-source"); info.ArgumentList.Add(workerSource);
            info.ArgumentList.Add("--state-dir"); info.ArgumentList.Add(stateDir);
            info.ArgumentList.Add("--port"); info.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
            info.ArgumentList.Add("--bootstrap-code"); info.ArgumentList.Add(bootstrapCode);
            if (dropPairResponse) info.ArgumentList.Add("--drop-first-pair-response");
            if (dropConfirmBeforeActivation) info.ArgumentList.Add("--drop-first-confirm-before-activation");
            if (dropPairCancelResponse) info.ArgumentList.Add("--drop-first-cancel-response");
            if (dropConfirmResponse) info.ArgumentList.Add("--drop-first-confirm-response");
            if (dropRevokeResponse) info.ArgumentList.Add("--drop-first-revoke-response");
            info.ArgumentList.Add("--pair-response-delay-ms"); info.ArgumentList.Add(pairResponseDelayMs.ToString(CultureInfo.InvariantCulture));
            var process = Process.Start(info) ?? throw new InvalidOperationException("Could not launch the actual Python worker harness.");
            var readyTask = process.StandardOutput.ReadLineAsync();
            var readyLine = await readyTask.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (string.IsNullOrEmpty(readyLine))
            {
                var diagnostic = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
                process.Dispose();
                throw new InvalidOperationException("Actual worker process failed before ready: " + diagnostic);
            }
            using var ready = JsonDocument.Parse(readyLine);
            if (ready.RootElement.GetProperty("event").GetString() != "ready")
                throw new InvalidDataException("Actual worker harness emitted an invalid startup receipt.");
            return new WorkerProcess(process,
                ready.RootElement.GetProperty("baseUrl").GetString()!,
                ready.RootElement.GetProperty("backend").GetString()!,
                ready.RootElement.GetProperty("modelManifestDigest").GetString()!,
                bootstrapCode);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
            }
            catch (InvalidOperationException) { }
            catch (TimeoutException) { }
            try { await _stdoutDrain.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            try { _ = await _stderr.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            _process.Dispose();
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "olfx-worker-process-" + Guid.NewGuid().ToString("N"));
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
