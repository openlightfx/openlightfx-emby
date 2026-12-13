using System.Net;
using System.Text;
using System.Text.Json;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

[Collection("Scene illumination GPU fence")]
public sealed class SceneIlluminationWorkerClientTests
{
    private const string Token = "test-worker-token-0123456789-abcdefgh";
    private const string PairCredential = "olfxw_pairing-test-token-0123456789-abcdefgh";
    private static string ValidManifestJson() => SceneIlluminationHttpWorkerClient.BuildManifestJson(new SceneIlluminationWorkerManifest(
        "lookup-idempotency-key", "lookup-scene-key", "lookup-boundary", 0, 125,
        new[] { new SceneIlluminationWorkerFrame(0, Encoding.UTF8.GetBytes("frame-0")),
            new SceneIlluminationWorkerFrame(42, Encoding.UTF8.GetBytes("frame-1")),
            new SceneIlluminationWorkerFrame(83, Encoding.UTF8.GetBytes("frame-2")) },
        SceneIlluminationHttpWorkerClient.PreviewProfileId));

    private static SceneIlluminationWorkerCredentials Credentials(string token = Token, string generation = "pair-generation-a") => new("http://127.0.0.1:8765", token)
    {
        PluginId = "test-plugin", WorkerId = "b58f5ff1-62ed-4e27-a66e-727b862b47e2",
        WorkerFingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.ASCII.GetBytes("b58f5ff1-62ed-4e27-a66e-727b862b47e2"))).ToLowerInvariant(), ProtocolVersion = "2",
        PairingGeneration = generation
    };

    [Fact(DisplayName = "ILLUM-005 @unit playback callbacks stay prompt during blocked initiation and reject late admission")]
    public async Task PlaybackCallbacksRemainPromptWhileInitiationBlocksAndLateAdmissionIsRejected()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        Assert.True(SceneIlluminationPlaybackFence.ConfirmWorkerIdle());
        using (var pendingLease = SceneIlluminationPlaybackFence.TryReserveDispatch())
        {
            Assert.NotNull(pendingLease);
            var initiationBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAdmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = 0;
            var pendingDispatch = Task.Run(async () =>
            {
                initiationBlocked.TrySetResult();
                await releaseAdmission.Task;
                if (!SceneIlluminationPlaybackFence.TryAdmitDispatch(pendingLease!)) return false;
                Interlocked.Increment(ref starts);
                return true;
            });
            await initiationBlocked.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Run(() => SceneIlluminationPlaybackFence.ReportPlaybackStart(
                "pending-admission", "item", "play", 1)).WaitAsync(TimeSpan.FromSeconds(2));
            releaseAdmission.TrySetResult();
            Assert.False(await pendingDispatch.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(0, starts);
        }

        SceneIlluminationPlaybackFence.ResetForTests();
        Assert.True(SceneIlluminationPlaybackFence.ConfirmWorkerIdle());
        using var admittedLease = SceneIlluminationPlaybackFence.TryReserveDispatch();
        Assert.NotNull(admittedLease);
        var requestStartEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRequestStart = new ManualResetEventSlim();
        var admittedDispatch = Task.Run(() =>
        {
            if (!SceneIlluminationPlaybackFence.TryAdmitDispatch(admittedLease!)
                || !SceneIlluminationPlaybackFence.TryCommitDispatchStart(admittedLease!)) return false;
            requestStartEntered.TrySetResult();
            if (!releaseRequestStart.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("request start barrier timed out");
            return true; // Already admitted before playback; remote delivery has no zero-window guarantee.
        });
        try
        {
            await requestStartEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Run(() => SceneIlluminationPlaybackFence.ReportPlaybackStart(
                "admitted-before-playback", "item", "play", 2)).WaitAsync(TimeSpan.FromSeconds(2));
            releaseRequestStart.Set();
            Assert.True(await admittedDispatch.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Contains("admitted-before-playback", SceneIlluminationPlaybackFence.ActiveSessionIds);
        }
        finally { releaseRequestStart.Set(); }
    }

    [Fact(DisplayName = "ILLUM-005 @unit GPU yield coordination covers multiple sessions and resumes only after all stop")]
    public async Task GpuYieldCoordinatorSerializesSessionTransitionsAndUsesAuthenticatedEndpoints()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var calls = new List<string>();
        var workerState = "available";
        long generation = 3;
        var handler = new FakeHandler(request =>
        {
            Assert.Equal(Token, request.Headers.Authorization?.Parameter);
            lock (calls) calls.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath == "/v1/capabilities")
                return Task.FromResult(GpuCapabilities(workerState, generation));
            if (request.RequestUri.AbsolutePath.EndsWith("/yield", StringComparison.Ordinal))
            {
                Assert.Null(request.Content);
                workerState = "yielded";
                generation++;
                return Task.FromResult(Json(HttpStatusCode.OK, $$"""{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":{{generation}}}"""));
            }
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal(generation, body.RootElement.GetProperty("expectedFenceGeneration").GetInt64());
            workerState = "available";
            return Task.FromResult(Json(HttpStatusCode.OK, $$"""{"state":"available","active":true,"resumed":true,"modelsLoaded":false,"modelsLoadedByRequest":false,"resumable":false,"fenceGeneration":{{generation}}}"""));
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => Credentials(),
            value => new SceneIlluminationHttpWorkerClient(value, handler));

        await Task.WhenAll(
            coordinator.ReconcileAsync(new[] { "session-a", "session-b" }),
            coordinator.ReconcileAsync(new[] { "session-b", "session-a" }));
        await coordinator.ReconcileAsync(new[] { "session-b" });
        Assert.Equal(new[] { "/v1/gpu/yield", "/v1/capabilities" }, calls);
        await coordinator.ReconcileAsync(Array.Empty<string>());
        Assert.Equal(new[] { "/v1/gpu/yield", "/v1/capabilities", "/v1/gpu/resume", "/v1/capabilities" }, calls);

        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit unsent playback deferral persists its plan and waiting reason")]
    public void DeferralPersistsWaitingStateWithoutDiscardingTheScenePlan()
    {
        using var temp = new TempDir();
        var credentials = PrepareConfirmedPairing(temp.Path);
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
            IdempotencyKey = "persistent-waiting-task", ManifestJson = "{}", Status = "preparing"
        };
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), RequestItemKey = "persistent-waiting-item",
            IdempotencyKey = "persistent-waiting-job", Status = "preparing", PlanPrepared = true,
            PlannedScenes = new() { new SceneIlluminationSelection(0, 1000) }, WorkerTasks = new() { task }
        };
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        var jobs = new SceneIlluminationJobStore(temp.Path);
        jobs.Create(job);
        Assert.True(jobs.TryMarkWorkerSubmission(job.Id, task));
        Assert.True(jobs.TryDeferWorkerSubmissionForPlayback(job.Id, task, submissionAttemptMarkedByThisCall: true));
        var persisted = jobs.Find(job.Id)!;
        Assert.Equal("waiting_for_playback", Assert.Single(persisted.WorkerTasks).Status);
        Assert.Contains("playback", persisted.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(persisted.PlanPrepared);
        Assert.Equal(new SceneIlluminationSelection(0, 1000), Assert.Single(persisted.PlannedScenes));
    }

    [Fact(DisplayName = "ILLUM-005 @unit repeated idle polls do not yield or cancel an active worker job")]
    public async Task ConfirmedIdlePreservesExistingWorkerWorkAcrossPolls()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var paths = new List<string>();
        Task<HttpResponseMessage> Respond(HttpRequestMessage request)
        {
            lock (paths) paths.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri!.AbsolutePath == "/v1/capabilities")
                return Task.FromResult(GpuCapabilities("available", 0));
            if (request.RequestUri.AbsolutePath == "/v1/jobs")
                return Task.FromResult(Json(HttpStatusCode.Accepted,
                    """{"jobId":"b58f5ff1-62ed-4e27-a66e-727b862b47e2","status":"queued","cursor":0,"result":null,"error":null}"""));
            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        }
        await using (var submitter = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token), new FakeHandler(Respond)))
        {
            var manifest = new SceneIlluminationWorkerManifest("idle-key", "idle-scene", "idle-revision", 0, 125,
                new[] { new SceneIlluminationWorkerFrame(0, Encoding.UTF8.GetBytes("frame-0")),
                    new SceneIlluminationWorkerFrame(42, Encoding.UTF8.GetBytes("frame-1")),
                    new SceneIlluminationWorkerFrame(83, Encoding.UTF8.GetBytes("frame-2")) },
                SceneIlluminationHttpWorkerClient.PreviewProfileId);
            Assert.Equal("queued", (await submitter.SubmitAsync(manifest, CancellationToken.None)).Status);
        }
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => Credentials(),
            value => new SceneIlluminationHttpWorkerClient(value, new FakeHandler(Respond)));
        await coordinator.ReconcileAsync(Array.Empty<string>());
        await coordinator.ReconcileAsync(Array.Empty<string>());
        Assert.Equal(1, paths.Count(path => path == "/v1/jobs"));
        Assert.Equal(1, paths.Count(path => path == "/v1/capabilities"));
        Assert.DoesNotContain("/v1/gpu/yield", paths);
        Assert.DoesNotContain(paths, path => path.EndsWith("/cancel", StringComparison.Ordinal));
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit unknown session snapshot cannot authorize idle resume")]
    public async Task FailedSessionSnapshotKeepsWorkerFencedAndAdmissionsClosed()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        SceneIlluminationPlaybackFence.MarkSessionSnapshotUnknown();
        var paths = new List<string>();
        var handler = new FakeHandler(request =>
        {
            lock (paths) paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(GpuCapabilities("yielded", 17));
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => Credentials(),
            value => new SceneIlluminationHttpWorkerClient(value, handler));
        await coordinator.ReconcileAsync(Array.Empty<string>());
        Assert.Empty(paths);
        Assert.False(SceneIlluminationPlaybackFence.IsWorkerAdmissionReady);
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit restart resumes a persisted idle fence without canceling jobs")]
    public async Task RestartWithNoPlaybackResumesExistingDurableFenceWithoutFreshYield()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var calls = new List<string>();
        var state = "yielded";
        var handler = new FakeHandler(async request =>
        {
            lock (calls) calls.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri!.AbsolutePath == "/v1/capabilities") return GpuCapabilities(state, 15);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(15, body.RootElement.GetProperty("expectedFenceGeneration").GetInt64());
            state = "available";
            return Json(HttpStatusCode.OK, """{"state":"available","active":true,"resumed":true,"modelsLoaded":true,"modelsLoadedByRequest":false,"resumable":false,"fenceGeneration":15}""");
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => Credentials(),
            value => new SceneIlluminationHttpWorkerClient(value, handler));
        await coordinator.ReconcileAsync(Array.Empty<string>());
        Assert.Equal(new[] { "/v1/capabilities", "/v1/gpu/resume", "/v1/capabilities" }, calls);
        Assert.True(SceneIlluminationPlaybackFence.IsWorkerAdmissionReady);
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit stale session observations cannot overwrite a newer active snapshot")]
    public async Task OlderVersionedSnapshotIsIgnored()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var calls = new List<string>();
        var handler = new FakeHandler(request =>
        {
            lock (calls) calls.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(request.RequestUri!.AbsolutePath == "/v1/capabilities"
                ? GpuCapabilities("yielded", 2)
                : Json(HttpStatusCode.OK, """{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":2}"""));
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => Credentials(),
            value => new SceneIlluminationHttpWorkerClient(value, handler));
        await coordinator.ReconcileAsync(new[] { "active" }, 20);
        await coordinator.ReconcileAsync(Array.Empty<string>(), 19);
        Assert.Equal(new[] { "/v1/gpu/yield", "/v1/capabilities" }, calls);
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit re-pair discards previous worker credentials and confirmations")]
    public async Task RePairDuringPlaybackOnlyUsesCurrentCredentialForYieldAndResume()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var calls = new List<string>();
        var states = new Dictionary<string, (string State, long Generation)>(StringComparer.Ordinal);
        SceneIlluminationWorkerCredentials current = Credentials();
        var handler = new FakeHandler(async request =>
        {
            var token = request.Headers.Authorization!.Parameter!;
            string state; long generation;
            lock (calls)
            {
                calls.Add(token);
                if (!states.TryGetValue(token, out var saved)) saved = ("available", 20);
                (state, generation) = saved;
            }
            if (request.RequestUri!.AbsolutePath == "/v1/capabilities")
                return GpuCapabilities(state, generation);
            if (request.RequestUri.AbsolutePath.EndsWith("/yield", StringComparison.Ordinal))
            {
                lock (calls) states[token] = ("yielded", ++generation);
                return Json(HttpStatusCode.OK, $$"""{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":{{generation}}}""");
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var expected = body.RootElement.GetProperty("expectedFenceGeneration").GetInt64();
            lock (calls) states[token] = ("available", generation);
            return Json(HttpStatusCode.OK, $$"""{"state":"available","active":true,"resumed":true,"modelsLoaded":true,"modelsLoadedByRequest":false,"resumable":false,"fenceGeneration":{{expected}}}""");
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => current,
            value => new SceneIlluminationHttpWorkerClient(value, handler), retryInterval: TimeSpan.Zero);
        await coordinator.ReconcileAsync(new[] { "session-a" });
        current = Credentials("replacement-worker-token-0123456789-abcdefgh", "pair-generation-b");
        await coordinator.ReconcileAsync(new[] { "session-a" });
        await coordinator.ReconcileAsync(Array.Empty<string>());
        var firstReplacementCall = calls.IndexOf(current.Token);
        Assert.True(firstReplacementCall > 0);
        Assert.All(calls.Take(firstReplacementCall), token => Assert.Equal(Token, token));
        Assert.All(calls.Skip(firstReplacementCall), token => Assert.Equal(current.Token, token));
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit forget during delayed yield prevents stale follow-up GPU requests")]
    public async Task DelayedYieldResponseAfterForgetIsDiscardedWithoutResume()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        var credentials = PrepareConfirmedPairing(temp.Path);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paths = new List<string>();
        var handler = new FakeHandler(async request =>
        {
            lock (paths) paths.Add(request.RequestUri!.AbsolutePath);
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return Json(HttpStatusCode.OK, """{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":1}""");
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => store.LoadForGpuOperations(),
            value => new SceneIlluminationHttpWorkerClient(value, handler));
        var pending = coordinator.ReconcileAsync(new[] { "forget-flight-session" });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.ForgetLocalPairing(explicitlyConfirmed: true);
        release.TrySetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        await coordinator.ReconcileAsync(Array.Empty<string>());
        Assert.Equal(new[] { "/v1/gpu/yield" }, paths);
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit revoking credential cannot dispatch GPU control")]
    public async Task FailedRevocationStateNeverAuthorizesGpuRequest()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        PrepareConfirmedPairing(temp.Path);
        Assert.NotNull(store.BeginRevocation());
        var requests = 0;
        var handler = new FakeHandler(_ =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(Json(HttpStatusCode.OK, "{}"));
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => store.LoadForGpuOperations(),
            value => new SceneIlluminationHttpWorkerClient(value, handler));
        await coordinator.ReconcileAsync(new[] { "revoking-session" });
        Assert.Equal(0, Volatile.Read(ref requests));
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit credential storage access is queued off the caller")]
    public async Task ReconcileReturnsWhilePairingLifecycleStorageIsBlocked()
    {
        var reads = 0;
        var handler = new FakeHandler(request => Task.FromResult(request.RequestUri!.AbsolutePath == "/v1/capabilities"
            ? GpuCapabilities("yielded", 1)
            : Json(HttpStatusCode.OK, """{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":1}""")));
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() =>
        {
            Interlocked.Increment(ref reads);
            return Credentials();
        }, value => new SceneIlluminationHttpWorkerClient(value, handler));
        await SceneIlluminationWorkerSubmissionGate.Lifecycle.WaitAsync();
        var held = true;
        try
        {
            var pending = coordinator.ReconcileAsync(new[] { "session-a" });
            Assert.Equal(0, Volatile.Read(ref reads));
            SceneIlluminationWorkerSubmissionGate.Lifecycle.Release();
            held = false;
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (held) SceneIlluminationWorkerSubmissionGate.Lifecycle.Release();
        }
        Assert.True(Volatile.Read(ref reads) > 0);
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit forget drops coordinator credentials without attempting resume")]
    public async Task ForgetDuringPlaybackDoesNotReuseCachedCredential()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var calls = new List<string>();
        SceneIlluminationWorkerCredentials? current = Credentials();
        var handler = new FakeHandler(request =>
        {
            lock (calls) calls.Add(request.Headers.Authorization!.Parameter!);
            return Task.FromResult(request.RequestUri!.AbsolutePath == "/v1/capabilities"
                ? GpuCapabilities("yielded", 6)
                : Json(HttpStatusCode.OK, """{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":6}"""));
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => current,
            value => new SceneIlluminationHttpWorkerClient(value, handler));
        await coordinator.ReconcileAsync(new[] { "session-a" });
        current = null;
        await coordinator.ReconcileAsync(Array.Empty<string>());
        Assert.Equal(new[] { Token, Token }, calls);
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit lost resume response reconciles with a fresh fence before retry")]
    public async Task AmbiguousResumeRequiresNewConfirmedYieldBeforeAnotherResume()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var calls = new List<string>();
        var resumeGenerations = new List<long>();
        var resumes = 0;
        long generation = 30;
        var workerState = "yielded";
        var handler = new FakeHandler(async request =>
        {
            lock (calls) calls.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri!.AbsolutePath == "/v1/capabilities")
                return GpuCapabilities(workerState, generation);
            if (request.RequestUri.AbsolutePath.EndsWith("/yield", StringComparison.Ordinal))
            {
                var next = Interlocked.Increment(ref generation);
                workerState = "yielded";
                return Json(HttpStatusCode.OK, $$"""{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":{{next}}}""");
            }
            if (Interlocked.Increment(ref resumes) == 1)
            {
                workerState = "available"; // Server accepted; only the HTTP response was lost.
                throw new HttpRequestException("simulated lost resume response");
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var expected = body.RootElement.GetProperty("expectedFenceGeneration").GetInt64();
            lock (calls) resumeGenerations.Add(expected);
            workerState = "available";
            return Json(HttpStatusCode.OK, $$"""{"state":"available","active":true,"resumed":true,"modelsLoaded":true,"modelsLoadedByRequest":false,"resumable":false,"fenceGeneration":{{expected}}}""");
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => Credentials(),
            value => new SceneIlluminationHttpWorkerClient(value, handler), _ => { }, TimeSpan.Zero);
        await coordinator.ReconcileAsync(Array.Empty<string>());
        await coordinator.ReconcileAsync(Array.Empty<string>());
        Assert.Equal(new[] { "/v1/capabilities", "/v1/gpu/resume", "/v1/capabilities" }, calls);
        Assert.Empty(resumeGenerations); // The coordinator reconciled the worker's explicit available state without yielding again.
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit equal old fence generation cannot confirm a new yield intent")]
    public async Task ReusedGenerationAfterResumeIsRejectedFailClosed()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var calls = new List<string>();
        var workerState = "yielded";
        var handler = new FakeHandler(async request =>
        {
            lock (calls) calls.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri!.AbsolutePath == "/v1/capabilities") return GpuCapabilities(workerState, 5);
            if (request.RequestUri.AbsolutePath.EndsWith("/yield", StringComparison.Ordinal))
            {
                workerState = "yielded";
                return Json(HttpStatusCode.OK, """{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":5}""");
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var expected = body.RootElement.GetProperty("expectedFenceGeneration").GetInt64();
            workerState = "available";
            return Json(HttpStatusCode.OK, $$"""{"state":"available","active":true,"resumed":true,"modelsLoaded":true,"modelsLoadedByRequest":false,"resumable":false,"fenceGeneration":{{expected}}}""");
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => Credentials(),
            value => new SceneIlluminationHttpWorkerClient(value, handler), retryInterval: TimeSpan.Zero);
        await coordinator.ReconcileAsync(Array.Empty<string>());
        await coordinator.ReconcileAsync(new[] { "session-a" });
        Assert.Equal("/v1/capabilities", calls[0]);
        Assert.Equal("/v1/gpu/resume", calls[1]);
        Assert.Contains("/v1/gpu/yield", calls.Skip(3));
        Assert.DoesNotContain("/v1/gpu/resume", calls.Skip(3));
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit idle reconciliation preserves worker jobs without yielding")]
    public async Task StartupWithoutPlayingSessionsAcceptsConfirmedIdleWithoutYielding()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var calls = new List<string>();
        var handler = new FakeHandler(request =>
        {
            lock (calls) calls.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(GpuCapabilities("available", 8));
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => Credentials(),
            value => new SceneIlluminationHttpWorkerClient(value, handler));
        await coordinator.ReconcileAsync(Array.Empty<string>());
        await coordinator.ReconcileAsync(Array.Empty<string>());
        Assert.Equal(new[] { "/v1/capabilities" }, calls);
        Assert.True(SceneIlluminationPlaybackFence.IsWorkerAdmissionReady);
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit start during delayed resume forces a fresh yield")]
    public async Task StartDuringAmbiguousResumeCannotLeaveWorkerUnfenced()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var calls = new List<string>();
        var resumeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long generation = 1;
        var workerState = "yielded";
        var handler = new FakeHandler(async request =>
        {
            lock (calls) calls.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri!.AbsolutePath == "/v1/capabilities")
                return GpuCapabilities(workerState, Volatile.Read(ref generation));
            if (request.RequestUri.AbsolutePath.EndsWith("/yield", StringComparison.Ordinal))
            {
                var next = Interlocked.Increment(ref generation);
                workerState = "yielded";
                return Json(HttpStatusCode.OK, $$"""{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":{{next}}}""");
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var expected = body.RootElement.GetProperty("expectedFenceGeneration").GetInt64();
            resumeEntered.TrySetResult();
            await releaseResume.Task.ConfigureAwait(false); // Simulate a delayed response even if the request was canceled.
            var current = Volatile.Read(ref generation);
            if (expected != current)
                return Json(HttpStatusCode.Conflict, $$"""{"error":"gpu_fence_stale","state":"yielded","resumed":false,"fenceGeneration":{{current}}}""");
            workerState = "available";
            return Json(HttpStatusCode.OK, $$"""{"state":"available","active":true,"resumed":true,"modelsLoaded":true,"modelsLoadedByRequest":false,"resumable":false,"fenceGeneration":{{expected}}}""");
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => Credentials(),
            value => new SceneIlluminationHttpWorkerClient(value, handler), retryInterval: TimeSpan.Zero);

        var idle = coordinator.ReconcileAsync(Array.Empty<string>());
        await resumeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var startDuringResume = coordinator.ReconcileAsync(new[] { "session-a" });
        releaseResume.TrySetResult();
        await Task.WhenAll(idle, startDuringResume).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("/v1/capabilities", calls[0]);
        Assert.Equal("/v1/gpu/resume", calls[1]);
        Assert.Contains("/v1/gpu/yield", calls.Skip(2));
        Assert.DoesNotContain("/v1/gpu/resume", calls.Skip(2));
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit disposal fences a queued resume and does not infer idle")]
    public async Task DisposeDuringYieldNeverSendsResume()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var calls = new List<string>();
        var yieldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseYield = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHandler(async request =>
        {
            lock (calls) calls.Add(request.RequestUri!.AbsolutePath);
            yieldEntered.TrySetResult();
            await releaseYield.Task.ConfigureAwait(false);
            return Json(HttpStatusCode.OK, """{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":4}""");
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => Credentials(),
            value => new SceneIlluminationHttpWorkerClient(value, handler));
        var pending = coordinator.ReconcileAsync(new[] { "session-a" });
        await yieldEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await coordinator.DisposeAsync();
        releaseYield.TrySetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "/v1/gpu/yield" }, calls);
    }

    [Fact(DisplayName = "ILLUM-005 @unit GPU yield failure remains unconfirmed and is safely retried")]
    public async Task GpuYieldFailureDoesNotClaimReleaseAndDoesNotResume()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var calls = new List<string>();
        var errors = 0;
        var workerState = "available";
        long generation = 10;
        var yieldFailures = 0;
        var handler = new FakeHandler(async request =>
        {
            lock (calls) calls.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri!.AbsolutePath == "/v1/capabilities")
                return GpuCapabilities(workerState, generation);
            if (request.RequestUri.AbsolutePath.EndsWith("/yield", StringComparison.Ordinal) && Interlocked.Increment(ref yieldFailures) == 1)
                return Json(HttpStatusCode.ServiceUnavailable, """{"error":"gpu_release_failed"}""");
            if (request.RequestUri.AbsolutePath.EndsWith("/yield", StringComparison.Ordinal))
            {
                workerState = "yielded";
                return Json(HttpStatusCode.OK, $$"""{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":{{generation}}}""");
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var expected = body.RootElement.GetProperty("expectedFenceGeneration").GetInt64();
            Assert.Equal(generation, expected);
            workerState = "available";
            return Json(HttpStatusCode.OK, $$"""{"state":"available","active":true,"resumed":true,"modelsLoaded":true,"modelsLoadedByRequest":false,"resumable":false,"fenceGeneration":{{generation}}}""");
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => Credentials(),
            value => new SceneIlluminationHttpWorkerClient(value, handler), _ => errors++, TimeSpan.Zero);
        await coordinator.ReconcileAsync(new[] { "session-a" });
        Assert.Equal(1, errors);
        Assert.DoesNotContain("/v1/gpu/resume", calls);
        await coordinator.ReconcileAsync(new[] { "session-a", "session-b" });
        await coordinator.ReconcileAsync(Array.Empty<string>());
        Assert.Equal(new[] { "/v1/gpu/yield", "/v1/gpu/yield", "/v1/capabilities", "/v1/gpu/resume", "/v1/capabilities" }, calls);
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit cancellation sees preparation registered before task scheduling")]
    public async Task CancellationCanReachPreparationClaimedBeforeItsTaskStarts()
    {
        using var temp = new TempDir();
        var jobs = new SceneIlluminationJobStore(temp.Path);
        var job = jobs.Create(new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), RequestItemKey = "register-before-schedule-item",
            IdempotencyKey = "register-before-schedule-job", Status = "preparing"
        });
        var owner = Guid.NewGuid().ToString("N");
        var registration = SceneIlluminationPreparationWaitRegistry.Register(job.Id, CancellationToken.None);
        var registeredToken = registration.Token;
        var releaseScheduledWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(jobs.TryClaimPreparation(job.Id, owner, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(45)));
            var scheduled = Task.Run(async () =>
            {
                await releaseScheduledWork.Task;
                Assert.True(registeredToken.IsCancellationRequested);
                registration.Dispose();
            });
            jobs.RequestCancel(job.Id);
            var cancelAndWait = SceneIlluminationPreparationWaitRegistry.CancelAndWaitAsync(
                job.Id, TimeSpan.FromSeconds(5), CancellationToken.None);
            releaseScheduledWork.TrySetResult();
            await scheduled.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await cancelAndWait.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            registration.Dispose();
            releaseScheduledWork.TrySetResult();
        }
    }

    [Fact(DisplayName = "ILLUM-005 @unit cancel wakes a playback-deferred submission waiter")]
    public async Task CancelSignalReleasesDeferredPreparationPromptly()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        var session = "cancel-wait-session";
        SceneIlluminationPlaybackFence.ReportPlaybackStart(session, "item", "play-session", SceneIlluminationPlaybackFence.NextVersion());
        using var temp = new TempDir();
        var credentials = PrepareConfirmedPairing(temp.Path);
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
            IdempotencyKey = "cancel-wait-task", ManifestJson = "{}", Status = "preparing"
        };
        var job = new SceneIlluminationJob { Id = Guid.NewGuid().ToString("N"), RequestItemKey = "cancel-wait-item",
            IdempotencyKey = "cancel-wait-job", Status = "preparing", WorkerTasks = new() { task } };
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        var deferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new LostWorkerSubmissionTransport();
        var waiter = SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(temp.Path, credentials, job, task,
            transport, "{}", null, () => true,
            marked => { deferred.TrySetResult(); return true; }, () => true, CancellationToken.None);
        await deferred.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(waiter.IsCompleted);
        Assert.True(await SceneIlluminationPreparationWaitRegistry.CancelAndWaitAsync(job.Id,
            TimeSpan.FromSeconds(5), CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiter.ConfigureAwait(false));
        Assert.Equal(0, transport.SubmissionCount);
    }

    [Fact(DisplayName = "ILLUM-005 @unit unsent submission waits for playback and confirmed worker idle")]
    public async Task PlaybackAdmissionDefersOnlyUnsentWorkAndReleasesItAfterConfirmedResume()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var credentials = PrepareConfirmedPairing(temp.Path);
        var id = Guid.NewGuid().ToString("N");
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
            IdempotencyKey = "unsent-admission-task", ManifestJson = "{}", Status = "preparing"
        };
        var job = new SceneIlluminationJob { Id = id, RequestItemKey = "admission-item", IdempotencyKey = "admission-job", Status = "preparing", WorkerTasks = new() { task } };
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        var transport = new ControlledWorkerTransport();
        var marks = 0; var deferrals = 0;
        SceneIlluminationPlaybackFence.ReportPlaybackStart("admit-session", "admit-item", "play-admit", SceneIlluminationPlaybackFence.NextVersion());
        var submission = SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(temp.Path, credentials, job, task,
            transport, "{}", null, () => { Interlocked.Increment(ref marks); return true; },
            markedHere => { Interlocked.Increment(ref deferrals); return true; },
            () => true, CancellationToken.None);
        Assert.False(transport.Started.Task.IsCompleted);
        Assert.Equal(1, deferrals);

        var paths = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var workerState = "available"; long generation = 0;
        var handler = new FakeHandler(async request =>
        {
            paths.Enqueue(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath == "/v1/capabilities") return GpuCapabilities(workerState, generation);
            if (request.RequestUri.AbsolutePath.EndsWith("/yield", StringComparison.Ordinal))
            {
                workerState = "yielded"; generation++;
                return Json(HttpStatusCode.OK, $$"""{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":{{generation}}}""");
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var expected = body.RootElement.GetProperty("expectedFenceGeneration").GetInt64();
            Assert.Equal(generation, expected); workerState = "available";
            return Json(HttpStatusCode.OK, $$"""{"state":"available","active":true,"resumed":true,"modelsLoaded":false,"modelsLoadedByRequest":false,"resumable":false,"fenceGeneration":{{generation}}}""");
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => credentials,
            value => new SceneIlluminationHttpWorkerClient(value, handler));
        await coordinator.ReconcileAsync(SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.False(transport.Started.Task.IsCompleted);
        Assert.DoesNotContain("/v1/jobs", paths);

        SceneIlluminationPlaybackFence.ReportPlaybackStop("admit-session", "admit-item", "play-admit", null, null,
            snapshotReliable: true, SceneIlluminationPlaybackFence.NextVersion());
        await coordinator.ReconcileAsync(SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.True(SceneIlluminationPlaybackFence.IsWorkerAdmissionReady, string.Join(",", paths));
        try { await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException ex) { throw new Xunit.Sdk.XunitException($"No local submission dispatch; marks={marks}, deferrals={deferrals}, lifecycle={SceneIlluminationWorkerSubmissionGate.Lifecycle.CurrentCount}, task={submission.Status}; {ex.Message}"); }
        Assert.Equal(1, marks);
        transport.Response.TrySetResult(new("worker-job-1", "queued", 0, null, null));
        Assert.Equal("queued", (await submission.WaitAsync(TimeSpan.FromSeconds(5)))!.Status);
        Assert.Equal(1, transport.SubmissionCount);
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit forced yield is dispatched while a submission response is held")]
    public async Task HeldSubmissionHttpResponseDoesNotHoldPairingGateAgainstPlaybackYield()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        var credentials = PrepareConfirmedPairing(temp.Path);
        Assert.True(SceneIlluminationPlaybackFence.ConfirmWorkerIdle());
        var task = new SceneIlluminationWorkerTask { ParentSceneStartMs = 0, ParentSceneEndMs = 1000,
            StartMs = 0, EndMs = 1000, IdempotencyKey = "held-response-task", ManifestJson = "{}", Status = "preparing" };
        var job = new SceneIlluminationJob { Id = Guid.NewGuid().ToString("N"), RequestItemKey = "held-response-item",
            IdempotencyKey = "held-response-job", Status = "preparing", WorkerTasks = new() { task } };
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        var transport = new ControlledWorkerTransport();
        var submission = SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(temp.Path, credentials, job, task,
            transport, "{}", null, () => true, _ => true, () => true, CancellationToken.None);
        if (submission.IsFaulted) await submission;
        await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var yielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseYield = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paths = new List<string>();
        long generation = 0;
        var handler = new FakeHandler(async request =>
        {
            lock (paths) paths.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri!.AbsolutePath.EndsWith("/yield", StringComparison.Ordinal))
            {
                generation++;
                yielded.TrySetResult();
                await releaseYield.Task.ConfigureAwait(false);
                return Json(HttpStatusCode.OK, $$"""{"state":"yielded","modelsUnloaded":true,"resumable":false,"fenceGeneration":{{generation}}}""");
            }
            return GpuCapabilities("yielded", generation);
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => store.LoadForGpuOperations(),
            value => new SceneIlluminationHttpWorkerClient(value, handler));
        var writerQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forget = Task.Run(async () =>
        {
            var acquiring = SceneIlluminationWorkerOperationFence.TryAcquireExclusiveAsync(TimeSpan.FromSeconds(10));
            writerQueued.TrySetResult(); // AcquireExclusive has synchronously registered its writer preference.
            var lease = await acquiring;
            Assert.NotNull(lease);
            using (lease!) store.ForgetLocalPairing(explicitlyConfirmed: true);
        });
        await writerQueued.Task;
        Assert.False(forget.IsCompleted);
        SceneIlluminationPlaybackFence.ReportPlaybackStart("held-session", "held-item", "held-play", SceneIlluminationPlaybackFence.NextVersion());
        var yieldWork = coordinator.ReconcileAsync(SceneIlluminationPlaybackFence.ActiveSessionIds);
        await yielded.Task.WaitAsync(TimeSpan.FromSeconds(5)); // Priority yield passes a queued Forget writer while both are read operations.
        Assert.Equal(1, transport.SubmissionCount);
        releaseYield.TrySetResult();
        await yieldWork.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(forget.IsCompleted); // Submission response still owns a read lease.
        transport.Response.TrySetResult(new("worker-job-held", "queued", 0, null, null));
        await submission.WaitAsync(TimeSpan.FromSeconds(5));
        await forget.WaitAsync(TimeSpan.FromSeconds(5));
        int pathsAtForgetCompletion;
        lock (paths) pathsAtForgetCompletion = paths.Count;
        lock (paths)
        {
            Assert.Contains("/v1/gpu/yield", paths);
            Assert.True(pathsAtForgetCompletion == paths.Count,
                $"Worker HTTP requests after Forget completion: {string.Join(",", paths.Skip(pathsAtForgetCompletion))}; all={string.Join(",", paths)}");
        }
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit pairing revocation makes GPU operations unavailable")]
    public void RevokingPairingCannotSupplyCredentialsToGpuCoordinator()
    {
        using var temp = new TempDir();
        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        var credentials = PrepareConfirmedPairing(temp.Path);
        Assert.NotNull(credentials);
        Assert.NotNull(store.BeginRevocation());
        Assert.NotNull(store.Load()); // Retained only to complete/retry remote revocation.
        Assert.Null(store.LoadForGpuOperations());
    }

    [Fact(DisplayName = "ILLUM-005 @unit stale queued GPU dispatch is fenced by local forget")]
    public async Task ForgetBeforeQueuedYieldDispatchPreventsOldCredentialUse()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        var credentials = PrepareConfirmedPairing(temp.Path);
        var requestCount = 0;
        var handler = new FakeHandler(_ =>
        {
            Interlocked.Increment(ref requestCount);
            return Task.FromResult(GpuCapabilities("yielded", 1));
        });
        var coordinator = new SceneIlluminationGpuYieldCoordinator(() => store.LoadForGpuOperations(),
            value => new SceneIlluminationHttpWorkerClient(value, handler));
        var exclusive = await SceneIlluminationWorkerOperationFence.TryAcquireExclusiveAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(exclusive);
        await SceneIlluminationWorkerSubmissionGate.Lifecycle.WaitAsync();
        var held = true;
        try
        {
            var queued = coordinator.ReconcileAsync(new[] { "forget-session" });
            store.ForgetLocalPairing(explicitlyConfirmed: true);
            SceneIlluminationWorkerSubmissionGate.Lifecycle.Release(); held = false;
            exclusive!.Dispose();
            await queued.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (held) SceneIlluminationWorkerSubmissionGate.Lifecycle.Release();
            exclusive?.Dispose();
        }
        Assert.Equal(0, requestCount);
        await coordinator.DisposeAsync();
    }

    [Fact(DisplayName = "ILLUM-005 @unit capabilities route is authenticated and omits worker secrets")]
    public void CapabilitiesRouteMatchesStudioOptionalDiscoveryContractAndPublicConfigOmitsSecret()
    {
        var route = Assert.Single(typeof(GetSceneIlluminationCapabilities).GetCustomAttributes(false), attribute => attribute.GetType().Name == "RouteAttribute");
        var auth = Assert.Single(typeof(GetSceneIlluminationCapabilities).GetCustomAttributes(false), attribute => attribute.GetType().Name == "AuthenticatedAttribute");
        Assert.Equal("/OpenLightFX/Studio/Illumination/Capabilities", route.GetType().GetProperty("Path")!.GetValue(route));
        Assert.Equal("GET", route.GetType().GetProperty("Verbs")!.GetValue(route));
        Assert.True(string.IsNullOrEmpty(auth.GetType().GetProperty("Roles")?.GetValue(auth) as string));
        Assert.Null(typeof(SceneIlluminationWorkerConfigResponse).GetProperty("Token"));
        Assert.Null(typeof(SceneIlluminationWorkerConfigResponse).GetProperty("WorkerCredentials"));
        Assert.Null(typeof(SceneIlluminationWorkerPairResponse).GetProperty("Credential"));
        Assert.NotNull(typeof(SceneIlluminationWorkerConfigResponse).GetProperty("WorkerRevocationUnconfirmed"));
        Assert.NotNull(typeof(SceneIlluminationWorkerConfigResponse).GetProperty("WorkerRevocationWarning"));
        AssertRoute(typeof(PostSceneIlluminationWorkerPair), "/OpenLightFX/Studio/Illumination/Pair", "POST", admin: true);
        AssertRoute(typeof(PostSceneIlluminationWorkerConfirm), "/OpenLightFX/Studio/Illumination/Pair/{PairingId}/Confirm", "POST", admin: true);
        AssertRoute(typeof(DeleteSceneIlluminationWorkerPair), "/OpenLightFX/Studio/Illumination/Pair/{PairingId}", "DELETE", admin: true);
        AssertRoute(typeof(PostSceneIlluminationWorkerPairCancel), "/OpenLightFX/Studio/Illumination/Pair/{PairingId}/Cancel", "POST", admin: true);
        AssertRoute(typeof(PostSceneIlluminationWorkerForget), "/OpenLightFX/Studio/Illumination/Worker/Forget", "POST", admin: true);
        Assert.DoesNotContain(typeof(SceneIlluminationWorkerCancelResponse).GetProperties(), property =>
            property.Name.Contains("Token", StringComparison.OrdinalIgnoreCase)
            || property.Name.Contains("Credential", StringComparison.OrdinalIgnoreCase));
    }

    [Fact(DisplayName = "ILLUM-005 @unit paired HTTP client uses authenticated worker v1 transport")]
    public async Task ConfiguredClientAuthenticatesAndUsesDocumentedV1RoutesAndManifest()
    {
        var handler = new FakeHandler(async request =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Token, request.Headers.Authorization?.Parameter);
            if (request.RequestUri!.AbsolutePath == "/v1/capabilities")
                return Json(HttpStatusCode.OK, """{"protocol":["1"],"backend":{"ready":true,"manifest":{"manifestDigest":"cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"}},"profiles":["limo-mirror-preview-v1","limo-mirror-v1"]}""");
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v1/jobs")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                var root = body.RootElement;
                Assert.Equal("idempotent-scene-request", root.GetProperty("idempotencyKey").GetString());
                Assert.Equal("scene-identity", root.GetProperty("sceneKey").GetString());
                Assert.Equal("boundary-digest", root.GetProperty("boundaryRevision").GetString());
                Assert.Equal(0, root.GetProperty("startMs").GetInt64());
                Assert.Equal(1000, root.GetProperty("endMs").GetInt64());
                Assert.Equal(SceneIlluminationHttpWorkerClient.PreviewProfileId, root.GetProperty("profile").GetProperty("id").GetString());
                Assert.Equal("image-bytes", Encoding.UTF8.GetString(Convert.FromBase64String(root.GetProperty("frames")[0].GetProperty("data").GetString()!)));
                return Json(HttpStatusCode.Accepted, """{"jobId":"b58f5ff1-62ed-4e27-a66e-727b862b47e2","status":"queued","cursor":0,"result":null,"error":null}""");
            }
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/v1/jobs/b58f5ff1-62ed-4e27-a66e-727b862b47e2")
                return Json(HttpStatusCode.OK, """{"jobId":"b58f5ff1-62ed-4e27-a66e-727b862b47e2","status":"completed","cursor":2,"result":{"contractVersion":"radiance-v1"},"error":null}""");
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.EndsWith("/cancel", StringComparison.Ordinal))
                return Json(HttpStatusCode.Accepted, """{"jobId":"b58f5ff1-62ed-4e27-a66e-727b862b47e2","status":"canceled","cursor":3,"result":null,"error":null}""");
            return Json(HttpStatusCode.NotFound, "{}");
        });
        await using var worker = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token), handler);

        var capabilities = await worker.GetCapabilitiesAsync(CancellationToken.None);
        var submitted = await worker.SubmitAsync(new("idempotent-scene-request", "scene-identity", "boundary-digest", 0, 1000,
            new[] { new SceneIlluminationWorkerFrame(100, Encoding.UTF8.GetBytes("image-bytes")) }, SceneIlluminationHttpWorkerClient.PreviewProfileId), CancellationToken.None);
        var polled = await worker.GetJobAsync(submitted.JobId, CancellationToken.None);
        var canceled = await worker.CancelAsync(submitted.JobId, CancellationToken.None);

        Assert.True(capabilities.Ready);
        Assert.Equal(new string('c', 64), capabilities.ModelManifestDigest);
        Assert.Equal("queued", submitted.Status);
        Assert.Equal("completed", polled.Status);
        Assert.Equal("radiance-v1", polled.Result!.Value.GetProperty("contractVersion").GetString());
        Assert.Equal("canceled", canceled.Status);
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact(DisplayName = "ILLUM-005 @unit only exact worker gpu_fenced JSON is typed as definite pre-admission")]
    public async Task GpuFencedResponseRequiresExactFieldsAndAdmittedFalse()
    {
        var fenced = new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.Conflict,
            """{"error":"gpu_fenced","state":"yielding","fenceGeneration":7,"admitted":false}""")));
        await using (var worker = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token), fenced))
        {
            var exception = await Assert.ThrowsAsync<SceneIlluminationWorkerGpuFencedException>(() =>
                worker.SubmitSerializedAsync(ValidManifestJson(), CancellationToken.None));
            Assert.Equal("yielding", exception.WorkerState);
            Assert.Equal(7, exception.FenceGeneration);
        }
        var ambiguous = new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.Conflict,
            """{"error":"gpu_fenced","state":"yielding","fenceGeneration":7,"admitted":true}""")));
        await using var oldOrMalformedWorker = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token), ambiguous);
        Assert.IsNotType<SceneIlluminationWorkerGpuFencedException>(
            await Assert.ThrowsAsync<HttpRequestException>(() => oldOrMalformedWorker.SubmitSerializedAsync(ValidManifestJson(), CancellationToken.None)));
        var arrayResponse = new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.Conflict, "[]")));
        await using var malformed409Worker = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token), arrayResponse);
        Assert.IsNotType<SceneIlluminationWorkerGpuFencedException>(
            await Assert.ThrowsAsync<HttpRequestException>(() => malformed409Worker.SubmitSerializedAsync(ValidManifestJson(), CancellationToken.None)));
    }

    [Fact(DisplayName = "ILLUM-005 @unit chunked malformed 409 body is bounded while remaining ambiguous")]
    public async Task ChunkedMalformedGpuFenceResponseIsReadWithBoundedMemory()
    {
        var stream = new CountingReadStream(new byte[64 * 1024]);
        var handler = new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StreamContent(stream)
        }));
        await using var worker = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token), handler);
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            worker.SubmitSerializedAsync(ValidManifestJson(), CancellationToken.None));
        Assert.Equal(HttpStatusCode.Conflict, exception.StatusCode);
        Assert.InRange(stream.BytesRead, 1, 16 * 1024 + 1);
    }

    [Fact(DisplayName = "ILLUM-005 @unit malformed 409 response remains an ambiguous non-replayed attempt")]
    public async Task MalformedGpuFence409RemainsAmbiguousAndIsNotReplayed()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var credentials = PrepareConfirmedPairing(temp.Path);
        Assert.True(SceneIlluminationPlaybackFence.ConfirmWorkerIdle());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var jobs = new SceneIlluminationJobStore(temp.Path);
        var manifest = ValidManifestJson();
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 125, StartMs = 0, EndMs = 125,
            IdempotencyKey = "lookup-idempotency-key", ManifestJson = manifest, Status = "preparing"
        };
        var job = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), RequestItemKey = "malformed-fence-item",
            IdempotencyKey = "malformed-fence-job", Status = "preparing", WorkerTasks = new() { task }
        };
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        jobs.Create(job);
        var handler = new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.Conflict, "[]")));
        await using var worker = new SceneIlluminationHttpWorkerClient(credentials, handler);
        var definiteDeferrals = 0;
        var submission = Task.Run(() => SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(
            temp.Path, credentials, job, task, worker, manifest, null,
            () => jobs.TryMarkWorkerSubmission(job.Id, task),
            marked => jobs.TryDeferWorkerSubmissionForPlayback(job.Id, task, marked),
            () => { definiteDeferrals++; return jobs.TryDeferWorkerSubmissionAfterGpuFenced(job.Id, task); },
            timeout.Token));
        await Assert.ThrowsAsync<HttpRequestException>(() => submission.WaitAsync(TimeSpan.FromSeconds(10)));
        var persisted = jobs.Find(job.Id)!;
        var persistedTask = persisted.WorkerTasks.Single();
        Assert.Single(handler.Requests);
        Assert.Equal(0, definiteDeferrals);
        Assert.Equal("preparing", persisted.Status);
        Assert.Equal("submitting", persistedTask.Status);
        Assert.Equal(1, persistedTask.SubmissionAttemptCount);
        Assert.Equal(0, persistedTask.DefinitelyUnadmittedSubmissionCount);
    }

    [Fact(DisplayName = "ILLUM-005 @unit typed gpu fence defers only a provably unique unsent attempt")]
    public async Task TypedGpuFenceDefersOnlyWithPersistedUniqueSubmissionNamespace()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var credentials = PrepareConfirmedPairing(temp.Path);
        var jobs = new SceneIlluminationJobStore(temp.Path);
        var task = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
            IdempotencyKey = "definite-fence-task", ManifestJson = "{}", Status = "preparing"
        };
        var job = new SceneIlluminationJob { Id = Guid.NewGuid().ToString("N"), RequestItemKey = "definite-fence-item",
            IdempotencyKey = "definite-fence-job", Status = "preparing", WorkerTasks = new() { task } };
        job.WorkerSubmissionNamespace = Guid.NewGuid().ToString("N");
        task.WorkerSubmissionNamespace = job.WorkerSubmissionNamespace;
        task.IdempotencyKey = job.WorkerSubmissionNamespace + "-definite-fence-task";
        task.ManifestJson = JsonSerializer.Serialize(new { idempotencyKey = task.IdempotencyKey });
        SceneIlluminationJobStore.BindToPairing(job, credentials);
        jobs.Create(job);
        Assert.True(SceneIlluminationPlaybackFence.ConfirmWorkerIdle());
        var transport = new FenceThenAcceptTransport();
        var definiteRefusal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submission = SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(temp.Path, credentials, job, task,
            transport, task.ManifestJson, null, () => jobs.TryMarkWorkerSubmission(job.Id, task),
            marked => jobs.TryDeferWorkerSubmissionForPlayback(job.Id, task, marked),
            () => { var deferred = jobs.TryDeferWorkerSubmissionAfterGpuFenced(job.Id, task); if (deferred) definiteRefusal.TrySetResult(); return deferred; },
            CancellationToken.None);
        await definiteRefusal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, transport.SubmissionCount);
        Assert.Equal("waiting_for_playback", Assert.Single(jobs.Find(job.Id)!.WorkerTasks).Status);
        Assert.True(SceneIlluminationPlaybackFence.ConfirmWorkerIdle());
        var response = await submission.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, transport.SubmissionCount);
        var persisted = jobs.Find(job.Id)!;
        Assert.Equal(2, Assert.Single(persisted.WorkerTasks).SubmissionAttemptCount);
        Assert.Equal(1, Assert.Single(persisted.WorkerTasks).DefinitelyUnadmittedSubmissionCount);
        Assert.NotNull(response);

        var ambiguousTask = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
            IdempotencyKey = "ambiguous-first-task", ManifestJson = "{}", Status = "preparing"
        };
        var ambiguousJob = new SceneIlluminationJob { Id = Guid.NewGuid().ToString("N"), RequestItemKey = "ambiguous-first-item",
            IdempotencyKey = "ambiguous-first-job", Status = "preparing", WorkerTasks = new() { ambiguousTask } };
        ambiguousJob.WorkerSubmissionNamespace = Guid.NewGuid().ToString("N");
        ambiguousTask.WorkerSubmissionNamespace = ambiguousJob.WorkerSubmissionNamespace;
        ambiguousTask.IdempotencyKey = ambiguousJob.WorkerSubmissionNamespace + "-ambiguous-first-task";
        ambiguousTask.ManifestJson = JsonSerializer.Serialize(new { idempotencyKey = ambiguousTask.IdempotencyKey });
        SceneIlluminationJobStore.BindToPairing(ambiguousJob, credentials);
        jobs.Create(ambiguousJob);
        var lostTransport = new LostWorkerSubmissionTransport();
        await Assert.ThrowsAsync<HttpRequestException>(() => SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(
            temp.Path, credentials, ambiguousJob, ambiguousTask, lostTransport, ambiguousTask.ManifestJson, null,
            () => jobs.TryMarkWorkerSubmission(ambiguousJob.Id, ambiguousTask),
            marked => jobs.TryDeferWorkerSubmissionForPlayback(ambiguousJob.Id, ambiguousTask, marked),
            () => jobs.TryDeferWorkerSubmissionAfterGpuFenced(ambiguousJob.Id, ambiguousTask), CancellationToken.None));
        var ambiguousSaved = jobs.Find(ambiguousJob.Id)!.WorkerTasks.Single();
        Assert.Equal("submitting", ambiguousSaved.Status);
        Assert.Equal(1, ambiguousSaved.SubmissionAttemptCount);
        Assert.Equal(0, ambiguousSaved.DefinitelyUnadmittedSubmissionCount);
        Assert.Null(await SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(
            temp.Path, credentials, ambiguousJob, ambiguousTask, lostTransport, ambiguousTask.ManifestJson, null,
            () => jobs.TryMarkWorkerSubmission(ambiguousJob.Id, ambiguousTask),
            marked => jobs.TryDeferWorkerSubmissionForPlayback(ambiguousJob.Id, ambiguousTask, marked),
            () => jobs.TryDeferWorkerSubmissionAfterGpuFenced(ambiguousJob.Id, ambiguousTask), CancellationToken.None));
        Assert.Equal(1, lostTransport.SubmissionCount);

        var legacyTask = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
            IdempotencyKey = "legacy-ambiguous-key", ManifestJson = "{}", Status = "preparing"
        };
        var legacyJob = new SceneIlluminationJob { Id = Guid.NewGuid().ToString("N"), RequestItemKey = "legacy-ambiguous-item",
            IdempotencyKey = "legacy-ambiguous-job", Status = "preparing", WorkerTasks = new() { legacyTask } };
        SceneIlluminationJobStore.BindToPairing(legacyJob, credentials);
        jobs.Create(legacyJob);
        var legacyTransport = new FenceThenAcceptTransport();
        await Assert.ThrowsAsync<SceneIlluminationWorkerGpuFencedException>(() =>
            SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(temp.Path, credentials, legacyJob, legacyTask,
                legacyTransport, "{}", null, () => jobs.TryMarkWorkerSubmission(legacyJob.Id, legacyTask),
                marked => jobs.TryDeferWorkerSubmissionForPlayback(legacyJob.Id, legacyTask, marked),
                () => jobs.TryDeferWorkerSubmissionAfterGpuFenced(legacyJob.Id, legacyTask), CancellationToken.None));
        Assert.Equal(1, legacyTransport.SubmissionCount);
        var ambiguousLegacy = jobs.Find(legacyJob.Id)!.WorkerTasks.Single();
        Assert.Equal("submitting", ambiguousLegacy.Status);
        Assert.Equal(1, ambiguousLegacy.SubmissionAttemptCount);
        Assert.Equal(0, ambiguousLegacy.DefinitelyUnadmittedSubmissionCount);
    }

    [Fact(DisplayName = "ILLUM-005 @unit yielded and resumed-lazy worker health is not incompatible")]
    public async Task ClientRecognizesRealYieldedAndResumedLazyBackendHealth()
    {
        var state = "yielded";
        var handler = new FakeHandler(_ => Task.FromResult(GpuCapabilities(state, 17, true,
            state == "available" ? "resumed; models load on next job" : "GPU yielded; models unloaded")));
        await using var worker = new SceneIlluminationHttpWorkerClient(Credentials(), handler);
        var yielded = await worker.GetCapabilitiesAsync(CancellationToken.None);
        Assert.False(yielded.Ready);
        Assert.True(yielded.CanInitialize);
        Assert.Equal("yielded", yielded.GpuState);
        Assert.Contains("yielded", yielded.Reason, StringComparison.OrdinalIgnoreCase);
        state = "yielding";
        var yielding = await worker.GetCapabilitiesAsync(CancellationToken.None);
        Assert.True(yielding.CanInitialize);
        state = "resuming";
        var resuming = await worker.GetCapabilitiesAsync(CancellationToken.None);
        Assert.True(resuming.CanInitialize);
        state = "available";
        var resumed = await worker.GetCapabilitiesAsync(CancellationToken.None);
        Assert.False(resumed.Ready);
        Assert.True(resumed.CanInitialize);
        Assert.Equal("available", resumed.GpuState);
        Assert.Contains("lazily", resumed.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(DisplayName = "ILLUM-005 @unit non-submitting receipt lookup sends exact original manifest and digest header")]
    public async Task LookupUsesOriginalManifestAndExpectedDigestHeader()
    {
        var expected = Credentials();
        var digest = new string('a', 64);
        var manifest = ValidManifestJson();
        var jobId = Guid.NewGuid().ToString();
        var requests = new List<(string Method, string Path, string? Digest, string? Body)>();
        var handler = new FakeHandler(async request =>
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync();
            requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath,
                request.Headers.TryGetValues("X-OLFX-Expected-Manifest-SHA256", out var values) ? values.Single() : null, body));
            if (request.RequestUri.AbsolutePath == "/v1/capabilities")
                return Json(HttpStatusCode.OK, $"{{\"protocol\":[\"1\",\"2\"],\"backend\":{{\"ready\":true,\"modelManifestDigest\":\"{digest}\"}},\"configuredManifestDigest\":\"{digest}\",\"nonSubmittingLookup\":true,\"workerIdentity\":{{\"workerId\":\"{expected.WorkerId}\",\"workerFingerprint\":\"{expected.WorkerFingerprint}\",\"protocolVersion\":\"2\"}},\"profiles\":[\"limo-mirror-preview-v1\"]}}");
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v1/jobs")
                return Json(HttpStatusCode.Accepted, $"{{\"jobId\":\"{jobId}\",\"status\":\"queued\",\"cursor\":1,\"result\":null,\"error\":null}}");
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v1/jobs/lookup")
                return Json(HttpStatusCode.OK, $"{{\"found\":true,\"job\":{{\"jobId\":\"{jobId}\",\"status\":\"queued\",\"cursor\":1,\"result\":null,\"error\":null}}}}");
            return Json(HttpStatusCode.NotFound, "{}");
        });
        await using var worker = new SceneIlluminationHttpWorkerClient(expected, handler);
        var capabilities = await worker.GetCapabilitiesAsync(CancellationToken.None);
        var submitted = await worker.SubmitSerializedAsync(manifest, digest, CancellationToken.None);
        var lookup = await worker.LookupJobByManifestAsync(manifest, digest, CancellationToken.None);

        Assert.True(capabilities.NonSubmittingLookup);
        Assert.Equal(digest, capabilities.ConfiguredManifestDigest);
        Assert.Equal(jobId, submitted.JobId);
        Assert.True(lookup.Supported);
        Assert.True(lookup.Found);
        Assert.Equal(jobId, lookup.Job!.JobId);
        Assert.Equal(manifest, requests[1].Body);
        Assert.Equal(manifest, requests[2].Body);
        Assert.Equal(digest, requests[1].Digest);
        Assert.Equal(digest, requests[2].Digest);
        Assert.Equal(new[] { "/v1/capabilities", "/v1/jobs", "/v1/jobs/lookup" }, requests.Select(value => value.Path));
    }

    [Fact(DisplayName = "ILLUM-005 @unit receipt miss and unsupported lookup remain non-submitting ambiguity")]
    public async Task LookupMissOrMissingEndpointNeverFallsBackToJobSubmission()
    {
        var handler = new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.OK,
            "{\"found\":false,\"reason\":\"not_found_or_evicted\"}")));
        await using var worker = new SceneIlluminationHttpWorkerClient(Credentials(), handler);
        var miss = await worker.LookupJobByManifestAsync(ValidManifestJson(), null, CancellationToken.None);
        Assert.True(miss.Supported);
        Assert.False(miss.Found);
        Assert.Equal("not_found_or_evicted", miss.Reason);
        Assert.Single(handler.Requests);
        Assert.Equal("/v1/jobs/lookup", handler.Requests[0].RequestUri!.AbsolutePath);

        await using var unsupported = new SceneIlluminationHttpWorkerClient(Credentials(),
            new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.NotFound, "{\"error\":\"not_found\"}"))));
        var unavailable = await unsupported.LookupJobByManifestAsync(ValidManifestJson(), null, CancellationToken.None);
        Assert.False(unavailable.Supported);
        Assert.False(unavailable.Found);

        await using var conflict = new SceneIlluminationHttpWorkerClient(Credentials(),
            new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.Conflict,
                "{\"error\":\"idempotency_key_request_conflict\"}"))));
        await Assert.ThrowsAsync<SceneIlluminationWorkerLookupConflictException>(() =>
            conflict.LookupJobByManifestAsync(ValidManifestJson(), null, CancellationToken.None));
    }

    [Fact(DisplayName = "ILLUM-005 @unit capability metadata is allowlisted and secret-free")]
    public async Task CapabilityStringsAreAllowlistedAndNeverReturnWorkerSecretsOrArbitraryText()
    {
        var handler = new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.OK,
            """{"protocol":["1"],"backend":{"ready":false,"reason":"token test-worker-token-0123456789-abcdefgh"},"profiles":["limo-mirror-preview-v1","token test-worker-token-0123456789-abcdefgh"]}""")));
        await using var worker = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token), handler);

        var capabilities = await worker.GetCapabilitiesAsync(CancellationToken.None);

        Assert.False(capabilities.Ready);
        Assert.False(capabilities.NonSubmittingLookup);
        Assert.Null(capabilities.ConfiguredManifestDigest);
        Assert.Equal("LiMo backend reported not ready.", capabilities.Reason);
        Assert.Equal(new[] { SceneIlluminationHttpWorkerClient.PreviewProfileId }, capabilities.Profiles);
        Assert.DoesNotContain(Token, capabilities.Reason);
    }

    [Fact(DisplayName = "ILLUM-005 @unit cold worker can be initialized without exposing raw reason")]
    public async Task ExactColdRuntimeCapabilityCanAcceptFirstJobWithoutExposingWorkerReason()
    {
        await using var worker = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token),
            new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.OK,
                """{"protocol":["1"],"backend":{"ready":false,"reason":"runtime not loaded"},"profiles":["limo-mirror-preview-v1"]}"""))));
        var capability = await worker.GetCapabilitiesAsync(CancellationToken.None);
        Assert.False(capability.Ready);
        Assert.True(capability.CanInitialize);
        Assert.Equal("Worker runtime is cold; model assets will be verified on first submission.", capability.Reason);
    }

    [Fact(DisplayName = "ILLUM-005 @unit ready worker must advertise a model manifest digest")]
    public async Task ReadyWorkerMustAdvertiseModelManifestDigest()
    {
        await using var worker = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token),
            new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.OK,
                """{"protocol":["1"],"backend":{"ready":true},"profiles":["limo-mirror-preview-v1"]}"""))));
        await Assert.ThrowsAsync<InvalidDataException>(() => worker.GetCapabilitiesAsync(CancellationToken.None));
    }

    [Fact(DisplayName = "ILLUM-005 @unit malformed capability schema fails closed")]
    public async Task MalformedCapabilitySchemaFailsClosedAsInvalidData()
    {
        await using var worker = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token),
            new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, "{}"))));
        await Assert.ThrowsAsync<InvalidDataException>(() => worker.GetCapabilitiesAsync(CancellationToken.None));
    }

    [Fact(DisplayName = "ILLUM-005 @unit persisted input manifest is validated before retry")]
    public async Task PersistedManifestIsRevalidatedBeforeRetrySubmission()
    {
        var handler = new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.Accepted,
            """{"jobId":"b58f5ff1-62ed-4e27-a66e-727b862b47e2","status":"queued","cursor":0,"result":null,"error":null}""")));
        await using var worker = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token), handler);

        await Assert.ThrowsAsync<InvalidDataException>(() => worker.SubmitSerializedAsync("{\"frames\":[]}", CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact(DisplayName = "ILLUM-005 @unit worker responses are bounded in size and time")]
    public async Task CapabilityBodyReadHasHardSizeAndTimeBounds()
    {
        await using var oversized = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token),
            new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new LengthOnlyContent(11) })),
            maxWorkerResponseBytes: 10);
        await Assert.ThrowsAsync<InvalidDataException>(() => oversized.GetCapabilitiesAsync(CancellationToken.None));

        await using var stalled = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token),
            new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NeverEndingStream()) })),
            responseTimeout: TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stalled.GetCapabilitiesAsync(CancellationToken.None));
    }

    [Theory(DisplayName = "ILLUM-005 @unit worker endpoint validation rejects untrusted or credential-bearing URLs")]
    [InlineData("http://example.com:8765")]
    [InlineData("https://127.0.0.1:8765")]
    [InlineData("http://user:pass@127.0.0.1:8765")]
    [InlineData("http://127.0.0.1:8765/path")]
    [InlineData("http://127.0.0.1:8765/?api_key=secret")]
    public void ConfigurationRejectsRemoteOrCredentialBearingUrls(string url)
    {
        using var temp = new TempDir();
        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        Assert.Throws<ArgumentException>(() => store.ConfigureBaseUrl(url));
    }

    [Fact(DisplayName = "ILLUM-005 @unit definitive wrong bootstrap response is distinguished from ambiguous transport failure")]
    public async Task PairClientClassifiesOnlyWorkerInvalidCodeResponseAsDefinitive()
    {
        await using var wrongCode = SceneIlluminationHttpWorkerClient.CreateUnpaired("http://127.0.0.1:8765",
            new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.Unauthorized,
                "{\"error\":\"invalid_pairing_code\",\"reason\":\"not logged\"}"))));
        var error = await Assert.ThrowsAsync<SceneIlluminationWorkerPairingException>(() => wrongCode.PairAsync(
            "ABCDEFG234567", "plugin-id", "unit-pair-request-0001", PairCredential, CancellationToken.None));
        Assert.Equal("invalid_pairing_code", error.WorkerErrorCode);
    }

    [Fact(DisplayName = "ILLUM-005 @unit paired capabilities must match persisted UUID-derived worker identity")]
    public async Task CapabilityIdentityChangeFailsClosedEvenWhenManifestIsReady()
    {
        var expected = Credentials();
        var digest = new string('c', 64);
        var handler = new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.OK,
            $"{{\"protocol\":[\"1\",\"2\"],\"backend\":{{\"ready\":true,\"modelManifestDigest\":\"{digest}\"}},\"workerIdentity\":{{\"workerId\":\"{expected.WorkerId}\",\"workerFingerprint\":\"{new string('0', 64)}\",\"protocolVersion\":\"2\"}},\"profiles\":[\"limo-mirror-preview-v1\"]}}")));
        await using var worker = new SceneIlluminationHttpWorkerClient(expected, handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => worker.GetCapabilitiesAsync(CancellationToken.None));
    }

    [Fact(DisplayName = "ILLUM-005 @unit pending credential confirmation uses authenticated protocol v2 route")]
    public async Task PendingConfirmationUsesGeneratedCredentialAndStableRequestId()
    {
        const string requestId = "unit-confirm-request-0001";
        var expected = Credentials();
        var credentials = new SceneIlluminationWorkerCredentials("http://127.0.0.1:8765", PairCredential)
        {
            PluginId = "test-plugin", WorkerId = expected.WorkerId,
            WorkerFingerprint = expected.WorkerFingerprint, ProtocolVersion = "2", PairingRequestId = requestId
        };
        var handler = new FakeHandler(async request =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(PairCredential, request.Headers.Authorization?.Parameter);
            Assert.Equal("/v1/pair/confirm", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("test-plugin", body.RootElement.GetProperty("pluginId").GetString());
            Assert.Equal(requestId, body.RootElement.GetProperty("requestId").GetString());
            return Json(HttpStatusCode.OK, "{\"confirmed\":true}");
        });
        await using var worker = new SceneIlluminationHttpWorkerClient(credentials, handler);
        Assert.True(await worker.ConfirmPairAsync(requestId, CancellationToken.None));
    }

    [Fact(DisplayName = "ILLUM-005 @unit worker v2 pair cancellation binds the reserved credential, plugin, and request")]
    public async Task CancelPairUsesExactCredentialBoundWorkerContract()
    {
        const string requestId = "unit-cancel-request-0001";
        var expected = Credentials();
        var credentials = new SceneIlluminationWorkerCredentials("http://127.0.0.1:8765", PairCredential)
        {
            PluginId = "test-plugin", WorkerId = expected.WorkerId,
            WorkerFingerprint = expected.WorkerFingerprint, ProtocolVersion = "2", PairingRequestId = requestId
        };
        var handler = new FakeHandler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/pair/cancel", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(PairCredential, request.Headers.Authorization?.Parameter);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("test-plugin", body.RootElement.GetProperty("pluginId").GetString());
            Assert.Equal(requestId, body.RootElement.GetProperty("requestId").GetString());
            Assert.Equal("ABCDEFG234567", body.RootElement.GetProperty("bootstrapCode").GetString());
            return Json(HttpStatusCode.OK, $"{{\"canceled\":true,\"workerId\":\"{expected.WorkerId}\",\"pluginId\":\"test-plugin\",\"requestId\":\"{requestId}\"}}");
        });
        credentials = credentials with { BootstrapCode = "ABCDEFG234567" };
        await using var worker = new SceneIlluminationHttpWorkerClient(credentials, handler);
        Assert.True((await worker.CancelPairAsync(requestId, credentials.BootstrapCode, CancellationToken.None)).Canceled);

        var unauthorized = new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.Unauthorized, "{\"error\":\"unauthorized\"}")));
        await using var rejected = new SceneIlluminationHttpWorkerClient(credentials, unauthorized);
        await Assert.ThrowsAsync<HttpRequestException>(() => rejected.CancelPairAsync(requestId, credentials.BootstrapCode, CancellationToken.None));
    }

    [Fact(DisplayName = "ILLUM-005 @unit recorded cancellation retries omit bootstrap proof but retain bearer binding")]
    public async Task RecordedCancelRetryUsesRequestCredentialWithoutOldBootstrapCode()
    {
        var expected = Credentials();
        var requestId = "recorded-cancel-request-0001";
        var credentials = new SceneIlluminationWorkerCredentials("http://127.0.0.1:8765", PairCredential)
        {
            PluginId = "test-plugin", WorkerId = expected.WorkerId,
            WorkerFingerprint = expected.WorkerFingerprint, ProtocolVersion = "2", PairingRequestId = requestId
        };
        var handler = new FakeHandler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(2, body.RootElement.EnumerateObject().Count());
            Assert.False(body.RootElement.TryGetProperty("bootstrapCode", out _));
            Assert.Equal(requestId, body.RootElement.GetProperty("requestId").GetString());
            return Json(HttpStatusCode.OK, $"{{\"canceled\":true,\"workerId\":\"{expected.WorkerId}\",\"pluginId\":\"test-plugin\",\"requestId\":\"{requestId}\"}}");
        });
        await using var worker = new SceneIlluminationHttpWorkerClient(credentials, handler);
        var outcome = await worker.CancelPairAsync(requestId, bootstrapCode: null, cancellationToken: CancellationToken.None);
        Assert.True(outcome.Canceled);
        Assert.False(outcome.BootstrapProofRequired);
    }

    [Fact(DisplayName = "ILLUM-005 @unit cancellation proof errors never report cancellation")]
    public async Task MissingAndExpiredProofRemainExplicitNonSuccessOutcomes()
    {
        var expected = Credentials();
        var requestId = "cancel-proof-error-request-01";
        var credentials = new SceneIlluminationWorkerCredentials("http://127.0.0.1:8765", PairCredential)
        {
            PluginId = "test-plugin", WorkerId = expected.WorkerId,
            WorkerFingerprint = expected.WorkerFingerprint, ProtocolVersion = "2", PairingRequestId = requestId,
            BootstrapCode = "ABCDEFG234567"
        };
        await using var missing = new SceneIlluminationHttpWorkerClient(credentials, new FakeHandler(_ => Task.FromResult(
            Json(HttpStatusCode.Unauthorized, "{\"error\":\"bootstrap_proof_required\"}"))));
        var missingProof = await missing.CancelPairAsync(requestId, credentials.BootstrapCode, CancellationToken.None);
        Assert.False(missingProof.Canceled);
        Assert.True(missingProof.BootstrapProofRequired);
        Assert.Equal("bootstrap_proof_required", missingProof.ErrorCode);

        await using var expired = new SceneIlluminationHttpWorkerClient(credentials, new FakeHandler(_ => Task.FromResult(
            Json(HttpStatusCode.Gone, "{\"error\":\"pairing_cancel_expired\"}"))));
        var expiredProof = await expired.CancelPairAsync(requestId, credentials.BootstrapCode, CancellationToken.None);
        Assert.False(expiredProof.Canceled);
        Assert.True(expiredProof.BootstrapProofExpired);
        Assert.Equal("bootstrap_proof_expired", expiredProof.ErrorCode);
    }

    [Fact(DisplayName = "ILLUM-005 @unit plugin-generated worker v2 credential stays pending until remote and local confirmation")]
    public async Task PairingReservationPersistsIdentityAndSecretBeforeV2RequestAndConfirmsExplicitly()
    {
        using var temp = new TempDir();
        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        var baseUrl = "http://127.0.0.1:8765";
        var pluginId = store.GetOrCreatePluginId();
        Assert.Equal(pluginId, new SceneIlluminationWorkerConfigurationStore(temp.Path).GetOrCreatePluginId());
        var workerId = "b58f5ff1-62ed-4e27-a66e-727b862b47e2";
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(workerId))).ToLowerInvariant();
        var requestId = "unit-test-pair-request-0001";
        var reservation = store.ReservePairing(baseUrl, requestId, PairCredential, "ABCDEFG234567");
        var bootstrapPath = Path.Combine(temp.Path, "OpenLightFX", "scene-illumination", "pending-bootstrap.code");
        Assert.Equal("ABCDEFG234567", File.ReadAllText(bootstrapPath).Trim());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(bootstrapPath));
        Assert.DoesNotContain("ABCDEFG234567", File.ReadAllText(Path.Combine(temp.Path, "OpenLightFX", "scene-illumination", "worker-settings.json")));
        var handler = new FakeHandler(async request =>
        {
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("/v1/pair", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(pluginId, body.RootElement.GetProperty("pluginId").GetString());
            Assert.Equal(requestId, body.RootElement.GetProperty("requestId").GetString());
            Assert.Equal(PairCredential, body.RootElement.GetProperty("credential").GetString());
            Assert.Equal("ABCDEFG234567", body.RootElement.GetProperty("bootstrapCode").GetString());
            return Json(HttpStatusCode.Created,
                $"{{\"workerId\":\"{workerId}\",\"workerFingerprint\":\"{fingerprint}\",\"protocolVersion\":\"2\",\"pluginId\":\"{pluginId}\",\"requestId\":\"{requestId}\",\"credentialState\":\"pending\",\"credentialExpiresAt\":{DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds() / 1000d}}}");
        });
        await using var worker = SceneIlluminationHttpWorkerClient.CreateUnpaired(baseUrl, handler);
        var paired = await worker.PairAsync("ABCDEFG234567", pluginId, requestId, PairCredential, CancellationToken.None);
        Assert.Throws<InvalidDataException>(() => store.SavePendingPairIdentity(paired,
            "http://127.0.0.1:8766", pluginId, requestId));
        store.SavePendingPairIdentity(paired, baseUrl, pluginId, requestId);
        Assert.False(File.Exists(Path.Combine(temp.Path, "OpenLightFX", "scene-illumination", "pending-bootstrap.code")));

        Assert.Null(store.Load());
        Assert.True(store.GetStatus().PairingPending);
        Assert.Equal("pending", store.GetStatus().WorkerCredentialState);
        Assert.Equal(PairCredential, store.LoadPending()!.Token);
        Assert.False(store.ConfirmPair(Guid.NewGuid().ToString("N"), baseUrl, workerId, fingerprint, "2"));
        Assert.False(store.ConfirmPair(requestId, baseUrl, workerId, new string('0', 64), "2"));
        Assert.True(store.BeginConfirmation(requestId, baseUrl));
        Assert.True(store.MarkWorkerConfirmed(requestId, baseUrl));
        Assert.True(store.ConfirmPair(requestId, baseUrl, workerId, fingerprint, "2"));
        var credentials = store.Load();
        Assert.Equal(PairCredential, credentials!.Token);
        Assert.Equal(pluginId, credentials.PluginId);
        Assert.Equal(workerId, credentials.WorkerId);
        Assert.Equal("2", credentials.ProtocolVersion);
        var credentialPath = Path.Combine(temp.Path, "OpenLightFX", "scene-illumination", "worker.credential");
        Assert.Contains(PairCredential, File.ReadAllText(credentialPath));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(credentialPath));
        Assert.DoesNotContain(PairCredential, File.ReadAllText(Path.Combine(temp.Path, "OpenLightFX", "scene-illumination", "worker-settings.json")));

        var revokeHandler = new FakeHandler(request =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(PairCredential, request.Headers.Authorization?.Parameter);
            Assert.Equal("/v1/pair/revoke", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(HttpStatusCode.OK, $"{{\"workerId\":\"{workerId}\",\"pluginId\":\"{pluginId}\",\"revoked\":true}}"));
        });
        await using var pairedClient = new SceneIlluminationHttpWorkerClient(credentials, revokeHandler);
        Assert.True(await pairedClient.RevokePairAsync(CancellationToken.None));
        Assert.NotNull(store.BeginRevocation());
        store.CompleteRevocation();
        Assert.False(store.GetStatus().Paired);
        Assert.Equal(pluginId, store.GetStatus().PluginId);
        Assert.Null(store.Load());
    }

    [Fact(DisplayName = "ILLUM-005 @unit pairing persistence faults recover without orphaning or losing credentials")]
    public async Task PairingReservationAndConfirmationTransitionsRecoverAcrossAtomicWriteFailures()
    {
        using var temp = new TempDir();
        var baseUrl = "http://127.0.0.1:8765";
        var pluginId = new SceneIlluminationWorkerConfigurationStore(temp.Path).GetOrCreatePluginId();
        var workerId = "b58f5ff1-62ed-4e27-a66e-727b862b47e2";
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(workerId))).ToLowerInvariant();
        var requestId = "persist-fault-request-0001";

        var afterReservationCommit = new SceneIlluminationWorkerConfigurationStore(temp.Path, point =>
        {
            if (point == "pairing.after-reservation-commit") throw new IOException("simulated process loss after reservation commit");
        });
        Assert.Throws<IOException>(() => afterReservationCommit.ReservePairing(baseUrl, requestId, PairCredential, "ABCDEFG234567"));
        var reopened = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        Assert.True(reopened.GetStatus().PairingPending);
        Assert.Equal(PairCredential, reopened.LoadPending()!.Token);
        Assert.Throws<InvalidOperationException>(() => reopened.ConfigureBaseUrl("http://127.0.0.1:8766"));
        Assert.Equal(1, reopened.BeginPairRequestAttempt(requestId, baseUrl));
        reopened = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        Assert.Equal(2, reopened.BeginPairRequestAttempt(requestId, baseUrl));
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            reopened.ReservePairing("http://127.0.0.1:8765", requestId, PairCredential, "ABCDEFG234567"))));
        Assert.All(concurrent, reservation => Assert.Equal(requestId, reservation.RequestId));
        Assert.Throws<InvalidOperationException>(() => reopened.ReservePairing("http://127.0.0.1:8765",
            "different-request-id-00001", PairCredential, "ABCDEFG234567"));

        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        var responsePersistenceFault = new SceneIlluminationWorkerConfigurationStore(temp.Path, point =>
        {
            if (point == "settings.before-replace") throw new IOException("simulated identity-save failure after worker reservation");
        });
        Assert.Throws<IOException>(() => responsePersistenceFault.SavePendingPairIdentity(
            new(workerId, fingerprint, "2", pluginId, requestId, "pending", expiresAt), baseUrl, pluginId, requestId));
        var identityRetry = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        Assert.True(identityRetry.GetStatus().PairingPending);
        Assert.Null(identityRetry.GetStatus().WorkerId);
        Assert.Equal(PairCredential, identityRetry.LoadPending()!.Token);
        identityRetry.SavePendingPairIdentity(new(workerId, fingerprint, "2", pluginId, requestId, "pending", expiresAt),
            baseUrl, pluginId, requestId);
        var confirmationWriteFault = new SceneIlluminationWorkerConfigurationStore(temp.Path, point =>
        {
            if (point == "settings.before-replace") throw new IOException("simulated settings replace failure");
        });
        Assert.Throws<IOException>(() => confirmationWriteFault.BeginConfirmation(requestId, baseUrl));
        var retry = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        Assert.Equal("pending", retry.GetStatus().WorkerCredentialState);
        Assert.Equal(PairCredential, retry.LoadPending()!.Token);
        Assert.True(retry.BeginConfirmation(requestId, baseUrl));
        Assert.True(retry.MarkWorkerConfirmed(requestId, baseUrl));
        Assert.True(retry.ConfirmPair(requestId, baseUrl, workerId, fingerprint, "2"));

        var revokeCommitFault = new SceneIlluminationWorkerConfigurationStore(temp.Path, point =>
        {
            if (point == "revocation.after-state-commit") throw new IOException("simulated process loss after revoke state commit");
        });
        Assert.NotNull(revokeCommitFault.BeginRevocation());
        Assert.Throws<IOException>(() => revokeCommitFault.CompleteRevocation());
        var recoveredRevocation = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        Assert.False(recoveredRevocation.GetStatus().Paired);
        Assert.Null(recoveredRevocation.Load());
        Assert.False(File.Exists(Path.Combine(temp.Path, "OpenLightFX", "scene-illumination", "worker.credential")));

        using var pendingTemp = new TempDir();
        var pendingStore = new SceneIlluminationWorkerConfigurationStore(pendingTemp.Path);
        var pendingPlugin = pendingStore.GetOrCreatePluginId();
        var pendingId = "pending-revoke-fault-0001";
        var reservation = pendingStore.ReservePairing("http://127.0.0.1:8765", pendingId, PairCredential, "ABCDEFG234567");
        pendingStore.SavePendingPairIdentity(new(workerId, fingerprint, "2", pendingPlugin, pendingId,
            "pending", DateTimeOffset.UtcNow.AddMinutes(5)), reservation.BaseUrl, pendingPlugin, pendingId);
        Assert.True(pendingStore.BeginConfirmation(pendingId, reservation.BaseUrl));
        Assert.NotNull(pendingStore.BeginRevocation());
        var reopenedPendingRevoke = new SceneIlluminationWorkerConfigurationStore(pendingTemp.Path);
        Assert.True(reopenedPendingRevoke.GetStatus().PairingPending);
        Assert.Equal("confirming", reopenedPendingRevoke.GetStatus().WorkerCredentialState);
        Assert.Equal(PairCredential, reopenedPendingRevoke.LoadPending()!.Token);
        Assert.NotNull(reopenedPendingRevoke.BeginRevocation());
        reopenedPendingRevoke.CompleteRevocation();
        Assert.False(reopenedPendingRevoke.GetStatus().PairingPending);
    }

    [Fact(DisplayName = "ILLUM-005 @unit crash after secret rename but before settings commit recovers orphan")]
    public void SecretRenameBeforeReservationSettingsCommitCannotCreateRemoteOrphan()
    {
        using var temp = new TempDir();
        var faulted = new SceneIlluminationWorkerConfigurationStore(temp.Path, point =>
        {
            if (point == "secret.after-replace") throw new IOException("simulated process loss after secret rename");
        });
        Assert.Throws<IOException>(() => faulted.ReservePairing("http://127.0.0.1:8765", "secret-rename-fault-0001", PairCredential, "ABCDEFG234567"));
        var reopened = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        Assert.False(reopened.GetStatus().PairingPending);
        Assert.Null(reopened.LoadPending());
        Assert.False(File.Exists(Path.Combine(temp.Path, "OpenLightFX", "scene-illumination", "worker.credential")));

    }

    [Fact(DisplayName = "ILLUM-005 @unit pending credential write fault is cleaned before any remote request")]
    public void SecretFileCreationFailureLeavesNoUsablePairingReservation()
    {
        using var temp = new TempDir();
        var root = Path.Combine(temp.Path, "OpenLightFX", "scene-illumination");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "worker.credential.tmp"));
        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        Assert.ThrowsAny<IOException>(() => store.ReservePairing("http://127.0.0.1:8765", "secret-fault-request-0001", PairCredential, "ABCDEFG234567"));
        Assert.False(store.GetStatus().PairingPending);
        Assert.False(File.Exists(Path.Combine(root, "worker.credential")));
    }

    [Fact(DisplayName = "ILLUM-005 @unit explicit local forget clears only protected local pairing and requires confirmation")]
    public void ExplicitForgetRequiresConfirmationClearsSecretAndPreservesStablePluginIdentity()
    {
        using var temp = new TempDir();
        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        var baseUrl = "http://127.0.0.1:8765";
        var pluginId = store.GetOrCreatePluginId();
        var workerId = "b58f5ff1-62ed-4e27-a66e-727b862b47e2";
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(workerId))).ToLowerInvariant();
        var requestId = "local-forget-request-0001";
        store.ReservePairing(baseUrl, requestId, PairCredential, "ABCDEFG234567");
        store.SavePendingPairIdentity(new(workerId, fingerprint, "2", pluginId, requestId,
            "pending", DateTimeOffset.UtcNow.AddMinutes(5)), baseUrl, pluginId, requestId);
        Assert.True(store.BeginConfirmation(requestId, baseUrl));
        Assert.True(store.MarkWorkerConfirmed(requestId, baseUrl));
        Assert.True(store.ConfirmPair(requestId, baseUrl, workerId, fingerprint, "2"));
        var retainedForPossibleManualRevocation = store.Load()!;
        var originalGeneration = retainedForPossibleManualRevocation.PairingGeneration;

        Assert.Throws<InvalidOperationException>(() => store.ForgetLocalPairing(explicitlyConfirmed: false));
        Assert.NotNull(store.Load());
        store.ForgetLocalPairing(explicitlyConfirmed: true);

        Assert.Null(store.Load());
        Assert.False(store.GetStatus().Paired);
        Assert.False(store.GetStatus().Configured);
        Assert.Equal(pluginId, store.GetStatus().PluginId);
        Assert.Equal(PairCredential, retainedForPossibleManualRevocation.Token);
        Assert.NotEmpty(originalGeneration);
        Assert.Null(store.GetStatus().PairingGeneration);
        Assert.True(store.GetStatus().WorkerRevocationUnconfirmed);
        Assert.False(File.Exists(Path.Combine(temp.Path, "OpenLightFX", "scene-illumination", "worker.credential")));
        Assert.False(File.Exists(Path.Combine(temp.Path, "OpenLightFX", "scene-illumination", "pending-bootstrap.code")));
        var restarted = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        Assert.True(restarted.GetStatus().WorkerRevocationUnconfirmed);
        restarted.ReservePairing("http://127.0.0.1:8766", "replacement-local-forget-0001", PairCredential, "HIJKLMN234567");
        Assert.NotEqual(originalGeneration, restarted.LoadPending()!.PairingGeneration);
        Assert.True(restarted.GetStatus().WorkerRevocationUnconfirmed);
    }

    [Fact(DisplayName = "ILLUM-005 @unit prepared old-worker submission is refused after explicit local forget")]
    public async Task PreparationReleasedAfterForgetCannotSubmitWithCapturedOldCredential()
    {
        using var temp = new TempDir();
        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        var baseUrl = "http://127.0.0.1:8765";
        var pluginId = store.GetOrCreatePluginId();
        var workerId = "b58f5ff1-62ed-4e27-a66e-727b862b47e2";
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(workerId))).ToLowerInvariant();
        var requestId = "dispatch-forget-request-0001";
        store.ReservePairing(baseUrl, requestId, PairCredential, "ABCDEFG234567");
        store.SavePendingPairIdentity(new(workerId, fingerprint, "2", pluginId, requestId,
            "pending", DateTimeOffset.UtcNow.AddMinutes(5)), baseUrl, pluginId, requestId);
        Assert.True(store.BeginConfirmation(requestId, baseUrl));
        Assert.True(store.MarkWorkerConfirmed(requestId, baseUrl));
        Assert.True(store.ConfirmPair(requestId, baseUrl, workerId, fingerprint, "2"));
        var capturedCredentials = store.Load()!;
        var dispatchTask = new SceneIlluminationWorkerTask
        {
            ParentSceneStartMs = 0, ParentSceneEndMs = 1000, StartMs = 0, EndMs = 1000,
            IdempotencyKey = "unit-dispatch-task", ManifestJson = "{}", Status = "preparing"
        };
        var dispatchJob = new SceneIlluminationJob
        {
            Id = Guid.NewGuid().ToString("N"), RequestItemKey = "unit-dispatch-item",
            IdempotencyKey = "unit-dispatch-job", Status = "preparing", WorkerTasks = new() { dispatchTask }
        };
        SceneIlluminationJobStore.BindToPairing(dispatchJob, capturedCredentials);
        SceneIlluminationPlaybackFence.ResetForTests();
        Assert.True(SceneIlluminationPlaybackFence.ConfirmWorkerIdle());
        var transport = new NeverSubmitTransport();
        var preparationReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePreparation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var markCalls = 0;
        var preparing = Task.Run(async () =>
        {
            preparationReady.TrySetResult(true);
            await releasePreparation.Task.ConfigureAwait(false);
            return await SceneIlluminationWorkerSubmissionGate.TrySubmitIfCurrentAsync(temp.Path, capturedCredentials,
                dispatchJob, dispatchTask, transport, "{}", null,
                () => { Interlocked.Increment(ref markCalls); return true; },
                _ => true, () => true, CancellationToken.None).ConfigureAwait(false);
        });
        await preparationReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.ForgetLocalPairing(explicitlyConfirmed: true);
        releasePreparation.TrySetResult(true);
        await Assert.ThrowsAsync<SceneIlluminationWorkerPairingChangedException>(async () => await preparing.ConfigureAwait(false));
        Assert.Equal(0, transport.SubmissionCount);
        Assert.Equal(0, markCalls);
        Assert.True(store.GetStatus().WorkerRevocationUnconfirmed);
    }

    [Fact(DisplayName = "ILLUM-005 @unit expired worker v2 pending pairing cannot be confirmed and locally cancels")]
    public void ExpiredPendingPairCannotBeConfirmedAndCanBeCanceledLocally()
    {
        using var temp = new TempDir();
        var store = new SceneIlluminationWorkerConfigurationStore(temp.Path);
        var baseUrl = "http://127.0.0.1:8765";
        var pluginId = store.GetOrCreatePluginId();
        var workerId = "b58f5ff1-62ed-4e27-a66e-727b862b47e2";
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(workerId))).ToLowerInvariant();
        var requestId = "unit-expired-pair-request-0001";
        var reservation = store.ReservePairing(baseUrl, requestId, PairCredential, "ABCDEFG234567");
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        store.SavePendingPairIdentity(new(workerId, fingerprint, "2", pluginId, requestId, "pending", expiresAt),
            reservation.BaseUrl, pluginId, requestId);

        Assert.True(store.BeginConfirmation(requestId, baseUrl));
        store.MarkPendingPairExpired(requestId, baseUrl);
        Assert.False(store.ConfirmPair(requestId, baseUrl, workerId, fingerprint, "2", expiresAt.AddSeconds(1)));
        Assert.False(store.GetStatus().Paired);
        Assert.True(store.CancelPending(requestId));
        Assert.Null(store.LoadPending());
        Assert.False(store.GetStatus().PairingPending);
    }

    [Fact(DisplayName = "ILLUM-005 @unit worker redirects never receive a forwarded bearer credential")]
    public async Task ClientRejectsRedirectWithoutFollowingItOrForwardingBearer()
    {
        var handler = new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
        {
            Headers = { Location = new Uri("http://127.0.0.1:8766/steal") }
        }));
        await using var worker = new SceneIlluminationHttpWorkerClient(new("http://127.0.0.1:8765", Token), handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => worker.GetCapabilitiesAsync(CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    private static SceneIlluminationWorkerCredentials PrepareConfirmedPairing(string dataPath)
    {
        var store = new SceneIlluminationWorkerConfigurationStore(dataPath);
        var baseUrl = "http://127.0.0.1:8765";
        var pluginId = store.GetOrCreatePluginId();
        var workerId = "b58f5ff1-62ed-4e27-a66e-727b862b47e2";
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(workerId))).ToLowerInvariant();
        var requestId = "admission-pair-" + Guid.NewGuid().ToString("N");
        store.ReservePairing(baseUrl, requestId, PairCredential, "ABCDEFG234567");
        store.SavePendingPairIdentity(new(workerId, fingerprint, "2", pluginId, requestId, "pending", DateTimeOffset.UtcNow.AddMinutes(5)),
            baseUrl, pluginId, requestId);
        Assert.True(store.BeginConfirmation(requestId, baseUrl));
        Assert.True(store.MarkWorkerConfirmed(requestId, baseUrl));
        Assert.True(store.ConfirmPair(requestId, baseUrl, workerId, fingerprint, "2"));
        return store.LoadForGpuOperations()!;
    }

    private static void AssertRoute(Type type, string path, string verbs, bool admin)
    {
        var route = Assert.Single(type.GetCustomAttributes(false), attribute => attribute.GetType().Name == "RouteAttribute");
        Assert.Equal(path, route.GetType().GetProperty("Path")!.GetValue(route));
        Assert.Equal(verbs, route.GetType().GetProperty("Verbs")!.GetValue(route));
        var auth = Assert.Single(type.GetCustomAttributes(false), attribute => attribute.GetType().Name == "AuthenticatedAttribute");
        var roles = auth.GetType().GetProperty("Roles")?.GetValue(auth) as string;
        if (admin) Assert.Equal("Admin", roles);
        else Assert.True(string.IsNullOrEmpty(roles));
    }

    private static HttpResponseMessage GpuCapabilities(string state, long generation, bool durable = true, string? reason = null) =>
        Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            protocol = new[] { "1", "2" },
            backend = new { ready = false, reason = reason ?? "runtime not loaded" },
            profiles = new[] { SceneIlluminationHttpWorkerClient.PreviewProfileId },
            workerIdentity = new
            {
                workerId = Credentials().WorkerId,
                workerFingerprint = Credentials().WorkerFingerprint,
                protocolVersion = "2"
            },
            gpu = new { state, fenceGeneration = generation, fenceDurable = durable }
        }));

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class LostWorkerSubmissionTransport : ISceneIlluminationWorkerTransport
    {
        private int _submissionCount;
        internal int SubmissionCount => Volatile.Read(ref _submissionCount);
        public Task<SceneIlluminationWorkerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerCapabilities>(new NotSupportedException());
        public Task<SceneIlluminationWorkerStatus> SubmitAsync(SceneIlluminationWorkerManifest manifest, CancellationToken cancellationToken) =>
            Lost();
        public Task<SceneIlluminationWorkerStatus> SubmitSerializedAsync(string manifestJson, string? expectedManifestDigest, CancellationToken cancellationToken) =>
            Lost();
        private Task<SceneIlluminationWorkerStatus> Lost()
        {
            Interlocked.Increment(ref _submissionCount);
            return Task.FromException<SceneIlluminationWorkerStatus>(new HttpRequestException("ambiguous worker response loss"));
        }
        public Task<SceneIlluminationWorkerStatus> GetJobAsync(string workerJobId, CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerStatus>(new NotSupportedException());
        public Task<SceneIlluminationWorkerStatus> CancelAsync(string workerJobId, CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerStatus>(new NotSupportedException());
    }

    private sealed class FenceThenAcceptTransport : ISceneIlluminationWorkerTransport
    {
        private int _submissionCount;
        internal int SubmissionCount => Volatile.Read(ref _submissionCount);
        public Task<SceneIlluminationWorkerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerCapabilities>(new NotSupportedException());
        public Task<SceneIlluminationWorkerStatus> SubmitAsync(SceneIlluminationWorkerManifest manifest, CancellationToken cancellationToken) =>
            SubmitCore();
        public Task<SceneIlluminationWorkerStatus> SubmitSerializedAsync(string manifestJson, string? expectedManifestDigest, CancellationToken cancellationToken) =>
            SubmitCore();
        private Task<SceneIlluminationWorkerStatus> SubmitCore() =>
            Interlocked.Increment(ref _submissionCount) == 1
                ? Task.FromException<SceneIlluminationWorkerStatus>(new SceneIlluminationWorkerGpuFencedException("yielding", 1))
                : Task.FromResult(new SceneIlluminationWorkerStatus("deduped-after-fence", "queued", 0, null, null));
        public Task<SceneIlluminationWorkerStatus> GetJobAsync(string workerJobId, CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerStatus>(new NotSupportedException());
        public Task<SceneIlluminationWorkerStatus> CancelAsync(string workerJobId, CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerStatus>(new NotSupportedException());
    }

    private sealed class ControlledWorkerTransport : ISceneIlluminationWorkerTransport
    {
        private int _submissionCount;
        internal int SubmissionCount => Volatile.Read(ref _submissionCount);
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<SceneIlluminationWorkerStatus> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<SceneIlluminationWorkerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerCapabilities>(new NotSupportedException());
        public Task<SceneIlluminationWorkerStatus> SubmitAsync(SceneIlluminationWorkerManifest manifest, CancellationToken cancellationToken) =>
            BeginSubmit();
        public Task<SceneIlluminationWorkerStatus> SubmitSerializedAsync(string manifestJson, string? expectedManifestDigest, CancellationToken cancellationToken) =>
            BeginSubmit();
        public Task<SceneIlluminationWorkerStatus> GetJobAsync(string workerJobId, CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerStatus>(new NotSupportedException());
        public Task<SceneIlluminationWorkerStatus> CancelAsync(string workerJobId, CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerStatus>(new NotSupportedException());
        private Task<SceneIlluminationWorkerStatus> BeginSubmit()
        {
            Interlocked.Increment(ref _submissionCount);
            Started.TrySetResult();
            return Response.Task;
        }
    }

    private sealed class NeverSubmitTransport : ISceneIlluminationWorkerTransport
    {
        private int _submissionCount;
        public int SubmissionCount => Volatile.Read(ref _submissionCount);
        public Task<SceneIlluminationWorkerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerCapabilities>(new NotSupportedException());
        public Task<SceneIlluminationWorkerStatus> SubmitAsync(SceneIlluminationWorkerManifest manifest, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _submissionCount);
            return Task.FromException<SceneIlluminationWorkerStatus>(new InvalidOperationException("unexpected worker submission"));
        }
        public Task<SceneIlluminationWorkerStatus> SubmitSerializedAsync(string manifestJson, string? expectedManifestDigest, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _submissionCount);
            return Task.FromException<SceneIlluminationWorkerStatus>(new InvalidOperationException("unexpected worker submission"));
        }
        public Task<SceneIlluminationWorkerStatus> GetJobAsync(string workerJobId, CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerStatus>(new NotSupportedException());
        public Task<SceneIlluminationWorkerStatus> CancelAsync(string workerJobId, CancellationToken cancellationToken) =>
            Task.FromException<SceneIlluminationWorkerStatus>(new NotSupportedException());
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return await responder(request);
        }
    }

    private sealed class CountingReadStream(byte[] content) : Stream
    {
        private int _position;
        public int BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => ReadInto(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadInto(buffer.Span));
        }
        private int ReadInto(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, content.Length - _position);
            content.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            BytesRead += count;
            return count;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class LengthOnlyContent(long length) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;
        protected override bool TryComputeLength(out long computedLength) { computedLength = length; return true; }
    }

    private sealed class NeverEndingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "olfx-worker-config-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
