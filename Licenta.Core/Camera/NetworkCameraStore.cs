using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Licenta.Core.Auth;
using Licenta.Core.Logging;
using Licenta.Core.Security;
using Licenta.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Camera;

/// <summary>What the pages may know about one network camera of this station: never the password.</summary>
public sealed record NetworkCameraInfo(Guid Id, string Name, string Address, string? UserName, bool HasPassword);

/// <summary>
/// Everything needed to open one network camera, password included. Only the camera service asks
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

    /// <summary>The name is empty, longer than <see cref="NetworkCameraNames.MaxLength"/> or has control characters.</summary>
    InvalidName,

    /// <summary>Another camera of the station already has this name (case and surrounding spaces ignored).</summary>
    DuplicateName,

    /// <summary>The station already has <see cref="NetworkCameraStore.MaxCameras"/> cameras.</summary>
    TooMany,

    /// <summary>The camera to change is no longer stored (removed meanwhile).</summary>
    NotFound,

    /// <summary>Not <c>rtsp://</c> or <c>rtsps://</c>, or malformed (see <see cref="NetworkCameraAddress.TryParse"/>).</summary>
    InvalidAddress,

    /// <summary>A password without a user name, or a value that is too long or has control characters.</summary>
    InvalidCredentials,

    /// <summary>The signed-in user is not an administrator.</summary>
    NotAuthorized,

    /// <summary>The file could not be written, or the system refused to protect it. Details are in the log.</summary>
    StorageFailed,
}

/// <summary>The answer of <see cref="INetworkCameraStore.SaveAsync"/>; <see cref="Id"/> is the camera saved, when Saved.</summary>
public readonly record struct NetworkCameraSaveResult(NetworkCameraSaveStatus Status, Guid Id)
{
    public static NetworkCameraSaveResult Failed(NetworkCameraSaveStatus status) => new(status, Guid.Empty);
}

/// <summary>The rules for the name an administrator gives a network camera.</summary>
public static class NetworkCameraNames
{
    public const int MaxLength = 64;

    /// <summary>
    /// The name as it is stored: trimmed and in composed form. False for an empty name, a longer
    /// one, or one with control or invisible formatting characters.
    /// </summary>
    public static bool TryNormalize(string? name, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string text;
        try
        {
            text = name.Trim().Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Not valid Unicode (a lone surrogate).
            return false;
        }

        if (text.Length > MaxLength)
        {
            return false;
        }

        foreach (var c in text)
        {
            var category = char.GetUnicodeCategory(c);
            if (char.IsControl(c)
                || category is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                return false;
            }
        }

        normalized = text;
        return true;
    }

