using System.Reflection;
using System.Text.Json;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class SceneMarkerTransitionTests
{
    private static string Op() => Guid.NewGuid().ToString("N");
    private static SceneMarkerValue Manual(string id, long time, string label = "") => new()
    {
        Id = id, TimeMs = time, Kind = "manual", Label = label, DetectionGeneration = null
    };
    private static SceneMarkerValue Detected(SceneCutDocument document) =>
        SceneMarkerValue.From(Assert.Single(document.Markers, m => m.IsDetected), document.DetectionGeneration);

    private static (SceneCutDocument Document, SceneMarkerOperationReceipt Receipt) Transition(
        SceneCutStore store, string itemId, double durationSeconds, string operationId, string markerId,
        SceneMarkerValue? expected, SceneMarkerValue? desired, Func<SceneCutSource?> source)
    {
        var saved = store.TryLoad(itemId);
        var prior = saved?.OperationReceipts.FirstOrDefault(receipt => receipt.OperationId == operationId);
        var version = prior?.ExpectedVersion ?? saved?.MarkerVersions.GetValueOrDefault(markerId) ?? 0;
        return store.Transition(itemId, durationSeconds, operationId, markerId, expected, desired, source, version);
    }

    [Fact]
    public void Migration_persists_generation_and_only_known_legacy_detected_values_can_be_restored()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        var file = dir.File("OpenLightFX/scene-cuts/42.json", JsonSerializer.Serialize(new
        {
            itemId = "42", source, durationSeconds = 10, cuts = new[] { 1.0 }, updatedAt = ""
        }));
        var migrated = store.TryLoad("42")!;
        Assert.NotEmpty(migrated.DetectionGeneration);
        Assert.Equal(migrated.DetectionGeneration, new SceneCutStore(dir.Path).TryLoad("42")!.DetectionGeneration);
        Assert.Contains("detectionGeneration", System.IO.File.ReadAllText(file));
        var value = Detected(migrated);
        Assert.Equal("applied", Transition(store, "42", 10, Op(), value.Id!, value, null, () => source).Receipt.Result);
        var fake = new SceneMarkerValue { Id = value.Id, TimeMs = 2000, Kind = "detected", Label = "", DetectionGeneration = value.DetectionGeneration };
        Assert.Equal("unknown_detected_marker", Transition(store, "42", 10, Op(), fake.Id!, null, fake, () => source).Receipt.Reason);
        Assert.Equal("applied", Transition(store, "42", 10, Op(), value.Id!, null, value, () => source).Receipt.Result);
    }

    [Fact]
    public void Legacy_manual_marker_without_id_gets_a_persisted_stable_id()
    {
        using var dir = new TempDir();
        dir.File("OpenLightFX/scene-cuts/42.json", "{\"itemId\":\"42\",\"durationSeconds\":10,\"markers\":[{\"kind\":\"manual\",\"timeMs\":1000,\"label\":\"old\"}]}");
        var store = new SceneCutStore(dir.Path);
        var first = Assert.Single(store.TryLoad("42")!.Markers);
        Assert.StartsWith("m", first.Id);
        Assert.Equal(first.Id, Assert.Single(new SceneCutStore(dir.Path).TryLoad("42")!.Markers).Id);
    }

    [Fact]
    public void Applied_and_conflict_receipts_survive_restart_and_later_edits()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var a = Manual("ma", 1000);
        var b = Manual("mb", 2000);
        var op = Op();
        Assert.Equal("applied", Transition(store, "42", 10, op, "ma", null, a, () => null).Receipt.Result);
        Transition(store, "42", 10, Op(), "mb", null, b, () => null);
        var staleOp = Op();
        Assert.Equal("expected_mismatch", Transition(store, "42", 10, staleOp, "ma", null, a, () => null).Receipt.Reason);
        Transition(store, "42", 10, Op(), "ma", a, null, () => null);
        store = new SceneCutStore(dir.Path);
        var replay = Transition(store, "42", 10, op, "ma", null, a, () => null);
        Assert.Equal("applied", replay.Receipt.Result);
        Assert.Equal(new[] { "mb" }, replay.Document.Markers.Select(m => m.Id));
        Assert.Equal("expected_mismatch", Transition(store, "42", 10, staleOp, "ma", null, a, () => null).Receipt.Reason);
        Assert.Throws<SceneMarkerOperationIdConflictException>(() => Transition(store, "42", 10, op, "mb", null, b, () => null));
        Assert.Equal(new[] { "mb" }, store.TryLoad("42")!.Markers.Select(m => m.Id));
    }

    [Fact]
    public void Detected_edits_restore_only_prior_values_and_stale_generations_are_rejected()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        SceneCutDocument Detection() => SceneCutDocument.Create("42", source, 27, 256, 10, new[] { 24 });
        store.SaveDetection(Detection());
        var before = Detected(store.TryLoad("42")!);
        var after = new SceneMarkerValue { Id = before.Id, TimeMs = 1500, Kind = "detected", Label = "changed", DetectionGeneration = before.DetectionGeneration };
        Assert.Equal("applied", Transition(store, "42", 10, Op(), before.Id!, before, after, () => source).Receipt.Result);
        Assert.Equal("applied", Transition(store, "42", 10, Op(), after.Id!, after, null, () => source).Receipt.Result);
        Assert.Equal("applied", Transition(store, "42", 10, Op(), before.Id!, null, before, () => source).Receipt.Result);
        store.SaveDetection(Detection());
        Assert.Equal("detection_generation_mismatch", Transition(store, "42", 10, Op(), before.Id!, before, null, () => source).Receipt.Reason);
        var fresh = Detected(store.TryLoad("42")!);
        Assert.Equal("detection_unavailable", Transition(store, "42", 10, Op(), fresh.Id!, fresh, null, () => null).Receipt.Reason);
        SceneCutActivity.Enter("42");
        try { Assert.Equal("detection_unavailable", Transition(store, "42", 10, Op(), fresh.Id!, fresh, null, () => source).Receipt.Reason); }
        finally { SceneCutActivity.Exit("42"); }
    }

    [Fact]
    public async Task Concurrent_detection_and_marker_transitions_are_serialized_and_preserve_unrelated_markers()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        SceneCutDocument Detection() => SceneCutDocument.Create("42", source, 27, 256, 10, new[] { 24 });
        for (var i = 0; i < 30; i++)
        {
            var item = i.ToString();
            SceneCutDocument ForItem() { var doc = Detection(); doc.ItemId = item; return doc; }
            store.SaveDetection(ForItem());
            var before = Detected(store.TryLoad(item)!);
            var manual = Manual("m" + i, 3000);
            using var barrier = new Barrier(3);
            var detection = Task.Run(() => { barrier.SignalAndWait(); store.SaveDetection(ForItem()); });
            var edit = Task.Run(() => { barrier.SignalAndWait(); return Transition(store, item, 10, Op(), before.Id!, before, null, () => source).Receipt; });
            var add = Task.Run(() => { barrier.SignalAndWait(); Transition(store, item, 10, Op(), manual.Id!, null, manual, () => source); });
            await Task.WhenAll(detection, edit, add);
            var receipt = await edit;
            Assert.Contains(receipt.Result, new[] { "applied", "conflict" });
            if (receipt.Result == "conflict") Assert.Equal("detection_generation_mismatch", receipt.Reason);
            var saved = store.TryLoad(item)!;
            Assert.Contains(saved.Markers, m => m.Id == manual.Id);
            Assert.Single(saved.Markers, m => m.IsDetected);
            Assert.Equal(2, saved.OperationReceipts.Count);
        }
    }

    [Fact]
    public void Legacy_edits_are_recorded_in_detected_provenance_and_corrupt_files_are_not_overwritten()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        store.SaveDetection(SceneCutDocument.Create("42", source, 27, 256, 10, new[] { 24 }));
        var original = Detected(store.TryLoad("42")!);
        store.Update("42", 10, doc => { doc.Markers.Single().TimeMs = 1700; return true; });
        var edited = Detected(store.TryLoad("42")!);
        store.Update("42", 10, doc => { doc.Markers.Clear(); return true; });
        Assert.Equal("applied", Transition(store, "42", 10, Op(), edited.Id!, null, edited, () => source).Receipt.Result);
        var file = dir.File("OpenLightFX/scene-cuts/42.json", "{");
        Assert.Throws<InvalidDataException>(() => Transition(store, "42", 10, Op(), original.Id!, original, null, () => source));
        Assert.Throws<InvalidDataException>(() => store.SaveDetection(SceneCutDocument.Create("42", source, 27, 256, 10, new[] { 24 })));
        Assert.Equal("{", System.IO.File.ReadAllText(file));
    }

    [Fact]
    public async Task Simultaneous_identical_operation_ids_apply_only_once()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var value = Manual("mtest", 1000);
        var operation = Op();
        using var barrier = new Barrier(2);
        Task<SceneMarkerOperationReceipt> Run() => Task.Run(() =>
        {
            barrier.SignalAndWait();
            return Transition(store, "movie", 10, operation, "mtest", null, value, () => null).Receipt;
        });
        var receipts = await Task.WhenAll(Run(), Run());
        Assert.All(receipts, receipt => Assert.Equal("applied", receipt.Result));
        var saved = store.TryLoad("movie")!;
        Assert.Single(saved.Markers);
        Assert.Single(saved.OperationReceipts);
    }

    [Fact]
    public void Expected_compares_all_marker_fields_without_touching_other_markers()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var first = Manual("mfirst", 1000, "first");
        var second = Manual("msecond", 2000, "second");
        Transition(store, "movie", 10, Op(), first.Id!, null, first, () => null);
        Transition(store, "movie", 10, Op(), second.Id!, null, second, () => null);
        var stale = Manual("mfirst", 1000, "wrong");
        var moved = Manual("mfirst", 1500, "first");
        Assert.Equal("expected_mismatch", Transition(store, "movie", 10, Op(), first.Id!, stale, moved, () => null).Receipt.Reason);
        Assert.Equal("applied", Transition(store, "movie", 10, Op(), first.Id!, first, moved, () => null).Receipt.Result);
        var saved = store.TryLoad("movie")!;
        Assert.True(second.SameAs(SceneMarkerValue.From(Assert.Single(saved.Markers, m => m.Id == second.Id), saved.DetectionGeneration)));
        Assert.True(moved.SameAs(SceneMarkerValue.From(Assert.Single(saved.Markers, m => m.Id == moved.Id), saved.DetectionGeneration)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Detection_startup_cannot_publish_processing_before_activity(bool proxy)
    {
        using var dir = new TempDir();
        var item = Guid.NewGuid().ToString("N");
        var store = new SceneCutStore(dir.Path);
        var media = dir.File("movie", "abc");
        var source = SceneCutSource.Capture(media);
        store.SaveDetection(SceneCutDocument.Create(item, source, 27, 256, 10, new[] { 24 }));
        var before = Detected(store.TryLoad(item)!);
        var job = new SceneCutDetectionJob(Op(), item, media, media, 10000, 27, 256, 144);
        var storeGate = typeof(SceneCutStore).GetField("IoGate", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        using var entered = new ManualResetEventSlim();
        Exception? error = null;
        var starter = new Thread(() =>
        {
            try
            {
                entered.Set();
                if (proxy) job.BeginProxyStream();
                else job.Start(System.IO.Path.Combine(dir.Path, "missing-ffmpeg"), false, null, false, 0);
            }
            catch (Exception ex) { error = ex; }
        });
        try
        {
            lock (storeGate)
            {
                starter.Start();
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                Assert.True(SpinWait.SpinUntil(() => (starter.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)));
                // The blocked start is ordered after this transition, not already processing.
                Assert.Equal("pending", job.Snapshot().State);
                Assert.False(SceneCutActivity.IsRunning(item));
                Assert.Equal("applied", Transition(store, item, 10, Op(), before.Id!, before, before, () => source).Receipt.Result);
            }
        }
        finally
        {
            Assert.True(starter.Join(TimeSpan.FromSeconds(5)));
            if (proxy) job.CompleteProxyStream(false);
            else Assert.True(SpinWait.SpinUntil(() => !SceneCutActivity.IsRunning(item), TimeSpan.FromSeconds(5)));
        }
        Assert.Null(error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Processing_detection_blocks_detected_transitions_under_the_store_lock(bool proxy)
    {
        using var dir = new TempDir();
        var item = Guid.NewGuid().ToString("N");
        var store = new SceneCutStore(dir.Path);
        var media = dir.File("movie", "abc");
        var source = SceneCutSource.Capture(media);
        store.SaveDetection(SceneCutDocument.Create(item, source, 27, 256, 10, new[] { 24 }));
        var before = Detected(store.TryLoad(item)!);
        var job = new SceneCutDetectionJob(Op(), item, media, media, 10000, 27, 256, 144);
        var storeGate = typeof(SceneCutStore).GetField("IoGate", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var jobGate = typeof(SceneCutDetectionJob).GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(job)!;
        try
        {
            lock (storeGate)
            lock (jobGate)
            {
                if (proxy) job.BeginProxyStream();
                else job.Start(System.IO.Path.Combine(dir.Path, "missing-ffmpeg"), false, null, false, 0);
                Assert.Equal("processing", job.Snapshot().State);
                Assert.True(SceneCutActivity.IsRunning(item));
                var receipt = Transition(store, item, 10, Op(), before.Id!, before, null, () => source).Receipt;
                Assert.Equal("detection_unavailable", receipt.Reason);
            }
        }
        finally
        {
            if (proxy) job.CompleteProxyStream(false);
            else Assert.True(SpinWait.SpinUntil(() => !SceneCutActivity.IsRunning(item), TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public void Running_transition_response_withholds_stale_saved_detections_but_get_keeps_partial_detections()
    {
        using var dir = new TempDir();
        var item = Guid.NewGuid().ToString("N");
        var store = new SceneCutStore(dir.Path);
        var media = dir.File("movie", "abc");
        var source = SceneCutSource.Capture(media);
        store.SaveDetection(SceneCutDocument.Create(item, source, 27, 256, 10, new[] { 24 }));
        System.IO.File.AppendAllText(media, "changed");
        var current = SceneCutSource.Capture(media);
        var manual = Manual("mtest", 3000);
        SceneCutActivity.Enter(item);
        try
        {
            var (document, receipt) = Transition(store, item, 10, Op(), manual.Id!, null, manual, () => current);
            var response = SceneCutApi.TransitionResponse(item, document, receipt, current, SceneCutActivity.IsRunning(item), 10);
            Assert.Equal("applied", response.Receipt.Result);
            Assert.Equal("running", response.Document.Status);
            Assert.Equal(new[] { "mtest" }, response.Document.Markers.Select(m => m.Id));
            Assert.Equal(new[] { 3.0 }, response.Document.Cuts);
            var partial = SceneCutDocument.Create(item, source, 27, 256, 10, new[] { 48 }).WithManualFrom(document);
            var get = SceneCutApi.Response(item, partial, current, running: true, liveDurationSeconds: 10, partialDetection: true);
            Assert.Equal("running", get.Status);
            Assert.Contains(get.Markers, m => m.Kind == "detected" && m.TimeMs == 2000);
            Assert.Contains(get.Markers, m => m.Id == "mtest");
        }
        finally { SceneCutActivity.Exit(item); }
    }

    [Fact]
    public void Out_of_range_expected_markers_can_be_deleted_or_moved_but_not_restored_out_of_range()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        var deletion = Manual("mdelete", 9000);
        var movement = Manual("mmove", 9000);
        Transition(store, "movie", 10, Op(), deletion.Id!, null, deletion, () => source);
        Transition(store, "movie", 10, Op(), movement.Id!, null, movement, () => source);
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 5, new[] { 24 }));
        var stale = Manual("mdelete", 9000, "different");
        Assert.Equal("expected_mismatch", Transition(store, "movie", 5, Op(), deletion.Id!, stale, null, () => source).Receipt.Reason);
        Assert.Equal("applied", Transition(store, "movie", 5, Op(), deletion.Id!, deletion, null, () => source).Receipt.Result);
        var moved = Manual("mmove", 4000);
        Assert.Equal("applied", Transition(store, "movie", 5, Op(), movement.Id!, movement, moved, () => source).Receipt.Result);
        Assert.Throws<ArgumentException>(() => Transition(store, "movie", 5, Op(), deletion.Id!, null, deletion, () => source));
        Assert.Throws<ArgumentException>(() => Transition(store, "movie", 5, Op(), movement.Id!, moved, movement, () => source));
        var saved = store.TryLoad("movie")!;
        Assert.DoesNotContain(saved.Markers, m => m.Id == deletion.Id);
        Assert.True(moved.SameAs(SceneMarkerValue.From(Assert.Single(saved.Markers, m => m.Id == moved.Id), saved.DetectionGeneration)));
    }

    [Fact]
    public void Detection_preserves_restored_legacy_manual_id_and_records_only_real_detected_ids()
    {
        using var dir = new TempDir();
        dir.File("OpenLightFX/scene-cuts/movie.json", "{\"itemId\":\"movie\",\"durationSeconds\":10,\"markers\":[{\"id\":\"d1000\",\"kind\":\"manual\",\"timeMs\":1500,\"label\":\"legacy\"},{\"id\":\"mkeep\",\"kind\":\"manual\",\"timeMs\":3000,\"label\":\"keep\"}]}");
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        var legacy = Manual("d1000", 1500, "legacy");
        var deletedManual = Op();
        Assert.Equal("applied", Transition(store, "movie", 10, deletedManual, legacy.Id!, legacy, null, () => source).Receipt.Result);
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 }));
        var firstDetection = Detected(store.TryLoad("movie")!);
        Assert.Equal("d1000", firstDetection.Id);
        Assert.Equal("applied", Transition(store, "movie", 10, Op(), firstDetection.Id!, firstDetection, null, () => source).Receipt.Result);
        Assert.Equal("applied", Transition(store, "movie", 10, Op(), legacy.Id!, null, legacy, () => source).Receipt.Result);

        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24, 48 }));
        store = new SceneCutStore(dir.Path);
        var saved = store.TryLoad("movie")!;
        Assert.Equal(4, saved.Markers.Count);
        Assert.Equal(4, saved.Markers.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.True(legacy.SameAs(SceneMarkerValue.From(Assert.Single(saved.Markers, m => m.Id == "d1000"), saved.DetectionGeneration)));
        Assert.Contains(saved.Markers, m => m.Id == "mkeep" && m.TimeMs == 3000 && m.Label == "keep" && !m.IsDetected);
        var collision = Assert.Single(saved.Markers, m => m.IsDetected && m.TimeMs == 1000);
        Assert.Equal("d1000_1", collision.Id);
        Assert.Contains(saved.Markers, m => m.IsDetected && m.Id == "d2000" && m.TimeMs == 2000);
        Assert.Equal(2, saved.DetectedHistory.Count);
        Assert.DoesNotContain(saved.DetectedHistory, value => value.Id == "d1000");
        var collisionValue = SceneMarkerValue.From(collision, saved.DetectionGeneration);
        Assert.Contains(saved.DetectedHistory, value => value.SameAs(collisionValue));

        var replay = Transition(store, "movie", 10, deletedManual, legacy.Id!, legacy, null, () => source);
        Assert.Equal("applied", replay.Receipt.Result);
        Assert.Equal(4, replay.Document.Markers.Count);
        Assert.Equal("applied", Transition(store, "movie", 10, Op(), collision.Id, collisionValue, null, () => source).Receipt.Result);
        Assert.Equal("applied", Transition(store, "movie", 10, Op(), collision.Id, null, collisionValue, () => source).Receipt.Result);
        Assert.Equal(4, store.TryLoad("movie")!.Markers.Count);

        var partial = SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 }).WithManualFrom(saved);
        var running = SceneCutApi.Response("movie", partial, source, running: true, liveDurationSeconds: 10, partialDetection: true);
        Assert.Equal(3, running.Markers.Count);
        Assert.Equal(3, running.Markers.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(running.Markers, m => m.Kind == "detected" && m.Id == "d1000_1");
        Assert.Contains(running.Markers, m => m.Kind == "manual" && m.Id == "d1000");
    }

    [Fact]
    public void Detection_collision_suffix_does_not_steal_an_existing_detection_or_manual_id()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        store.Update("movie", 10, document =>
        {
            document.Markers.Add(new SceneMarkerEntry { Id = "d1000", Kind = "manual", TimeMs = 3000, Label = "one" });
            document.Markers.Add(new SceneMarkerEntry { Id = "d1000_2", Kind = "manual", TimeMs = 4000, Label = "two" });
            return true;
        });
        var detection = SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24, 48 });
        Assert.Equal("d2000", detection.Markers[1].Id);
        detection.Markers[1].Id = "d1000_1";
        store.SaveDetection(detection);
        var saved = store.TryLoad("movie")!;
        Assert.Equal(4, saved.Markers.Count);
        Assert.Contains(saved.Markers, m => m.IsDetected && m.Id == "d1000_3" && m.TimeMs == 1000);
        Assert.Contains(saved.Markers, m => m.IsDetected && m.Id == "d1000_1" && m.TimeMs == 2000);
        Assert.Contains(saved.Markers, m => !m.IsDetected && m.Id == "d1000" && m.Label == "one");
        Assert.Contains(saved.Markers, m => !m.IsDetected && m.Id == "d1000_2" && m.Label == "two");
        Assert.Equal(new[] { "d1000_1", "d1000_3" }, saved.DetectedHistory.Select(v => v.Id).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public void Expected_value_can_match_a_legacy_marker_outside_current_creation_rules()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        store.Update("movie", 5, doc =>
        {
            doc.Markers.Add(new SceneMarkerEntry { Id = "legacy-id", TimeMs = 9000, Kind = "manual", Label = " old " });
            return true;
        });
        var expected = Manual("legacy-id", 9000, " old ");
        Assert.Equal("applied", Transition(store, "movie", 5, Op(), expected.Id!, expected, null, () => null).Receipt.Result);
        Assert.Empty(store.TryLoad("movie")!.Markers);
    }

    [Fact]
    public void Legacy_manual_id_can_move_rename_delete_and_restore_only_recorded_values()
    {
        using var dir = new TempDir();
        dir.File("OpenLightFX/scene-cuts/movie.json", "{\"itemId\":\"movie\",\"durationSeconds\":10,\"markers\":[{\"id\":\"legacy-id\",\"kind\":\"manual\",\"timeMs\":1000,\"label\":\"old\"},{\"id\":\"mother\",\"kind\":\"manual\",\"timeMs\":4000,\"label\":\"other\"}]}");
        var store = new SceneCutStore(dir.Path);
        var original = Manual("legacy-id", 1000, "old");
        var moved = Manual("legacy-id", 2000, "old");
        var renamed = Manual("legacy-id", 2000, "new");
        Assert.Equal("applied", Transition(store, "movie", 10, Op(), original.Id!, original, moved, () => null).Receipt.Result);
        Assert.Equal("applied", Transition(store, "movie", 10, Op(), original.Id!, moved, renamed, () => null).Receipt.Result);
        var stale = Transition(store, "movie", 10, Op(), original.Id!, original, null, () => null);
        Assert.Equal("expected_mismatch", stale.Receipt.Reason);
        var deletion = Op();
        Assert.Equal("applied", Transition(store, "movie", 10, deletion, original.Id!, renamed, null, () => null).Receipt.Result);
        store = new SceneCutStore(dir.Path);
        var fake = Manual("legacy-id", 2000, "invented");
        Assert.Throws<ArgumentException>(() => Transition(store, "movie", 10, Op(), fake.Id!, null, fake, () => null));
        var unknown = Manual("unrelated-id", 2000);
        Assert.Throws<ArgumentException>(() => Transition(store, "movie", 10, Op(), unknown.Id!, null, unknown, () => null));
        var restoration = Op();
        Assert.Equal("applied", Transition(store, "movie", 10, restoration, original.Id!, null, renamed, () => null).Receipt.Result);
        var saved = store.TryLoad("movie")!;
        Assert.True(renamed.SameAs(SceneMarkerValue.From(Assert.Single(saved.Markers, m => m.Id == renamed.Id), "")));
        Assert.Contains(saved.Markers, m => m.Id == "mother" && m.TimeMs == 4000 && m.Label == "other");
        Assert.Equal("applied", Transition(new SceneCutStore(dir.Path), "movie", 10, restoration, original.Id!, null, renamed, () => null).Receipt.Result);
    }

    [Fact]
    public void Legacy_endpoint_deletion_history_survives_detection_and_rejects_fabricated_restorations()
    {
        using var dir = new TempDir();
        dir.File("OpenLightFX/scene-cuts/movie.json", "{\"itemId\":\"movie\",\"durationSeconds\":10,\"markers\":[{\"id\":\"legacy-id\",\"kind\":\"manual\",\"timeMs\":1000,\"label\":\"original\"}]}");
        var store = new SceneCutStore(dir.Path);
        store.Update("movie", 10, doc => { doc.Markers.Single().TimeMs = 2000; return true; });
        store.Update("movie", 10, doc => { doc.Markers.Clear(); return true; });
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 }));
        store = new SceneCutStore(dir.Path);
        var fake = Manual("legacy-id", 3000, "original");
        Assert.Throws<ArgumentException>(() => Transition(store, "movie", 10, Op(), fake.Id!, null, fake, () => source));
        var recorded = Manual("legacy-id", 2000, "original");
        Assert.Equal("applied", Transition(store, "movie", 10, Op(), recorded.Id!, null, recorded, () => source).Receipt.Result);
        var saved = store.TryLoad("movie")!;
        Assert.Contains(saved.Markers, m => m.IsDetected);
        Assert.Contains(saved.Markers, m => m.Id == recorded.Id && m.TimeMs == 2000);
    }

    [Fact]
    public async Task Legacy_deletion_history_survives_concurrent_detection()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        for (var i = 0; i < 12; i++)
        {
            var item = "legacy-race-" + i;
            var value = Manual("legacy-id", 2000, "saved");
            store.Update(item, 10, document =>
            {
                document.Markers.Add(new SceneMarkerEntry { Id = value.Id!, TimeMs = value.TimeMs!.Value, Kind = "manual", Label = value.Label! });
                return true;
            });
            using var barrier = new Barrier(2);
            var detection = Task.Run(() => { barrier.SignalAndWait(); store.SaveDetection(SceneCutDocument.Create(item, source, 27, 256, 10, new[] { 24 })); });
            var deletion = Task.Run(() => { barrier.SignalAndWait(); store.Update(item, 10, doc => doc.Markers.RemoveAll(m => m.Id == value.Id) > 0); });
            await Task.WhenAll(detection, deletion);
            Assert.Equal("applied", Transition(new SceneCutStore(dir.Path), item, 10, Op(), value.Id!, null, value, () => source).Receipt.Result);
            var saved = store.TryLoad(item)!;
            Assert.Contains(saved.Markers, m => m.Id == value.Id);
            Assert.Contains(saved.Markers, m => m.IsDetected);
        }
    }

    [Fact]
    public void Pre_history_applied_deletion_receipt_proves_legacy_restoration_but_conflict_receipt_does_not()
    {
        using var dir = new TempDir();
        var expected = Manual("legacy-id", 1000, "recorded");
        var fake = Manual("legacy-id", 2000, "conflicted");
        dir.File("OpenLightFX/scene-cuts/movie.json", JsonSerializer.Serialize(new
        {
            itemId = "movie", durationSeconds = 10, markers = Array.Empty<object>(),
            operationReceipts = new[]
            {
                new { operationId = Op(), markerId = "legacy-id", expected, desired = (SceneMarkerValue?)null, result = "applied" },
                new { operationId = Op(), markerId = "legacy-id", expected = fake, desired = (SceneMarkerValue?)null, result = "conflict" }
            }
        }));
        var store = new SceneCutStore(dir.Path);
        Assert.Throws<ArgumentException>(() => Transition(store, "movie", 10, Op(), fake.Id!, null, fake, () => null));
        Assert.Equal("applied", Transition(store, "movie", 10, Op(), expected.Id!, null, expected, () => null).Receipt.Result);
        Assert.Contains(store.TryLoad("movie")!.LegacyManualHistory, value => value.SameAs(expected));
    }

    [Fact]
    public void Transition_prefers_live_duration_for_shorter_and_longer_replacements()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var savedMarker = Manual("msaved", 2000);
        Transition(store, "movie", 10, Op(), savedMarker.Id!, null, savedMarker, () => null);
        var tooLate = Manual("mlate", 9000);
        Assert.Throws<ArgumentException>(() => Transition(store, "movie", 5, Op(), tooLate.Id!, null, tooLate, () => null));
        var nowInRange = Manual("mlong", 15000);
        var operation = Op();
        var (document, receipt) = Transition(store, "movie", 20, operation, nowInRange.Id!, null, nowInRange, () => null);
        Assert.Equal("applied", receipt.Result);
        Assert.Equal(10, document.DurationSeconds);
        Assert.Equal(20, SceneCutApi.TransitionResponse("movie", document, receipt, null, false, 20).Document.DurationSeconds);
        var replay = Transition(store, "movie", 5, operation, nowInRange.Id!, null, nowInRange, () => null);
        Assert.Equal("applied", replay.Receipt.Result);
        Assert.Equal(5, SceneCutApi.TransitionResponse("movie", replay.Document, replay.Receipt, null, false, 5).Document.DurationSeconds);
        Assert.Equal("applied", Transition(store, "movie", 5, Op(), nowInRange.Id!, nowInRange, null, () => null).Receipt.Result);
        Assert.Equal("applied", Transition(store, "movie", 0, Op(), tooLate.Id!, null, tooLate, () => null).Receipt.Result);
        Assert.Throws<ArgumentException>(() => Transition(store, "movie", 0, Op(), "moutside", null, Manual("moutside", 11000), () => null));
        Assert.Equal(10, SceneCutApi.TransitionResponse("movie", replay.Document, replay.Receipt, null, false, 0).Document.DurationSeconds);
    }

    [Theory]
    [InlineData(false, 5, 5)]
    [InlineData(false, 20, 20)]
    [InlineData(false, 0, 10)]
    [InlineData(true, 5, 5)]
    [InlineData(true, 20, 20)]
    [InlineData(true, 0, 10)]
    public void Get_and_transition_responses_use_the_same_effective_duration(bool withDetection, double liveDuration, double expectedDuration)
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        if (withDetection)
            store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 }));
        else
            store.Update("movie", 10, doc => { doc.Markers.Add(SceneMarkerEntry.CreateManual(1000, "saved")); return true; });
        var document = store.TryLoad("movie")!;
        var get = SceneCutApi.Response("movie", document, source, running: false, liveDurationSeconds: liveDuration);
        var transition = SceneCutApi.TransitionResponse("movie", document, new SceneMarkerOperationReceipt(), source, false, liveDuration);
        Assert.Equal(expectedDuration, get.DurationSeconds);
        Assert.Equal(get.DurationSeconds, transition.Document.DurationSeconds);
    }

    [Fact]
    public void Unknown_duration_rejects_desired_markers_but_allows_deletion_and_receipt_replay()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var marker = Manual("mtest", 1000);
        var operation = Op();
        Assert.Throws<ArgumentException>(() => Transition(store, "movie", 0, operation, marker.Id!, null, marker, () => null));
        Assert.Null(store.TryLoad("movie"));
        store.Update("movie", 0, doc => { doc.Markers.Add(new SceneMarkerEntry { Id = marker.Id!, TimeMs = marker.TimeMs!.Value, Kind = "manual" }); return true; });
        var deletion = Op();
        Assert.Equal("applied", Transition(store, "movie", 0, deletion, marker.Id!, marker, null, () => null).Receipt.Result);
        Assert.Equal("applied", Transition(new SceneCutStore(dir.Path), "movie", 0, deletion, marker.Id!, marker, null, () => null).Receipt.Result);
        Assert.Empty(store.TryLoad("movie")!.Markers);
    }

    [Fact]
    public void Route_is_admin_only_and_transition_json_has_camel_case_members()
    {
        var type = typeof(PostStudioSceneMarkerTransition);
        var route = Assert.Single(type.GetCustomAttributes(false), a => a.GetType().Name == "RouteAttribute");
        Assert.Equal("/OpenLightFX/Studio/Items/{ItemId}/SceneCuts/Markers/Transition", route.GetType().GetProperty("Path")!.GetValue(route));
        Assert.Equal("POST", route.GetType().GetProperty("Verbs")!.GetValue(route));
        Assert.NotNull(typeof(StudioService).GetMethod("Post", new[] { type }));
        var auth = Assert.Single(type.GetCustomAttributes(false), a => a.GetType().Name == "AuthenticatedAttribute");
        Assert.Equal("Admin", auth.GetType().GetProperty("Roles")!.GetValue(auth));
        var json = JsonSerializer.Serialize(new StudioSceneMarkerTransitionResponse { Receipt = new() { OperationId = "abc", Expected = Manual("m1", 1) } });
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal("abc", parsed.RootElement.GetProperty("receipt").GetProperty("operationId").GetString());
        Assert.Equal(1, parsed.RootElement.GetProperty("receipt").GetProperty("expected").GetProperty("timeMs").GetInt64());
        var embyJson = ServiceStack.Text.JsonSerializer.SerializeToString(new StudioSceneMarkerTransitionResponse
        {
            Receipt = new() { OperationId = "abc", Expected = Manual("m1", 1) }
        });
        using var embyParsed = JsonDocument.Parse(embyJson);
        Assert.Equal("abc", embyParsed.RootElement.GetProperty("receipt").GetProperty("operationId").GetString());
        Assert.Equal(1, embyParsed.RootElement.GetProperty("receipt").GetProperty("expected").GetProperty("timeMs").GetInt64());
        Assert.False(embyParsed.RootElement.GetProperty("receipt").TryGetProperty("desired", out _));
        Assert.False(embyParsed.RootElement.GetProperty("receipt").GetProperty("expected").TryGetProperty("detectionGeneration", out _));
        var request = ServiceStack.Text.JsonSerializer.DeserializeFromString<PostStudioSceneMarkerTransition>(
            "{\"operationId\":\"abc\",\"markerId\":\"m1\",\"expected\":null,\"desired\":{\"id\":\"m1\",\"timeMs\":1,\"kind\":\"manual\",\"label\":\"\",\"detectionGeneration\":null}}");
        Assert.Equal("abc", request.OperationId);
        Assert.Null(request.Expected);
        Assert.Equal(1, request.Desired!.TimeMs);
        Assert.Null(request.Desired.DetectionGeneration);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "olfx-transition-" + Guid.NewGuid().ToString("N"));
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
