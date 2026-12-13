using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class SceneIlluminationJobStoreTests
{
    [Fact(DisplayName = "ILLUM-005 @unit durable job survives reopen and idempotent retry")]
    public void JobSurvivesStoreReopenAndIdempotentCreateReturnsSameRecord()
    {
        using var directory = new TempDir();
        var job = NewJob();
        var first = new SceneIlluminationJobStore(directory.Path).Create(job);
        var reopened = new SceneIlluminationJobStore(directory.Path);

        var duplicate = reopened.Create(NewJob());

        Assert.Equal(first.Id, duplicate.Id);
        Assert.Equal("failed", reopened.Find(first.Id)!.Status);
        Assert.Equal("worker_unavailable", reopened.Find(first.Id)!.ErrorCode);
        Assert.Contains("no inference", reopened.Find(first.Id)!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(DisplayName = "ILLUM-005 @unit job and each task persist immutable worker pairing identity")]
    public void PairingGenerationAndWorkerIdentitySurviveJobStoreReopen()
    {
        using var directory = new TempDir();
        var pairingStore = new SceneIlluminationWorkerConfigurationStore(directory.Path);
        var pluginId = pairingStore.GetOrCreatePluginId();
        var workerId = "b58f5ff1-62ed-4e27-a66e-727b862b47e2";
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(workerId))).ToLowerInvariant();
        pairingStore.ReservePairing("http://127.0.0.1:8765", "job-origin-request-0001",
            "olfxw_job-origin-token-0123456789-abcdefgh", "ABCDEFG234567");
        pairingStore.SavePendingPairIdentity(new(workerId, fingerprint, "2", pluginId,
            "job-origin-request-0001", "pending", DateTimeOffset.UtcNow.AddMinutes(5)),
            "http://127.0.0.1:8765", pluginId, "job-origin-request-0001");
        Assert.True(pairingStore.BeginConfirmation("job-origin-request-0001", "http://127.0.0.1:8765"));
        Assert.True(pairingStore.MarkWorkerConfirmed("job-origin-request-0001", "http://127.0.0.1:8765"));
        Assert.True(pairingStore.ConfirmPair("job-origin-request-0001", "http://127.0.0.1:8765", workerId, fingerprint, "2"));
        var credentials = pairingStore.Load()!;

        var job = NewJob();
        job.WorkerTasks.Add(new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 10_000, StartMs = 0, EndMs = 10_000,
            IdempotencyKey = "origin-task", ManifestJson = "manifest"
        });
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        var saved = new SceneIlluminationJobStore(directory.Path).Create(job);
        var reopened = new SceneIlluminationJobStore(directory.Path).Find(saved.Id)!;
        var savedTask = Assert.Single(reopened.WorkerTasks);

        Assert.Equal(credentials.PairingGeneration, reopened.WorkerPairingGeneration);
        Assert.Equal(workerId, reopened.WorkerId);
        Assert.Equal(fingerprint, reopened.WorkerFingerprint);
        Assert.Equal(pluginId, reopened.WorkerPluginId);
        Assert.Equal(reopened.WorkerPairingGeneration, savedTask.WorkerPairingGeneration);
        Assert.Equal(reopened.WorkerId, savedTask.WorkerId);
        Assert.True(SceneIlluminationJobStore.IsBoundToPairing(reopened, credentials));
        var replacementGeneration = credentials with { PairingGeneration = Guid.NewGuid().ToString("N") };
        Assert.False(SceneIlluminationJobStore.IsBoundToPairing(reopened, replacementGeneration));
    }

    [Theory(DisplayName = "ILLUM-005 @unit restart recovery finalizes a last persisted draft only for its original pairing")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartAfterLastTaskDraftCommitHonorsSameOrChangedPairing(bool replacePairing)
    {
        using var directory = new TempDir();
        var pairingStore = new SceneIlluminationWorkerConfigurationStore(directory.Path);
        var pluginId = pairingStore.GetOrCreatePluginId();
        var workerAId = "b58f5ff1-62ed-4e27-a66e-727b862b47e2";
        var workerAFingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(workerAId))).ToLowerInvariant();
        pairingStore.ReservePairing("http://127.0.0.1:8765", "restart-pairing-generation-a-0001",
            "olfxw_restart-generation-a-token-0123456789", "ABCDEFG234567");
        pairingStore.SavePendingPairIdentity(new(workerAId, workerAFingerprint, "2", pluginId,
            "restart-pairing-generation-a-0001", "pending", DateTimeOffset.UtcNow.AddMinutes(5)),
            "http://127.0.0.1:8765", pluginId, "restart-pairing-generation-a-0001");
        Assert.True(pairingStore.BeginConfirmation("restart-pairing-generation-a-0001", "http://127.0.0.1:8765"));
        Assert.True(pairingStore.MarkWorkerConfirmed("restart-pairing-generation-a-0001", "http://127.0.0.1:8765"));
        Assert.True(pairingStore.ConfirmPair("restart-pairing-generation-a-0001", "http://127.0.0.1:8765", workerAId, workerAFingerprint, "2"));
        var credentialsA = pairingStore.Load()!;

        var scene = new SceneIlluminationSelection(0, 1000);
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
            WorkerJobId = "worker-a-job", Status = "inference", IdempotencyKey = "restart-last-draft-task"
        };
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), RequestItemKey = "restart-last-draft-item",
            IdempotencyKey = "restart-last-draft-job", Status = "inference", PlanPrepared = true,
            SelectedScenes = new() { scene }, PlannedScenes = new() { scene }, WorkerTasks = new() { task }
        };
        SceneIlluminationJobStore.BindToPairing(job, credentialsA);
        var jobs = new SceneIlluminationJobStore(directory.Path);
        var saved = jobs.Create(job);

        var faulted = new SceneIlluminationJobStore(directory.Path, point =>
        {
            if (point == "job.update.after-commit") throw new IOException("simulated process loss after task-draft commit");
        });
        Assert.Throws<IOException>(() => faulted.Update(saved.Id, value =>
        {
            var finalTask = value.WorkerTasks.Single();
            finalTask.Status = "completed";
            finalTask.DraftJson = "validated task draft";
            finalTask.ResultJson = "validated worker receipt";
        }));
        var restartedJob = new SceneIlluminationJobStore(directory.Path).Find(saved.Id)!;
        Assert.Equal("inference", restartedJob.Status);
        Assert.Equal("completed", restartedJob.WorkerTasks.Single().Status);
        Assert.NotEmpty(restartedJob.WorkerTasks.Single().DraftJson!);

        if (replacePairing)
        {
            pairingStore.ForgetLocalPairing(explicitlyConfirmed: true);
            var pluginIdB = pairingStore.GetOrCreatePluginId();
            var workerBId = "d142f132-bdbd-473e-8e4d-b00e77d5cc35";
            var workerBFingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(workerBId))).ToLowerInvariant();
            pairingStore.ReservePairing("http://127.0.0.1:8766", "restart-pairing-generation-b-0001",
                "olfxw_restart-generation-b-token-0123456789", "HIJKLMN234567");
            pairingStore.SavePendingPairIdentity(new(workerBId, workerBFingerprint, "2", pluginIdB,
                "restart-pairing-generation-b-0001", "pending", DateTimeOffset.UtcNow.AddMinutes(5)),
                "http://127.0.0.1:8766", pluginIdB, "restart-pairing-generation-b-0001");
            Assert.True(pairingStore.BeginConfirmation("restart-pairing-generation-b-0001", "http://127.0.0.1:8766"));
            Assert.True(pairingStore.MarkWorkerConfirmed("restart-pairing-generation-b-0001", "http://127.0.0.1:8766"));
            Assert.True(pairingStore.ConfirmPair("restart-pairing-generation-b-0001", "http://127.0.0.1:8766", workerBId, workerBFingerprint, "2"));
        }

        var recovered = await StudioService.RecoverPersistedSceneIlluminationCompletionAsync(
            directory.Path, saved.Id, CancellationToken.None);
        if (replacePairing)
        {
            Assert.Equal("failed", recovered.Status);
            Assert.Equal("worker_pairing_mismatch", recovered.ErrorCode);
            Assert.Null(recovered.WorkerTasks.Single().DraftJson);
            Assert.Null(recovered.WorkerTasks.Single().ResultJson);
            Assert.True(recovered.Invalidated);
            var withheld = SceneIlluminationResultResponse.From(recovered, revisionsCurrent: true);
            Assert.False(withheld.Available);
            Assert.Null(withheld.Result);
            Assert.Empty(withheld.Scenes);
        }
        else
        {
            Assert.Equal("completed", recovered.Status);
            Assert.Empty(recovered.ErrorCode);
            Assert.Equal("validated task draft", recovered.WorkerTasks.Single().DraftJson);
        }
    }

    [Fact(DisplayName = "ILLUM-005 @unit identical retry resolves before stale revision checks")]
    public void IdenticalRetryReturnsRecordedJobDespiteNewlyComputedRevisionAndDifferentBodyConflicts()
    {
        using var directory = new TempDir();
        var store = new SceneIlluminationJobStore(directory.Path);
        var original = NewJob();
        var recorded = store.Create(original);
        var identical = NewJob();
        identical.BoundaryFingerprint = new string('b', 64);

        Assert.Equal(recorded.Id, store.FindByIdempotency("movie", "request-1", identical.SelectedScenes,
            identical.ExpectedSourceRevision, identical.ExpectedBoundaryRevision, identical.Layout, identical.TrackId, identical.TrackRevision)!.Id);
        Assert.Equal(recorded.Id, store.CreateOrGet(identical, () => throw new InvalidOperationException("live state changed")).Id);
        var changed = NewJob();
        changed.SelectedScenes[0] = new SceneIlluminationSelection(0, 20_000);
        Assert.Throws<InvalidOperationException>(() => store.FindByIdempotency("movie", "request-1", changed.SelectedScenes,
            changed.ExpectedSourceRevision, changed.ExpectedBoundaryRevision, changed.Layout, changed.TrackId, changed.TrackRevision));
    }

    [Fact(DisplayName = "ILLUM-005 @unit job creation checks source revision inside the idempotency lock")]
    public void CreateOrGetValidatesRevisionUnderTheAtomicIdempotencyGate()
    {
        using var directory = new TempDir();
        var store = new SceneIlluminationJobStore(directory.Path);
        var job = NewJob();
        Assert.Throws<InvalidOperationException>(() => store.CreateOrGet(job, () => false));
        Assert.Null(store.Find(job.Id));
    }

    [Fact(DisplayName = "ILLUM-005 @unit new empty-task job pins configured manifest before planning or POST")]
    public void EmptyInitialJobDurablyPinsConfiguredManifestIdentityBeforeAnyTaskExists()
    {
        using var directory = new TempDir();
        var store = new SceneIlluminationJobStore(directory.Path);
        var job = NewJob();
        job.Status = "preparing";
        job.PlanPrepared = false;
        Assert.Empty(job.WorkerTasks);
        var created = store.Create(job);
        var configuredDigest = new string('a', 64);
        var modelDigest = new string('b', 64);

        var pinned = store.PinWorkerManifestIdentity(created.Id, configuredDigest, modelDigest)!;
        Assert.Empty(pinned.WorkerTasks);
        var reopened = new SceneIlluminationJobStore(directory.Path).Find(created.Id)!;
        Assert.Equal(configuredDigest, reopened.ExpectedSubmissionManifestDigest);
        Assert.Equal(modelDigest, reopened.ExpectedModelManifestDigest);

        var plannedTask = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
            Status = "preparing", ManifestJson = "planned manifest",
            ExpectedManifestDigest = reopened.ExpectedSubmissionManifestDigest
        };
        store.Update(created.Id, value => value.WorkerTasks.Add(plannedTask));
        Assert.Equal(configuredDigest, new SceneIlluminationJobStore(directory.Path).Find(created.Id)!.WorkerTasks.Single().ExpectedManifestDigest);
        Assert.Throws<InvalidOperationException>(() => store.PinWorkerManifestIdentity(created.Id,
            new string('c', 64), modelDigest));
    }

    [Fact(DisplayName = "ILLUM-005 @unit ambiguous in-flight submission remains durable until worker identity is reconciled")]
    public void CancellationDoesNotDiscardAnAmbiguousSubmissionManifest()
    {
        using var directory = new TempDir();
        var store = new SceneIlluminationJobStore(directory.Path);
        var job = NewJob();
        job.Status = "preparing";
        job.PlanPrepared = true;
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 10_000, StartMs = 0, EndMs = 10_000,
            Status = "preparing", ManifestJson = "durable-idempotent-manifest"
        };
        job.WorkerTasks.Add(task);
        var created = store.Create(job);

        Assert.True(store.TryMarkWorkerSubmission(created.Id, task));
        Assert.Equal("submitting", store.Find(created.Id)!.WorkerTasks.Single().Status);
        Assert.Equal("canceling", store.RequestCancel(created.Id)!.Status);
        var afterCancelRequest = store.Find(created.Id)!;
        Assert.Null(afterCancelRequest.WorkerTasks.Single().WorkerJobId);
        Assert.Equal("durable-idempotent-manifest", afterCancelRequest.WorkerTasks.Single().ManifestJson);
        Assert.False(afterCancelRequest.CancellationAcknowledged);
        Assert.False(store.TryMarkWorkerSubmission(created.Id, task));
    }

    [Fact(DisplayName = "ILLUM-005 @unit planned unsubmitted tasks remain recoverably preparing after restart")]
    public void PreparingStateAndPlannedManifestsCanBeReclaimedAfterStoreReopen()
    {
        using var directory = new TempDir();
        var scene = new SceneIlluminationSelection(0, 10_000);
        var job = NewJob();
        job.Status = "preparing";
        job.PlanPrepared = true;
        job.SelectedScenes = new() { scene };
        job.PlannedScenes = new() { scene };
        job.WorkerTasks = new() { new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 10_000, StartMs = 0, EndMs = 10_000,
            Status = "preparing", ManifestJson = "durable-manifest", PlannedInputTimestampsMs = new() { 100, 142, 183 }
        } };
        var first = new SceneIlluminationJobStore(directory.Path);
        var saved = first.Create(job);

        var reopened = new SceneIlluminationJobStore(directory.Path);
        var recovered = reopened.Find(saved.Id)!;
        Assert.Equal("preparing", recovered.Status);
        Assert.True(recovered.PlanPrepared);
        Assert.Null(recovered.WorkerTasks.Single().WorkerJobId);
        Assert.Equal("durable-manifest", recovered.WorkerTasks.Single().ManifestJson);
        Assert.True(reopened.TryClaimPreparation(saved.Id, "restart-worker", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(45)));
    }

    [Fact(DisplayName = "ILLUM-005 @unit late submit response cannot overwrite terminal cancellation")]
    public void DelayedOriginalSubmitResponseCannotUndoCancelAcknowledgedByIdempotentRecovery()
    {
        using var directory = new TempDir();
        var store = new SceneIlluminationJobStore(directory.Path);
        var job = NewJob();
        job.Status = "preparing";
        job.PlanPrepared = true;
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 10_000, StartMs = 0, EndMs = 10_000,
            Status = "preparing", ManifestJson = "durable-manifest"
        };
        job.WorkerTasks = new() { task };
        var created = store.Create(job);
        Assert.True(store.TryMarkWorkerSubmission(created.Id, task));
        Assert.Equal("canceling", store.RequestCancel(created.Id)!.Status);
        var workerJobId = Guid.NewGuid().ToString();
        store.Update(created.Id, current =>
        {
            current.WorkerTasks.Single().WorkerJobId = workerJobId;
            current.WorkerTasks.Single().Status = "canceled";
            current.WorkerTasks.Single().ManifestJson = null;
            current.Status = "canceled";
            current.CancelRequested = false;
            current.CancellationAcknowledged = true;
        });
        var canceled = store.Find(created.Id)!;
        var cursor = canceled.EventCursor;

        var recorded = store.TryRecordWorkerSubmissionResponse(created.Id, task,
            new SceneIlluminationWorkerStatus(workerJobId, "queued", 1, null, null));

        Assert.False(recorded);
        Assert.Equal("canceled", store.Find(created.Id)!.Status);
        Assert.Equal("canceled", store.Find(created.Id)!.WorkerTasks.Single().Status);
        Assert.Equal(cursor, store.Find(created.Id)!.EventCursor);
    }

    [Fact(DisplayName = "ILLUM-005 @unit invalidated result can still recover receipt identity for cancellation")]
    public void InvalidatedSubmissionRecoversWorkerJobIdOnlyAfterExplicitCancelRequest()
    {
        using var directory = new TempDir();
        var store = new SceneIlluminationJobStore(directory.Path);
        var job = NewJob();
        job.Status = "preparing";
        job.PlanPrepared = true;
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 10_000, StartMs = 0, EndMs = 10_000,
            Status = "preparing", ManifestJson = "durable-manifest"
        };
        job.WorkerTasks = new() { task };
        var created = store.Create(job);
        Assert.True(store.TryMarkWorkerSubmission(created.Id, task));
        store.Update(created.Id, current =>
        {
            current.Invalidated = true;
            current.Status = "failed";
            current.ErrorCode = "scene_preparation_invalid";
        });
        Assert.False(store.TryRecordWorkerSubmissionResponse(created.Id, task,
            new SceneIlluminationWorkerStatus(Guid.NewGuid().ToString(), "queued", 1, null, null)));

        store.RequestCancel(created.Id);
        var receiptId = Guid.NewGuid().ToString();
        Assert.True(store.TryRecordWorkerSubmissionResponse(created.Id, task,
            new SceneIlluminationWorkerStatus(receiptId, "queued", 1, null, null)));
        var recovered = store.Find(created.Id)!;
        Assert.True(recovered.Invalidated);
        Assert.True(recovered.CancelRequested);
        Assert.False(recovered.CancellationAcknowledged);
        Assert.Equal("canceling", recovered.Status);
        Assert.Equal(receiptId, recovered.WorkerTasks.Single().WorkerJobId);
        Assert.Equal("cancel_requested", recovered.WorkerTasks.Single().Status);
    }

    [Fact(DisplayName = "ILLUM-005 @unit late completion remains unacknowledged after transient error replacement")]
    public void LateCompletionFlagSurvivesWorkerOfflineErrorAndPreventsLaterCancellationAck()
    {
        using var directory = new TempDir();
        var job = NewJob();
        job.Status = "canceling";
        job.Invalidated = true;
        job.LateCompletionObserved = true;
        job.CancelRequested = true;
        job.CancellationAcknowledged = false;
        job.ErrorCode = "worker_offline";
        job.WorkerTasks = new()
        {
            new SceneIlluminationWorkerTask
            {
                ParentSceneStartMs = 0, ParentSceneEndMs = 10_000, StartMs = 0, EndMs = 10_000,
                WorkerJobId = "worker-a-completed", Status = "completed"
            },
            new SceneIlluminationWorkerTask
            {
                ParentSceneStartMs = 10_000, ParentSceneEndMs = 20_000, StartMs = 10_000, EndMs = 20_000,
                WorkerJobId = "worker-b-failed", Status = "failed"
            }
        };
        var store = new SceneIlluminationJobStore(directory.Path);
        var saved = store.Create(job);
        var reopened = new SceneIlluminationJobStore(directory.Path).Find(saved.Id)!;
        Assert.True(reopened.LateCompletionObserved);
        Assert.Equal("worker_offline", reopened.ErrorCode);

        var reconciled = StudioService.CancelSceneIlluminationJob(new SceneIlluminationJobStore(directory.Path), saved.Id,
            "Repeated cancellation status refresh.");

        Assert.False(reconciled.CancellationAcknowledged);
        Assert.True(reconciled.CancelRequested);
        Assert.True(reconciled.LateCompletionObserved);
        Assert.Equal("worker_offline", reconciled.ErrorCode);
        Assert.Equal("failed", reconciled.Status);
    }

    [Fact(DisplayName = "ILLUM-005 @unit ambiguous late submit records identity without undoing cancellation")]
    public void SubmissionResponseDuringCancellationIsRecordedOnlyForFurtherCancelReconciliation()
    {
        using var directory = new TempDir();
        var store = new SceneIlluminationJobStore(directory.Path);
        var job = NewJob();
        job.Status = "preparing";
        job.PlanPrepared = true;
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 10_000, StartMs = 0, EndMs = 10_000,
            Status = "preparing", ManifestJson = "durable-manifest"
        };
        job.WorkerTasks = new() { task };
        var created = store.Create(job);
        Assert.True(store.TryMarkWorkerSubmission(created.Id, task));
        store.RequestCancel(created.Id);
        var workerJobId = Guid.NewGuid().ToString();

        Assert.True(store.TryRecordWorkerSubmissionResponse(created.Id, task,
            new SceneIlluminationWorkerStatus(workerJobId, "queued", 1, null, null)));
        var current = store.Find(created.Id)!;
        Assert.Equal("canceling", current.Status);
        Assert.True(current.CancelRequested);
        Assert.Equal(workerJobId, current.WorkerTasks.Single().WorkerJobId);
        Assert.Equal("cancel_requested", current.WorkerTasks.Single().Status);
    }

    [Fact(DisplayName = "ILLUM-005 @unit multi-scene prefix cannot claim a complete job result")]
    public void JobResponseDoesNotMarkPrefixTasksAsAvailableOrResolved()
    {
        var job = NewJob();
        job.Status = "completed";
        job.PlanPrepared = false;
        job.SelectedScenes.Add(new SceneIlluminationSelection(10_000, 20_000));
        job.WorkerTasks.Add(new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 10_000, StartMs = 1000, EndMs = 2000,
            WorkerJobId = Guid.NewGuid().ToString(), Status = "completed", DraftJson = "{}"
        });

        var response = SceneIlluminationJobResponse.From(job);

        Assert.False(response.ResultAvailable);
        Assert.Equal(0, response.Scenes.Resolved);
        Assert.Equal(2, response.Scenes.Unresolved);
    }

    [Fact(DisplayName = "ILLUM-005 @unit source and boundary revisions ignore labels but bind semantic time")]
    public void SemanticRevisionsIgnoreLabelsAndDetectionRunIdsButBindSourceAndBoundaryTimes()
    {
        var source = new SceneCutSource { Path = "/proxy", Size = 10, MtimeUtc = "2026-01-01T00:00:00.0000000Z" };
        var first = new SceneCutDocument { Detector = new SceneCutDetectorSettings(), DetectionGeneration = "one" };
        var relabeled = new SceneCutDocument { Detector = new SceneCutDetectorSettings(), DetectionGeneration = "two" };

        Assert.Equal(SceneIlluminationBoundaryIdentity.SourceRevision(source, first), SceneIlluminationBoundaryIdentity.SourceRevision(source, relabeled));
        Assert.Equal(SceneIlluminationBoundaryIdentity.MarkerRevision(10, new long[] { 2000, 1000, 1000 }),
            SceneIlluminationBoundaryIdentity.MarkerRevision(10, new long[] { 1000, 2000 }));
        Assert.NotEqual(SceneIlluminationBoundaryIdentity.SourceRevision(source, first),
            SceneIlluminationBoundaryIdentity.SourceRevision(new SceneCutSource { Path = source.Path, Size = 11, MtimeUtc = source.MtimeUtc }, first));
        Assert.NotEqual(SceneIlluminationBoundaryIdentity.SourceRevision(source, first, "/movie/a.mkv"),
            SceneIlluminationBoundaryIdentity.SourceRevision(source, first, "/movie/b.mkv"));
        Assert.NotEqual(SceneIlluminationBoundaryIdentity.MarkerRevision(10, new long[] { 1000 }),
            SceneIlluminationBoundaryIdentity.MarkerRevision(10, new long[] { 1100 }));
    }

    [Fact(DisplayName = "ILLUM-005 @unit planner intervals normalize authoritative cuts without unvalidated candidates")]
    public void PlannerIntervalsNormalizeExistingCutsAndMarkCandidatesUnvalidated()
    {
        var plan = SceneIntervalPlanner.Plan(new SceneBoundarySnapshot(30_000, new long[] { 10_000, 10_000, 20_000 }), 21_000);

        Assert.Equal(new[] { (0L, 10_000L), (10_000L, 20_000L), (20_000L, 30_000L) },
            plan.Windows.Select(window => (window.ProposedRangeStartMs, window.ProposedRangeEndMs)));
        Assert.All(plan.Windows, window => Assert.True(window.IsUnvalidatedProposal));
    }

    [Fact(DisplayName = "ILLUM-005 @unit expired preparation lease cannot be renewed by its former owner")]
    public void ExpiredPreparationLeaseCannotBeRevived()
    {
        using var directory = new TempDir();
        var store = new SceneIlluminationJobStore(directory.Path);
        var job = NewJob();
        job.Status = "preparing";
        job.PreparationLeaseOwner = "former-owner";
        job.PreparationLeaseUntil = DateTimeOffset.UtcNow.AddMinutes(-1);
        var saved = store.Create(job);

        Assert.False(store.RenewPreparationLease(saved.Id, "former-owner", TimeSpan.FromMinutes(1)));
        Assert.Equal(job.PreparationLeaseUntil, store.Find(saved.Id)!.PreparationLeaseUntil);
    }

    [Fact(DisplayName = "ILLUM-005 @unit repeated finalization preserves acknowledged failed terminal cancellation")]
    public void RepeatedCancelFinalizerDoesNotEraseAcknowledgedInvalidatedCancellation()
    {
        using var directory = new TempDir();
        var job = NewJob();
        job.Status = "failed";
        job.Invalidated = true;
        job.CancellationAcknowledged = true;
        job.WorkerTasks = new() { new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 10_000, StartMs = 0, EndMs = 10_000,
            WorkerJobId = "original-worker-job", Status = "canceled"
        } };
        var store = new SceneIlluminationJobStore(directory.Path);
        var saved = store.Create(job);

        var finalized = StudioService.CancelSceneIlluminationJob(store, saved.Id, "repeat finalizer");

        Assert.Equal("failed", finalized.Status);
        Assert.True(finalized.CancellationAcknowledged);
        Assert.False(finalized.CancelRequested);
        Assert.Equal("canceled", finalized.WorkerTasks.Single().Status);
    }

    [Theory(DisplayName = "ILLUM-005 @unit receipt-error update cannot reopen terminal job outside pending cancellation")]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("canceled")]
    public void ReceiptErrorUpdatePreservesTerminalStatus(string terminalStatus)
    {
        using var directory = new TempDir();
        var job = NewJob();
        job.Status = terminalStatus;
        job.ErrorCode = "terminal-code";
        var store = new SceneIlluminationJobStore(directory.Path);
        var saved = store.Create(job);
        var cursor = saved.EventCursor;

        var delayed = store.UpdateWhileNonterminalOrCancellationPending(saved.Id, value =>
        {
            value.Status = "submission_unconfirmed";
            value.ErrorCode = "worker_receipt_unconfirmed";
        })!;

        Assert.Equal(terminalStatus, delayed.Status);
        Assert.Equal("terminal-code", delayed.ErrorCode);
        Assert.Equal(cursor, delayed.EventCursor);
    }

    [Fact(DisplayName = "ILLUM-005 @unit receipt-error update remains available for a pending cancellation")]
    public void ReceiptErrorUpdateCanRefreshGenuinelyPendingCancellation()
    {
        using var directory = new TempDir();
        var job = NewJob();
        job.Status = "canceling";
        job.CancelRequested = true;
        job.CancellationAcknowledged = false;
        var store = new SceneIlluminationJobStore(directory.Path);
        var saved = store.Create(job);

        var pending = store.UpdateWhileNonterminalOrCancellationPending(saved.Id, value =>
            value.ErrorCode = "worker_receipt_unconfirmed")!;

        Assert.Equal("canceling", pending.Status);
        Assert.True(pending.CancelRequested);
        Assert.False(pending.CancellationAcknowledged);
        Assert.Equal("worker_receipt_unconfirmed", pending.ErrorCode);
    }

    [Fact(DisplayName = "ILLUM-005 @unit stale cancellation pending transition cannot erase terminal acknowledgment")]
    public void PendingCancellationTransitionIsAtomicallyFencedByAcknowledgedTerminalState()
    {
        using var directory = new TempDir();
        var job = NewJob();
        job.Status = "canceled";
        job.CancelRequested = false;
        job.CancellationAcknowledged = true;
        var store = new SceneIlluminationJobStore(directory.Path);
        var saved = store.Create(job);
        var cursor = saved.EventCursor;

        var delayed = store.UpdateWhileCancellationPending(saved.Id, value =>
        {
            value.Status = "canceling";
            value.CancellationAcknowledged = false;
        })!;

        Assert.Equal("canceled", delayed.Status);
        Assert.True(delayed.CancellationAcknowledged);
        Assert.False(delayed.CancelRequested);
        Assert.Equal(cursor, delayed.EventCursor);
    }

    [Fact(DisplayName = "ILLUM-005 @unit preparation mutation rechecks lease time after waiting for store lock")]
    public async Task PreparationMutationUsesCurrentTimeAfterLockWait()
    {
        using var directory = new TempDir();
        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        DateTimeOffset Clock() => new(Interlocked.Read(ref nowTicks), TimeSpan.Zero);
        using var lockEntered = new ManualResetEventSlim();
        using var releaseLock = new ManualResetEventSlim();
        var store = new SceneIlluminationJobStore(directory.Path, point =>
        {
            if (point == "job.update.after-commit")
            {
                lockEntered.Set();
                releaseLock.Wait();
            }
        }, Clock);
        var job = NewJob();
        job.Status = "preparing";
        job.PreparationLeaseOwner = "lease-owner";
        job.PreparationLeaseUntil = Clock().AddSeconds(10);
        var saved = store.Create(job);
        var holdingUpdate = Task.Run(() => store.Update(saved.Id, value => value.Message = "hold store lock"));
        Assert.True(lockEntered.Wait(TimeSpan.FromSeconds(5)));
        var attemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleTimeAttempt = Task.Run(() =>
        {
            var capturedBeforeLock = Clock();
            attemptStarted.SetResult();
            return store.TryUpdatePreparation(saved.Id, "lease-owner", capturedBeforeLock,
                value => value.Message = "must not commit after expiry");
        });
        await attemptStarted.Task;
        Assert.False(staleTimeAttempt.IsCompleted);
        Interlocked.Exchange(ref nowTicks, Clock().AddSeconds(11).UtcTicks);
        releaseLock.Set();
        await holdingUpdate;

        Assert.False(await staleTimeAttempt);
        Assert.Equal("hold store lock", store.Find(saved.Id)!.Message);
    }

    [Fact(DisplayName = "ILLUM-005 @unit guarded refresh cannot reopen acknowledged terminal cancellation")]
    public void GuardedRefreshLeavesAcknowledgedCancellationAndCursorUntouched()
    {
        using var directory = new TempDir();
        var store = new SceneIlluminationJobStore(directory.Path);
        var job = NewJob();
        job.Status = "canceled";
        job.CancellationAcknowledged = true;
        job.CancelRequested = false;
        var saved = store.Create(job);
        var cursor = saved.EventCursor;

        var refreshed = store.UpdateUnlessTerminalOrCancelRequested(saved.Id, value => value.Status = "queued")!;

        Assert.Equal("canceled", refreshed.Status);
        Assert.True(refreshed.CancellationAcknowledged);
        Assert.False(refreshed.CancelRequested);
        Assert.Equal(cursor, refreshed.EventCursor);
    }

    private static SceneIlluminationJob NewJob() => new()
    {
        Id = Guid.NewGuid().ToString("N"), ItemId = "movie", RequestItemKey = "movie", IdempotencyKey = "request-1",
        Status = "failed", ErrorCode = "worker_unavailable", BoundaryFingerprint = new string('a', 64),
        ExpectedSourceRevision = new string('c', 64), ExpectedBoundaryRevision = new string('d', 64), Layout = "LAYOUT_5_0",
        TrackId = "track", TrackRevision = "revision-1",
        SelectedScenes = new List<SceneIlluminationSelection> { new(0, 10_000) }
    };

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "olfx-limo-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
