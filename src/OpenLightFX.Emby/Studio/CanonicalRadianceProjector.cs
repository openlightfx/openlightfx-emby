namespace OpenLightFX.Emby.Studio;

/// <summary>
/// Unintegrated ILLUM-001/004 directional projection prototype. Kernel widths and
/// elevation policy are deliberately uncalibrated; this is not production quality,
/// probe calibration, inference, or a public API. Each channel returns its directional
/// kernel-weighted radiance integral divided by 4π, not a per-channel normalized mean;
/// partition-of-unity kernels therefore preserve the sphere-average RGB across channels.
/// Coordinates: +X right, +Y up, +Z screen-front; azimuth is atan2(X,Z), elevation is asin(Y).
/// </summary>
public static class CanonicalRadianceProjector
{
    public const string Version = "uncalibrated-prototype-1";
    private const double SigmaRadians = 0.9; // Broad azimuth-only Gaussian; uncalibrated prototype choice.

    public static IReadOnlyDictionary<string, LinearRgb> Project(string layout, EquirectangularRadianceMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        if (map.Width <= 0 || map.Height <= 0) throw new ArgumentOutOfRangeException(nameof(map), "Map dimensions must be positive.");
        if (map.Pixels == null || map.Pixels.Count != checked(map.Width * map.Height))
            throw new ArgumentException("Pixel count must equal width × height.", nameof(map));
        var channels = ChannelsFor(layout);
        var positions = channels.Select(id => ChannelAzimuth(layout, id)).ToArray();
        // Scale each component by its map-wide maximum before integration. The normalized
        // weighted integral is bounded by the sphere area, avoiding finite-input overflow.
        var scales = new double[3];
        foreach (var pixel in map.Pixels)
        {
            if (pixel is null) throw new ArgumentException("Radiance samples cannot be null.", nameof(map));
            Validate(pixel);
            scales[0] = Math.Max(scales[0], pixel.R);
            scales[1] = Math.Max(scales[1], pixel.G);
            scales[2] = Math.Max(scales[2], pixel.B);
        }
        var totals = new double[channels.Length, 3];
        var weights = new double[channels.Length];
        var dPhi = 2 * Math.PI / map.Width;
        for (var y = 0; y < map.Height; y++)
        {
            var solidAngle = dPhi * (Math.Cos(Math.PI * y / map.Height) - Math.Cos(Math.PI * (y + 1) / map.Height));
            for (var x = 0; x < map.Width; x++)
            {
                var pixel = map.Pixels[y * map.Width + x];
                var azimuth = 2 * Math.PI * ((x + 0.5) / map.Width - 0.5);
                var local = new double[channels.Length];
                var kernelSum = 0d;
                for (var c = 0; c < channels.Length; c++)
                {
                    local[c] = layout == "LAYOUT_AMBIENT" ? 1 : Math.Exp(-0.5 * Math.Pow(Wrap(azimuth - positions[c]) / SigmaRadians, 2));
                    kernelSum += local[c];
                }
                for (var c = 0; c < channels.Length; c++)
                {
                    // Elevation is integrated into the declared layout, never a height lane.
                    // Partition overlap per direction so total directional energy is not duplicated.
                    var w = solidAngle * local[c] / kernelSum;
                    weights[c] += w;
                    totals[c, 0] += (scales[0] == 0 ? 0 : pixel.R / scales[0]) * w;
                    totals[c, 1] += (scales[1] == 0 ? 0 : pixel.G / scales[1]) * w;
                    totals[c, 2] += (scales[2] == 0 ? 0 : pixel.B / scales[2]) * w;
                }
            }
        }
        var output = new Dictionary<string, LinearRgb>(StringComparer.Ordinal);
        for (var c = 0; c < channels.Length; c++)
            output.Add(channels[c], new LinearRgb(
                scales[0] * (totals[c, 0] / (4 * Math.PI)),
                scales[1] * (totals[c, 1] / (4 * Math.PI)),
                scales[2] * (totals[c, 2] / (4 * Math.PI))));
        return output;
    }

    private static double ChannelAzimuth(string layout, string channel)
    {
        var degrees = layout switch
        {
            "LAYOUT_AMBIENT" => 0,
            "LAYOUT_2_0" => channel == "left" ? -45 : 45,
            "LAYOUT_3_0" => channel switch { "left" => -45, "center" => 0, _ => 45 },
            "LAYOUT_5_0" => channel switch { "left" => -45, "center" => 0, "right" => 45, "surround-left" => -135, _ => 135 },
            _ => throw new ArgumentException($"Unsupported channel layout '{layout}'.", nameof(layout))
        };
        return degrees * Math.PI / 180;
    }

    private static string[] ChannelsFor(string layout) => layout switch
    {
        "LAYOUT_AMBIENT" => ["ambient"],
        "LAYOUT_2_0" => ["left", "right"],
        "LAYOUT_3_0" => ["left", "center", "right"],
        "LAYOUT_5_0" => ["left", "center", "right", "surround-left", "surround-right"],
        _ => throw new ArgumentException($"Unsupported channel layout '{layout}'.", nameof(layout))
    };

    private static void Validate(LinearRgb value)
    {
        if (!double.IsFinite(value.R) || !double.IsFinite(value.G) || !double.IsFinite(value.B) || value.R < 0 || value.G < 0 || value.B < 0)
            throw new ArgumentException("Radiance samples must be finite and nonnegative.");
    }

    private static double Wrap(double angle) => Math.Atan2(Math.Sin(angle), Math.Cos(angle));
}

public sealed record LinearRgb(double R, double G, double B);
public sealed record EquirectangularRadianceMap(int Width, int Height, IReadOnlyList<LinearRgb> Pixels);
