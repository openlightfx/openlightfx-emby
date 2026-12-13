using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Text.Json;

namespace OpenLightFX.Emby.Studio;

public sealed record SceneIlluminationWorkerCredentials(string BaseUrl, string Token)
{
    public string PluginId { get; init; } = "";
    public string WorkerId { get; init; } = "";
    public string WorkerFingerprint { get; init; } = "";
    public string ProtocolVersion { get; init; } = "";
    public string PairingRequestId { get; init; } = "";
    public string PairingGeneration { get; init; } = "";
    public string BootstrapCode { get; init; } = "";
}

public sealed record SceneIlluminationWorkerPairingResponse(string WorkerId, string WorkerFingerprint,
    string ProtocolVersion, string PluginId, string RequestId, string CredentialState, DateTimeOffset CredentialExpiresAt);
public sealed record SceneIlluminationWorkerPairingStatus(bool Configured, string BaseUrl, string PluginId,
    bool Paired, bool PairingPending, string? PairingId, DateTimeOffset? PairingExpiresAt,
    string? WorkerId, string? WorkerFingerprint, string? ProtocolVersion, string WorkerCredentialState,
    string LifecycleState, bool BootstrapCodeAvailable, bool WorkerRevocationUnconfirmed, string? PairingGeneration);
public sealed record SceneIlluminationWorkerPairingReservation(string BaseUrl, string PluginId,
    string RequestId, string Credential, string BootstrapCode);

