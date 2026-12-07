using System.Text.Json;
using OpenLightFX.Emby.Api;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class SceneMarkerVersionTests
{
    private static string Op() => Guid.NewGuid().ToString("N");
    private static SceneMarkerValue Manual(string id, long time, string label = "") => new()
    {
        Id = id, TimeMs = time, Kind = SceneMarkerEntry.Manual, Label = label
    };

    [Fact]
    public void Direct_save_cannot_rewind_versions_after_marker_aba()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var original = Manual("ma", 1000);
        store.Transition("movie", 10, Op(), "ma", null, original, () => null, 0);
        var snapshotA = store.TryLoad("movie")!;
        var snapshotB = store.TryLoad("movie")!;
        snapshotB.Markers.Single().TimeMs = 2000;
#pragma warning disable CS0618
        Assert.Throws<NotSupportedException>(() => store.Save(snapshotB));
#pragma warning restore CS0618
        Assert.Equal(1, store.TryLoad("movie")!.MarkerVersions["ma"]);
        store.Update("movie", 10, document => { document.Markers.Single().TimeMs = 2000; return true; });
#pragma warning disable CS0618
        Assert.Throws<NotSupportedException>(() => store.Save(snapshotA));
#pragma warning restore CS0618
        store.Update("movie", 10, document => { document.Markers.Single().TimeMs = 1000; return true; });
#pragma warning disable CS0618
        Assert.Throws<NotSupportedException>(() => store.Save(snapshotA));
#pragma warning restore CS0618
        var conflict = store.Transition("movie", 10, Op(), "ma", original, Manual("ma", 3000), () => null, 1);
        Assert.Equal("version_mismatch", conflict.Receipt.Reason);
        Assert.Equal(3, conflict.Receipt.ResultVersion);
        Assert.Equal(1000, Assert.Single(conflict.Document.Markers).TimeMs);
    }

    [Fact]
    public void Direct_stale_snapshot_save_cannot_remove_receipts_or_tombstones()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var first = Manual("ma", 1000);
        var second = Manual("mb", 2000);
        store.Transition("movie", 10, Op(), "ma", null, first, () => null, 0);
        store.Transition("movie", 10, Op(), "mb", null, second, () => null, 0);
        var old = store.TryLoad("movie")!;
        var deletion = Op();
        var deleted = store.Transition("movie", 10, deletion, "mb", second, null, () => null, 1);
        Assert.Equal(2, deleted.Receipt.ResultVersion);
        store.Update("movie", 10, document => { document.Markers.Single().TimeMs = 3000; return true; });
#pragma warning disable CS0618
        Assert.Throws<NotSupportedException>(() => store.Save(old));
