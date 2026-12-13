using System.Security.Cryptography;
using System.Text;

namespace OpenLightFX.Emby.Studio;

/// <summary>
/// Pure index over caller-supplied presentation intervals. Source digest is distinct from stable source identity; both are caller assertions, not cryptographic proof. This does not infer a source/movie mapping, invoke media tools, or participate in production/API flows.
/// </summary>
public sealed class PresentationPtsIndex
{
    public const int MaximumFrames = 1_000_000;
    public const int MaximumIdentityLength = 4096;

    public readonly record struct FrameInterval(long StartPts, long? EndPts);

    private readonly FrameInterval[] _frames;
    public string SourceDigest { get; }
    public string StreamIdentity { get; }
    public long TimeBaseNumerator { get; }
    public long TimeBaseDenominator { get; }
    public string Identity { get; }
    public int Count => _frames.Length;
    internal FrameInterval GetFrameInterval(int index) => _frames[index];

    private PresentationPtsIndex(string digest, string stream, long numerator, long denominator, FrameInterval[] frames)
    {
        SourceDigest = digest;
        StreamIdentity = stream;
        TimeBaseNumerator = numerator;
        TimeBaseDenominator = denominator;
        _frames = frames;
        Identity = ComputeIdentity();
    }

    public static PresentationPtsIndex Create(string sourceDigest, string streamIdentity, long timeBaseNumerator, long timeBaseDenominator, IEnumerable<FrameInterval> intervals)
    {
        ValidateIdentityPart(sourceDigest, nameof(sourceDigest));
        ValidateIdentityPart(streamIdentity, nameof(streamIdentity));
        if (timeBaseNumerator <= 0) throw new ArgumentOutOfRangeException(nameof(timeBaseNumerator));
        if (timeBaseDenominator <= 0) throw new ArgumentOutOfRangeException(nameof(timeBaseDenominator));
        ArgumentNullException.ThrowIfNull(intervals);
        var collected = new List<FrameInterval>();
        foreach (var interval in intervals)
        {
            if (collected.Count == MaximumFrames) throw new ArgumentOutOfRangeException(nameof(intervals), $"Frame count must not exceed {MaximumFrames}.");
            collected.Add(interval);
        }
        var frames = collected.ToArray();
        if (frames.Length == 0) throw new ArgumentOutOfRangeException(nameof(intervals), $"Frame count must be between 1 and {MaximumFrames}.");
        Array.Sort(frames, static (a, b) => a.StartPts.CompareTo(b.StartPts));
        for (var i = 0; i < frames.Length; i++)
        {
            var frame = frames[i];
            if (!frame.EndPts.HasValue) throw new ArgumentException("Every frame requires an explicit end PTS.", nameof(intervals));
            if (frame.EndPts.Value <= frame.StartPts) throw new ArgumentException("Frame intervals must have positive duration.", nameof(intervals));
            if (i > 0 && frames[i - 1].EndPts!.Value > frame.StartPts) throw new ArgumentException("Frame intervals may not overlap or duplicate.", nameof(intervals));
        }
        return new(sourceDigest, streamIdentity, timeBaseNumerator, timeBaseDenominator, frames);
    }

    public bool TryFindFrame(string sourceDigest, string streamIdentity, long sourcePts, out int frameIndex)
    {
        frameIndex = -1;
        if (!string.Equals(SourceDigest, sourceDigest, StringComparison.Ordinal) || !string.Equals(StreamIdentity, streamIdentity, StringComparison.Ordinal)) return false;
        var low = 0;
        var high = _frames.Length - 1;
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            var frame = _frames[mid];
            if (sourcePts < frame.StartPts) high = mid - 1;
            else if (sourcePts >= frame.EndPts!.Value) low = mid + 1;
            else { frameIndex = mid; return true; }
        }
        return false;
    }

    private string ComputeIdentity()
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write("presentation-pts-index-v1");
            writer.Write(SourceDigest);
            writer.Write(StreamIdentity);
            writer.Write(TimeBaseNumerator);
            writer.Write(TimeBaseDenominator);
            writer.Write(_frames.Length);
            foreach (var frame in _frames) { writer.Write(frame.StartPts); writer.Write(frame.EndPts!.Value); }
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    private static void ValidateIdentityPart(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumIdentityLength) throw new ArgumentException("A bounded non-empty identity is required.", name);
    }
}