    /// <summary>Two names that a person would read as the same camera.</summary>
    public static bool AreSame(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The network cameras of this station: each with a name, an address and optional credentials,
/// kept for the Windows account that runs the application. Thread-safe.
/// </summary>
public interface INetworkCameraStore
{
    /// <summary>Every camera, without passwords, ordered by name; empty when nothing is set or it cannot be read.</summary>
    Task<IReadOnlyList<NetworkCameraInfo>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>One camera with its password; null when it is not set or cannot be read. For the camera service only.</summary>
    Task<NetworkCameraSettings?> GetSettingsAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a camera (<paramref name="id"/> null) or changes one (administrators only). The name is
    /// required and unique on the station. <paramref name="password"/>: null keeps the stored
    /// password of a changed camera, but only when the host, the port and the user name stay the
    /// same (otherwise the camera is stored without one); empty stores none; anything else is the
    /// new password.
    /// </summary>
    Task<NetworkCameraSaveResult> SaveAsync(Guid? id, string name, string address, string? userName, string? password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets one camera and its credentials (administrators only). Statuses: Saved (also when
    /// it was not there), NotAuthorized, StorageFailed.
    /// </summary>
    Task<NetworkCameraSaveStatus> RemoveAsync(Guid id, CancellationToken cancellationToken = default);
}

/// <summary>
/// Keeps every camera in one file below the data root, <c>station/network-camera.bin</c>: a small
/// JSON document, encrypted as a whole by <see cref="ISecretProtector"/>. A file that cannot be
/// read back (another Windows account, another computer, damaged) counts as "nothing set".
/// </summary>
/// <remarks>
/// <para>
/// The administrator check is made here, by the application: the file belongs to the Windows
/// account, not to the database, so whoever has that account can delete the file anyway. What
/// the check gives is that an operator cannot point the application at an address of their choice
/// from inside it.
/// </para>
/// <para>
/// A change rewrites the whole file. The new content is written completely under a second name
/// first, so a failure between removing the old file and writing the new one cannot lose the
/// cameras: the next read takes the second file.
/// </para>
/// <para>
/// The first version of the file held one camera without a name. It is read as one camera named
/// after its host, with a fixed identifier, and written in the current form at the next change.
/// </para>
/// </remarks>
internal sealed class NetworkCameraStore : INetworkCameraStore, IDisposable
{
    internal const string RelativePath = "station/network-camera.bin";

    /// <summary>The complete new content, written before the main file is replaced.</summary>
    internal const string PendingRelativePath = "station/network-camera.next.bin";

    /// <summary>The most cameras one station keeps.</summary>
    public const int MaxCameras = 16;

    /// <summary>Far above what <see cref="MaxCameras"/> cameras can need; a larger file is not ours.</summary>
    internal const int MaxFileBytes = 64 * 1024;

    /// <summary>The identifier given to the camera of a first-version file.</summary>
    internal static readonly Guid MigratedCameraId = new("6a3c2a8e-4b1f-4d7e-9c55-2f0f3b1d9e01");

    private const int FormatVersion = 2;
    private const int FirstFormatVersion = 1;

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

    public async Task<IReadOnlyList<NetworkCameraInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        // The pages ask this at every visit: no password is turned into a string for them.
        var stored = await ReadLockedAsync(PasswordsOf.None, cancellationToken).ConfigureAwait(false);
        return stored.Cameras
            .Select(static camera => new NetworkCameraInfo(camera.Id, camera.Name, camera.Address.Text, camera.UserName, camera.HasPassword))
            .OrderBy(static camera => camera.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static camera => camera.Name, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task<NetworkCameraSettings?> GetSettingsAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var stored = await ReadLockedAsync(PasswordsOf.One(id), cancellationToken).ConfigureAwait(false);
        return stored.Cameras.FirstOrDefault(camera => camera.Id == id) is { } found
            ? new NetworkCameraSettings(found.Address, found.UserName, found.Password)
            : null;
    }

    public async Task<NetworkCameraSaveResult> SaveAsync(
        Guid? id,
        string name,
        string address,
        string? userName,
        string? password,
        CancellationToken cancellationToken = default)
    {
        if (!_session.IsInRole(Role.Admin))
        {
            _logger.NetworkCameraNotAuthorized(nameof(SaveAsync));
            return NetworkCameraSaveResult.Failed(NetworkCameraSaveStatus.NotAuthorized);
        }

        if (!NetworkCameraNames.TryNormalize(name, out var cameraName))
        {
            return NetworkCameraSaveResult.Failed(NetworkCameraSaveStatus.InvalidName);
        }

        if (!NetworkCameraAddress.TryParse(address, out var parsed))
        {
            return NetworkCameraSaveResult.Failed(NetworkCameraSaveStatus.InvalidAddress);
        }

        var user = string.IsNullOrWhiteSpace(userName) ? null : userName.Trim();
        if (!NetworkCameraAddress.AreValidCredentials(user, password))
        {
            return NetworkCameraSaveResult.Failed(NetworkCameraSaveStatus.InvalidCredentials);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The whole file is written again, so every password is read. A file that is there but
            // cannot be read now (locked, disk error) is never replaced by a list without its cameras.
            var snapshot = await ReadAsync(PasswordsOf.All, cancellationToken).ConfigureAwait(false);
            if (snapshot.ReadFailed)
            {
                return NetworkCameraSaveResult.Failed(NetworkCameraSaveStatus.StorageFailed);
            }

            var cameras = snapshot.Cameras.ToList();
            var index = -1;
            if (id is { } existingId)
            {
                index = cameras.FindIndex(camera => camera.Id == existingId);
                if (index < 0)
                {
                    return NetworkCameraSaveResult.Failed(NetworkCameraSaveStatus.NotFound);
                }
            }
            else if (cameras.Count >= MaxCameras)
            {
                return NetworkCameraSaveResult.Failed(NetworkCameraSaveStatus.TooMany);
            }

            for (var i = 0; i < cameras.Count; i++)
            {
                if (i != index && NetworkCameraNames.AreSame(cameras[i].Name, cameraName))
                {
                    return NetworkCameraSaveResult.Failed(NetworkCameraSaveStatus.DuplicateName);
                }
            }

            var kept = false;
            if (password is null && user is not null && index >= 0)
            {
                // The stored password goes only to the host it was given for, under the same name.
                var stored = cameras[index];
                if (stored.Password is not null
                    && stored.Address.HasSameEndpoint(parsed)
                    && string.Equals(stored.UserName, user, StringComparison.Ordinal))
                {
                    password = stored.Password;
                    kept = true;
                }
            }

            var settings = new NetworkCameraSettings(parsed, user, password);
            var saved = new Stored(index >= 0 ? cameras[index].Id : Guid.NewGuid(), cameraName, settings.Address, settings.UserName, settings.Password, settings.Password is not null);
            if (index >= 0)
            {
                cameras[index] = saved;
            }
            else
            {
                cameras.Add(saved);
            }

            if (!await WriteAsync(cameras, snapshot.MainExists, cancellationToken).ConfigureAwait(false))
            {
                return NetworkCameraSaveResult.Failed(NetworkCameraSaveStatus.StorageFailed);
            }

            _logger.NetworkCameraSaved(index < 0, settings.UserName is not null, settings.Password is not null, kept, cameras.Count);
            return new NetworkCameraSaveResult(NetworkCameraSaveStatus.Saved, saved.Id);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<NetworkCameraSaveStatus> RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (!_session.IsInRole(Role.Admin))
        {
            _logger.NetworkCameraNotAuthorized(nameof(RemoveAsync));
            return NetworkCameraSaveStatus.NotAuthorized;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = await ReadAsync(PasswordsOf.All, cancellationToken).ConfigureAwait(false);
            if (snapshot.ReadFailed)
            {
                return NetworkCameraSaveStatus.StorageFailed;
            }

            var cameras = snapshot.Cameras.ToList();
            if (cameras.RemoveAll(camera => camera.Id == id) == 0)
            {
                // Already gone: removed from another window meanwhile.
                return NetworkCameraSaveStatus.Saved;
            }

            if (!await WriteAsync(cameras, snapshot.MainExists, cancellationToken).ConfigureAwait(false))
            {
                return NetworkCameraSaveStatus.StorageFailed;
            }

            _logger.NetworkCameraRemoved(cameras.Count);
            return NetworkCameraSaveStatus.Saved;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<Snapshot> ReadLockedAsync(PasswordsOf passwords, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadAsync(passwords, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The cameras stored. The main file first; the second one only when the main one is missing,
    /// which happens only when a write stopped between removing one and writing the other.
    /// </summary>
    private async Task<Snapshot> ReadAsync(PasswordsOf passwords, CancellationToken cancellationToken)
    {
        var (blob, mainState) = await TryReadBlobAsync(RelativePath, cancellationToken).ConfigureAwait(false);
        var mainExists = mainState != BlobState.Missing;
        if (mainState == BlobState.TooLarge)
        {
            _logger.NetworkCameraUnreadable("unexpected content");
            return new Snapshot([], MainExists: true, ReadFailed: false);
        }

        if (mainState == BlobState.Failed)
        {
            // There, but not readable now: neither "no camera" nor the older second file.
            _logger.NetworkCameraStorageFailed("read", nameof(StorageException));
            return new Snapshot([], MainExists: true, ReadFailed: true);
        }

        if (blob is null)
        {
            (blob, var pendingState) = await TryReadBlobAsync(PendingRelativePath, cancellationToken).ConfigureAwait(false);
            if (pendingState is BlobState.Failed or BlobState.TooLarge)
            {
                _logger.NetworkCameraStorageFailed("read", nameof(StorageException));
                return new Snapshot([], MainExists: false, ReadFailed: true);
            }
        }

        if (blob is null)
        {
            // The usual case: nothing was ever set, so there is no file.
            return new Snapshot([], mainExists, ReadFailed: false);
        }

        // From here on, a file that is not exactly what this class writes counts as no camera,
        // and the next save replaces it: there is nothing in it that could be kept.
        var plain = _protector.Unprotect(blob);
        if (plain is null)
        {
            _logger.NetworkCameraUnreadable("not protected for this account");
            return new Snapshot([], mainExists, ReadFailed: false);
        }

        try
        {
            if (TryReadDocument(plain, passwords) is { } stored)
            {
                return new Snapshot(stored, mainExists, ReadFailed: false);
            }

            _logger.NetworkCameraUnreadable("unexpected content");
            return new Snapshot([], mainExists, ReadFailed: false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// The bytes of the file; Missing when there is no such file, TooLarge when it is larger than
    /// any file this class writes, Failed when it is there but could not be read now.
    /// </summary>
    private async Task<(byte[]? Blob, BlobState State)> TryReadBlobAsync(string relativePath, CancellationToken cancellationToken)
    {
        try
        {
            return (await _files.ReadAsync(relativePath, MaxFileBytes, cancellationToken).ConfigureAwait(false), BlobState.Read);
        }
        catch (StorageException ex) when (ex.InnerException is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, BlobState.Missing);
        }
        catch (StorageException ex) when (ex.InnerException is null)
        {
            // The store's own refusal of a file over the limit: content, not a disk failure.
            return (null, BlobState.TooLarge);
        }
        catch (Exception ex) when (ex is StorageException or DataRootException)
        {
            return (null, BlobState.Failed);
        }
    }

    /// <summary>
    /// The document as this class writes it (or as its first version wrote it), or null for
    /// anything else. The document is read in place; a password becomes a string only when
    /// <paramref name="passwords"/> asks for it, and only then is its content checked.
    /// </summary>
    private static List<Stored>? TryReadDocument(byte[] plain, PasswordsOf passwords)
    {
        try
        {
            using var document = JsonDocument.Parse(plain.AsMemory());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number))
            {
                return null;
            }

            if (number == FirstFormatVersion)
            {
                // One camera, without identifier or name.
                return TryReadCamera(root, passwords, MigratedCameraId, name: null) is { } only ? [only] : null;
            }

            if (number != FormatVersion
                || !root.TryGetProperty("cameras", out var list)
                || list.ValueKind != JsonValueKind.Array
                || list.GetArrayLength() > MaxCameras)
            {
                return null;
            }

            var cameras = new List<Stored>(list.GetArrayLength());
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !TryGetText(item, "id", out var idText)
                    || !Guid.TryParseExact(idText, "D", out var id)
                    || id == Guid.Empty
                    || !TryGetText(item, "name", out var name)
                    || name is null
                    || TryReadCamera(item, passwords, id, name) is not { } camera
                    || cameras.Exists(other => other.Id == id || NetworkCameraNames.AreSame(other.Name, camera.Name)))
                {
                    return null;
                }

                cameras.Add(camera);
            }

            return cameras;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// One camera of the document; <paramref name="name"/> null names it after its host (first
    /// version). Null when anything in it is not what this class writes.
    /// </summary>
    private static Stored? TryReadCamera(JsonElement item, PasswordsOf passwords, Guid id, string? name)
    {
        if (!TryGetText(item, "address", out var addressText)
            || addressText is null
            || !TryGetText(item, "user", out var userName)
            || !NetworkCameraAddress.TryParse(addressText, out var address)
            || !string.Equals(address.Text, addressText, StringComparison.Ordinal))
        {
            return null;
        }

        string? cameraName;
        if (name is null)
        {
            // The host has no control or invisible characters, so only its length can be too much.
            var host = address.Host.Length > NetworkCameraNames.MaxLength ? address.Host[..NetworkCameraNames.MaxLength] : address.Host;
            if (!NetworkCameraNames.TryNormalize(host, out cameraName))
            {
                return null;
            }
        }
        else if (!NetworkCameraNames.TryNormalize(name, out var normalized) || !string.Equals(normalized, name, StringComparison.Ordinal))
        {
            return null;
        }
        else
        {
            cameraName = normalized;
        }

        var hasPassword = false;
        string? password = null;
        if (item.TryGetProperty("password", out var stored) && stored.ValueKind != JsonValueKind.Null)
        {
            if (stored.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            hasPassword = !stored.ValueEquals(ReadOnlySpan<char>.Empty);
            if (hasPassword)
            {
                // Checked at every read, so the list and a save always agree on what is stored
                // (the plain document is in memory anyway); kept only when the read asked for it.
                var text = stored.GetString();
                if (!NetworkCameraAddress.AreValidCredentials(string.IsNullOrEmpty(userName) ? null : userName, text))
                {
                    return null;
                }

                if (passwords.Includes(id))
                {
                    password = text;
                }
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

        return new Stored(id, cameraName, address, userName, password, hasPassword);
    }

    /// <summary>False when the property is there but is not a text; a missing or null one is a null text.</summary>
    private static bool TryGetText(JsonElement element, string name, out string? text)
    {
        text = null;
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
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

    /// <summary>
    /// Writes every camera. True when a read from now on gives the new content (it may then still
    /// be under the second name, which the next write puts back); false when the old one stays.
    /// </summary>
    private async Task<bool> WriteAsync(List<Stored> cameras, bool mainExists, CancellationToken cancellationToken)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(new StoredDocument
        {
            Version = FormatVersion,
            Cameras = cameras.ConvertAll(static camera => new StoredCamera
            {
                Id = camera.Id.ToString("D"),
                Name = camera.Name,
                Address = camera.Address.Text,
                UserName = camera.UserName,
                Password = camera.Password,
            }),
        });
        var visible = false;
        try
        {
            var blob = _protector.Protect(plain);

            // The store writes only free names, and a read takes the main file, or the second one
            // when the main one is missing. From here on nothing is cancelled, so a window that
            // closes right now does not leave the station between two versions.
            cancellationToken.ThrowIfCancellationRequested();
            if (mainExists)
            {
                // The complete content goes under the second name before the main file is removed.
                _files.Delete(PendingRelativePath);
                await _files.WriteNewAsync(PendingRelativePath, blob, CancellationToken.None).ConfigureAwait(false);
                _files.Delete(RelativePath);
                visible = true;
            }

            // Without a main file, the second one may be the only copy: it is removed only once
            // the main file holds the new content.
            await _files.WriteNewAsync(RelativePath, blob, CancellationToken.None).ConfigureAwait(false);
            visible = true;
            _files.Delete(PendingRelativePath);
            return true;
        }
        catch (Exception ex) when (ex is StorageException or DataRootException or CryptographicException)
        {
            _logger.NetworkCameraStorageFailed("write", ex.GetType().Name);
            return visible;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>Which passwords a read turns into strings.</summary>
    private readonly record struct PasswordsOf(bool Every, Guid Only)
    {
        public static PasswordsOf None => new(false, Guid.Empty);

        public static PasswordsOf All => new(true, Guid.Empty);

        public static PasswordsOf One(Guid id) => new(false, id);

        public bool Includes(Guid id) => Every || (Only != Guid.Empty && Only == id);
    }

    private enum BlobState
    {
        Read,
        Missing,
        TooLarge,
        Failed,
    }

    /// <summary>What a read found. <see cref="MainExists"/>: the main file is there (read or not).</summary>
    private sealed record Snapshot(IReadOnlyList<Stored> Cameras, bool MainExists, bool ReadFailed);

    /// <summary>One camera as read. <see cref="Password"/> is filled only when the read asked for it.</summary>
    private sealed record Stored(Guid Id, string Name, NetworkCameraAddress Address, string? UserName, string? Password, bool HasPassword);

    /// <summary>The document inside the protected file.</summary>
    private sealed class StoredDocument
    {
        [JsonPropertyName("v")]
        public int Version { get; set; }

        [JsonPropertyName("cameras")]
        public List<StoredCamera> Cameras { get; set; } = [];
    }

    private sealed class StoredCamera
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("address")]
        public string? Address { get; set; }

        [JsonPropertyName("user")]
        public string? UserName { get; set; }

        [JsonPropertyName("password")]
        public string? Password { get; set; }
    }
}
