using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenLightFX.Emby.Studio;

public sealed record SceneIlluminationWorkerStatus(string JobId, string Status, long Cursor, JsonElement? Result, string? Error);
public sealed record SceneIlluminationGpuYieldResult(bool Confirmed, long FenceGeneration);
public sealed record SceneIlluminationGpuResumeResult(bool Confirmed, long FenceGeneration);
public sealed class SceneIlluminationWorkerGpuFencedException : HttpRequestException
{
    public string WorkerState { get; }
    public long FenceGeneration { get; }
    public SceneIlluminationWorkerGpuFencedException(string workerState, long fenceGeneration)
        : base("Worker confirmed that this new job was rejected before receipt admission.", null, HttpStatusCode.Conflict)
    {
        WorkerState = workerState;
        FenceGeneration = fenceGeneration;
    }
}
public sealed class SceneIlluminationWorkerPairingException : HttpRequestException
{
    public string WorkerErrorCode { get; }
    public SceneIlluminationWorkerPairingException(string workerErrorCode) : base("Worker rejected the bootstrap code.") => WorkerErrorCode = workerErrorCode;
}
public sealed record SceneIlluminationPairCancellationResult(bool Canceled, bool BootstrapProofRequired = false,
    bool BootstrapProofExpired = false, string? ErrorCode = null);
public sealed record SceneIlluminationWorkerCapabilities(string Protocol, bool Ready, bool CanInitialize,
    string? Reason, string? ModelManifestDigest, IReadOnlyList<string> Profiles,
    string? WorkerId = null, string? WorkerFingerprint = null, string? WorkerProtocolVersion = null,
    bool NonSubmittingLookup = false, string? ConfiguredManifestDigest = null,
    string? GpuState = null, long? GpuFenceGeneration = null, bool? GpuFenceDurable = null);
public sealed record SceneIlluminationWorkerLookupResult(bool Supported, bool Found,
    SceneIlluminationWorkerStatus? Job = null, string? Reason = null);
public sealed class SceneIlluminationWorkerLookupConflictException : Exception
{
    public SceneIlluminationWorkerLookupConflictException() : base("Worker lookup found the idempotency key bound to different manifest content.") { }
}
public sealed record SceneIlluminationWorkerFrame(long TimestampMs, byte[] Data);
public sealed record SceneIlluminationWorkerManifest(string IdempotencyKey, string SceneKey, string BoundaryRevision,
    long StartMs, long EndMs, IReadOnlyList<SceneIlluminationWorkerFrame> Frames, string ProfileId);

/// <summary>Authenticated adapter for worker API v1. Redirects are rejected to prevent bearer leakage.</summary>
public sealed class SceneIlluminationHttpWorkerClient : ISceneIlluminationWorkerTransport, IAsyncDisposable
{
    public const int MaxFrames = 21;
    public const string PreviewProfileId = "limo-mirror-preview-v1";
    public const string ReferenceProfileId = "limo-mirror-v1";
    public const int MaxFrameBytes = 2 * 1024 * 1024;
    public const int MaxRequestBytes = 24 * 1024 * 1024;
    public const long MaxSceneDurationMs = long.MaxValue;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
    private readonly HttpClient _client;
    private readonly Uri _baseUri;
    private readonly string? _token;
    private readonly string? _pairedPluginId;
    private readonly string? _pairedWorkerId;
    private readonly string? _pairedWorkerFingerprint;
    private readonly string? _pairedProtocolVersion;
    private readonly TimeSpan _responseTimeout;
    private readonly int _maxWorkerResponseBytes;

    public SceneIlluminationHttpWorkerClient(SceneIlluminationWorkerCredentials credentials, HttpMessageHandler? handler = null,
        TimeSpan? responseTimeout = null, int maxWorkerResponseBytes = MaxWorkerResponseBytes)
        : this(credentials.BaseUrl, credentials.Token, handler, responseTimeout, maxWorkerResponseBytes)
    {
        _pairedPluginId = credentials.PluginId;
        _pairedWorkerId = credentials.WorkerId;
        _pairedWorkerFingerprint = credentials.WorkerFingerprint;
        _pairedProtocolVersion = credentials.ProtocolVersion;
    }

    public static SceneIlluminationHttpWorkerClient CreateUnpaired(string baseUrl, HttpMessageHandler? handler = null,
        TimeSpan? responseTimeout = null, int maxWorkerResponseBytes = MaxWorkerResponseBytes) =>
        new(baseUrl, null, handler, responseTimeout, maxWorkerResponseBytes);

