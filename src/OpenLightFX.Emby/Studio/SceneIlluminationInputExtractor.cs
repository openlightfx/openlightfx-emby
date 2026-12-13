using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenLightFX.Emby.Studio;

public sealed record SceneObservedFrame(long TimestampMs, double Luma, double Red, double Green, double Blue,
    double ClippedFraction, IReadOnlyList<double> SpatialLuma);
public sealed record SceneInputWindow(long StartMs, long EndMs, long ApplicableStartMs, long ApplicableEndMs,
    IReadOnlyList<long> FrameTimestampsMs, string SelectionReason);
public sealed record SceneEvidencePlan(IReadOnlyList<SceneInputWindow> Windows, IReadOnlyList<SceneUnresolvedInterval> UnresolvedRanges,
    string PlannerVersion);

/// <summary>Cheap proxy-frame scan used only to choose a stable contiguous model window inside one selected scene.</summary>
public static class SceneRepresentativeWindowSelector
{
    public const int ObservationWidth = 64;
    public const int ObservationHeight = 64;
    public const int ObservationBytes = ObservationWidth * ObservationHeight * 3;
    public const int ObservationVersion = 1;
    private const int ModelFrames = SceneIlluminationHttpWorkerClient.MaxFrames;
    private const int ModelRateFps = 24;
    public const double VfrCadenceToleranceMs = 2.0;
    private const int FrameWidthLimit = 512;

    public static SceneInputWindow Select(long sceneStartMs, long sceneEndMs, IReadOnlyList<byte[]> observations)
    {
        if (sceneStartMs < 0 || sceneEndMs <= sceneStartMs || sceneEndMs - sceneStartMs > SceneIlluminationHttpWorkerClient.MaxSceneDurationMs)
            throw new ArgumentOutOfRangeException(nameof(sceneEndMs));
        if (observations == null || observations.Count == 0 || observations.Any(frame => frame == null || frame.Length != ObservationBytes))
            throw new InvalidDataException("No valid in-scene low-resolution observations are available.");
        var features = observations.Select((frame, index) => Measure(frame, sceneStartMs + index * 1000L)).ToArray();
        var usable = features.Where(frame => frame.TimestampMs >= sceneStartMs + 300 && frame.TimestampMs < sceneEndMs - 300
            && frame.Luma > 1.0 / 255 && frame.ClippedFraction < 0.25).ToArray();
        if (usable.Length == 0) throw new InvalidDataException("Selected scene has no stable, non-clipped representative observation.");
        var medians = new[] { Median(usable.Select(frame => frame.Luma)), Median(usable.Select(frame => frame.Red)),
            Median(usable.Select(frame => frame.Green)), Median(usable.Select(frame => frame.Blue)) };
        var best = usable.Select(frame =>
        {
            var index = (int)Math.Clamp((frame.TimestampMs - sceneStartMs) / 1000, 0, features.Length - 1);
            var motion = (index == 0 ? 0 : Difference(features[index - 1], frame))
                + (index + 1 == features.Length ? 0 : Difference(frame, features[index + 1]));
            var representativeDistance = Math.Abs(frame.Luma - medians[0])
                + Math.Abs(frame.Red - medians[1]) + Math.Abs(frame.Green - medians[2]) + Math.Abs(frame.Blue - medians[3]);
            return (Frame: frame, Score: motion * 2 + representativeDistance);
        }).OrderBy(candidate => candidate.Score).ThenBy(candidate => candidate.Frame.TimestampMs).First().Frame;

        var frameCount = (int)Math.Clamp((sceneEndMs - sceneStartMs) * ModelRateFps / 1000, 1, ModelFrames);
        var windowLength = (long)Math.Round((frameCount - 1) * 1000d / ModelRateFps, MidpointRounding.AwayFromZero);
        var start = Math.Clamp(best.TimestampMs - windowLength / 2, sceneStartMs, Math.Max(sceneStartMs, sceneEndMs - windowLength - 1));
        var times = Enumerable.Range(0, frameCount).Select(index => start
            + (long)Math.Round(index * 1000d / ModelRateFps, MidpointRounding.AwayFromZero)).ToArray();
        if (times.Any(time => time < sceneStartMs || time >= sceneEndMs) || times.Distinct().Count() != times.Length)
            throw new InvalidDataException("Selected contiguous model input window escaped its authoritative scene.");
        ValidateInferenceCadence(times);
        return new SceneInputWindow(start, Math.Min(sceneEndMs, start + (long)Math.Round(frameCount * 1000d / ModelRateFps, MidpointRounding.AwayFromZero)), sceneStartMs, sceneEndMs, times,
            "low-resolution stability/median-representativeness ranking; observations are not model inputs");
    }

