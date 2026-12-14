using System.Security.Cryptography;
using System.Text.Json;
using Licenta.Core.Auth;
using Licenta.Core.Logging;
using Licenta.Core.Security;
using Licenta.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Camera;

/// <summary>What the pages may know about the network camera of this station: never the password.</summary>
public sealed record NetworkCameraInfo(string Address, string? UserName, bool HasPassword);

/// <summary>
/// Everything needed to open the network camera, password included. Only the camera service asks
/// for it, right before it opens the stream.
/// </summary>
public sealed class NetworkCameraSettings
{
    public NetworkCameraSettings(NetworkCameraAddress address, string? userName, string? password)
    {
        Address = address ?? throw new ArgumentNullException(nameof(address));
        UserName = string.IsNullOrEmpty(userName) ? null : userName;
        Password = UserName is null || string.IsNullOrEmpty(password) ? null : password;
    }

    public NetworkCameraAddress Address { get; }

    public string? UserName { get; }

    public string? Password { get; }

    /// <summary>The address with the credentials in it; see <see cref="NetworkCameraAddress.ToConnectionAddress"/>.</summary>
    public string ToConnectionAddress() => Address.ToConnectionAddress(UserName, Password);

    /// <summary>Never the credentials: this text may end up in a log.</summary>
    public override string ToString() => Address.Text;
}

public enum NetworkCameraSaveStatus
{
    Saved,

    /// <summary>Not <c>rtsp://</c> or <c>rtsps://</c>, or malformed (see <see cref="NetworkCameraAddress.TryParse"/>).</summary>
    InvalidAddress,

    /// <summary>A password without a user name, or a value that is too long or has control characters.</summary>
    InvalidCredentials,

    /// <summary>The signed-in user is not an administrator.</summary>
    NotAuthorized,

    /// <summary>The file could not be written, or the system refused to protect it. Details are in the log.</summary>
    StorageFailed,
}

