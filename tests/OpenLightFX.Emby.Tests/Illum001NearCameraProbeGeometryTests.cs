using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>
/// ILLUM-001 deterministic analytic geometry only. Canonical camera axes are +X right,
/// +Y up, +Z forward; vectors use arbitrary consistent distance units. These tests are not
/// LiMo/model/GPU evidence, a product threshold, or profile-selection validation.
/// </summary>
public sealed class Illum001NearCameraProbeGeometryTests
{
    private readonly record struct V(double X, double Y, double Z)
    {
        public static V operator -(V a, V b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static V operator +(V a, V b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public V Unit()
        {
            var length = Math.Sqrt(X * X + Y * Y + Z * Z);
            if (length == 0) throw new InvalidOperationException("Direction is undefined at zero distance.");
            return new V(X / length, Y / length, Z / length);
        }
        public double Dot(V other) => X * other.X + Y * other.Y + Z * other.Z;
        public double AngleDegrees(V other) => Math.Acos(Math.Clamp(Unit().Dot(other.Unit()), -1, 1)) * 180 / Math.PI;
    }

    // Source position and probe offset are camera-relative. The point-light incident
    // source direction is source minus observation point (toward the emitter).
    private static V Incident(V source, V observer) => (source - observer).Unit();

    [Theory]
    [InlineData("symmetric left", -2, 0, 4, 0, 0, 0, -0.4472135954999579, 0, 0.8944271909999159)]
    [InlineData("symmetric right", 2, 0, 4, 0, 0, 0, 0.4472135954999579, 0, 0.8944271909999159)]
    public void Camera_relative_incident_direction_has_canonical_axes(string _, double sx, double sy, double sz,
        double px, double py, double pz, double ex, double ey, double ez)
    {
        var direction = Incident(new V(sx, sy, sz), new V(px, py, pz));
        AssertClose(ex, direction.X); AssertClose(ey, direction.Y); AssertClose(ez, direction.Z);
    }

    [Theory]
    // Inputs (source, probe offset); exact expected parallax is atan(0.5/2)=14.036...°
    // and atan(0.5/10)=2.862...° respectively. Bound is ±0.001° for numeric rounding.
    [InlineData(0, 0, 2, 0.5, 0, 0, 14.036243467926479)]
    [InlineData(0, 0, 10, 0.5, 0, 0, 2.862405226111748)]
    public void Probe_offset_parallax_matches_independently_derived_geometry(double sx, double sy, double sz,
        double ox, double oy, double oz, double expectedDegrees)
    {
        var source = new V(sx, sy, sz);
        var cameraDirection = Incident(source, new V(0, 0, 0));
        var probeDirection = Incident(source, new V(ox, oy, oz));
        Assert.InRange(cameraDirection.AngleDegrees(probeDirection), expectedDegrees - 0.001, expectedDegrees + 0.001);
    }

    [Fact]
    public void Zero_probe_offset_equals_camera_direction()
    {
        var source = new V(3, -1, 8);
        Assert.Equal(0, Incident(source, new V(0, 0, 0)).AngleDegrees(Incident(source, new V(0, 0, 0))));
    }

    [Theory]
    [InlineData(0, 0, 5, 0, 0, 1)]
    [InlineData(0, 0, -5, 0, 0, -1)]
    public void Front_and_behind_source_keep_signed_forward_axis(double sx, double sy, double sz, double ex, double ey, double ez)
    {
        var direction = Incident(new V(sx, sy, sz), new V(0, 0, 0));
        AssertClose(ex, direction.X); AssertClose(ey, direction.Y); AssertClose(ez, direction.Z);
    }

    [Fact]
    public void Zero_distance_source_is_invalid()
    {
        Assert.Throws<InvalidOperationException>(() => Incident(new V(1, 2, 3), new V(1, 2, 3)));
    }

    [Fact]
    public void Camera_yaw_rotates_canonical_source_direction()
    {
        // Match Studio's analytic renderer convention: positive yaw turns camera +Z
        // toward world +X, so world-to-camera transforms world +Z to camera-relative -X.
        var yaw = Math.PI / 2;
        var world = new V(0, 0, 4);
        var cameraRelative = new V(Math.Cos(yaw) * world.X - Math.Sin(yaw) * world.Z,
            world.Y, Math.Sin(yaw) * world.X + Math.Cos(yaw) * world.Z);
        AssertClose(-1, Incident(cameraRelative, new V(0, 0, 0)).X);
        AssertClose(0, Incident(cameraRelative, new V(0, 0, 0)).Y);
        AssertClose(0, Incident(cameraRelative, new V(0, 0, 0)).Z);
    }

    // This is unobstructed direct point-source geometry only. It does not model source
    // visibility/occlusion, global illumination, finite emitters, or actual LiMo probe orientation.
    private static void AssertClose(double expected, double actual) => Assert.InRange(actual, expected - 1e-12, expected + 1e-12);
}
