namespace OpenLightFX.Emby.Studio;

/// <summary>
/// Uncalibrated ILLUM-001/004 pure observation prototype for caller-supplied downsampled
/// linear RGB frames. Features are descriptive only: comparison does not infer events,
/// lighting direction, foreground, or camera motion. Camera motion cannot be distinguished automatically.
/// </summary>
public static class LinearRgbObservation
{
    public const string Version = "linear-rgb-observation-prototype-1";

    public static Observation Extract(int width, int height, IReadOnlyList<LinearRgb> pixels, int gridWidth = 4, int gridHeight = 3)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (width <= 0 || height <= 0 || gridWidth <= 0 || gridHeight <= 0 || gridWidth > width || gridHeight > height)
            throw new ArgumentOutOfRangeException(nameof(width), "Frame and grid dimensions must be positive, and the grid cannot exceed frame dimensions.");
        if (pixels.Count != checked(width * height)) throw new ArgumentException("Pixel count must equal width × height.", nameof(pixels));
        foreach (var p in pixels)
            if (p is null || !double.IsFinite(p.R) || !double.IsFinite(p.G) || !double.IsFinite(p.B) || p.R < 0 || p.G < 0 || p.B < 0)
                throw new ArgumentException("Frame samples must be non-null, finite, nonnegative linear RGB.", nameof(pixels));

        var luminance = new List<double>(pixels.Count);
        var chroma = new List<double>(pixels.Count);
        foreach (var p in pixels)
        {
            // Normalize first so finite inputs near double.MaxValue cannot overflow a sum.
            var scale = Math.Max(p.R, Math.Max(p.G, p.B));
            if (scale == 0)
            {
                luminance.Add(0);
                chroma.Add(0);
                continue;
            }
            var r = p.R / scale; var g = p.G / scale; var b = p.B / scale;
            var y = scale * (0.2126 * r + 0.7152 * g + 0.0722 * b);
            if (!double.IsFinite(y)) throw new ArgumentException("Derived frame features must be finite.", nameof(pixels));
            luminance.Add(y);
            chroma.Add((Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b))) / (r + g + b));
        }
        var cells = new List<CellFeature>(gridWidth * gridHeight);
        for (var gy = 0; gy < gridHeight; gy++)
        for (var gx = 0; gx < gridWidth; gx++)
        {
            var ys = new List<double>(); var cs = new List<double>();
            var x0 = gx * width / gridWidth; var x1 = (gx + 1) * width / gridWidth;
            var y0 = gy * height / gridHeight; var y1 = (gy + 1) * height / gridHeight;
            for (var y = y0; y < y1; y++) for (var x = x0; x < x1; x++) { var i = y * width + x; ys.Add(luminance[i]); cs.Add(chroma[i]); }
            cells.Add(new CellFeature(Median(ys), Median(cs)));
        }
        return new Observation(Median(luminance), Median(chroma), cells.AsReadOnly(), gridWidth, gridHeight);
    }

    public static Comparison Compare(Observation first, Observation second)
    {
        ArgumentNullException.ThrowIfNull(first); ArgumentNullException.ThrowIfNull(second);
        ValidateObservation(first, nameof(first));
        ValidateObservation(second, nameof(second));
        if (first.GridWidth != second.GridWidth || first.GridHeight != second.GridHeight)
            throw new ArgumentException("Observations must use the same grid.");
        var changes = first.Cells.Select((cell, i) => new CellChange(second.Cells[i].MedianLuminance - cell.MedianLuminance, second.Cells[i].MedianChroma - cell.MedianChroma)).ToArray();
        var luminanceDelta = second.MedianLuminance - first.MedianLuminance;
        var chromaDelta = second.MedianChroma - first.MedianChroma;
        if (!double.IsFinite(luminanceDelta) || !double.IsFinite(chromaDelta) || changes.Any(c => !double.IsFinite(c.LuminanceDelta) || !double.IsFinite(c.ChromaDelta)))
            throw new ArgumentException("Observation differences must be finite.");
        return new Comparison(luminanceDelta, chromaDelta,
            Median(changes.Select(c => Math.Abs(c.LuminanceDelta)).ToList()), Median(changes.Select(c => Math.Abs(c.ChromaDelta)).ToList()), changes);
    }

    private static void ValidateObservation(Observation observation, string parameterName)
    {
        if (observation.GridWidth <= 0 || observation.GridHeight <= 0 || observation.GridWidth > int.MaxValue / observation.GridHeight)
            throw new ArgumentException("Observation grid dimensions must be positive and representable.", parameterName);
        if (!double.IsFinite(observation.MedianLuminance) || observation.MedianLuminance < 0 || !double.IsFinite(observation.MedianChroma) || observation.MedianChroma < 0 || observation.MedianChroma > 1)
            throw new ArgumentException("Observation features must be finite and in range.", parameterName);
        if (observation.Cells is null || observation.Cells.Count != observation.GridWidth * observation.GridHeight)
            throw new ArgumentException("Observation cell count must match its grid.", parameterName);
        foreach (var cell in observation.Cells)
            if (cell is null || !double.IsFinite(cell.MedianLuminance) || cell.MedianLuminance < 0 || !double.IsFinite(cell.MedianChroma) || cell.MedianChroma < 0 || cell.MedianChroma > 1)
                throw new ArgumentException("Observation cells must contain finite in-range features.", parameterName);
    }

    private static double Median(List<double> values)
    {
        values.Sort(); var middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : values[middle - 1] / 2 + values[middle] / 2;
    }
}

public sealed record CellFeature(double MedianLuminance, double MedianChroma);
public sealed record Observation(double MedianLuminance, double MedianChroma, IReadOnlyList<CellFeature> Cells, int GridWidth, int GridHeight);
public sealed record CellChange(double LuminanceDelta, double ChromaDelta);
public sealed record Comparison(double LuminanceDelta, double ChromaDelta, double MedianAbsoluteCellLuminanceDelta, double MedianAbsoluteCellChromaDelta, IReadOnlyList<CellChange> CellChanges);
