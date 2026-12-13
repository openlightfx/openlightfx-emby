using System.Security.Cryptography;

namespace OpenLightFX.Emby.Studio;

/// <summary>
/// INTERNAL/UNINTEGRATED ILLUM-002/004 opaque-byte integrity seam only. Verifies bounded streamed
/// bytes against caller-supplied length and SHA-256; it does not validate radiance, orientation,
/// masks, coverage, authenticated source, or ownership. It never opens paths or deserializes data.
/// The caller retains ownership of <paramref name="input"/>; this method never disposes it. A successful
/// result applies only to bytes read from this stream during verification: callers must preserve an immutable
/// binding to those bytes and must not trust a reopened mutable stream or file without guarding against TOCTOU.
/// </summary>
public static class SceneArtifactIntegrityVerifierPrototype
{
    private const int BufferSize = 8192;

    /// <summary>Returns true only when exactly the declared bytes and digest are verified.</summary>
    public static async Task<bool> VerifyAsync(Stream input, long expectedByteLength, string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead) throw new ArgumentException("Input stream must be readable.", nameof(input));
        if (expectedByteLength <= 0 || expectedByteLength > SceneWorkContractPrototype.MaxArtifactBytes)
            throw new ArgumentOutOfRangeException(nameof(expectedByteLength));
        if (expectedSha256 is null || expectedSha256.Length != 64 || expectedSha256.Any(c => !Uri.IsHexDigit(c)))
            throw new ArgumentException("Expected SHA-256 must contain exactly 64 hexadecimal characters.", nameof(expectedSha256));

        cancellationToken.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        long total = 0;
        while (total < expectedByteLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var wanted = (int)Math.Min(buffer.Length, expectedByteLength - total);
            var read = await input.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
            if (read == 0) return false;
            hash.AppendData(buffer, 0, read);
            total += read;
        }

        // Probe one byte to distinguish exact length from extra data, including non-seekable streams.
        cancellationToken.ThrowIfCancellationRequested();
        if (await input.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0) return false;
        var actual = hash.GetHashAndReset();
        var expected = Convert.FromHexString(expectedSha256);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
