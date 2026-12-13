using System.Net;
using System.Reflection;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Session;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

[CollectionDefinition("Scene illumination GPU fence", DisableParallelization = true)]
public sealed class SceneIlluminationGpuFenceCollection { }

[Collection("Scene illumination GPU fence")]
public sealed class SceneIlluminationGpuYieldEntryPointTests
{
    [Fact(DisplayName = "ILLUM-005 @unit GPU coordinator reads the plugin pairing directory, not Emby data")]
    public async Task CoordinatorUsesPluginPairingDirectory()
    {
        using var embyData = new TempDir();
        using var pluginData = new TempDir();
        var store = new SceneIlluminationWorkerConfigurationStore(pluginData.Path);
        var baseUrl = "http://127.0.0.1:8765";
        var pluginId = store.GetOrCreatePluginId();
        var workerId = "b58f5ff1-62ed-4e27-a66e-727b862b47e2";
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(workerId))).ToLowerInvariant();
        var requestId = "unit-test-pair-request-0001";
        const string credential = "olfxw_pairing-test-token-0123456789-abcdefgh";
        store.ReservePairing(baseUrl, requestId, credential, "ABCDEFG234567");
        store.SavePendingPairIdentity(new SceneIlluminationWorkerPairingResponse(workerId, fingerprint, "2",
            pluginId, requestId, "pending", DateTimeOffset.UtcNow.AddMinutes(5)), baseUrl, pluginId, requestId);
        Assert.True(store.BeginConfirmation(requestId, baseUrl));
        Assert.True(store.MarkWorkerConfirmed(requestId, baseUrl));
        Assert.True(store.ConfirmPair(requestId, baseUrl, workerId, fingerprint, "2"));
        var entry = new ServerEntryPoint(null, embyData.Path, new NullLogger(), () => Array.Empty<SessionInfo>(), () => pluginData.Path);
        var coordinator = (SceneIlluminationGpuYieldCoordinator)typeof(ServerEntryPoint)
            .GetField("_gpuYieldCoordinator", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(entry)!;
        var load = (Func<SceneIlluminationWorkerCredentials?>)typeof(SceneIlluminationGpuYieldCoordinator)
            .GetField("_credentials", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(coordinator)!;
        Assert.Equal(workerId, load()!.WorkerId);
        Assert.Null(new SceneIlluminationWorkerConfigurationStore(embyData.Path).LoadForGpuOperations());
        await DisposeCoordinatorAsync(entry);
    }

    [Fact(DisplayName = "ILLUM-005 @unit actual playback callbacks retain newer evidence across stale stop and empty snapshots")]
    public async Task EntryPointStartProgressAndStopCallbacksUseItemAndPlaySessionIdentity()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var sessions = new List<SessionInfo>();
        var entry = CreateEntryPoint(temp.Path, () => sessions);
        var sessionId = "entrypoint-session-" + Guid.NewGuid().ToString("N");
        var itemA = Item("item-a");
        var itemB = Item("item-b");

        Invoke(entry, "OnPlaybackStart", Event(sessionId, itemA, "play-a"));
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Invoke(entry, "OnPlaybackStopped", Event(sessionId, itemA, "play-a"));
        await WaitForGpuObservationAsync(entry);
        Assert.DoesNotContain(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);

        // A tokenless positive event for item B after A closes must not be mistaken for A's tombstone.
        Invoke(entry, "OnPlaybackProgress", Event(sessionId, itemB, null));
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Invoke(entry, "OnPlaybackStopped", Event(sessionId, itemA, "play-a"));
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);

        // A tokenless same-item stop cannot clear while a fresh authoritative snapshot still sees B.
        sessions.Add(SessionWithNowPlayingItem(sessionId, itemB));
        Invoke(entry, "OnPlaybackStopped", Event(sessionId, itemB, null));
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);

        // Even a present-then-empty same-item snapshot cannot identify which tokenless play stopped.
        sessions.Clear();
        RequestGpuObservation(entry);
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.True(SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity);

        // Token-bearing events for the same item are still ambiguous after an unverified tokenless sequence.
        Invoke(entry, "OnPlaybackStart", Event(sessionId, itemB, "play-b"));
        Invoke(entry, "OnPlaybackStopped", Event(sessionId, itemB, "play-b"));
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.True(SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity);

        // Further same-session events cannot clear the unresolved same-item instance identity.
        var itemC = Item("item-c");
        Invoke(entry, "OnPlaybackStart", Event(sessionId, itemC, "play-c"));
        Invoke(entry, "OnPlaybackStopped", Event(sessionId, itemB, null));
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Invoke(entry, "OnPlaybackStopped", Event(sessionId, itemC, "play-c"));
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.True(SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity);
        await DisposeCoordinatorAsync(entry);
    }

    [Fact(DisplayName = "ILLUM-005 @unit delayed token-bearing A start and progress cannot identify tokenless same-item B")]
    public async Task DelayedTokenBearingStartAndProgressCannotResolveNewerTokenlessPlayback()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var sessions = new List<SessionInfo>();
        var entry = CreateEntryPoint(temp.Path, () => sessions);
        var sessionId = "same-item-tokenless-" + Guid.NewGuid().ToString("N");
        var item = Item("same-item");

        Invoke(entry, "OnPlaybackStart", Event(sessionId, item, null)); // A
        Invoke(entry, "OnPlaybackStart", Event(sessionId, Item("same-item"), null)); // B, no play-session identity.
        Invoke(entry, "OnPlaybackProgress", Event(sessionId, item, "play-a")); // Delayed A progress carries its old token.
        Invoke(entry, "OnPlaybackStart", Event(sessionId, item, "play-a")); // Delayed A start also cannot promote it.
        Invoke(entry, "OnPlaybackStopped", Event(sessionId, item, "play-a")); // Delayed stop for A.
        await WaitForGpuObservationAsync(entry); // Empty stale snapshot is insufficient to identify A or B.
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.True(SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity);
        Assert.Contains("restart Emby", SceneIlluminationPlaybackFence.PlaybackIdentityRecoveryReason, StringComparison.OrdinalIgnoreCase);

        sessions.Add(SessionWithNowPlayingItem(sessionId, item, "play-a"));
        RequestGpuObservation(entry);
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.True(SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity);

        sessions.Clear();
        RequestGpuObservation(entry);
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.True(SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity);

        // A later token-bearing start/stop for the same item still cannot authenticate the old ambiguous stop.
        Invoke(entry, "OnPlaybackStart", Event(sessionId, item, "play-b"));
        Invoke(entry, "OnPlaybackStopped", Event(sessionId, item, "play-b"));
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.True(SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity);
        await DisposeCoordinatorAsync(entry);
    }

    [Fact(DisplayName = "ILLUM-005 @unit known stop survives same-item snapshots that omit the token")]
    public async Task KnownTokenStopRemainsPendingUntilSnapshotConfirmsAbsence()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var sessions = new List<SessionInfo>();
        var entry = CreateEntryPoint(temp.Path, () => sessions);
        var sessionId = "known-stop-token-" + Guid.NewGuid().ToString("N");
        var item = Item("known-stop-item");
        Invoke(entry, "OnPlaybackStart", Event(sessionId, item, "play-a"));
        sessions.Add(SessionWithNowPlayingItem(sessionId, item)); // Current snapshot omits the play token.
        Invoke(entry, "OnPlaybackStopped", Event(sessionId, item, "play-a"));
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);

        sessions.Clear();
        RequestGpuObservation(entry);
        await WaitForGpuObservationAsync(entry);
        Assert.DoesNotContain(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        await DisposeCoordinatorAsync(entry);
    }

    [Fact(DisplayName = "ILLUM-005 @unit stale different-item snapshot preserves known start and exposes recovery")]
    public async Task StaleDifferentItemSnapshotCannotReplaceKnownEventEvidence()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var sessions = new List<SessionInfo>();
        var entry = CreateEntryPoint(temp.Path, () => sessions);
        var sessionId = "stale-snapshot-known-start-" + Guid.NewGuid().ToString("N");
        var itemX = Item("item-x");
        var itemY = Item("item-y");

        Invoke(entry, "OnPlaybackStart", Event(sessionId, itemX, "play-x"));
        sessions.Add(SessionWithNowPlayingItem(sessionId, itemY, "play-y")); // Stale snapshot from the previous item.
        RequestGpuObservation(entry);
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.True(SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity);

        Invoke(entry, "OnPlaybackStopped", Event(sessionId, itemX, "play-x"));
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.True(SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity);

        sessions.Clear(); // A stale empty snapshot must not silently erase the unresolved positive event.
        RequestGpuObservation(entry);
        await WaitForGpuObservationAsync(entry);
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        Assert.True(SceneIlluminationPlaybackFence.HasUnresolvedPlaybackIdentity);
        await DisposeCoordinatorAsync(entry);
    }

    [Fact(DisplayName = "ILLUM-005 @unit same-token progress after stop retains and resolves the pending stop")]
    public async Task SameTokenProgressAfterStopDoesNotStrandPendingStop()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var sessions = new List<SessionInfo>();
        var snapshotEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockNextSnapshot = 0;
        var entry = CreateEntryPoint(temp.Path, () =>
        {
            if (Interlocked.Exchange(ref blockNextSnapshot, 0) == 1)
            {
                snapshotEntered.TrySetResult();
                releaseSnapshot.Task.GetAwaiter().GetResult();
            }
            return sessions;
        });
        var sessionId = "same-token-stop-race-" + Guid.NewGuid().ToString("N");
        var item = Item("same-token-item");
        Invoke(entry, "OnPlaybackStart", Event(sessionId, item, "play-a"));
        await WaitForGpuObservationAsync(entry);

        Volatile.Write(ref blockNextSnapshot, 1);
        Invoke(entry, "OnPlaybackStopped", Event(sessionId, item, "play-a"));
        await snapshotEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Invoke(entry, "OnPlaybackProgress", Event(sessionId, item, "play-a"));
        releaseSnapshot.TrySetResult();
        await WaitForGpuObservationAsync(entry);
        Assert.DoesNotContain(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        await DisposeCoordinatorAsync(entry);
    }

    [Fact(DisplayName = "ILLUM-005 @unit actual playback callback cancels resume after marker before HttpClient send")]
    public async Task PlaybackStartCancelsResumeAfterMarkerButBeforeHttpSend()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var entry = CreateEntryPoint(temp.Path, () => Array.Empty<SessionInfo>());
        SceneIlluminationPlaybackFence.ObserveSnapshot(Array.Empty<SceneIlluminationPlaybackFence.SessionEvidence>());
        using var lease = SceneIlluminationPlaybackFence.TryReserveResume();
        Assert.NotNull(lease);
        Assert.True(SceneIlluminationPlaybackFence.TryAdmitResume(lease!));
        Assert.True(SceneIlluminationPlaybackFence.TryBeginResumeStart(lease!)); // Admission marker has been crossed.
        var handler = new RequestCountingHandler();
        await using var worker = new SceneIlluminationHttpWorkerClient(
            new SceneIlluminationWorkerCredentials("http://127.0.0.1:8765", "test-resume-token-0123456789-abcdefgh"), handler);
        var initiationBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSendAsync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = Task.Run(async () =>
        {
            initiationBlocked.TrySetResult();
            await releaseSendAsync.Task;
            var request = worker.ResumeGpuAsync(17, lease!.ResumeStartToken);
            _ = lease.MarkResumeRequestStarted();
            return await request;
        });
        try
        {
            await initiationBlocked.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Run(() => Invoke(entry, "OnPlaybackStart", Event("resume-barrier", Item("resume-item"), null)))
                .WaitAsync(TimeSpan.FromSeconds(2));
            releaseSendAsync.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await resume.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(0, handler.RequestCount);
            Assert.Contains("resume-barrier", SceneIlluminationPlaybackFence.ActiveSessionIds);
        }
        finally
        {
            releaseSendAsync.TrySetResult();
            await DisposeCoordinatorAsync(entry);
        }
    }

    [Fact(DisplayName = "ILLUM-005 @unit throwing session inspection preserves GPU evidence while stop cleanup continues")]
    public async Task StopCleanupContinuesWhenSessionInspectionThrows()
    {
        SceneIlluminationPlaybackFence.ResetForTests();
        using var temp = new TempDir();
        var entry = CreateEntryPoint(temp.Path, () => throw new IOException("session snapshot unavailable"));
        var sessionId = "inspection-failure-" + Guid.NewGuid().ToString("N");

        Invoke(entry, "OnPlaybackStart", Event(sessionId, null, "play-a"));
        entry.SetLightingEnabled(sessionId, false);
        var noTrack = (System.Collections.Concurrent.ConcurrentDictionary<string, bool>)
            typeof(ServerEntryPoint).GetField("_noTrackSessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(entry)!;
        noTrack[sessionId] = true;

        Invoke(entry, "OnPlaybackStopped", Event(sessionId, null, "play-a"));
        await WaitForGpuObservationAsync(entry);
        Assert.True(noTrack.ContainsKey(sessionId) == false);
        Assert.True(entry.IsLightingEnabled(sessionId));
        Assert.Contains(sessionId, SceneIlluminationPlaybackFence.ActiveSessionIds);
        await DisposeCoordinatorAsync(entry);
    }

    private static ServerEntryPoint CreateEntryPoint(string dataPath,
        Func<IEnumerable<SessionInfo>> sessions) => new(null, dataPath, new NullLogger(), sessions);

    private static BaseItemDto Item(string id) => new() { Id = id, Path = "" };

    private static SessionInfo SessionWithNowPlayingItem(string sessionId, BaseItemDto item, string? playSessionId = null)
    {
        var session = new SessionInfo { Id = sessionId };
        var playKey = playSessionId ?? "snapshot-without-play-id";
        var playSession = (PlaySessionInfo)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PlaySessionInfo));
        typeof(PlaySessionInfo).GetField("<Id>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playSession, playSessionId);
        typeof(PlaySessionInfo).GetField("<SessionInfo>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playSession, session);
        typeof(PlaySessionInfo).GetField("<NowPlayingItem>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playSession, item);
        var playSessions = (System.Collections.Concurrent.ConcurrentDictionary<string, PlaySessionInfo>)
            typeof(SessionInfo).GetField("_playSessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        playSessions[playKey] = playSession;
        typeof(SessionInfo).GetField("_lastPlaySessionId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, playKey);
        return session;
    }

    private static PlaybackProgressEventArgs Event(string sessionId, BaseItemDto? item, string? playSessionId)
    {
        var session = new SessionInfo { Id = sessionId };
        return new PlaybackProgressEventArgs
        {
            Session = session,
            MediaInfo = item,
            PlaySessionId = playSessionId
        };
    }

    private static void Invoke(ServerEntryPoint entry, string callback, PlaybackProgressEventArgs args) =>
        typeof(ServerEntryPoint).GetMethod(callback, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(entry, new object?[] { null, args });

    private static void RequestGpuObservation(ServerEntryPoint entry) =>
        typeof(ServerEntryPoint).GetMethod("ReconcileGpuYield", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(entry, null);

    private static async Task WaitForGpuObservationAsync(ServerEntryPoint entry)
    {
        var task = (Task?)typeof(ServerEntryPoint).GetField("_gpuObservationTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(entry);
        if (task != null) await task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task DisposeCoordinatorAsync(ServerEntryPoint entry)
    {
        await entry.StopGpuObservationPump().WaitAsync(TimeSpan.FromSeconds(5));
        var coordinator = (SceneIlluminationGpuYieldCoordinator)
            typeof(ServerEntryPoint).GetField("_gpuYieldCoordinator", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(entry)!;
        await coordinator.DisposeAsync();
        var tasks = new[] { "_workTask", "_forcedYieldTask", "_pairingMonitorTask" }
            .Select(name => typeof(SceneIlluminationGpuYieldCoordinator).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(coordinator))
            .OfType<Task>().ToArray();
        if (tasks.Length > 0) await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class RequestCountingHandler : HttpMessageHandler
    {
        private int _requestCount;
        internal int RequestCount => Volatile.Read(ref _requestCount);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            return Task.FromException<HttpResponseMessage>(new InvalidOperationException("Resume reached the worker handler after playback invalidated its unsent lease."));
        }
    }

    private sealed class TempDir : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "olfx-entrypoint-gpu-" + Guid.NewGuid().ToString("N"));
        internal TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
