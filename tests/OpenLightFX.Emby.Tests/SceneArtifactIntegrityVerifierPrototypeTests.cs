using System.Security.Cryptography;
using OpenLightFX.Emby.Studio;
using Xunit;

namespace OpenLightFX.Emby.Tests;

/// <summary>ILLUM-002/004 unintegrated opaque artifact byte-integrity seam only.</summary>
public sealed class SceneArtifactIntegrityVerifierPrototypeTests
{
    [Fact]
    public async Task Verifies_nonzero_exact_bytes_and_digest_without_owning_stream()
    {
        var bytes = new byte[] { 1, 2, 3, 4 };
        var stream = new NonSeekableStream(bytes);
        Assert.True(await SceneArtifactIntegrityVerifierPrototype.VerifyAsync(stream, bytes.Length, Hash(bytes)));
        Assert.True(stream.CanRead);
    }

    [Fact]
    public async Task Rejects_wrong_hash_short_and_extra_streams()
    {
        var bytes = new byte[] { 7, 8, 9 };
        Assert.False(await Verify(bytes, bytes.Length, Hash(new byte[] { 9, 8, 7 })));
        Assert.False(await Verify(new byte[] { 7, 8 }, 3, Hash(new byte[] { 7, 8, 9 })));
        Assert.False(await Verify(new byte[] { 7, 8, 9, 10 }, 3, Hash(bytes)));
    }

    [Fact]
    public async Task Rejects_invalid_metadata_and_prototype_cap()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Verify(Array.Empty<byte>(), 0, Hash(Array.Empty<byte>())));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Verify(Array.Empty<byte>(), -1, Hash(Array.Empty<byte>())));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Verify(Array.Empty<byte>(), SceneWorkContractPrototype.MaxArtifactBytes + 1, Hash(Array.Empty<byte>())));
        await Assert.ThrowsAsync<ArgumentException>(() => Verify(Array.Empty<byte>(), 1, "bad"));
    }

    [Fact]
    public async Task Cancellation_io_failure_and_concurrent_calls_are_safe()
    {
        using var cts = new CancellationTokenSource();
        var slowRead = SceneArtifactIntegrityVerifierPrototype.VerifyAsync(new SlowStream(new byte[] { 1 }), 1, Hash(new byte[] { 1 }), cts.Token);
        cts.CancelAfter(20);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slowRead);
        await Assert.ThrowsAsync<IOException>(() => SceneArtifactIntegrityVerifierPrototype.VerifyAsync(new FailingStream(), 1, Hash(new byte[] { 1 })));
        var payload = Enumerable.Range(0, 40_000).Select(i => (byte)i).ToArray();
        var tasks = Enumerable.Range(0, 8).Select(_ => Verify(payload, payload.Length, Hash(payload)));
        Assert.All(await Task.WhenAll(tasks), Assert.True);
    }

    private static Task<bool> Verify(byte[] data, long length, string digest) =>
        SceneArtifactIntegrityVerifierPrototype.VerifyAsync(new NonSeekableStream(data), length, digest);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private sealed class NonSeekableStream(byte[] data) : MemoryStream(data) { public override bool CanSeek => false; }
    private sealed class SlowStream(byte[] data) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { await Task.Delay(Timeout.Infinite, cancellationToken); return 0; }
    }
    private sealed class FailingStream : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("injected");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException<int>(new IOException("injected"));
        public override void Flush() => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
