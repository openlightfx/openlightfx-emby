using System.Diagnostics;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

public sealed class SceneIlluminationFfmpegExtractionTests
{
    [Fact(DisplayName = "ILLUM-005 @unit extracts one real PNG frame from a short selected scene without crossing its boundary")]
    public async Task ShortSceneUsesRealFfmpegSingleFrameFallback()
    {
        using var temp = new TempDir();
        var video = await CreateSyntheticVideoAsync(temp.Path, "short.mp4", "0.5");
        var scene = new SceneIlluminationSelection(125, 250);
        var inputWindow = new SceneInputWindow(125, 126, scene.StartMs, scene.EndMs, new long[] { 125 }, "short-scene single observed point");

        var frames = await SceneRepresentativeWindowSelector.ExtractWindowAsync("ffmpeg", video, inputWindow,
            scene.StartMs, scene.EndMs, Path.Combine(temp.Path, "private-inputs"), CancellationToken.None);

        var frame = Assert.Single(frames);
        Assert.InRange(frame.TimestampMs, scene.StartMs, scene.EndMs - 1);
        Assert.True(frame.Data.Length > 8);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, frame.Data.Take(8));
        Assert.Equal(new SceneIlluminationInputSize(320, 180), SceneRepresentativeWindowSelector.ReadPngDimensions(frame.Data));
        SceneRepresentativeWindowSelector.ValidateInferenceCadence(new[] { frame.TimestampMs });
    }

    [Fact(DisplayName = "ILLUM-005 @unit FFmpeg resampling yields exact consecutive 24 fps VFR-tolerant PTS")]
    public async Task SelectedWindowResamplingUsesActualFfmpegPresentationTimestamps()
    {
        using var temp = new TempDir();
        var video = await CreateSyntheticVideoAsync(temp.Path, "window.mp4", "1.0");
        var selected = new SceneIlluminationSelection(125, 1000);
        var timestamps = Enumerable.Range(0, 21)
            .Select(index => selected.StartMs + (long)Math.Round(index * 1000d / 24, MidpointRounding.AwayFromZero)).ToArray();
        var window = new SceneInputWindow(selected.StartMs, selected.EndMs, selected.StartMs, selected.EndMs,
            timestamps, "synthetic stable state");

        var frames = await SceneRepresentativeWindowSelector.ExtractWindowAsync("ffmpeg", video, window,
            selected.StartMs, selected.EndMs, Path.Combine(temp.Path, "private-inputs"), CancellationToken.None);
        var actualPts = frames.Select(frame => frame.TimestampMs).ToArray();

        Assert.Equal(21, frames.Count);
        SceneRepresentativeWindowSelector.ValidateInferenceCadence(actualPts);
        Assert.All(actualPts, timestamp => Assert.InRange(timestamp, selected.StartMs, selected.EndMs - 1));
    }

    [Fact(DisplayName = "ILLUM-005 @unit rounded 24fps seek retains the first frame without crossing the scene")]
    public async Task RoundedMillisecondSeekRetainsSubmillisecondFrame()
    {
        using var temp = new TempDir();
        var video = await CreateSyntheticVideoAsync(temp.Path, "rounded.mp4", "10.0", "gray");
        var scene = new SceneIlluminationSelection(0, 10000);
        var timestamps = Enumerable.Range(0, 21)
            .Select(index => 8167L + (long)Math.Round(index * 1000d / 24, MidpointRounding.AwayFromZero)).ToArray();
        var window = new SceneInputWindow(8167, 9001, 0, 9001, timestamps, "rounded synthetic window");

        var frames = await SceneRepresentativeWindowSelector.ExtractWindowAsync("ffmpeg", video, window,
            scene.StartMs, scene.EndMs, Path.Combine(temp.Path, "private-inputs"), CancellationToken.None);

        Assert.Equal(21, frames.Count);
        Assert.Equal(8167, frames[0].TimestampMs);
        Assert.Equal(9000, frames[^1].TimestampMs);
        Assert.All(frames, frame => Assert.InRange(frame.TimestampMs, scene.StartMs, scene.EndMs - 1));
    }

    [Fact(DisplayName = "ILLUM-005 @unit real FFmpeg 125ms scene runs observation through planning and extraction")]
    public async Task SubsecondSceneUsesRealObservationPlanningAndSingleFrameFallback()
    {
        using var temp = new TempDir();
        var video = await CreateSyntheticVideoAsync(temp.Path, "planned-subsecond.mp4", "0.5", "gray");
        var scene = new SceneIlluminationSelection(125, 250);
        var boundaries = new SceneBoundarySnapshot(500, new long[] { 125, 250 });

        var observations = await SceneRepresentativeWindowSelector.ObserveAsync("ffmpeg", video,
            scene.StartMs, scene.EndMs, CancellationToken.None);
        var plan = SceneRepresentativeWindowSelector.PlanEvidenceWindows(boundaries,
            scene.StartMs, scene.EndMs, observations);
        var window = Assert.Single(plan.Windows);
        var frames = await SceneRepresentativeWindowSelector.ExtractWindowAsync("ffmpeg", video,
            window, scene.StartMs, scene.EndMs, Path.Combine(temp.Path, "planned-private-inputs"), CancellationToken.None);

        var frame = Assert.Single(frames);
        Assert.Single(observations);
        Assert.InRange(frame.TimestampMs, scene.StartMs, scene.EndMs - 1);
        Assert.Equal(new SceneIlluminationInputSize(320, 180), SceneRepresentativeWindowSelector.ReadPngDimensions(frame.Data));
        SceneRepresentativeWindowSelector.ValidateInferenceCadence(new[] { frame.TimestampMs });
        Assert.Contains(plan.UnresolvedRanges, range => range.StartMs > scene.StartMs && range.EndMs == scene.EndMs);
    }

    private static async Task<string> CreateSyntheticVideoAsync(string root, string name, string duration, string color = "red")
    {
        var video = Path.Combine(root, name);
        var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[]
        {
            "-hide_banner", "-v", "error", "-f", "lavfi", "-i", $"color=c={color}:s=320x180:r=24",
            "-t", duration, "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "12", "-movflags", "+faststart", "-y", video
        }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start ffmpeg");
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await stderr);
        return video;
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "olfx-limo-ffmpeg-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
