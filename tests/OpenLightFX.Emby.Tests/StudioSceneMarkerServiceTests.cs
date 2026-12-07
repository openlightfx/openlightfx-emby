using System.Reflection;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Logging;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class StudioSceneMarkerServiceTests
{
    [Theory]
    [InlineData(5, 9000, false)]
    [InlineData(20, 15000, true)]
    [InlineData(0, 9000, true)]
    public void Legacy_post_and_put_validate_against_the_effective_movie_duration(int liveSeconds, long requestedMs, bool accepted)
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var movie = Movie(liveSeconds);
        var itemId = StudioExternalId.PublicId(movie);
        store.Update(itemId, 10, document =>
        {
            document.Markers.Add(new SceneMarkerEntry { Id = "mexisting", Kind = "manual", TimeMs = 1000, Label = "existing" });
            return true;
        });
        var service = Service(movie, store);
        var post = new PostStudioSceneMarker { ItemId = itemId, TimeMs = requestedMs, Label = "added" };
        var put = new PutStudioSceneMarker { ItemId = itemId, MarkerId = "mexisting", TimeMs = requestedMs };
        if (accepted)
        {
            var added = Assert.IsType<StudioSceneCutsResponse>(service.Post(post));
            Assert.Equal(liveSeconds > 0 ? liveSeconds : 10, added.DurationSeconds);
            Assert.Contains(added.Markers, m => m.TimeMs == requestedMs && m.Label == "added");
            var moved = Assert.IsType<StudioSceneCutsResponse>(service.Put(put));
            Assert.Equal(added.DurationSeconds, moved.DurationSeconds);
            Assert.Contains(moved.Markers, m => m.Id == "mexisting" && m.TimeMs == requestedMs && m.Label == "existing");
            Assert.Contains(moved.Markers, m => m.Label == "added" && m.TimeMs == requestedMs);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => service.Post(post));
            Assert.Throws<ArgumentException>(() => service.Put(put));
            var saved = store.TryLoad(itemId)!;
            var unchanged = Assert.Single(saved.Markers);
            Assert.Equal("mexisting", unchanged.Id);
            Assert.Equal(1000, unchanged.TimeMs);
            Assert.Equal("existing", unchanged.Label);
        }
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(5, 5)]
    [InlineData(20, 20)]
    public void Running_get_legacy_edit_and_transition_share_saved_duration_fallback(int liveSeconds, int expectedSeconds)
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var movie = Movie(liveSeconds);
        var itemId = StudioExternalId.PublicId(movie);
        store.Update(itemId, 10, document =>
        {
            document.Markers.Add(new SceneMarkerEntry { Id = "mexisting", Kind = "manual", TimeMs = 1000, Label = "existing" });
            return true;
        });
        var service = Service(movie, store);
        var source = dir.File("proxy", "abc");
        var job = SceneCutDetectionJobs.PrepareForProxy(itemId, source, 20000, 27, 256, 144, source);
        try
        {
            var get = Assert.IsType<StudioSceneCutsResponse>(service.Get(new GetStudioSceneCuts { ItemId = itemId }));
            Assert.Equal("running", get.Status);
            Assert.Equal(expectedSeconds, get.DurationSeconds);
            Assert.Contains(get.Markers, marker => marker.Id == "mexisting" && marker.TimeMs == 1000 && marker.Version == 1);
            Assert.Equal(1, get.MarkerVersions["mexisting"]);
            var transition = Assert.IsType<StudioSceneMarkerTransitionResponse>(service.Post(new PostStudioSceneMarkerTransition
            {
                ItemId = itemId, OperationId = Guid.NewGuid().ToString("N"), MarkerId = "mexisting", ExpectedVersion = get.MarkerVersions["mexisting"],
                Expected = Manual("mexisting", 1000, "existing"), Desired = Manual("mexisting", 1200, "existing")
            }));
            Assert.Equal("applied", transition.Receipt.Result);
            Assert.Equal(1, transition.Receipt.ExpectedVersion);
            Assert.Equal(2, transition.Receipt.ResultVersion);
            Assert.Equal("running", transition.Document.Status);
            Assert.Equal(get.DurationSeconds, transition.Document.DurationSeconds);
            var edited = Assert.IsType<StudioSceneCutsResponse>(service.Put(new PutStudioSceneMarker
            {
                ItemId = itemId, MarkerId = "mexisting", TimeMs = 1400
            }));
            Assert.Equal(get.DurationSeconds, edited.DurationSeconds);
            Assert.Equal(3, edited.MarkerVersions["mexisting"]);
            Assert.Contains(edited.Markers, marker => marker.Id == "mexisting" && marker.TimeMs == 1400 && marker.Version == 3);
        }
        finally { job.CompleteProxyStream(false); }
    }

    [Fact]
    public void Running_get_does_not_use_probed_duration_when_no_saved_document_or_live_duration_exists()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var movie = Movie(0);
        var itemId = StudioExternalId.PublicId(movie);
        var service = Service(movie, store);
        var source = dir.File("proxy", "abc");
        var job = SceneCutDetectionJobs.PrepareForProxy(itemId, source, 20000, 27, 256, 144, source);
        try
        {
            var get = Assert.IsType<StudioSceneCutsResponse>(service.Get(new GetStudioSceneCuts { ItemId = itemId }));
            Assert.Equal("running", get.Status);
            Assert.Equal(0, get.DurationSeconds);
            Assert.Null(store.TryLoad(itemId));
            var transition = Assert.IsType<StudioSceneMarkerTransitionResponse>(service.Post(new PostStudioSceneMarkerTransition
            {
                ItemId = itemId, OperationId = Guid.NewGuid().ToString("N"), MarkerId = "munknown", ExpectedVersion = 0,
                Expected = Manual("munknown", 1000, ""), Desired = null
            }));
            Assert.Equal("expected_mismatch", transition.Receipt.Reason);
            Assert.Equal(0, transition.Receipt.ResultVersion);
            Assert.False(transition.Document.MarkerVersions.ContainsKey("munknown"));
            Assert.Equal(0, transition.Document.DurationSeconds);
            Assert.Equal(get.DurationSeconds, Assert.IsType<StudioSceneCutsResponse>(
                service.Get(new GetStudioSceneCuts { ItemId = itemId })).DurationSeconds);
        }
        finally { job.CompleteProxyStream(false); }
    }

    private static SceneMarkerValue Manual(string id, long time, string label) => new()
    {
        Id = id, TimeMs = time, Kind = "manual", Label = label
    };

    private static Movie Movie(int liveSeconds) => new()
    {
        Id = Guid.NewGuid(), RunTimeTicks = liveSeconds > 0 ? liveSeconds * TimeSpan.TicksPerSecond : null
    };

    private static TestStudioService Service(Movie movie, SceneCutStore store)
    {
        var logs = DispatchProxy.Create<ILogManager, LogManagerProxy>();
        return new TestStudioService(movie, logs, store);
    }

    public class LogManagerProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "GetLogger" ? new NullLogger() : throw new NotSupportedException(targetMethod?.Name);
    }

    private sealed class TestStudioService : StudioService
    {
        private readonly SceneCutStore _store;
        private readonly Movie _movie;
        public TestStudioService(Movie movie, ILogManager logs, SceneCutStore store)
            : base(null!, logs, null!, null!, null!, null!, null!) { _movie = movie; _store = store; }
        protected override SceneCutStore OpenSceneCutStore() => _store;
        protected override BaseItem RequireItem(string itemId) =>
            itemId == StudioExternalId.PublicId(_movie) ? _movie : throw new ArgumentException("Unknown movie");
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "olfx-scene-service-" + Guid.NewGuid().ToString("N"));
        public string File(string name, string contents)
        {
            var path = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, contents);
            return path;
        }
        public void Dispose() => Directory.Delete(Path, true);
    }
}