    private SceneIlluminationHttpWorkerClient(string baseUrl, string? token, HttpMessageHandler? handler,
        TimeSpan? responseTimeout, int maxWorkerResponseBytes)
    {
        if (!SceneIlluminationWorkerHttpEndpoint.IsValid(baseUrl) || token != null && token.Length < 32)
            throw new ArgumentException("Worker URL or credential is invalid.");
        _baseUri = new Uri(baseUrl.TrimEnd('/') + "/");
        if (responseTimeout is { } timeout && timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(responseTimeout));
        if (maxWorkerResponseBytes < 1 || maxWorkerResponseBytes > MaxWorkerResponseBytes) throw new ArgumentOutOfRangeException(nameof(maxWorkerResponseBytes));
        _token = token;
        _responseTimeout = responseTimeout ?? TimeSpan.FromSeconds(45);
        _maxWorkerResponseBytes = maxWorkerResponseBytes;
        _client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true)
        { Timeout = _responseTimeout };
    }

    public async Task<SceneIlluminationWorkerPairingResponse> PairAsync(string bootstrapCode, string pluginId,
        string requestId, string credential, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(bootstrapCode) || bootstrapCode.Length is < 8 or > 64
            || bootstrapCode.Any(character => !char.IsAscii(character) || char.IsControl(character)) || !IsPluginId(pluginId) || !IsPairingRequestId(requestId)
            || !IsPairCredential(credential))
            throw new ArgumentException("Worker bootstrap code, stable plugin identity, request ID, or generated credential is invalid.");
        using var response = await SendAsync(HttpMethod.Post, "v1/pair",
            JsonSerializer.Serialize(new { bootstrapCode, pluginId, requestId, credential }, JsonOptions), cancellationToken, authenticate: false).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            var code = await ReadErrorCodeAsync(response, cancellationToken).ConfigureAwait(false);
            if (code == "invalid_pairing_code") throw new SceneIlluminationWorkerPairingException(code);
            throw new HttpRequestException("Worker pairing was not authenticated.", null, response.StatusCode);
        }
        using var document = await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        var fields = new HashSet<string>(StringComparer.Ordinal)
            { "workerId", "workerFingerprint", "protocolVersion", "pluginId", "requestId", "credentialState", "credentialExpiresAt" };
        if (root.ValueKind != JsonValueKind.Object || !HasExactFields(root, fields)
            || String(root, "workerId").Length == 0 || String(root, "workerFingerprint").Length == 0
            || String(root, "protocolVersion").Length == 0 || String(root, "pluginId").Length == 0
            || String(root, "requestId").Length == 0 || String(root, "credentialState").Length == 0
            || !root.TryGetProperty("credentialExpiresAt", out var expiryJson) || expiryJson.ValueKind != JsonValueKind.Number
            || !expiryJson.TryGetDouble(out var expirySeconds) || !double.IsFinite(expirySeconds) || expirySeconds <= 0)
            throw new InvalidDataException("Worker pairing response schema is invalid.");
        var workerId = String(root, "workerId");
        var fingerprint = String(root, "workerFingerprint");
        var protocol = String(root, "protocolVersion");
        var state = String(root, "credentialState");
        if (String(root, "pluginId") != pluginId || String(root, "requestId") != requestId || protocol != "2"
            || !Guid.TryParse(workerId, out _) || workerId.Length > 128 || workerId.Any(char.IsControl)
            || !IsSha256Digest(fingerprint) || !FingerprintMatches(workerId, fingerprint)
            || state is not ("pending" or "confirmed" or "expired"))
            throw new InvalidDataException("Worker pairing identity or durable request state does not match the reserved installation.");
        DateTimeOffset expiresAt;
        try { expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(checked((long)Math.Round(expirySeconds * 1000d))); }
        catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException)
        { throw new InvalidDataException("Worker pairing expiry is invalid.", ex); }
        return new SceneIlluminationWorkerPairingResponse(workerId, fingerprint, protocol, pluginId, requestId, state, expiresAt);
    }

    public async Task<bool> ConfirmPairAsync(string requestId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_token) || string.IsNullOrEmpty(_pairedPluginId) || string.IsNullOrEmpty(_pairedWorkerId)
            || !IsPairingRequestId(requestId))
            throw new InvalidOperationException("This worker client is not bound to a pending pairing request.");
        using var response = await SendAsync(HttpMethod.Post, "v1/pair/confirm",
            JsonSerializer.Serialize(new { pluginId = _pairedPluginId, requestId }, JsonOptions), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Gone) return false;
        using var document = await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !HasExactFields(root, new HashSet<string>(StringComparer.Ordinal) { "confirmed" })
            || !root.TryGetProperty("confirmed", out var confirmed) || confirmed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Worker pairing confirmation response schema is invalid.");
        return confirmed.GetBoolean();
    }

    public async Task<SceneIlluminationPairCancellationResult> CancelPairAsync(string requestId,
        string? bootstrapCode, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_token) || string.IsNullOrEmpty(_pairedPluginId) || !IsPairingRequestId(requestId)
            || !string.IsNullOrEmpty(bootstrapCode) && !IsBootstrapCode(bootstrapCode))
            throw new InvalidOperationException("This worker client is not bound to a valid pairing cancellation request.");
        var body = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pluginId"] = _pairedPluginId,
            ["requestId"] = requestId
        };
        if (!string.IsNullOrEmpty(bootstrapCode)) body["bootstrapCode"] = bootstrapCode;
        using var response = await SendAsync(HttpMethod.Post, "v1/pair/cancel",
            JsonSerializer.Serialize(body, JsonOptions), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Gone or HttpStatusCode.TooManyRequests)
        {
            var code = await ReadErrorCodeAsync(response, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized
                && (code is "bootstrap_proof_required" or "invalid_pairing_code"))
                return new(false, true, false, "bootstrap_proof_required");
            if (response.StatusCode == HttpStatusCode.Gone
                && (code is "pairing_cancel_expired" or "pairing_code_consumed" or "bootstrap_code_stale"))
                return new(false, false, true, "bootstrap_proof_expired");
            if (response.StatusCode == HttpStatusCode.TooManyRequests && code == "pairing_cancel_capacity")
                return new(false, false, false, "pairing_cancel_capacity");
            if (response.StatusCode == HttpStatusCode.TooManyRequests && code == "pairing_attempts_exhausted")
                return new(false, false, true, "bootstrap_proof_expired");
            throw new HttpRequestException("Worker did not confirm pairing cancellation.", null, response.StatusCode);
        }
        using var document = await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !HasExactFields(root,
                new HashSet<string>(StringComparer.Ordinal) { "canceled", "workerId", "pluginId", "requestId" })
            || !root.TryGetProperty("canceled", out var canceled) || canceled.ValueKind != JsonValueKind.True
            || String(root, "pluginId") != _pairedPluginId || String(root, "requestId") != requestId
            || !Guid.TryParse(String(root, "workerId"), out var responseWorkerId)
            || !string.IsNullOrEmpty(_pairedWorkerId) && responseWorkerId.ToString() != Guid.Parse(_pairedWorkerId).ToString()
            || !string.IsNullOrEmpty(_pairedWorkerFingerprint) && !FingerprintMatches(String(root, "workerId"), _pairedWorkerFingerprint))
            throw new InvalidDataException("Worker pairing cancellation did not confirm the requested identity.");
        return new(true, false);
    }

    private async Task<SceneIlluminationWorkerGpuFencedException?> TryReadGpuFencedRejectionAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        const int maxErrorBytes = 16 * 1024;
        if (response.Content.Headers.ContentLength is long length && length > maxErrorBytes) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_responseTimeout);
        byte[] bytes;
        try
        {
            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var remaining = maxErrorBytes + 1 - (int)output.Length;
                if (remaining <= 0) return null;
                var count = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), deadline.Token)
                    .ConfigureAwait(false);
                if (count == 0) break;
                if (output.Length + count > maxErrorBytes) return null;
                output.Write(buffer, 0, count);
            }
            bytes = output.ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (IOException) { return null; }
        catch (HttpRequestException) { return null; }
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!HasExactFields(root, new HashSet<string>(StringComparer.Ordinal)
                { "error", "state", "fenceGeneration", "admitted" })
                || String(root, "error") != "gpu_fenced"
                || String(root, "state") is not ("yielding" or "yielded" or "release_failed" or "resuming")
                || !root.TryGetProperty("fenceGeneration", out var generationJson)
                || generationJson.ValueKind != JsonValueKind.Number || !generationJson.TryGetInt64(out var generation) || generation < 0
                || !root.TryGetProperty("admitted", out var admittedJson) || admittedJson.ValueKind != JsonValueKind.False)
                return null;
            return new SceneIlluminationWorkerGpuFencedException(String(root, "state"), generation);
        }
        catch (JsonException) { return null; }
    }

    private async Task<string?> ReadErrorCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is long length && length > Math.Min(_maxWorkerResponseBytes, 16 * 1024))
            throw new InvalidDataException("Worker error response exceeds the plugin limit.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_responseTimeout);
        await using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var count = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            if (count == 0) break;
            if (output.Length + count > Math.Min(_maxWorkerResponseBytes, 16 * 1024))
                throw new InvalidDataException("Worker error response exceeds the plugin limit.");
            output.Write(buffer, 0, count);
        }
        try
        {
            using var document = JsonDocument.Parse(output.ToArray());
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var code)
                && code.ValueKind == JsonValueKind.String && code.GetString()!.Length <= 64 ? code.GetString() : null;
        }
        catch (JsonException ex) { throw new InvalidDataException("Worker error response JSON is invalid.", ex); }
    }

    private static bool IsBootstrapCode(string? value) => value is { Length: >= 8 and <= 64 }
        && value.All(character => char.IsAscii(character) && !char.IsControl(character));

    private static bool IsPluginId(string? value) => value is { Length: > 0 and <= 128 }
        && value[0] is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9'
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or ':' or '-');

    private static bool IsPairingRequestId(string? value) => value is { Length: >= 16 and <= 128 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or ':' or '-');

    private static bool IsPairCredential(string? value) => value is { Length: >= 40 and <= 128 }
        && value.StartsWith("olfxw_", StringComparison.Ordinal) && value.All(character => character is >= '!' and <= '~');

    private static bool FingerprintMatches(string workerId, string fingerprint) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.ASCII.GetBytes(workerId)), Convert.FromHexString(fingerprint));

    private static bool HasExactFields(JsonElement root, HashSet<string> expected) =>
        root.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() == root.EnumerateObject().Count()
        && root.EnumerateObject().Count() == expected.Count
        && root.EnumerateObject().All(property => expected.Contains(property.Name));

    public async Task<bool> RevokePairAsync(CancellationToken cancellationToken)
    {
        if (_token == null || string.IsNullOrEmpty(_pairedPluginId) || string.IsNullOrEmpty(_pairedWorkerId))
            throw new InvalidOperationException("This worker client is not bound to a paired installation.");
        using var response = await SendAsync(HttpMethod.Post, "v1/pair/revoke", null, cancellationToken).ConfigureAwait(false);
        using var document = await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (!root.TryGetProperty("pluginId", out var responsePlugin) || responsePlugin.ValueKind != JsonValueKind.String
            || responsePlugin.GetString() != _pairedPluginId || !root.TryGetProperty("workerId", out var responseWorker)
            || responseWorker.ValueKind != JsonValueKind.String || responseWorker.GetString() != _pairedWorkerId
            || !root.TryGetProperty("revoked", out var revoked) || revoked.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Worker revoke response identity is invalid.");
        return revoked.GetBoolean();
    }

    public async Task<SceneIlluminationGpuYieldResult> YieldGpuAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, "v1/gpu/yield", null, cancellationToken).ConfigureAwait(false);
        using var document = await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        var generation = ReadFenceGeneration(root);
        var confirmed = root.ValueKind == JsonValueKind.Object
            && String(root, "state") == "yielded"
            && root.TryGetProperty("modelsUnloaded", out var unloaded) && unloaded.ValueKind == JsonValueKind.True
            && root.TryGetProperty("resumable", out var resumable) && resumable.ValueKind == JsonValueKind.False;
        return new SceneIlluminationGpuYieldResult(confirmed, generation);
    }

    public async Task<SceneIlluminationGpuResumeResult> ResumeGpuAsync(long expectedFenceGeneration,
        CancellationToken cancellationToken)
    {
        if (expectedFenceGeneration < 0) throw new ArgumentOutOfRangeException(nameof(expectedFenceGeneration));
        using var response = await SendAsync(HttpMethod.Post, "v1/gpu/resume",
            JsonSerializer.Serialize(new { expectedFenceGeneration }, JsonOptions), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict)
            return new SceneIlluminationGpuResumeResult(false, -1);
        using var document = await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        var generation = ReadFenceGeneration(root);
        var didNotLoadModels = root.TryGetProperty("modelsLoadedByRequest", out var loadedByRequest)
            && loadedByRequest.ValueKind == JsonValueKind.False;
        var confirmed = root.ValueKind == JsonValueKind.Object
            && String(root, "state") == "available"
            && root.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True
            && root.TryGetProperty("resumed", out var resumed) && resumed.ValueKind == JsonValueKind.True
            && root.TryGetProperty("resumable", out var resumable) && resumable.ValueKind == JsonValueKind.False
            && didNotLoadModels && generation == expectedFenceGeneration;
        return new SceneIlluminationGpuResumeResult(confirmed, generation);
    }

    public async Task<SceneIlluminationWorkerCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, "v1/capabilities", null, cancellationToken).ConfigureAwait(false);
        using var document = await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        try
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("protocol", out var protocolJson)
                || protocolJson.ValueKind != JsonValueKind.Array || !protocolJson.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == "1")
                || !root.TryGetProperty("backend", out var backend) || backend.ValueKind != JsonValueKind.Object
                || !backend.TryGetProperty("ready", out var readyJson) || readyJson.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("profiles", out var profileJson) || profileJson.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Worker capabilities schema is invalid.");
            var profiles = profileJson.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()!).Where(value => value is PreviewProfileId or ReferenceProfileId)
                .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
            if (!profiles.Contains(PreviewProfileId, StringComparer.Ordinal))
                throw new InvalidDataException("Worker lacks the required supported profile.");
            var ready = readyJson.ValueKind == JsonValueKind.True;
            var backendReason = String(backend, "reason");
            var nestedDigest = backend.TryGetProperty("manifest", out var manifest) && manifest.ValueKind == JsonValueKind.Object
                ? String(manifest, "manifestDigest") : "";
            if (nestedDigest.Length == 0 && backend.TryGetProperty("manifest", out manifest) && manifest.ValueKind == JsonValueKind.Object)
                nestedDigest = String(manifest, "modelManifestDigest");
            var manifestDigest = nestedDigest.Length > 0 ? nestedDigest : String(backend, "modelManifestDigest");
            var configuredManifestDigest = (string?)null;
            if (root.TryGetProperty("configuredManifestDigest", out var configuredDigestJson))
            {
                if (configuredDigestJson.ValueKind == JsonValueKind.String)
                    configuredManifestDigest = configuredDigestJson.GetString();
                else if (configuredDigestJson.ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException("Configured worker manifest digest is malformed.");
                if (configuredManifestDigest != null && !IsSha256Digest(configuredManifestDigest))
                    throw new InvalidDataException("Configured worker manifest digest is malformed.");
            }
            var nonSubmittingLookup = false;
            if (root.TryGetProperty("nonSubmittingLookup", out var lookupJson))
            {
                if (lookupJson.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("Worker lookup capability is malformed.");
                nonSubmittingLookup = lookupJson.GetBoolean();
            }
            if (ready && !IsSha256Digest(manifestDigest))
                throw new InvalidDataException("Worker model manifest digest is missing or invalid.");
            string? workerId = null, workerFingerprint = null, workerProtocol = null;
            string? gpuState = null;
            long? gpuFenceGeneration = null;
            bool? gpuFenceDurable = null;
            if (root.TryGetProperty("gpu", out var gpu))
            {
                if (gpu.ValueKind != JsonValueKind.Object || !gpu.TryGetProperty("state", out var gpuStateJson)
                    || gpuStateJson.ValueKind != JsonValueKind.String
                    || !gpu.TryGetProperty("fenceGeneration", out var gpuGenerationJson)
                    || gpuGenerationJson.ValueKind != JsonValueKind.Number || !gpuGenerationJson.TryGetInt64(out var parsedGpuGeneration)
                    || parsedGpuGeneration < 0)
                    throw new InvalidDataException("Worker GPU state or fence generation is invalid.");
                gpuState = gpuStateJson.GetString();
                gpuFenceGeneration = parsedGpuGeneration;
                if (gpu.TryGetProperty("fenceDurable", out var durableJson))
                {
                    if (durableJson.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new InvalidDataException("Worker GPU fence durability state is invalid.");
                    gpuFenceDurable = durableJson.GetBoolean();
                }
            }
            var canInitialize = !ready && (backendReason == "runtime not loaded"
                || gpuFenceDurable == true && (gpuState is "yielded" or "yielding" or "resuming")
                || gpuFenceDurable == true && gpuState == "available" && backendReason == "resumed; models load on next job");
            if (!string.IsNullOrEmpty(_pairedWorkerId))
            {
                if (!root.TryGetProperty("workerIdentity", out var identity) || identity.ValueKind != JsonValueKind.Object
                    || !HasExactFields(identity, new HashSet<string>(StringComparer.Ordinal)
                        { "workerId", "workerFingerprint", "protocolVersion" }))
                    throw new InvalidDataException("Worker identity is missing from capabilities.");
                workerId = String(identity, "workerId");
                workerFingerprint = String(identity, "workerFingerprint");
                workerProtocol = String(identity, "protocolVersion");
                if (workerId != _pairedWorkerId || workerFingerprint != _pairedWorkerFingerprint
                    || workerProtocol != _pairedProtocolVersion || workerProtocol != "2"
                    || !IsSha256Digest(workerFingerprint) || !FingerprintMatches(workerId, workerFingerprint))
                    throw new InvalidDataException("Configured worker identity does not match the confirmed pairing.");
            }
            return new SceneIlluminationWorkerCapabilities("1", ready, canInitialize,
                ready ? null : (gpuState is "yielded" or "yielding") ? "Worker GPU is yielded or stopping for playback; unsent work will wait for explicit idle confirmation."
                    : gpuState == "resuming" ? "Worker GPU is resuming lazily; unsent work will wait for explicit idle confirmation."
                    : gpuState == "available" && backendReason == "resumed; models load on next job"
                        ? "Worker resumed lazily; local model assets will be loaded only when new work is accepted."
                        : canInitialize ? "Worker runtime is cold; model assets will be verified on first submission."
                        : "LiMo backend reported not ready.",
                ready ? manifestDigest : null, profiles, workerId, workerFingerprint, workerProtocol,
                nonSubmittingLookup, configuredManifestDigest, gpuState, gpuFenceGeneration, gpuFenceDurable);
        }
        catch (InvalidOperationException ex) { throw new InvalidDataException("Worker capabilities schema is invalid.", ex); }
        catch (KeyNotFoundException ex) { throw new InvalidDataException("Worker capabilities schema is invalid.", ex); }
    }

    public async Task<SceneIlluminationWorkerStatus> SubmitAsync(SceneIlluminationWorkerManifest manifest, CancellationToken cancellationToken)
    {
        if (manifest.Frames.Count is < 1 or > MaxFrames) throw new ArgumentException("Worker v1 accepts one to 21 frames.", nameof(manifest));
        if (manifest.StartMs < 0 || manifest.EndMs <= manifest.StartMs || manifest.EndMs - manifest.StartMs > MaxSceneDurationMs
            || manifest.Frames.Any(frame => frame.Data == null || frame.Data.Length == 0 || frame.Data.Length > MaxFrameBytes)
            || manifest.Frames.Select(frame => frame.TimestampMs).Any(time => time < manifest.StartMs || time >= manifest.EndMs)
            || !manifest.Frames.Select(frame => frame.TimestampMs).SequenceEqual(manifest.Frames.Select(frame => frame.TimestampMs).Order())
            || manifest.Frames.Select(frame => frame.TimestampMs).Distinct().Count() != manifest.Frames.Count
            || manifest.ProfileId is not (PreviewProfileId or ReferenceProfileId))
            throw new ArgumentException("Worker manifest is outside v1 bounds.", nameof(manifest));
        var json = BuildManifestJson(manifest);
        return await SubmitSerializedAsync(json, cancellationToken).ConfigureAwait(false);
    }

    public static string BuildManifestJson(SceneIlluminationWorkerManifest manifest)
    {
        SceneRepresentativeWindowSelector.ValidateInferenceCadence(manifest.Frames.Select(frame => frame.TimestampMs).ToArray());
        if (manifest.Frames.Count is < 1 or > MaxFrames || manifest.StartMs < 0 || manifest.EndMs <= manifest.StartMs
            || manifest.EndMs - manifest.StartMs > MaxSceneDurationMs || manifest.IdempotencyKey.Length is < 1 or > 256
            || manifest.SceneKey.Length is < 1 or > 256 || manifest.BoundaryRevision.Length is < 1 or > 256
            || manifest.ProfileId is not (PreviewProfileId or ReferenceProfileId)
            || manifest.Frames.Any(frame => frame.Data == null || frame.Data.Length == 0 || frame.Data.Length > MaxFrameBytes
                || frame.TimestampMs < manifest.StartMs || frame.TimestampMs >= manifest.EndMs)
            || manifest.Frames.Select(frame => frame.TimestampMs).Distinct().Count() != manifest.Frames.Count
            || !manifest.Frames.Select(frame => frame.TimestampMs).SequenceEqual(manifest.Frames.Select(frame => frame.TimestampMs).Order())
            || manifest.Frames.Sum(frame => (long)frame.Data.Length) > 17L * 1024 * 1024)
            throw new ArgumentException("Worker manifest is outside v1 bounds.", nameof(manifest));
        var frames = manifest.Frames.Select(frame => new { timestampMs = frame.TimestampMs, data = Convert.ToBase64String(frame.Data) }).ToArray();
        var payload = new
        {
            idempotencyKey = manifest.IdempotencyKey, sceneKey = manifest.SceneKey,
            boundaryRevision = manifest.BoundaryRevision, startMs = manifest.StartMs, endMs = manifest.EndMs,
            frames, profile = new { id = manifest.ProfileId }
        };
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    public async Task<SceneIlluminationWorkerStatus> SubmitSerializedAsync(string manifestJson, CancellationToken cancellationToken) =>
        await SubmitSerializedAsync(manifestJson, expectedManifestDigest: null, cancellationToken).ConfigureAwait(false);

    public Func<Task<SceneIlluminationWorkerStatus>> PrepareSerializedSubmission(string manifestJson,
        string? expectedManifestDigest, CancellationToken cancellationToken)
    {
        ValidateSerializedManifest(manifestJson);
        ValidateExpectedManifestDigest(expectedManifestDigest);
        var payload = Encoding.UTF8.GetBytes(manifestJson);
        return () => SubmitPreparedSerializedAsync(payload, expectedManifestDigest, cancellationToken);
    }

    public async Task<SceneIlluminationWorkerStatus> SubmitSerializedAsync(string manifestJson,
        string? expectedManifestDigest, CancellationToken cancellationToken)
    {
        ValidateSerializedManifest(manifestJson);
        ValidateExpectedManifestDigest(expectedManifestDigest);
        return await SubmitPreparedSerializedAsync(Encoding.UTF8.GetBytes(manifestJson), expectedManifestDigest, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SceneIlluminationWorkerStatus> SubmitPreparedSerializedAsync(byte[] payload,
        string? expectedManifestDigest, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, "v1/jobs", null, cancellationToken,
            expectedManifestDigest: expectedManifestDigest, preparedJson: payload).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict
            && await TryReadGpuFencedRejectionAsync(response, cancellationToken).ConfigureAwait(false) is { } fenced)
            throw fenced;
        using var document = await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseStatus(document.RootElement);
    }

    /// <summary>Looks up a receipt without submitting or restarting inference; never substitutes a POST on miss.</summary>
    public async Task<SceneIlluminationWorkerLookupResult> LookupJobByManifestAsync(string manifestJson,
        string? expectedManifestDigest, CancellationToken cancellationToken)
    {
        ValidateSerializedManifest(manifestJson);
        ValidateExpectedManifestDigest(expectedManifestDigest);
        using var response = await SendAsync(HttpMethod.Post, "v1/jobs/lookup", manifestJson, cancellationToken,
            expectedManifestDigest: expectedManifestDigest).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            return new(false, false, Reason: "lookup_unsupported");
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var code = await ReadErrorCodeAsync(response, cancellationToken).ConfigureAwait(false);
            if (code == "idempotency_key_request_conflict")
                throw new SceneIlluminationWorkerLookupConflictException();
            if (code == "configured_manifest_mismatch")
                return new(false, false, Reason: "lookup_manifest_mismatch");
            throw new HttpRequestException("Worker receipt lookup was not confirmed.", null, response.StatusCode);
        }
        using var document = await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("found", out var foundJson)
            || foundJson.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Worker lookup response schema is invalid.");
        if (foundJson.ValueKind == JsonValueKind.False)
        {
            if (!HasExactFields(root, new HashSet<string>(StringComparer.Ordinal) { "found", "reason" })
                || String(root, "reason") != "not_found_or_evicted")
                throw new InvalidDataException("Worker lookup miss response schema is invalid.");
            return new(true, false, Reason: "not_found_or_evicted");
        }
        if (!HasExactFields(root, new HashSet<string>(StringComparer.Ordinal) { "found", "job" })
            || !root.TryGetProperty("job", out var jobJson) || jobJson.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Worker lookup receipt response schema is invalid.");
        return new(true, true, ParseStatus(jobJson));
    }

    public static void ValidateSerializedManifest(string manifestJson)
    {
        if (Encoding.UTF8.GetByteCount(manifestJson) > MaxRequestBytes) throw new InvalidDataException("Worker manifest exceeds the v1 request limit.");
        try
        {
            using var document = JsonDocument.Parse(manifestJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !BoundedString(root, "idempotencyKey", 256)
                || !BoundedString(root, "sceneKey", 256) || !BoundedString(root, "boundaryRevision", 256)
                || !root.TryGetProperty("startMs", out var startJson) || !startJson.TryGetInt64(out var start)
                || !root.TryGetProperty("endMs", out var endJson) || !endJson.TryGetInt64(out var end)
                || start < 0 || end <= start || end - start > MaxSceneDurationMs
                || !root.TryGetProperty("profile", out var profile) || profile.ValueKind != JsonValueKind.Object
                || !BoundedString(profile, "id", 64) || profile.GetProperty("id").GetString() is not (PreviewProfileId or ReferenceProfileId)
                || !root.TryGetProperty("frames", out var frames) || frames.ValueKind != JsonValueKind.Array
                || frames.GetArrayLength() is < 1 or > MaxFrames)
                throw new InvalidDataException("Worker manifest schema or bounds are invalid.");
            long previous = -1;
            var timestamps = new List<long>();
            foreach (var frame in frames.EnumerateArray())
            {
                if (frame.ValueKind != JsonValueKind.Object || !frame.TryGetProperty("timestampMs", out var timestampJson)
                    || !timestampJson.TryGetInt64(out var timestamp) || timestamp <= previous || timestamp < start || timestamp >= end
                    || !BoundedString(frame, "data", MaxFrameBytes * 4 / 3 + 8))
                    throw new InvalidDataException("Worker manifest frame schedule is invalid.");
                var encoded = frame.GetProperty("data").GetString()!;
                byte[] bytes;
                try { bytes = Convert.FromBase64String(encoded); }
                catch (FormatException ex) { throw new InvalidDataException("Worker manifest frame encoding is invalid.", ex); }
                if (Convert.ToBase64String(bytes) != encoded || bytes.Length == 0 || bytes.Length > MaxFrameBytes) throw new InvalidDataException("Worker manifest frame exceeds its bound.");
                previous = timestamp;
                timestamps.Add(timestamp);
            }
            SceneRepresentativeWindowSelector.ValidateInferenceCadence(timestamps);
        }
        catch (JsonException ex) { throw new InvalidDataException("Worker manifest JSON is invalid.", ex); }
    }

    private static string String(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static long ReadFenceGeneration(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("fenceGeneration", out var value)
            || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var generation) || generation < 0)
            throw new InvalidDataException("Worker GPU response is missing its persisted fence generation.");
        return generation;
    }

    private static bool IsSha256Digest(string? value) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void ValidateExpectedManifestDigest(string? value)
    {
        if (value != null && !IsSha256Digest(value))
            throw new ArgumentException("Expected worker manifest digest must be a lowercase SHA-256 value.", nameof(value));
    }

    private static bool BoundedString(JsonElement parent, string name, int maximum) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString()) && value.GetString()!.Length <= maximum;

    public async Task<SceneIlluminationWorkerStatus> GetJobAsync(string workerJobId, CancellationToken cancellationToken)
    {
        var id = Uri.EscapeDataString(RequireWorkerId(workerJobId));
        using var response = await SendAsync(HttpMethod.Get, "v1/jobs/" + id, null, cancellationToken).ConfigureAwait(false);
        using var document = await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseStatus(document.RootElement);
    }

    public async Task<SceneIlluminationWorkerStatus> CancelAsync(string workerJobId, CancellationToken cancellationToken)
    {
        var id = Uri.EscapeDataString(RequireWorkerId(workerJobId));
        using var response = await SendAsync(HttpMethod.Post, "v1/jobs/" + id + "/cancel", "{}", cancellationToken).ConfigureAwait(false);
        using var document = await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return ParseStatus(document.RootElement);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? json,
        CancellationToken cancellationToken, bool authenticate = true, string? expectedManifestDigest = null, byte[]? preparedJson = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(method, new Uri(_baseUri, path));
        if (authenticate)
        {
            if (string.IsNullOrEmpty(_token)) throw new InvalidOperationException("This worker client has no paired credential.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }
        if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        else if (preparedJson != null)
        {
            var content = new ByteArrayContent(preparedJson);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            request.Content = content;
        }
        if (expectedManifestDigest != null)
            request.Headers.TryAddWithoutValidation("X-OLFX-Expected-Manifest-SHA256", expectedManifestDigest);
        cancellationToken.ThrowIfCancellationRequested();
        var send = _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await Task.Yield(); // Keep synchronous test/handler completions from parsing responses inline with request initiation.
        var response = await send.ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            response.Dispose();
            throw new HttpRequestException("Worker redirects are not accepted.");
        }
        return response;
    }

    private async Task<JsonDocument> ReadSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var statusCode = (int)response.StatusCode;
            throw new HttpRequestException($"Worker returned HTTP {statusCode}.", null, response.StatusCode);
        }
        if (response.Content.Headers.ContentLength is long length && length > _maxWorkerResponseBytes)
            throw new InvalidDataException("Worker response exceeds the plugin limit.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_responseTimeout);
        await using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var count = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            if (count == 0) break;
            if (output.Length + count > _maxWorkerResponseBytes)
                throw new InvalidDataException("Worker response exceeds the plugin limit.");
            output.Write(buffer, 0, count);
        }
        try { return JsonDocument.Parse(output.ToArray()); }
        catch (JsonException ex) { throw new InvalidDataException("Worker response JSON is invalid.", ex); }
    }

    public const int MaxWorkerResponseBytes = 5 * 1024 * 1024;

    private static SceneIlluminationWorkerStatus ParseStatus(JsonElement root)
    {
        try
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("jobId", out var jobIdJson)
                || jobIdJson.ValueKind != JsonValueKind.String || !root.TryGetProperty("status", out var statusJson)
                || statusJson.ValueKind != JsonValueKind.String || !root.TryGetProperty("cursor", out var cursorJson)
                || !cursorJson.TryGetInt64(out var cursor) || cursor < 0)
                throw new InvalidDataException("Worker job response schema is invalid.");
            var id = RequireWorkerId(jobIdJson.GetString() ?? "");
            var status = statusJson.GetString()!;
            if (status is not ("queued" or "preparing" or "geometry" or "inference" or "reconstructing" or "cancel_requested" or "completed" or "canceled" or "failed"))
                throw new InvalidDataException("Worker returned an unknown job state.");
            JsonElement? result = root.TryGetProperty("result", out var resultJson) && resultJson.ValueKind != JsonValueKind.Null
                ? resultJson.Clone() : null;
            var error = root.TryGetProperty("error", out var errorJson) && errorJson.ValueKind == JsonValueKind.String
                ? errorJson.GetString() : null;
            return new SceneIlluminationWorkerStatus(id, status, cursor, result, error);
        }
        catch (InvalidOperationException ex) { throw new InvalidDataException("Worker job response schema is invalid.", ex); }
        catch (KeyNotFoundException ex) { throw new InvalidDataException("Worker job response schema is invalid.", ex); }
    }

    private static string RequireWorkerId(string value)
    {
        if (!Guid.TryParse(value, out var id) || id.ToString() != value) throw new InvalidDataException("Worker returned an invalid job id.");
        return value;
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