/// <summary>Crash-safe store for a plugin-generated pending credential and its confirmed worker identity.</summary>
public sealed class SceneIlluminationWorkerConfigurationStore
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };
    private readonly string _directory;
    private readonly string _settingsPath;
    private readonly string _credentialPath;
    private readonly string _bootstrapCodePath;
    private readonly Action<string>? _faultInjector;

    public SceneIlluminationWorkerConfigurationStore(string pluginDataPath) : this(pluginDataPath, null) { }

    internal SceneIlluminationWorkerConfigurationStore(string pluginDataPath, Action<string>? faultInjector)
    {
        _faultInjector = faultInjector;
        _directory = Path.Combine(pluginDataPath, "OpenLightFX", "scene-illumination");
        Directory.CreateDirectory(_directory);
        RestrictDirectory(_directory);
        _settingsPath = Path.Combine(_directory, "worker-settings.json");
        _credentialPath = Path.Combine(_directory, "worker.credential");
        _bootstrapCodePath = Path.Combine(_directory, "pending-bootstrap.code");
    }

    public string GetOrCreatePluginId()
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (IsPluginId(settings.PluginId)) return settings.PluginId;
            settings.PluginId = Guid.NewGuid().ToString("N");
            SaveSettings(settings);
            return settings.PluginId;
        }
    }

    public SceneIlluminationWorkerPairingStatus GetStatus()
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (!IsPluginId(settings.PluginId))
            {
                settings.PluginId = Guid.NewGuid().ToString("N");
                SaveSettings(settings);
            }
            var paired = settings.State is "paired" or "revoking";
            var pending = settings.State is "pending" or "pending-revoking" or "canceling-pair";
            return new SceneIlluminationWorkerPairingStatus(
                SceneIlluminationWorkerHttpEndpoint.IsValid(settings.BaseUrl), settings.BaseUrl,
                settings.PluginId, paired, pending, pending ? settings.RequestId : null,
                pending ? settings.CredentialExpiresAt : null,
                paired || pending && settings.WorkerId.Length > 0 ? settings.WorkerId : null,
                paired || pending && settings.WorkerFingerprint.Length > 0 ? settings.WorkerFingerprint : null,
                paired || pending && settings.ProtocolVersion.Length > 0 ? settings.ProtocolVersion : null,
                settings.WorkerCredentialState, settings.State,
                pending && File.Exists(_bootstrapCodePath) && IsBootstrapCode(ReadSecret(_bootstrapCodePath)),
                settings.WorkerRevocationUnconfirmed, settings.PairingGeneration.Length == 0 ? null : settings.PairingGeneration);
        }
    }

    public void ConfigureBaseUrl(string baseUrl)
    {
        if (!SceneIlluminationWorkerHttpEndpoint.IsValid(baseUrl))
            throw new ArgumentException("Worker URL must be an HTTP loopback origin with no credentials, query, or fragment.", nameof(baseUrl));
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State != "none" && settings.BaseUrl != CanonicalBaseUrl(baseUrl))
                throw new InvalidOperationException("Finish or cancel the pending worker pairing, or revoke the paired worker, before changing its URL.");
            settings.BaseUrl = CanonicalBaseUrl(baseUrl);
            if (!IsPluginId(settings.PluginId)) settings.PluginId = Guid.NewGuid().ToString("N");
            SaveSettings(settings);
        }
    }

    public string RequirePairingBaseUrl()
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (!SceneIlluminationWorkerHttpEndpoint.IsValid(settings.BaseUrl))
                throw new InvalidOperationException("Configure the trusted loopback worker endpoint before pairing.");
            return settings.BaseUrl;
        }
    }

    public string RequirePluginId() => GetOrCreatePluginId();

    /// <summary>Persist credential, request id, stable plugin id, and endpoint before the first network send.</summary>
    public SceneIlluminationWorkerPairingReservation ReservePairing(string baseUrl, string requestId, string credential, string bootstrapCode)
    {
        if (!SceneIlluminationWorkerHttpEndpoint.IsValid(baseUrl) || !IsRequestId(requestId)
            || !IsCredential(credential) || !IsBootstrapCode(bootstrapCode))
            throw new ArgumentException("Pairing reservation is outside the pinned worker v2 contract.");
        var canonicalBaseUrl = CanonicalBaseUrl(baseUrl);
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State == "pending")
            {
                if (settings.BaseUrl != canonicalBaseUrl || settings.RequestId != requestId
                    || ReadSecret(_credentialPath) != credential)
                    throw new InvalidOperationException("A different pending pairing reservation already exists; cancel it before starting another.");
                var savedCode = File.Exists(_bootstrapCodePath) ? ReadSecret(_bootstrapCodePath) : "";
                if (savedCode.Length > 0 && !IsBootstrapCode(savedCode))
                    throw new InvalidDataException("Protected pending bootstrap code is invalid.");
                if (savedCode.Length == 0 || !string.Equals(savedCode, bootstrapCode, StringComparison.Ordinal))
                {
                    WriteSecret(_bootstrapCodePath, bootstrapCode);
                    savedCode = bootstrapCode;
                }
                return new SceneIlluminationWorkerPairingReservation(settings.BaseUrl, settings.PluginId, requestId, credential, savedCode);
            }
            if (settings.State != "none")
                throw new InvalidOperationException("Worker is already paired or revocation is pending.");
            if (!IsPluginId(settings.PluginId)) settings.PluginId = Guid.NewGuid().ToString("N");
            settings.BaseUrl = canonicalBaseUrl;
            settings.State = "pending";
            settings.RequestId = requestId;
            settings.WorkerId = "";
            settings.WorkerFingerprint = "";
            settings.ProtocolVersion = "";
            settings.WorkerCredentialState = "";
            settings.CredentialExpiresAt = null;
            settings.PairRequestAttempts = 0;
            settings.PairingGeneration = Guid.NewGuid().ToString("N");
            WriteSecret(_credentialPath, credential);
            WriteSecret(_bootstrapCodePath, bootstrapCode);
            SaveSettings(settings);
            Hit("pairing.after-reservation-commit");
            return new SceneIlluminationWorkerPairingReservation(settings.BaseUrl, settings.PluginId, requestId, credential, bootstrapCode);
        }
    }

    /// <summary>Persist each network attempt so a later 401 cannot erase an earlier ambiguous POST.</summary>
    public int BeginPairRequestAttempt(string requestId, string expectedBaseUrl)
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State != "pending" || settings.RequestId != requestId
                || settings.BaseUrl != CanonicalBaseUrl(expectedBaseUrl) || settings.WorkerId.Length > 0)
                throw new InvalidOperationException("Pair request no longer matches an unresolved local reservation.");
            if (settings.PairRequestAttempts >= 100)
                throw new InvalidOperationException("Pair request retry limit reached; cancel or reconcile the durable request.");
            settings.PairRequestAttempts = checked(settings.PairRequestAttempts + 1);
            SaveSettings(settings);
            return settings.PairRequestAttempts;
        }
    }

    /// <summary>Compare-and-save the worker identity against the endpoint/request reserved before POST.</summary>
    public void SavePendingPairIdentity(SceneIlluminationWorkerPairingResponse response, string expectedBaseUrl,
        string expectedPluginId, string expectedRequestId)
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State != "pending" || settings.BaseUrl != CanonicalBaseUrl(expectedBaseUrl)
                || settings.PluginId != expectedPluginId || settings.RequestId != expectedRequestId
                || response.PluginId != expectedPluginId || response.RequestId != expectedRequestId
                || response.ProtocolVersion != "2" || !IsWorkerId(response.WorkerId)
                || !IsDigest(response.WorkerFingerprint) || !FingerprintMatches(response.WorkerId, response.WorkerFingerprint)
                || response.CredentialState is not ("pending" or "confirmed" or "expired")
                || response.CredentialExpiresAt == default || !File.Exists(_credentialPath))
                throw new InvalidDataException("Worker pairing identity, endpoint, or durable request did not match the reserved state.");
            var credential = ReadSecret(_credentialPath);
            if (!IsCredential(credential)) throw new InvalidDataException("Reserved pairing credential is unavailable.");
            settings.WorkerId = response.WorkerId;
            settings.WorkerFingerprint = response.WorkerFingerprint;
            settings.ProtocolVersion = response.ProtocolVersion;
            settings.WorkerCredentialState = response.CredentialState;
            settings.CredentialExpiresAt = response.CredentialExpiresAt;
            SaveSettings(settings);
            DeleteSecret(_bootstrapCodePath);
        }
    }

    public SceneIlluminationWorkerCredentials? Load()
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State is not ("paired" or "revoking")) return null;
            return Credentials(settings);
        }
    }

    /// <summary>GPU operations are allowed only while pairing is fully confirmed and not revoking.</summary>
    public SceneIlluminationWorkerCredentials? LoadForGpuOperations()
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State != "paired") return null;
            return Credentials(settings);
        }
    }

    public SceneIlluminationWorkerCredentials? LoadPending()
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State is not ("pending" or "pending-revoking" or "canceling-pair")) return null;
            return Credentials(settings);
        }
    }

    /// <summary>Local confirmation is written only after the worker's idempotent /pair/confirm succeeds.</summary>
    public bool BeginConfirmation(string requestId, string expectedBaseUrl)
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State != "pending" || settings.RequestId != requestId
                || settings.BaseUrl != CanonicalBaseUrl(expectedBaseUrl) || settings.WorkerId.Length == 0
                || settings.WorkerCredentialState == "expired") return false;
            settings.WorkerCredentialState = "confirming";
            SaveSettings(settings);
            return true;
        }
    }

    public void MarkPendingPairExpired(string requestId, string expectedBaseUrl)
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State != "pending" || settings.RequestId != requestId
                || settings.BaseUrl != CanonicalBaseUrl(expectedBaseUrl)) return;
            settings.WorkerCredentialState = "expired";
            SaveSettings(settings);
        }
    }

    public bool MarkWorkerConfirmed(string requestId, string expectedBaseUrl)
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State != "pending" || settings.WorkerCredentialState is not ("confirming" or "confirmed")
                || settings.RequestId != requestId || settings.BaseUrl != CanonicalBaseUrl(expectedBaseUrl)) return false;
            settings.WorkerCredentialState = "confirmed";
            SaveSettings(settings);
            return true;
        }
    }

    public bool ConfirmPair(string requestId, string expectedBaseUrl, string workerId,
        string workerFingerprint, string protocolVersion, DateTimeOffset? now = null)
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            var currentTime = now ?? DateTimeOffset.UtcNow;
            if (settings.State != "pending" || settings.WorkerCredentialState != "confirmed"
                || settings.RequestId != requestId || settings.BaseUrl != CanonicalBaseUrl(expectedBaseUrl) || settings.WorkerId != workerId
                || settings.WorkerFingerprint != workerFingerprint || settings.ProtocolVersion != protocolVersion
                || protocolVersion != "2" || !IsDigest(workerFingerprint) || !FingerprintMatches(workerId, workerFingerprint)
                || settings.WorkerCredentialState == "expired"
                || settings.WorkerCredentialState != "confirmed" && settings.CredentialExpiresAt <= currentTime
                || !File.Exists(_credentialPath)) return false;
            if (!IsCredential(ReadSecret(_credentialPath))) return false;
            settings.State = "paired";
            settings.RequestId = "";
            settings.PairRequestAttempts = 0;
            settings.WorkerCredentialState = "";
            settings.CredentialExpiresAt = null;
            SaveSettings(settings);
            return true;
        }
    }

    public SceneIlluminationWorkerCredentials? BeginPairCancellation(string requestId, string? bootstrapCode = null)
    {
        if (!string.IsNullOrEmpty(bootstrapCode) && !IsBootstrapCode(bootstrapCode))
            throw new ArgumentException("Worker bootstrap code is outside the v2 bounds.", nameof(bootstrapCode));
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State is not ("pending" or "pending-revoking" or "canceling-pair")
                || settings.RequestId != requestId) return null;
            if (!string.IsNullOrEmpty(bootstrapCode)) WriteSecret(_bootstrapCodePath, bootstrapCode);
            if (settings.State != "canceling-pair")
            {
                settings.State = "canceling-pair";
                settings.WorkerCredentialState = "canceling";
                SaveSettings(settings);
            }
            return Credentials(settings);
        }
    }

    public void CompletePairCancellation(string requestId)
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State != "canceling-pair" || settings.RequestId != requestId)
                throw new InvalidOperationException("Pair cancellation no longer matches the durable local request.");
            settings.State = "none";
            ClearWorkerIdentity(settings);
            SaveSettings(settings);
            Hit("pair-cancellation.after-state-commit");
            DeleteSecret(_credentialPath);
            DeleteSecret(_bootstrapCodePath);
        }
    }

    public SceneIlluminationWorkerCredentials? BeginRevocation()
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State == "paired")
            {
                settings.State = "revoking";
                SaveSettings(settings);
            }
            else if (settings.State == "pending" && settings.WorkerCredentialState is "confirming" or "confirmed")
            {
                settings.State = "pending-revoking";
                SaveSettings(settings);
            }
            return settings.State is "revoking" or "pending-revoking" ? Credentials(settings) : null;
        }
    }

    /// <summary>Persist no-longer-usable state before deleting the bearer; retries remain possible until this commits.</summary>
    public void CompleteRevocation()
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            settings.State = "none";
            ClearWorkerIdentity(settings);
            SaveSettings(settings);
            Hit("revocation.after-state-commit");
            DeleteSecret(_credentialPath);
            DeleteSecret(_bootstrapCodePath);
        }
    }

    /// <summary>Pending credentials cannot access jobs; worker-side expiry makes local cancellation safe.</summary>
    public bool CancelPending(string requestId)
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State != "pending" || settings.WorkerCredentialState is "confirming" or "confirmed"
                || settings.RequestId != requestId) return false;
            settings.State = "none";
            ClearWorkerIdentity(settings);
            SaveSettings(settings);
            DeleteSecret(_credentialPath);
            DeleteSecret(_bootstrapCodePath);
            return true;
        }
    }

    public void RevokeLocal()
    {
        lock (Gate)
        {
            var settings = LoadSettings();
            if (settings.State is "paired" or "revoking" or "pending-revoking" or "canceling-pair")
                throw new InvalidOperationException("A potentially active worker credential cannot be deleted before worker revocation is confirmed.");
            if (settings.State == "pending")
            {
                settings.State = "none";
                ClearWorkerIdentity(settings);
                SaveSettings(settings);
            }
            DeleteSecret(_credentialPath);
            DeleteSecret(_bootstrapCodePath);
        }
    }

    /// <summary>Explicit local recovery only; this deliberately does not contact or revoke the worker.</summary>
    public void ForgetLocalPairing(bool explicitlyConfirmed)
    {
        if (!explicitlyConfirmed)
            throw new InvalidOperationException("Explicit administrator confirmation is required to forget local worker pairing state.");
        lock (Gate)
        {
            var settings = LoadSettings();
            settings.State = "none";
            settings.BaseUrl = "";
            settings.WorkerRevocationUnconfirmed = true;
            ClearWorkerIdentity(settings);
            SaveSettings(settings);
            Hit("local-forget.after-state-commit");
            DeleteSecret(_credentialPath);
            DeleteSecret(_bootstrapCodePath);
        }
    }

    private SceneIlluminationWorkerCredentials Credentials(WorkerSettings settings)
    {
        var token = ReadSecret(_credentialPath);
        if (!IsCredential(token)) throw new InvalidDataException("Worker pairing credential file is invalid or inaccessible.");
        return new SceneIlluminationWorkerCredentials(settings.BaseUrl, token)
        {
            PluginId = settings.PluginId, WorkerId = settings.WorkerId,
            WorkerFingerprint = settings.WorkerFingerprint, ProtocolVersion = settings.ProtocolVersion,
            PairingRequestId = settings.RequestId,
            PairingGeneration = settings.PairingGeneration,
            BootstrapCode = settings.State is "pending" or "pending-revoking" or "canceling-pair"
                && File.Exists(_bootstrapCodePath) ? ReadSecret(_bootstrapCodePath) : ""
        };
    }

    private WorkerSettings LoadSettings()
    {
        DeleteSecret(_credentialPath + ".tmp");
        DeleteSecret(_bootstrapCodePath + ".tmp");
        if (Directory.Exists(_settingsPath)) throw new InvalidDataException("Worker pairing settings path is not a regular settings file.");
        if (!File.Exists(_settingsPath))
        {
            DeleteSecret(_credentialPath); // A reservation is always durable before the worker is contacted.
            DeleteSecret(_bootstrapCodePath);
            DeleteSecret(_settingsPath + ".tmp");
            return new WorkerSettings();
        }
        if ((File.GetAttributes(_settingsPath) & FileAttributes.ReparsePoint) != 0 || new FileInfo(_settingsPath).LinkTarget != null)
            throw new UnauthorizedAccessException("Worker pairing settings must not be a symbolic link.");
        VerifySecretAccess(_settingsPath);
        WorkerSettings settings;
        try { settings = JsonSerializer.Deserialize<WorkerSettings>(File.ReadAllText(_settingsPath), Options) ?? throw new JsonException(); }
        catch (JsonException ex) { throw new InvalidDataException("Worker pairing settings are corrupt; refusing to regenerate the installation identity.", ex); }
        if (!IsPluginId(settings.PluginId) || settings.BaseUrl.Length > 0 && !SceneIlluminationWorkerHttpEndpoint.IsValid(settings.BaseUrl)
            || settings.State is not ("none" or "pending" or "pending-revoking" or "canceling-pair" or "paired" or "revoking")
            || settings.PairRequestAttempts is < 0 or > 100)
            throw new InvalidDataException("Worker pairing settings violate the pinned local identity contract.");
        if (settings.State == "none")
        {
            if (settings.RequestId.Length > 0 || settings.WorkerId.Length > 0 || settings.WorkerFingerprint.Length > 0
                || settings.ProtocolVersion.Length > 0 || settings.WorkerCredentialState.Length > 0
                || settings.CredentialExpiresAt != null || settings.PairRequestAttempts != 0 || settings.PairingGeneration.Length != 0)
                throw new InvalidDataException("Unpaired worker settings retain stale identity state.");
            DeleteSecret(_credentialPath); // Crash after state commit but before secret deletion is recoverable.
            DeleteSecret(_bootstrapCodePath);
            DeleteSecret(Path.Combine(_directory, "paired-worker.credential"));
            DeleteSecret(Path.Combine(_directory, "pending-worker.credential"));
            return settings;
        }
        if (settings.PairingGeneration.Length == 0)
        {
            // Upgrade an existing configured installation exactly once. Old durable jobs lack
            // this generation and therefore fail closed at job recovery instead of rebinding.
            settings.PairingGeneration = Guid.NewGuid().ToString("N");
            SaveSettings(settings);
        }
        if (!IsPairingGeneration(settings.PairingGeneration))
            throw new InvalidDataException("Worker pairing generation is invalid.");
        if (!File.Exists(_credentialPath) || !IsCredential(ReadSecret(_credentialPath)))
            throw new InvalidDataException("Worker pairing state exists without its protected bearer credential; failing closed.");
        if (settings.State is "pending" or "pending-revoking" or "canceling-pair")
        {
            if (!IsRequestId(settings.RequestId)) throw new InvalidDataException("Pending worker request identity is invalid.");
            var identityPresent = settings.WorkerId.Length > 0 || settings.WorkerFingerprint.Length > 0 || settings.ProtocolVersion.Length > 0;
            if (identityPresent && (!IsWorkerId(settings.WorkerId) || !IsDigest(settings.WorkerFingerprint)
                || !FingerprintMatches(settings.WorkerId, settings.WorkerFingerprint) || settings.ProtocolVersion != "2"
                || settings.WorkerCredentialState is not ("pending" or "confirming" or "confirmed" or "expired" or "canceling")
                || settings.CredentialExpiresAt == null))
                throw new InvalidDataException("Pending worker identity is incomplete or invalid.");
            if (!identityPresent && (settings.WorkerCredentialState.Length > 0 || settings.CredentialExpiresAt != null)
                && !(settings.State == "canceling-pair" && settings.WorkerCredentialState == "canceling" && settings.CredentialExpiresAt == null))
                throw new InvalidDataException("Pending worker response metadata has no verified identity.");
            if (settings.State == "pending-revoking" && settings.WorkerCredentialState is not ("confirming" or "confirmed"))
                throw new InvalidDataException("Pending revocation state is not backed by a possibly confirmed credential.");
            if (identityPresent) DeleteSecret(_bootstrapCodePath);
            if (identityPresent) DeleteSecret(_bootstrapCodePath);
        }
        else if (!IsWorkerId(settings.WorkerId) || !IsDigest(settings.WorkerFingerprint)
            || !FingerprintMatches(settings.WorkerId, settings.WorkerFingerprint) || settings.ProtocolVersion != "2"
            || settings.RequestId.Length > 0 || settings.CredentialExpiresAt != null || settings.WorkerCredentialState.Length > 0
            || settings.PairRequestAttempts != 0)
            throw new InvalidDataException("Confirmed worker pairing identity is invalid.");
        return settings;
    }

    private void SaveSettings(WorkerSettings settings)
    {
        Hit("settings.before-write");
        var temp = _settingsPath + ".tmp";
        DeleteSecret(temp);
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            RestrictFile(temp);
            JsonSerializer.Serialize(stream, settings, Options);
            stream.Flush(flushToDisk: true);
        }
        Hit("settings.before-replace");
        try { File.Move(temp, _settingsPath, true); }
        catch { DeleteSecret(temp); throw; }
        Hit("settings.after-replace");
        RestrictFile(_settingsPath);
        SceneIlluminationPlaybackFence.NotifyPairingChanged();
    }

    private static string CanonicalBaseUrl(string value) => new Uri(value.TrimEnd('/') + "/").GetLeftPart(UriPartial.Authority);

    private static void ClearWorkerIdentity(WorkerSettings settings)
    {
        settings.RequestId = "";
        settings.WorkerId = "";
        settings.WorkerFingerprint = "";
        settings.ProtocolVersion = "";
        settings.WorkerCredentialState = "";
        settings.CredentialExpiresAt = null;
        settings.PairRequestAttempts = 0;
        settings.PairingGeneration = "";
    }

    private void WriteSecret(string path, string value)
    {
        var temp = path + ".tmp";
        DeleteSecret(temp);
        Hit("secret.before-write");
        var bytes = System.Text.Encoding.UTF8.GetBytes(value + "\n");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                RestrictFile(temp);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, true);
            Hit("secret.after-replace");
            RestrictFile(path);
        }
        catch
        {
            DeleteSecret(temp);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void Hit(string boundary) => _faultInjector?.Invoke(boundary);

    private static void DeleteSecret(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
    }

    private static string ReadSecret(string path)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
            || new FileInfo(path).LinkTarget != null)
            throw new UnauthorizedAccessException("Worker credential file is missing or is a symbolic link.");
        VerifySecretAccess(path);
        return File.ReadAllText(path).Trim();
    }

    private static bool IsPluginId(string? value) => !string.IsNullOrEmpty(value) && value.Length <= 128
        && value[0] is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9'
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or ':' or '-');

    private static bool IsRequestId(string? value) => value is { Length: >= 16 and <= 128 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or ':' or '-');

    private static bool IsPairingGeneration(string? value) => value is { Length: 32 } && Guid.TryParseExact(value, "N", out _);

    private static bool IsCredential(string? value) => value is { Length: >= 40 and <= 128 }
        && value.StartsWith("olfxw_", StringComparison.Ordinal) && value.All(character => character is >= '!' and <= '~');

    private static bool IsBootstrapCode(string? value) => value is { Length: >= 8 and <= 64 }
        && value.All(character => char.IsAscii(character) && !char.IsControl(character));

    private static bool IsWorkerId(string? value) => !string.IsNullOrEmpty(value)
        && Guid.TryParse(value, out _) && !value.Any(char.IsControl);

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool FingerprintMatches(string workerId, string fingerprint) => IsDigest(fingerprint)
        && CryptographicOperations.FixedTimeEquals(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(workerId)), Convert.FromHexString(fingerprint));

    private static void RestrictDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return;
        }
        var sid = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("Current Windows identity has no SID.");
        var security = new DirectorySecurity();
        security.SetOwner(sid);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
        VerifyWindowsAcl(new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), sid);
    }

    private static void RestrictFile(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return;
        }
        var sid = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("Current Windows identity has no SID.");
        var security = new FileSecurity();
        security.SetOwner(sid);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
        VerifyWindowsAcl(new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), sid);
    }

    private static void VerifySecretAccess(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) != 0)
                throw new UnauthorizedAccessException("Worker credential file permissions are not private.");
            return;
        }
        var sid = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("Current Windows identity has no SID.");
        VerifyWindowsAcl(new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), sid);
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyWindowsAcl(FileSystemSecurity security, SecurityIdentifier currentSid)
    {
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (!security.AreAccessRulesProtected || owner == null || !owner.Equals(currentSid))
            throw new UnauthorizedAccessException("Worker secret storage ACL is not protected for the current Windows identity.");
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        var allowed = false;
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.IsInherited || !rule.IdentityReference.Equals(currentSid) || rule.AccessControlType != AccessControlType.Allow)
                throw new UnauthorizedAccessException("Worker secret storage ACL grants access outside the current Windows identity.");
            if ((rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl) allowed = true;
        }
        if (!allowed) throw new UnauthorizedAccessException("Worker secret storage ACL lacks current-user full control.");
    }

    private sealed class WorkerSettings
    {
        public string BaseUrl { get; set; } = "";
        public string PluginId { get; set; } = "";
        public string State { get; set; } = "none";
        public string RequestId { get; set; } = "";
        public string WorkerId { get; set; } = "";
        public string WorkerFingerprint { get; set; } = "";
        public string ProtocolVersion { get; set; } = "";
        public string WorkerCredentialState { get; set; } = "";
        public DateTimeOffset? CredentialExpiresAt { get; set; }
        public int PairRequestAttempts { get; set; }
        public string PairingGeneration { get; set; } = "";
        public bool WorkerRevocationUnconfirmed { get; set; }
    }
}

public static class SceneIlluminationWorkerHttpEndpoint
{
    public static bool IsValid(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
            && (uri.AbsolutePath == "/" || uri.AbsolutePath.Length == 0);
    }
}