#pragma warning restore CS0618
        var replay = new SceneCutStore(dir.Path).Transition("movie", 10, deletion, "mb", second, null, () => null, 1);
        Assert.Equal("applied", replay.Receipt.Result);
        Assert.Equal(2, replay.Receipt.ResultVersion);
        Assert.Equal(2, replay.Document.MarkerVersions["mb"]);
        Assert.Equal(3000, Assert.Single(replay.Document.Markers).TimeMs);
        Assert.Equal(2, replay.Document.MarkerVersions["ma"]);
    }

    [Fact]
    public void Stale_marker_replacement_via_update_cannot_erase_receipts_or_rewind_versions()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var initial = Manual("ma", 1000);
        var later = Manual("ma", 2000);
        store.Transition("movie", 10, Op(), "ma", null, initial, () => null, 0);
        var old = store.TryLoad("movie")!;
        var operation = Op();
        store.Transition("movie", 10, operation, "ma", initial, later, () => null, 1);
        store.Update("movie", 10, document => { document.Markers = old.Markers; return true; });
        var saved = store.TryLoad("movie")!;
        Assert.Equal(1000, Assert.Single(saved.Markers).TimeMs);
        Assert.Equal(3, saved.MarkerVersions["ma"]);
        Assert.Equal("version_mismatch", store.Transition("movie", 10, Op(), "ma", initial, null, () => null, 1).Receipt.Reason);
        var replay = store.Transition("movie", 10, operation, "ma", initial, later, () => null, 1);
        Assert.Equal("applied", replay.Receipt.Result);
        Assert.Equal(2, replay.Receipt.ResultVersion);
        Assert.Equal(1000, Assert.Single(replay.Document.Markers).TimeMs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Duplicate_detected_and_manual_marker_ids_are_rejected_without_provenance(bool detectedFirst)
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, Array.Empty<int>()));
        var manual = Manual("mshadow", 1000, "manual");
        var createOp = Op();
        store.Transition("movie", 10, createOp, manual.Id!, null, manual, () => source, 0);
        var before = store.TryLoad("movie")!;
        var phantom = new SceneMarkerValue
        {
            Id = manual.Id, TimeMs = 2000, Kind = SceneMarkerEntry.Detected,
            Label = "", DetectionGeneration = before.DetectionGeneration
        };
        var path = System.IO.Path.Combine(dir.Path, "OpenLightFX", "scene-cuts", "movie.json");
        var bytesBefore = System.IO.File.ReadAllBytes(path);
        Assert.Throws<InvalidDataException>(() => store.Update("movie", 10, document =>
        {
            var duplicate = new SceneMarkerEntry { Id = manual.Id!, Kind = "detected", TimeMs = 2000 };
            if (detectedFirst) document.Markers.Insert(0, duplicate);
            else document.Markers.Add(duplicate);
            return true;
        }));
        Assert.Equal(bytesBefore, System.IO.File.ReadAllBytes(path));
        var unchanged = new SceneCutStore(dir.Path).TryLoad("movie")!;
        Assert.Single(unchanged.Markers);
        Assert.Empty(unchanged.DetectedHistory);
        Assert.Equal(1, unchanged.MarkerVersions[manual.Id!]);
        Assert.Contains(unchanged.OperationReceipts, receipt => receipt.OperationId == createOp);
        Assert.Equal("applied", store.Transition("movie", 10, Op(), manual.Id!, manual, null, () => source, 1).Receipt.Result);
        var rejected = store.Transition("movie", 10, Op(), phantom.Id!, null, phantom, () => source, 2);
        Assert.Equal("unknown_detected_marker", rejected.Receipt.Reason);
        Assert.Empty(rejected.Document.Markers);
        Assert.Empty(rejected.Document.DetectedHistory);
        Assert.Equal(2, rejected.Document.MarkerVersions[phantom.Id!]);
        var replay = store.Transition("movie", 10, createOp, manual.Id!, null, manual, () => source, 0);
        Assert.Equal("applied", replay.Receipt.Result);
        Assert.Empty(replay.Document.Markers);
    }

    [Fact]
    public void Duplicate_detection_input_and_conflicting_transition_preserve_saved_history()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 }));
        var manual = Manual("mmanual", 3000);
        var operation = Op();
        store.Transition("movie", 10, operation, manual.Id!, null, manual, () => source, 0);
        var file = System.IO.Path.Combine(dir.Path, "OpenLightFX", "scene-cuts", "movie.json");
        var before = System.IO.File.ReadAllBytes(file);
        var duplicate = SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 });
        duplicate.Markers.Add(SceneMarkerEntry.FromDetection(1000));
        Assert.Throws<ArgumentException>(() => store.SaveDetection(duplicate));
        Assert.Equal(before, System.IO.File.ReadAllBytes(file));
        var conflict = store.Transition("movie", 10, Op(), manual.Id!, null, manual, () => source, 1);
        Assert.Equal("expected_mismatch", conflict.Receipt.Reason);
        Assert.Equal(2, conflict.Document.Markers.Count);
        Assert.Equal(1, conflict.Document.MarkerVersions[manual.Id!]);
        var replay = store.Transition("movie", 10, operation, manual.Id!, null, manual, () => source, 0);
        Assert.Equal("applied", replay.Receipt.Result);
        Assert.Contains(replay.Document.Markers, marker => marker.Id == manual.Id && !marker.IsDetected);
        Assert.Contains(replay.Document.DetectedHistory, value => value.Id == "d1000");
    }

    [Fact]
    public void Existing_document_with_duplicate_marker_ids_fails_closed_without_rewriting_history()
    {
        using var dir = new TempDir();
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        var file = dir.File("OpenLightFX/scene-cuts/movie.json", JsonSerializer.Serialize(new
        {
            itemId = "movie", source, durationSeconds = 10,
            markers = new[]
            {
                new { id = "d1000", kind = "detected", timeMs = 1000, label = "" },
                new { id = "d1000", kind = "manual", timeMs = 2000, label = "manual" }
            }
        }));
        var before = System.IO.File.ReadAllBytes(file);
        var store = new SceneCutStore(dir.Path);
        Assert.Throws<InvalidDataException>(() => store.TryLoad("movie"));
        Assert.Throws<InvalidDataException>(() => store.Update("movie", 10, doc => { doc.Markers.Clear(); return true; }));
        Assert.Throws<InvalidDataException>(() => store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 })));
        Assert.Throws<InvalidDataException>(() => store.Transition("movie", 10, Op(), "ma", null, Manual("ma", 1000), () => source, 0));
        Assert.Equal(before, System.IO.File.ReadAllBytes(file));
    }

    [Fact]
    public void Pre_fix_history_migration_preserves_unverified_values_and_restores_only_proven_values()
    {
        using var dir = new TempDir();
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        const string generation = "old-generation";
        var phantom = new SceneMarkerValue { Id = "dphantom", TimeMs = 1000, Kind = "detected", Label = "", DetectionGeneration = generation };
        var provenDeleted = new SceneMarkerValue { Id = "dproven", TimeMs = 2000, Kind = "detected", Label = "", DetectionGeneration = generation };
        var provenCreated = new SceneMarkerValue { Id = "dcreated", TimeMs = 3000, Kind = "detected", Label = "", DetectionGeneration = generation };
        var current = new SceneMarkerValue { Id = "dcurrent", TimeMs = 4000, Kind = "detected", Label = "", DetectionGeneration = generation };
        var deleteOp = Op();
        var createOp = Op();
        var file = dir.File("OpenLightFX/scene-cuts/movie.json", JsonSerializer.Serialize(new
        {
            itemId = "movie", source, durationSeconds = 10, detectionGeneration = generation,
            markers = new[] { new { id = current.Id, kind = current.Kind, timeMs = current.TimeMs, label = current.Label } },
            detectedHistory = new[] { phantom, provenDeleted, provenCreated, current },
            operationReceipts = new object[]
            {
                new { operationId = deleteOp, markerId = provenDeleted.Id, expected = provenDeleted, desired = (SceneMarkerValue?)null, result = "applied" },
                new { operationId = createOp, markerId = provenCreated.Id, expected = (SceneMarkerValue?)null, desired = provenCreated, result = "applied" },
                new { operationId = Op(), markerId = phantom.Id, expected = phantom, desired = (SceneMarkerValue?)null, result = "conflict" },
                new { operationId = Op(), markerId = "different-id", expected = phantom, desired = (SceneMarkerValue?)null, result = "applied" }
            }
        }));
        var store = new SceneCutStore(dir.Path);
        var migrated = store.TryLoad("movie")!;
        Assert.Equal(1, migrated.DetectedHistorySchema);
        Assert.Contains(migrated.UnverifiedDetectedHistory, value => value.SameAs(phantom));
        Assert.DoesNotContain(migrated.DetectedHistory, value => value.SameAs(phantom));
        Assert.Contains(migrated.DetectedHistory, value => value.SameAs(provenDeleted));
        Assert.Contains(migrated.DetectedHistory, value => value.SameAs(provenCreated));
        Assert.Contains(migrated.DetectedHistory, value => value.SameAs(current));
        Assert.Contains("unverifiedDetectedHistory", System.IO.File.ReadAllText(file));
        var rejectOp = Op();
        var rejected = store.Transition("movie", 10, rejectOp, phantom.Id!, null, phantom, () => source, 1);
        Assert.Equal("unverified_detected_marker", rejected.Receipt.Reason);
        Assert.Equal(1, rejected.Receipt.ResultVersion);
        Assert.DoesNotContain(rejected.Document.Markers, marker => marker.Id == phantom.Id);
        store = new SceneCutStore(dir.Path);
        Assert.Contains(store.TryLoad("movie")!.UnverifiedDetectedHistory, value => value.SameAs(phantom));
        Assert.Equal("unverified_detected_marker", store.Transition("movie", 10, rejectOp, phantom.Id!, null, phantom, () => source, 1).Receipt.Reason);
        Assert.Equal("applied", store.Transition("movie", 10, Op(), provenDeleted.Id!, null, provenDeleted, () => source, 1).Receipt.Result);
        Assert.Equal("applied", store.Transition("movie", 10, Op(), provenCreated.Id!, null, provenCreated, () => source, 1).Receipt.Result);
        var replay = store.Transition("movie", 10, deleteOp, provenDeleted.Id!, provenDeleted, null, () => source, null);
        Assert.Equal("applied", replay.Receipt.Result);
        Assert.Contains(replay.Document.Markers, marker => marker.Id == provenDeleted.Id);
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 }));
        var afterDetection = new SceneCutStore(dir.Path).TryLoad("movie")!;
        Assert.Contains(afterDetection.UnverifiedDetectedHistory, value => value.SameAs(phantom));
        Assert.Contains(afterDetection.OperationReceipts, receipt => receipt.OperationId == rejectOp);
    }

    [Fact]
    public void Update_cannot_invent_detected_ids_or_convert_manual_markers_but_can_edit_real_detections()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 }));
        var manual = Manual("mmanual", 3000, "manual");
        var createOp = Op();
        store.Transition("movie", 10, createOp, manual.Id!, null, manual, () => source, 0);
        var path = System.IO.Path.Combine(dir.Path, "OpenLightFX", "scene-cuts", "movie.json");
        var before = System.IO.File.ReadAllBytes(path);
        Assert.Throws<InvalidDataException>(() => store.Update("movie", 10, document =>
        {
            document.Markers.Add(new SceneMarkerEntry { Id = "dfabricated", Kind = "detected", TimeMs = 2000 });
            return true;
        }));
        Assert.Throws<InvalidDataException>(() => store.Update("movie", 10, document =>
        {
            document.Markers.Single(marker => marker.Id == manual.Id).Kind = "detected";
            return true;
        }));
        Assert.Throws<InvalidDataException>(() => store.Update("movie", 10, document =>
        {
            document.Markers.Single(marker => marker.Id == "d1000").Id = "drenamed";
            return true;
        }));
        Assert.Equal(before, System.IO.File.ReadAllBytes(path));
        var unchanged = store.TryLoad("movie")!;
        Assert.DoesNotContain(unchanged.DetectedHistory, value => value.Id is "dfabricated" or "mmanual" or "drenamed");
        Assert.Equal(1, unchanged.MarkerVersions["d1000"]);
        Assert.Equal(1, unchanged.MarkerVersions[manual.Id!]);
        Assert.Contains(unchanged.OperationReceipts, receipt => receipt.OperationId == createOp);
        var fake = new SceneMarkerValue { Id = "dfabricated", TimeMs = 2000, Kind = "detected", Label = "", DetectionGeneration = unchanged.DetectionGeneration };
        Assert.Equal("unknown_detected_marker", store.Transition("movie", 10, Op(), fake.Id!, null, fake, () => source, 0).Receipt.Reason);

        store.Update("movie", 10, document =>
        {
            var marker = document.Markers.Single(marker => marker.Id == "d1000");
            marker.TimeMs = 1500;
            marker.Label = "moved";
            return true;
        });
        var edited = store.TryLoad("movie")!;
        var value = SceneMarkerValue.From(Assert.Single(edited.Markers, marker => marker.Id == "d1000"), edited.DetectionGeneration);
        Assert.Equal(2, edited.MarkerVersions["d1000"]);
        Assert.Equal("applied", store.Transition("movie", 10, Op(), value.Id!, value, null, () => source, 2).Receipt.Result);
        Assert.Equal("applied", store.Transition("movie", 10, Op(), value.Id!, null, value, () => source, 3).Receipt.Result);
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 48 }));
        var redetected = store.TryLoad("movie")!;
        Assert.Contains(redetected.Markers, marker => marker.Id == "d2000" && marker.IsDetected);
        Assert.Contains(redetected.Markers, marker => marker.Id == manual.Id && !marker.IsDetected);
        Assert.Contains(redetected.DetectedHistory, value => value.Id == "d2000");
    }

    [Theory]
    [InlineData("d1000", "manual", false)]
    [InlineData("d1000", "manual", true)]
    [InlineData("d1000", "DETECTED", false)]
    [InlineData("mmanual", "detected", false)]
    [InlineData("mmanual", "detected", true)]
    [InlineData("mmanual", "other", false)]
    public void Update_rejects_kind_changes_and_preserves_detected_edits(string markerId, string newKind, bool replaceMarker)
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 }));
        var manual = Manual("mmanual", 3000, "manual");
        var creation = Op();
        store.Transition("movie", 10, creation, manual.Id!, null, manual, () => source, 0);
        var file = System.IO.Path.Combine(dir.Path, "OpenLightFX", "scene-cuts", "movie.json");
        var bytes = System.IO.File.ReadAllBytes(file);
        var prior = store.TryLoad("movie")!;
        Assert.Throws<InvalidDataException>(() => store.Update("movie", 10, document =>
        {
            var changed = document.Markers.Single(marker => marker.Id == markerId);
            if (replaceMarker)
            {
                document.Markers.Remove(changed);
                document.Markers.Add(new SceneMarkerEntry { Id = markerId, Kind = newKind, TimeMs = changed.TimeMs, Label = changed.Label });
            }
            else changed.Kind = newKind;
            document.Markers.Single(marker => marker.Id == "mmanual").TimeMs = 3500;
            return true;
        }));
        Assert.Equal(bytes, System.IO.File.ReadAllBytes(file));
        var unchanged = new SceneCutStore(dir.Path).TryLoad("movie")!;
        Assert.Equal(prior.DetectionGeneration, unchanged.DetectionGeneration);
        Assert.Equal(1, unchanged.MarkerVersions["d1000"]);
        Assert.Equal(1, unchanged.MarkerVersions["mmanual"]);
        Assert.Contains(unchanged.Markers, marker => marker.Id == "d1000" && marker.Kind == "detected" && marker.TimeMs == 1000);
        Assert.Contains(unchanged.Markers, marker => marker.Id == "mmanual" && marker.Kind == "manual" && marker.TimeMs == 3000);
        Assert.Contains(unchanged.DetectedHistory, value => value.Id == "d1000" && value.TimeMs == 1000);
        Assert.Single(unchanged.DetectedHistory);
        Assert.Contains(unchanged.OperationReceipts, receipt => receipt.OperationId == creation);

        store.Update("movie", 10, document =>
        {
            var marker = document.Markers.Single(marker => marker.Id == "d1000");
            marker.TimeMs = 1500;
            marker.Label = "moved";
            return true;
        });
        var edited = store.TryLoad("movie")!;
        Assert.Contains(edited.Markers, marker => marker.Id == "d1000" && marker.Kind == "detected" && marker.TimeMs == 1500 && marker.Label == "moved");
        Assert.Equal(2, edited.MarkerVersions["d1000"]);
        Assert.Equal(1, edited.MarkerVersions["mmanual"]);
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 48 }));
        var redetected = store.TryLoad("movie")!;
        Assert.DoesNotContain(redetected.Markers, marker => marker.Id == "d1000");
        Assert.Contains(redetected.Markers, marker => marker.Id == "d2000" && marker.Kind == "detected");
        Assert.Contains(redetected.Markers, marker => marker.Id == "mmanual" && marker.Kind == "manual" && marker.TimeMs == 3000);
        Assert.Contains(redetected.OperationReceipts, receipt => receipt.OperationId == creation);
    }

    [Fact]
    public void Detection_input_cannot_smuggle_manual_or_duplicate_markers_past_versioning()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var detected = SceneCutDocument.Create("movie", new SceneCutSource(), 27, 256, 10, new[] { 24 });
        detected.Markers.Add(new SceneMarkerEntry { Id = "mmanual", Kind = "manual", TimeMs = 1000 });
        Assert.Throws<ArgumentException>(() => store.SaveDetection(detected));
        Assert.Null(store.TryLoad("movie"));
        detected.Markers.RemoveAt(1);
        detected.Markers.Add(SceneMarkerEntry.FromDetection(1000));
        Assert.Throws<ArgumentException>(() => store.SaveDetection(detected));
        Assert.Null(store.TryLoad("movie"));
    }

    [Fact]
    public void Update_callback_cannot_change_versions_or_receipts_and_is_detached_from_saved_state()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var first = Manual("ma", 1000);
        var create = Op();
        store.Transition("movie", 10, create, "ma", null, first, () => null, 0);
        store.Update("movie", 10, document => { document.Markers.Single().TimeMs = 2000; return true; });
        Assert.Throws<InvalidOperationException>(() => store.Update("movie", 10, document =>
        {
            document.MarkerVersions["ma"] = 1;
            document.OperationReceipts.Clear();
            document.Markers.Single().TimeMs = 1000;
            return true;
        }));
        var saved = store.TryLoad("movie")!;
        Assert.Equal(2, saved.MarkerVersions["ma"]);
        Assert.Equal(2000, Assert.Single(saved.Markers).TimeMs);
        Assert.Contains(saved.OperationReceipts, receipt => receipt.OperationId == create);
        Assert.Equal("version_mismatch", store.Transition("movie", 10, Op(), "ma", first, null, () => null, 1).Receipt.Reason);

        SceneCutDocument? exposed = null;
        var result = store.Update("movie", 10, document => { exposed = document; document.Markers.Single().TimeMs = 3000; return true; });
        exposed!.Markers.Single().TimeMs = 5000;
        Assert.Equal(3000, Assert.Single(result.Markers).TimeMs);
        Assert.Equal(3000, Assert.Single(store.TryLoad("movie")!.Markers).TimeMs);
        var skipped = store.Update("movie", 10, document => { document.Markers.Clear(); return false; });
        Assert.Equal(3000, Assert.Single(skipped.Markers).TimeMs);
    }

    [Fact]
    public void Update_callback_cannot_reenter_a_store_write_and_discard_its_receipt()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var first = Manual("ma", 1000);
        var second = Manual("mb", 2000);
        store.Transition("movie", 10, Op(), "ma", null, first, () => null, 0);
        var nestedOp = Op();
        Assert.Throws<InvalidOperationException>(() => store.Update("movie", 10, document =>
        {
            new SceneCutStore(dir.Path).Transition("movie", 10, nestedOp, "mb", null, second, () => null, 0);
            return true;
        }));
        Assert.Throws<InvalidOperationException>(() => store.Update("movie", 10, document =>
        {
            store.Update("movie", 10, nested => { nested.Markers.Clear(); return true; });
            return true;
        }));
        Assert.Throws<InvalidOperationException>(() => store.Update("movie", 10, document =>
        {
            store.SaveDetection(SceneCutDocument.Create("movie", new SceneCutSource(), 27, 256, 10, new[] { 24 }));
            return true;
        }));
        var saved = store.TryLoad("movie")!;
        Assert.Equal("ma", Assert.Single(saved.Markers).Id);
        Assert.Equal(1, saved.MarkerVersions["ma"]);
        Assert.DoesNotContain(saved.OperationReceipts, receipt => receipt.OperationId == nestedOp);
        Assert.Equal("applied", store.Transition("movie", 10, nestedOp, "mb", null, second, () => null, 0).Receipt.Result);
    }

    [Fact]
    public void Current_source_callback_cannot_reenter_a_store_write_and_discard_its_receipt()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 }));
        var saved = store.TryLoad("movie")!;
        var detected = SceneMarkerValue.From(Assert.Single(saved.Markers), saved.DetectionGeneration);
        var manual = Manual("mmanual", 2000);
        var nestedOp = Op();
        Assert.Throws<InvalidOperationException>(() => store.Transition("movie", 10, Op(), detected.Id!, detected, null, () =>
        {
            new SceneCutStore(dir.Path).Transition("movie", 10, nestedOp, manual.Id!, null, manual, () => source, 0);
            return source;
        }, 1));
        var unchanged = store.TryLoad("movie")!;
        Assert.Equal(detected.Id, Assert.Single(unchanged.Markers).Id);
        Assert.Equal(1, unchanged.MarkerVersions[detected.Id!]);
        Assert.Empty(unchanged.OperationReceipts);
        Assert.Equal("applied", store.Transition("movie", 10, nestedOp, manual.Id!, null, manual, () => source, 0).Receipt.Result);
    }

    [Fact]
    public void Detection_input_is_not_mutated_or_shared_with_the_saved_document()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        store.Update("movie", 10, document =>
        {
            document.Markers.Add(new SceneMarkerEntry { Id = "d1000", Kind = "manual", TimeMs = 3000 });
            return true;
        });
        var input = SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24 });
        store.SaveDetection(input);
        Assert.Equal("d1000", Assert.Single(input.Markers).Id);
        Assert.Empty(input.DetectionGeneration);
        Assert.Empty(input.MarkerVersions);
        input.Markers.Single().TimeMs = 5000;
        var saved = store.TryLoad("movie")!;
        Assert.Contains(saved.Markers, marker => marker.Id == "d1000" && marker.Kind == "manual" && marker.TimeMs == 3000);
        Assert.Contains(saved.Markers, marker => marker.Id == "d1000_1" && marker.IsDetected && marker.TimeMs == 1000);
    }

    [Fact]
    public void Transition_receipt_does_not_share_mutable_request_values()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var desired = Manual("ma", 1000);
        var operation = Op();
        var result = store.Transition("movie", 10, operation, "ma", null, desired, () => null, 0);
        desired.TimeMs = 3000;
        Assert.Equal(1000, result.Receipt.Desired!.TimeMs);
        var replay = store.Transition("movie", 10, operation, "ma", null, Manual("ma", 1000), () => null, 0);
        Assert.Equal("applied", replay.Receipt.Result);
        Assert.Equal(1000, Assert.Single(replay.Document.Markers).TimeMs);
    }

    [Fact]
    public void Legacy_move_away_and_back_and_delete_recreate_do_not_allow_stale_cas()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var a = Manual("ma", 1000, "A");
        var create = store.Transition("movie", 10, Op(), "ma", null, a, () => null, 0);
        Assert.Equal(1, create.Receipt.ResultVersion);
        var other = Manual("mb", 4000, "untouched");
        store.Transition("movie", 10, Op(), "mb", null, other, () => null, 0);
        store.Update("movie", 10, document => { document.Markers.Single(m => m.Id == "ma").TimeMs = 2000; return true; });
        store.Update("movie", 10, document => { document.Markers.Single(m => m.Id == "ma").TimeMs = 1000; return true; });
        var staleOp = Op();
        var conflict = store.Transition("movie", 10, staleOp, "ma", a, Manual("ma", 3000), () => null, 1);
        Assert.Equal("version_mismatch", conflict.Receipt.Reason);
        Assert.Equal(1, conflict.Receipt.ExpectedVersion);
        Assert.Equal(3, conflict.Receipt.ResultVersion);
        Assert.Equal(1000, Assert.Single(conflict.Document.Markers, m => m.Id == "ma").TimeMs);
        Assert.Equal(1, conflict.Document.MarkerVersions["mb"]);

        store.Update("movie", 10, document => document.Markers.RemoveAll(m => m.Id == "ma") != 0);
        var absent = store.TryLoad("movie")!;
        Assert.Equal(4, absent.MarkerVersions["ma"]);
        store.Update("movie", 10, document => { document.Markers.Add(new SceneMarkerEntry { Id = "ma", TimeMs = 1000, Kind = "manual", Label = "A" }); return true; });
        var staleAfterRecreate = store.Transition("movie", 10, Op(), "ma", a, null, () => null, 3);
        Assert.Equal("version_mismatch", staleAfterRecreate.Receipt.Reason);
        Assert.Equal(5, staleAfterRecreate.Receipt.ResultVersion);
        var replay = new SceneCutStore(dir.Path).Transition("movie", 10, staleOp, "ma", a, Manual("ma", 3000), () => null, 1);
        Assert.Equal("version_mismatch", replay.Receipt.Reason);
        Assert.Equal(3, replay.Receipt.ResultVersion);
        Assert.Equal(5, replay.Document.MarkerVersions["ma"]);
    }

    [Fact]
    public void Applied_transitions_bump_versions_and_tombstones_reject_absent_aba()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var a = Manual("ma", 1000);
        var b = Manual("ma", 2000);
        Assert.Equal(1, store.Transition("movie", 10, Op(), "ma", null, a, () => null, 0).Receipt.ResultVersion);
        Assert.Equal(2, store.Transition("movie", 10, Op(), "ma", a, b, () => null, 1).Receipt.ResultVersion);
        Assert.Equal(3, store.Transition("movie", 10, Op(), "ma", b, a, () => null, 2).Receipt.ResultVersion);
        Assert.Equal("version_mismatch", store.Transition("movie", 10, Op(), "ma", a, null, () => null, 1).Receipt.Reason);
        Assert.Equal(4, store.Transition("movie", 10, Op(), "ma", a, null, () => null, 3).Receipt.ResultVersion);
        var absentAba = store.Transition("movie", 10, Op(), "ma", null, a, () => null, 0);
        Assert.Equal("version_mismatch", absentAba.Receipt.Reason);
        Assert.Equal(4, absentAba.Receipt.ResultVersion);
        Assert.Empty(absentAba.Document.Markers);
        var doc = SceneCutApi.Response("movie", new SceneCutStore(dir.Path).TryLoad("movie"), null, false, 10);
        Assert.Equal(4, doc.MarkerVersions["ma"]);
        Assert.Equal(5, store.Transition("movie", 10, Op(), "ma", null, a, () => null, 4).Receipt.ResultVersion);
        Assert.Equal(6, store.Transition("movie", 10, Op(), "ma", a, a, () => null, 5).Receipt.ResultVersion);
    }

    [Fact]
    public async Task Concurrent_expected_version_allows_only_one_transition()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var a = Manual("ma", 1000);
        store.Transition("movie", 10, Op(), "ma", null, a, () => null, 0);
        using var barrier = new Barrier(2);
        Task<SceneMarkerOperationReceipt> Run(long next) => Task.Run(() =>
        {
            barrier.SignalAndWait();
            return store.Transition("movie", 10, Op(), "ma", a, Manual("ma", next), () => null, 1).Receipt;
        });
        var receipts = await Task.WhenAll(Run(2000), Run(3000));
        Assert.Single(receipts, receipt => receipt.Result == "applied");
        Assert.Single(receipts, receipt => receipt.Reason == "version_mismatch");
        Assert.Equal(2, store.TryLoad("movie")!.MarkerVersions["ma"]);
    }

    [Fact]
    public void Detection_replacement_advances_each_detected_id_and_keeps_manual_versions()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        var manual = Manual("mmanual", 4000);
        store.Transition("movie", 10, Op(), "mmanual", null, manual, () => source, 0);
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24, 48 }));
        var first = store.TryLoad("movie")!;
        var old = SceneMarkerValue.From(Assert.Single(first.Markers, m => m.Id == "d1000"), first.DetectionGeneration);
        Assert.Equal(1, first.MarkerVersions["d1000"]);
        Assert.Equal(1, first.MarkerVersions["d2000"]);
        store.SaveDetection(SceneCutDocument.Create("movie", source, 27, 256, 10, new[] { 24, 72 }));
        var second = store.TryLoad("movie")!;
        Assert.Equal(2, second.MarkerVersions["d1000"]);
        Assert.Equal(2, second.MarkerVersions["d2000"]);
        Assert.Equal(1, second.MarkerVersions["d3000"]);
        Assert.Equal(1, second.MarkerVersions["mmanual"]);
        Assert.DoesNotContain(second.Markers, m => m.Id == "d2000");
        Assert.Equal("detection_generation_mismatch", store.Transition("movie", 10, Op(), "d1000", old, null, () => source, 1).Receipt.Reason);
        var response = SceneCutApi.Response("movie", second, source, false, 10);
        Assert.Equal(2, response.MarkerVersions["d2000"]);
        Assert.Equal(2, Assert.Single(response.Markers, m => m.Id == "d1000").Version);
    }

    [Fact]
    public void Old_document_migrates_marker_and_tombstone_versions_and_old_receipts_replay()
    {
        using var dir = new TempDir();
        var deleted = Manual("mdeleted", 2000);
        var operation = Op();
        var file = dir.File("OpenLightFX/scene-cuts/movie.json", JsonSerializer.Serialize(new
        {
            itemId = "movie", durationSeconds = 10,
            markers = new[] { new { id = "mcurrent", kind = "manual", timeMs = 1000, label = "" } },
            operationReceipts = new[] { new { operationId = operation, markerId = "mdeleted", expected = deleted, desired = (SceneMarkerValue?)null, result = "applied", reason = "" } }
        }));
        var store = new SceneCutStore(dir.Path);
        var first = store.TryLoad("movie")!;
        Assert.Equal(1, first.MarkerVersionSchema);
        Assert.Equal(1, first.MarkerVersions["mcurrent"]);
        Assert.Equal(1, first.MarkerVersions["mdeleted"]);
        Assert.Contains("markerVersionSchema", System.IO.File.ReadAllText(file));
        var response = SceneCutApi.Response("movie", first, null, false, 10);
        Assert.Equal(1, Assert.Single(response.Markers).Version);
        Assert.Equal(1, response.MarkerVersions["mdeleted"]);
        var oldReplay = new SceneCutStore(dir.Path).Transition("movie", 10, operation, "mdeleted", deleted, null, () => null, null);
        Assert.Equal("applied", oldReplay.Receipt.Result);
        Assert.Null(oldReplay.Receipt.ExpectedVersion);
        Assert.DoesNotContain(oldReplay.Document.Markers, m => m.Id == "mdeleted");
        Assert.Throws<ArgumentException>(() => store.Transition("movie", 10, Op(), "mnew", null, Manual("mnew", 1000), () => null, null));
        Assert.Equal("version_mismatch", store.Transition("movie", 10, Op(), "mdeleted", null, deleted, () => null, 0).Receipt.Reason);
    }

    [Fact]
    public void Partial_response_exposes_saved_manual_and_tombstone_versions_but_not_unsaved_detected_versions()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var source = SceneCutSource.Capture(dir.File("movie", "abc"));
        var manual = Manual("mmanual", 3000);
        var deleted = Manual("mdeleted", 4000);
        store.Transition("movie", 10, Op(), "mmanual", null, manual, () => source, 0);
        store.Transition("movie", 10, Op(), "mdeleted", null, deleted, () => source, 0);
        store.Transition("movie", 10, Op(), "mdeleted", deleted, null, () => source, 1);
        var saved = store.TryLoad("movie")!;
        var partial = SceneCutDocument.Create("movie", source, 27, 256, 20, new[] { 24 });
        var response = SceneCutApi.PartialResponse("movie", saved, partial, source, 0);
        Assert.Equal(10, response.DurationSeconds);
        Assert.Equal(1, Assert.Single(response.Markers, m => m.Id == "mmanual").Version);
        Assert.Null(Assert.Single(response.Markers, m => m.Kind == "detected").Version);
        Assert.Equal(2, response.MarkerVersions["mdeleted"]);
        Assert.False(response.MarkerVersions.ContainsKey("d1000"));
    }

    [Fact]
    public void Studio_serializer_exposes_versions_tombstones_and_expected_version()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var live = Manual("mLive", 1000);
        var removed = Manual("mRemoved", 2000);
        var create = store.Transition("movie", 10, Op(), live.Id!, null, live, () => null, 0);
        store.Transition("movie", 10, Op(), removed.Id!, null, removed, () => null, 0);
        store.Transition("movie", 10, Op(), removed.Id!, removed, null, () => null, 1);
        var response = SceneCutApi.TransitionResponse("movie", store.TryLoad("movie")!, create.Receipt, null, false, 10);
        var json = ServiceStack.Text.JsonSerializer.SerializeToString(response);
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        Assert.Equal(1, root.GetProperty("document").GetProperty("markerVersions").GetProperty("mLive").GetInt64());
        Assert.Equal(2, root.GetProperty("document").GetProperty("markerVersions").GetProperty("mRemoved").GetInt64());
        Assert.Equal(1, root.GetProperty("document").GetProperty("markers")[0].GetProperty("version").GetInt64());
        Assert.Equal(0, root.GetProperty("receipt").GetProperty("expectedVersion").GetInt64());
        Assert.Equal(1, root.GetProperty("receipt").GetProperty("resultVersion").GetInt64());
        var request = ServiceStack.Text.JsonSerializer.DeserializeFromString<PostStudioSceneMarkerTransition>(
            "{\"operationId\":\"abc\",\"markerId\":\"mLive\",\"expectedVersion\":1,\"expected\":{\"id\":\"mLive\",\"timeMs\":1000,\"kind\":\"manual\",\"label\":\"\",\"version\":1},\"desired\":null}");
        Assert.Equal(1, request.ExpectedVersion);
    }

    [Fact]
    public void Conflict_on_never_seen_id_does_not_create_a_tombstone()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var value = Manual("ma", 1000);
        var conflict = store.Transition("movie", 10, Op(), "ma", value, null, () => null, 0);
        Assert.Equal("expected_mismatch", conflict.Receipt.Reason);
        Assert.Equal(0, conflict.Receipt.ResultVersion);
        Assert.False(new SceneCutStore(dir.Path).TryLoad("movie")!.MarkerVersions.ContainsKey("ma"));
        Assert.Equal("applied", store.Transition("movie", 10, Op(), "ma", null, value, () => null, 0).Receipt.Result);
    }

    [Fact]
    public void Exhausted_version_fails_closed_without_writing_the_marker_or_receipt()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        const long max = 9007199254740991;
        // An on-disk fixture is needed to exercise a counter at its maximum value.
        dir.File("OpenLightFX/scene-cuts/movie.json", JsonSerializer.Serialize(new
        {
            itemId = "movie", durationSeconds = 10, markerVersionSchema = 1,
            markerVersions = new Dictionary<string, long> { ["ma"] = max },
            markers = new[] { new { id = "ma", kind = "manual", timeMs = 1000, label = "" } }
        }));
        var original = Manual("ma", 1000);
        var desired = Manual("ma", 2000);
        Assert.Throws<ArgumentException>(() => store.Transition("movie", 10, Op(), "ma", original, desired, () => null, max + 1));
        Assert.Throws<InvalidDataException>(() => store.Transition("movie", 10, Op(), "ma", original, desired, () => null, max));
        var saved = new SceneCutStore(dir.Path).TryLoad("movie")!;
        Assert.Equal(1000, Assert.Single(saved.Markers).TimeMs);
        Assert.Equal(max, saved.MarkerVersions["ma"]);
        Assert.Empty(saved.OperationReceipts);
    }

    [Fact]
    public void Successful_receipt_replay_returns_original_version_without_reapplying_after_later_changes()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var original = Manual("ma", 1000);
        var moved = Manual("ma", 2000);
        var operation = Op();
        Assert.Equal(1, store.Transition("movie", 10, operation, "ma", null, original, () => null, 0).Receipt.ResultVersion);
        Assert.Equal(2, store.Transition("movie", 10, Op(), "ma", original, moved, () => null, 1).Receipt.ResultVersion);
        var replay = new SceneCutStore(dir.Path).Transition("movie", 10, operation, "ma", null, original, () => null, 0);
        Assert.Equal("applied", replay.Receipt.Result);
        Assert.Equal(0, replay.Receipt.ExpectedVersion);
        Assert.Equal(1, replay.Receipt.ResultVersion);
        Assert.Equal(2, replay.Document.MarkerVersions["ma"]);
        Assert.Equal(2000, Assert.Single(replay.Document.Markers).TimeMs);
    }

    [Fact]
    public void Reusing_operation_id_with_different_expected_version_is_a_conflict()
    {
        using var dir = new TempDir();
        var store = new SceneCutStore(dir.Path);
        var value = Manual("ma", 1000);
        var operation = Op();
        var first = store.Transition("movie", 10, operation, "ma", null, value, () => null, 0);
        Assert.Equal(1, first.Receipt.ResultVersion);
        Assert.Throws<SceneMarkerOperationIdConflictException>(() => store.Transition("movie", 10, operation, "ma", null, value, () => null, 1));
        Assert.Equal(1, store.TryLoad("movie")!.MarkerVersions["ma"]);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "olfx-marker-versions-" + Guid.NewGuid().ToString("N"));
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