/// <summary>
/// The network camera of this station: one address with optional credentials, kept for the
/// Windows account that runs the application. Thread-safe.
/// </summary>
public interface INetworkCameraStore
{
    /// <summary>What is set, without the password; null when nothing is set or it cannot be read.</summary>
    Task<NetworkCameraInfo?> GetInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>What is set, with the password; null when nothing is set or it cannot be read. For the camera service only.</summary>
    Task<NetworkCameraSettings?> GetSettingsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the camera (administrators only). <paramref name="password"/>: null keeps the stored
    /// password, but only when the host, the port and the user name stay the same (otherwise the
    /// camera is stored without one); empty stores none; anything else is the new password.
    /// </summary>
    Task<NetworkCameraSaveStatus> SaveAsync(string address, string? userName, string? password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets the camera and its credentials (administrators only). Statuses: Saved (also when
    /// there was nothing to forget), NotAuthorized, StorageFailed.
    /// </summary>
    Task<NetworkCameraSaveStatus> RemoveAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Keeps the settings in one file below the data root, <c>station/network-camera.bin</c>: a small
/// JSON document, encrypted as a whole by <see cref="ISecretProtector"/>. A file that cannot be
/// read back (another Windows account, another computer, damaged) counts as "nothing set".
/// </summary>
/// <remarks>
/// The administrator check is made here, by the application: the file belongs to the Windows
/// account, not to the database, so whoever has that account can delete the file anyway. What
/// the check gives is that an operator cannot point the application at an address of their choice
/// from inside it.
/// </remarks>
internal sealed class NetworkCameraStore : INetworkCameraStore, IDisposable
{
    internal const string RelativePath = "station/network-camera.bin";

    /// <summary>Far above what the document can need; a larger file is not ours.</summary>
    internal const int MaxFileBytes = 16 * 1024;

    private const int FormatVersion = 1;

    private readonly IProjectStore _files;
    private readonly ISecretProtector _protector;
    private readonly ISessionContext _session;
    private readonly ILogger<NetworkCameraStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public NetworkCameraStore(IProjectStore files, ISecretProtector protector, ISessionContext session, ILogger<NetworkCameraStore> logger)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<NetworkCameraInfo?> GetInfoAsync(CancellationToken cancellationToken = default)
    {
        // The pages ask this at every visit: the password is not turned into a string for them.
        return await ReadLockedAsync(withPassword: false, cancellationToken).ConfigureAwait(false) is { } stored
            ? new NetworkCameraInfo(stored.Address.Text, stored.UserName, stored.HasPassword)
            : null;
    }

    public async Task<NetworkCameraSettings?> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        return await ReadLockedAsync(withPassword: true, cancellationToken).ConfigureAwait(false) is { } stored
            ? new NetworkCameraSettings(stored.Address, stored.UserName, stored.Password)
            : null;
    }

    private async Task<Stored?> ReadLockedAsync(bool withPassword, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadAsync(withPassword, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<NetworkCameraSaveStatus> SaveAsync(string address, string? userName, string? password, CancellationToken cancellationToken = default)
    {
        if (!_session.IsInRole(Role.Admin))
        {
            _logger.NetworkCameraNotAuthorized(nameof(SaveAsync));
            return NetworkCameraSaveStatus.NotAuthorized;
        }

        if (!NetworkCameraAddress.TryParse(address, out var parsed))
        {
            return NetworkCameraSaveStatus.InvalidAddress;
        }

        var user = string.IsNullOrWhiteSpace(userName) ? null : userName.Trim();
        if (!NetworkCameraAddress.AreValidCredentials(user, password))
        {
            return NetworkCameraSaveStatus.InvalidCredentials;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var kept = false;
            if (password is null && user is not null)
            {
                // The stored password goes only to the host it was given for, under the same name.
                var stored = await ReadAsync(withPassword: true, cancellationToken).ConfigureAwait(false);
                if (stored is { Password: not null }
                    && stored.Address.HasSameEndpoint(parsed)
                    && string.Equals(stored.UserName, user, StringComparison.Ordinal))
                {
                    password = stored.Password;
                    kept = true;
                }
            }

            var settings = new NetworkCameraSettings(parsed, user, password);
            if (!await WriteAsync(settings, cancellationToken).ConfigureAwait(false))
            {
                return NetworkCameraSaveStatus.StorageFailed;
            }

            _logger.NetworkCameraSaved(settings.UserName is not null, settings.Password is not null, kept);
            return NetworkCameraSaveStatus.Saved;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<NetworkCameraSaveStatus> RemoveAsync(CancellationToken cancellationToken = default)
    {
        if (!_session.IsInRole(Role.Admin))
        {
            _logger.NetworkCameraNotAuthorized(nameof(RemoveAsync));
            return NetworkCameraSaveStatus.NotAuthorized;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _files.Delete(RelativePath);
            _logger.NetworkCameraRemoved();
            return NetworkCameraSaveStatus.Saved;
        }
        catch (Exception ex) when (ex is StorageException or DataRootException)
        {
            _logger.NetworkCameraStorageFailed("delete", ex.GetType().Name);
            return NetworkCameraSaveStatus.StorageFailed;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<Stored?> ReadAsync(bool withPassword, CancellationToken cancellationToken)
    {
        byte[] blob;
        try
        {
            blob = await _files.ReadAsync(RelativePath, MaxFileBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StorageException or DataRootException)
        {
            // The usual case: nothing was ever set, so there is no file.
            return null;
        }

        var plain = _protector.Unprotect(blob);
        if (plain is null)
        {
            _logger.NetworkCameraUnreadable("not protected for this account");
            return null;
        }

        try
        {
            if (TryReadDocument(plain, withPassword) is { } stored)
            {
                return stored;
            }

            _logger.NetworkCameraUnreadable("unexpected content");
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// The document as this class writes it, or null for anything else. The document is read in
    /// place; the password becomes a string only when <paramref name="withPassword"/> asks for it,
    /// and only then is its content checked.
    /// </summary>
    private static Stored? TryReadDocument(byte[] plain, bool withPassword)
    {
        try
        {
            using var document = JsonDocument.Parse(plain.AsMemory());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number)
                || number != FormatVersion
                || !TryGetText(root, "address", out var addressText)
                || addressText is null
                || !TryGetText(root, "user", out var userName)
                || !NetworkCameraAddress.TryParse(addressText, out var address)
                || !string.Equals(address.Text, addressText, StringComparison.Ordinal))
            {
                return null;
            }

            var hasPassword = false;
            string? password = null;
            if (root.TryGetProperty("password", out var stored) && stored.ValueKind != JsonValueKind.Null)
            {
                if (stored.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                hasPassword = !stored.ValueEquals(ReadOnlySpan<char>.Empty);
                if (hasPassword && withPassword)
                {
                    password = stored.GetString();
                }
            }

            if (string.IsNullOrEmpty(userName))
            {
                userName = null;
            }

            if ((hasPassword && userName is null) || !NetworkCameraAddress.AreValidCredentials(userName, password))
            {
                return null;
            }

            return new Stored(address, userName, password, hasPassword);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>False when the property is there but is not a text; a missing or null one is a null text.</summary>
    private static bool TryGetText(JsonElement root, string name, out string? text)
    {
        text = null;
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        text = value.GetString();
        return true;
    }

    private async Task<bool> WriteAsync(NetworkCameraSettings settings, CancellationToken cancellationToken)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(new StoredCamera
        {
            Version = FormatVersion,
            Address = settings.Address.Text,
            UserName = settings.UserName,
            Password = settings.Password,
        });
        try
        {
            var blob = _protector.Protect(plain);

            // The old file goes first: the store accepts a name only when it is free. A failure in
            // between leaves no camera set, never half of one. From the delete on nothing is
            // cancelled, so a window that closes right now does not leave the station without
            // the camera it had.
            cancellationToken.ThrowIfCancellationRequested();
            _files.Delete(RelativePath);
            await _files.WriteNewAsync(RelativePath, blob, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is StorageException or DataRootException or CryptographicException)
        {
            _logger.NetworkCameraStorageFailed("write", ex.GetType().Name);
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>What a read found. <see cref="Password"/> is filled only when the read asked for it.</summary>
    private sealed record Stored(NetworkCameraAddress Address, string? UserName, string? Password, bool HasPassword);

    /// <summary>The document inside the protected file.</summary>
    private sealed class StoredCamera
    {
        [System.Text.Json.Serialization.JsonPropertyName("v")]
        public int Version { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("address")]
        public string? Address { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("user")]
        public string? UserName { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("password")]
        public string? Password { get; set; }
    }
}