    /// <summary>Split only sustained low-resolution changes and choose bounded representative windows within each evidence-supported stable span.</summary>
    public static SceneEvidencePlan PlanEvidenceWindows(SceneBoundarySnapshot authoritativeBoundaries, long sceneStartMs, long sceneEndMs,
        IReadOnlyList<byte[]> observations, int maximumWindowsPerScene = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(authoritativeBoundaries);
        if (maximumWindowsPerScene < 1) throw new ArgumentOutOfRangeException(nameof(maximumWindowsPerScene));
        var ordered = authoritativeBoundaries.BoundaryTimesMs.Append(0).Append(authoritativeBoundaries.DurationMs).Distinct().Order().ToArray();
        var sceneIndex = Array.BinarySearch(ordered, sceneStartMs);
        if (sceneIndex < 0 || sceneIndex + 1 >= ordered.Length || ordered[sceneIndex + 1] != sceneEndMs)
            throw new ArgumentException("Evidence planning range must match one authoritative scene.", nameof(sceneStartMs));
        if (observations == null || observations.Count == 0 || observations.Any(frame => frame == null || frame.Length != ObservationBytes))
            throw new InvalidDataException("No valid in-scene low-resolution observations are available.");
        var features = observations.Select((frame, index) => Measure(frame, sceneStartMs + index * 1000L)).ToArray();
        const double changeThreshold = 0.12;
        var splitAt = new SortedSet<int>();
        var changes = new List<SceneChangeEvidence>();
        var unresolved = new List<SceneUnresolvedInterval>();
        for (var index = 1; index < features.Length; index++)
        {
            var change = Difference(features[index - 1], features[index]) > changeThreshold;
            if (!change) continue;
            var sustained = index + 1 == features.Length || Difference(features[index], features[index + 1]) <= changeThreshold;
            var gapStart = features[index - 1].TimestampMs + 1;
            var gapEnd = features[index].TimestampMs;
            if (sustained)
            {
                splitAt.Add(index);
                if (gapStart < gapEnd) changes.Add(new SceneChangeEvidence(gapStart, gapEnd, "sustained-low-resolution-feature-change-v1"));
            }
            else if (index + 1 < features.Length)
            {
                var transientEnd = Math.Min(sceneEndMs, features[index + 1].TimestampMs);
                if (gapStart < transientEnd) unresolved.Add(new SceneUnresolvedInterval(gapStart, transientEnd, "transient-low-resolution-change-unresolved"));
            }
        }
        var stateBounds = new[] { 0 }.Concat(splitAt).Append(features.Length).ToArray();
        var windows = new List<SceneInputWindow>();
        for (var state = 0; state < stateBounds.Length - 1; state++)
        {
            var firstIndex = stateBounds[state];
            var afterLast = stateBounds[state + 1];
            var firstTime = features[firstIndex].TimestampMs;
            var lastTime = features[afterLast - 1].TimestampMs;
            var applicableEnd = Math.Min(sceneEndMs, lastTime + 1);
            var applicableStart = firstTime;
            if (applicableEnd <= applicableStart) continue;
            var stateLength = applicableEnd - applicableStart;
            SceneInputWindow window;
            try
            {
                if (features.Skip(firstIndex).Take(afterLast - firstIndex)
                    .Any(frame => frame.Luma <= 1.0 / 255 || frame.ClippedFraction >= 0.25))
                    throw new InvalidDataException("black-or-clipped-observation-not-inferred");
                if (afterLast - firstIndex == 1)
                {
                    window = new SceneInputWindow(applicableStart, applicableEnd, sceneStartMs, sceneEndMs,
                        new[] { applicableStart }, "single observed low-resolution state point; no hold asserted; worker scope is parent scene only");
                }
                else
                {
                    var stateObservations = observations.Skip(firstIndex).Take(afterLast - firstIndex).ToArray();
                    var paddedSceneEnd = checked(firstTime + (afterLast - firstIndex) * 1000L);
                    var ranked = Select(firstTime, paddedSceneEnd, stateObservations);
                    var count = (int)Math.Clamp(stateLength * ModelRateFps / 1000, 1, ModelFrames);
                    var length = (long)Math.Round((count - 1) * 1000d / ModelRateFps, MidpointRounding.AwayFromZero);
                    var center = ranked.StartMs + (ranked.EndMs - ranked.StartMs) / 2;
                    var start = Math.Clamp(center - length / 2, applicableStart, Math.Max(applicableStart, applicableEnd - length - 1));
                    var timestamps = Enumerable.Range(0, count).Select(frame => start
                        + (long)Math.Round(frame * 1000d / ModelRateFps, MidpointRounding.AwayFromZero)).ToArray();
                    ValidateInferenceCadence(timestamps);
                    if (timestamps.Any(timestamp => timestamp < applicableStart || timestamp >= applicableEnd))
                        throw new InvalidDataException("Representative model window escaped its evidence-supported stable span.");
                    window = new SceneInputWindow(start, Math.Min(applicableEnd, start + (long)Math.Round(count * 1000d / ModelRateFps, MidpointRounding.AwayFromZero)), applicableStart, applicableEnd, timestamps,
                        $"stable-low-resolution-state-window; observation-count={afterLast - firstIndex}; feature-version={ObservationVersion}; change-threshold={changeThreshold.ToString("0.00", CultureInfo.InvariantCulture)}; observation-cadence-ms=1000; planner={SceneIntervalPlanner.Version}");
                }
                windows.Add(window);
            }
            catch (InvalidDataException ex)
            {
                unresolved.Add(new SceneUnresolvedInterval(applicableStart, applicableEnd,
                    "stable-window-unavailable:" + (ex.Message == "black-or-clipped-observation-not-inferred" ? "black-or-clipped-scene" : "insufficient-stable-observations")));
            }
        }
        unresolved.AddRange(changes.Select(change => new SceneUnresolvedInterval(change.StartMs, change.EndMs,
            "observed-low-resolution-change-transition-not-inferred")));
        if (features.Length > 0 && features[^1].TimestampMs + 1 < sceneEndMs)
            unresolved.Add(new SceneUnresolvedInterval(features[^1].TimestampMs + 1, sceneEndMs, "scene-tail-outside-observation-evidence"));
        foreach (var window in windows.Skip(maximumWindowsPerScene))
            unresolved.Add(new SceneUnresolvedInterval(window.ApplicableStartMs, window.ApplicableEndMs,
                "scene-refinement-budget-exhausted; stable state was not submitted"));
        return new SceneEvidencePlan(windows.Take(maximumWindowsPerScene).ToArray(),
            unresolved.OrderBy(range => range.StartMs).ThenBy(range => range.EndMs).ToArray(), SceneIntervalPlanner.Version);
    }

    /// <summary>Enforce the worker's 24-fps selected-window cadence with 2 ms cumulative tolerance.</summary>
    public static void ValidateInferenceCadence(IReadOnlyList<long> timestamps)
    {
        if (timestamps == null || timestamps.Count is < 1 or > ModelFrames
            || !timestamps.SequenceEqual(timestamps.Order()) || timestamps.Distinct().Count() != timestamps.Count)
            throw new InvalidDataException("LiMo frames must have unique ordered presentation timestamps.");
        if (timestamps.Count < 2) return;
        var origin = timestamps[0];
        for (var index = 0; index < timestamps.Count; index++)
        {
            var expected = origin + index * 1000d / ModelRateFps;
            if (Math.Abs(timestamps[index] - expected) > VfrCadenceToleranceMs)
                throw new InvalidDataException($"LiMo inference input {index} is outside the consecutive 24-fps VFR timestamp tolerance.");
        }
    }

    public static async Task<IReadOnlyList<byte[]>> ObserveAsync(string ffmpegPath, string proxyPath,
        long startMs, long endMs, CancellationToken cancellationToken, bool hdr = false, string? colorTransfer = null, bool zscale = true)
    {
        if (endMs <= startMs || endMs - startMs > SceneIlluminationHttpWorkerClient.MaxSceneDurationMs)
            throw new ArgumentOutOfRangeException(nameof(endMs));
        var startSeconds = (startMs / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
        var duration = ((endMs - startMs) / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
        var observationScale = StudioFramePlan.Filter(hdr, colorTransfer, ObservationWidth, zscale)
            + $",scale='min({ObservationWidth},iw)':'min({ObservationHeight},ih)':force_original_aspect_ratio=decrease"
            + $",pad={ObservationWidth}:{ObservationHeight}:(ow-iw)/2:(oh-ih)/2:color=black,format=rgb24";
        if (endMs - startMs < 1000)
        {
            // fps=1 can legitimately emit zero frames for a subsecond interval. Decode
            // one bounded in-scene observation at the interval start; this is only cheap
            // planning evidence, not a periodic model-inference schedule.
            var shortArgs = new[] { "-hide_banner", "-v", "info", "-ss", startSeconds, "-accurate_seek",
                "-copyts", "-start_at_zero", "-i", proxyPath, "-map", "0:v:0", "-an", "-frames:v", "1",
                "-vf", "showinfo," + observationScale, "-vsync", "0", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1" };
            var single = await StudioProcess.RunAsync(ffmpegPath, shortArgs, cancellationToken).ConfigureAwait(false);
            if (single.ExitCode != 0 || single.Stdout.Length != ObservationBytes)
                throw new InvalidDataException("Could not extract bounded low-resolution evidence from a short selected scene.");
            var actual = StudioFramePlan.SourceTimeMs(single.Stderr, startMs);
            if (actual < startMs || actual >= endMs)
                throw new InvalidDataException("Short-scene low-resolution observation decoded outside its authoritative scene boundary.");
            return new[] { single.Stdout };
        }
        var args = new[] { "-hide_banner", "-v", "error", "-ss", startSeconds, "-t", duration, "-i", proxyPath,
            "-an", "-vf", "fps=1," + observationScale,
            "-vsync", "0", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1" };
        var output = await StudioProcess.RunAsync(ffmpegPath, args, cancellationToken).ConfigureAwait(false);
        if (output.ExitCode != 0) throw new InvalidDataException("Could not scan selected scene for a representative input window.");
        if (output.Stdout.Length == 0 || output.Stdout.Length % ObservationBytes != 0)
            throw new InvalidDataException("Selected-scene observation stream was incomplete.");
        var count = output.Stdout.Length / ObservationBytes;
        return Enumerable.Range(0, count).Select(index => output.Stdout.AsSpan(index * ObservationBytes, ObservationBytes).ToArray()).ToArray();
    }

    /// <summary>Resamples only the chosen in-scene window to consecutive 24 fps image inputs; no frame crosses a cut.</summary>
    public static async Task<IReadOnlyList<SceneIlluminationWorkerFrame>> ExtractWindowAsync(string ffmpegPath,
        string proxyPath, SceneInputWindow window, long sceneStartMs, long sceneEndMs, string privateTempRoot,
        CancellationToken cancellationToken, bool hdr = false, string? colorTransfer = null, bool zscale = true)
    {
        if (window.StartMs < sceneStartMs || window.EndMs <= window.StartMs || window.EndMs > sceneEndMs)
            throw new ArgumentOutOfRangeException(nameof(window));
        Directory.CreateDirectory(privateTempRoot);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(privateTempRoot,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var frameDirectory = Path.Combine(privateTempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(frameDirectory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(frameDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            if (window.FrameTimestampsMs.Count == 1)
            {
                var timestamp = window.FrameTimestampsMs[0];
                var single = await StudioProcess.RunAsync(ffmpegPath,
                    StudioFramePlan.Arguments(proxyPath, timestamp, hdr, colorTransfer, maxWidth: FrameWidthLimit, zscale),
                    cancellationToken).ConfigureAwait(false);
                if (single.ExitCode != 0 || single.Stdout.Length == 0 || single.Stdout.Length > SceneIlluminationHttpWorkerClient.MaxFrameBytes)
                    throw new InvalidDataException("Short-scene single-frame extraction failed or exceeded its byte limit.");
                var actual = StudioFramePlan.SourceTimeMs(single.Stderr, timestamp);
                if (actual < sceneStartMs || actual >= sceneEndMs)
                    throw new InvalidDataException("Short-scene decoded PTS escaped the selected scene boundary.");
                return new[] { new SceneIlluminationWorkerFrame(actual, single.Stdout) };
            }
            var outputPattern = Path.Combine(frameDirectory, "input-%03d.png");
            // Window timestamps are rounded to milliseconds. A frame at 8.166667s,
            // for example, is represented as 8167ms; seeking to 8.167s drops it.
            // Allow that rounding margin only within the authoritative scene, never
            // across a cut. The decoded PTS checks below still guard the window.
            var seekMs = Math.Max(sceneStartMs, window.StartMs - 1);
            var startSeconds = (seekMs / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
            var duration = ((window.EndMs - seekMs) / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
            var scale = StudioFramePlan.Filter(hdr, colorTransfer, FrameWidthLimit, zscale);
            var args = new[] { "-hide_banner", "-v", "info", "-ss", startSeconds, "-t", duration, "-accurate_seek",
                "-copyts", "-start_at_zero", "-i", proxyPath, "-map", "0:v:0", "-an", "-vf", $"fps=24:round=near,{scale},showinfo",
                "-vsync", "0", "-frames:v", ModelFrames.ToString(CultureInfo.InvariantCulture), "-start_number", "0",
                "-c:v", "png", "-f", "image2", outputPattern };
            var run = await StudioProcess.RunAsync(ffmpegPath, args, cancellationToken).ConfigureAwait(false);
            if (run.ExitCode != 0) throw new InvalidDataException("Could not decode the selected contiguous LiMo inference window.");
            var files = Directory.GetFiles(frameDirectory, "input-*.png").OrderBy(path => path, StringComparer.Ordinal).ToArray();
            if (files.Length != window.FrameTimestampsMs.Count || files.Length is < 1 or > ModelFrames)
                throw new InvalidDataException("Resampled worker frame count differs from the selected 24 fps window.");
            var timestamps = ParseShowInfoTimestamps(run.Stderr);
            if (timestamps.Count != files.Length) throw new InvalidDataException("Could not bind decoded frame PTS to each worker input.");
            ValidateInferenceCadence(timestamps);
            var frames = new List<SceneIlluminationWorkerFrame>(files.Length);
            for (var index = 0; index < files.Length; index++)
            {
                var timestamp = timestamps[index];
                if (timestamp < sceneStartMs || timestamp >= sceneEndMs || timestamp < window.StartMs - (long)Math.Ceiling(VfrCadenceToleranceMs)
                    || timestamp >= window.EndMs + (long)Math.Ceiling(VfrCadenceToleranceMs))
                    throw new InvalidDataException("Resampled presentation timestamp escaped the selected scene/window.");
                var data = await File.ReadAllBytesAsync(files[index], cancellationToken).ConfigureAwait(false);
                if (data.Length == 0 || data.Length > SceneIlluminationHttpWorkerClient.MaxFrameBytes)
                    throw new InvalidDataException("Selected-scene model frame exceeded the worker input byte bound.");
                frames.Add(new SceneIlluminationWorkerFrame(timestamp, data));
            }
            return frames;
        }
        finally
        {
            try { Directory.Delete(frameDirectory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static SceneIlluminationInputSize ReadPngDimensions(byte[] png)
    {
        ReadOnlySpan<byte> signature = stackalloc byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        if (png == null || png.Length < 24 || !png.AsSpan(0, 8).SequenceEqual(signature)
            || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException("Extracted inference frame is not a valid PNG header.");
        var width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
        if (width < 32 || height < 32 || width > 8192 || height > 8192)
            throw new InvalidDataException("Extracted inference frame dimensions are outside the worker-supported limits.");
        return new SceneIlluminationInputSize(width, height);
    }

    private static IReadOnlyList<long> ParseShowInfoTimestamps(string log)
    {
        var matches = Regex.Matches(log, @"pts_time:\s*(-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)", RegexOptions.CultureInvariant);
        var times = new List<long>(matches.Count);
        foreach (Match match in matches)
        {
            if (!double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                || !double.IsFinite(seconds)) throw new InvalidDataException("Decoded frame PTS is invalid.");
            times.Add((long)Math.Round(seconds * 1000d, MidpointRounding.AwayFromZero));
        }
        return times;
    }

    private static SceneObservedFrame Measure(byte[] pixels, long timestampMs)
    {
        double r = 0, g = 0, b = 0;
        var clipped = 0;
        var spatial = new double[32];
        var counts = new int[32];
        for (var pixelIndex = 0; pixelIndex < pixels.Length / 3; pixelIndex++)
        {
            var index = pixelIndex * 3;
            var red = pixels[index] / 255d;
            var green = pixels[index + 1] / 255d;
            var blue = pixels[index + 2] / 255d;
            r += red; g += green; b += blue;
            if (red > 0.98 || green > 0.98 || blue > 0.98) clipped++;
            var x = pixelIndex % ObservationWidth;
            var y = pixelIndex / ObservationWidth;
            var cell = (y / (ObservationHeight / 4)) * 8 + x / (ObservationWidth / 8);
            spatial[cell] += 0.2126 * red + 0.7152 * green + 0.0722 * blue;
            counts[cell]++;
        }
        var count = pixels.Length / 3d;
        r /= count; g /= count; b /= count;
        for (var cell = 0; cell < spatial.Length; cell++) spatial[cell] /= counts[cell];
        return new SceneObservedFrame(timestampMs, 0.2126 * r + 0.7152 * g + 0.0722 * b,
            r, g, b, clipped / count, spatial);
    }

    private static double Difference(SceneObservedFrame left, SceneObservedFrame right) =>
        Math.Abs(left.Luma - right.Luma) + Math.Abs(left.Red - right.Red) + Math.Abs(left.Green - right.Green) + Math.Abs(left.Blue - right.Blue)
        + left.SpatialLuma.Zip(right.SpatialLuma).Average(pair => Math.Abs(pair.First - pair.Second));

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 0 ? (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2 : sorted[sorted.Length / 2];
    }
}
