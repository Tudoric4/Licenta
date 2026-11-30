using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Licenta.Core.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Licenta.Core.Storage;

/// <summary>The data root cannot be used as it is. The message is safe to log; it is never shown to the user.</summary>
public sealed class DataRootException : Exception
{
    public DataRootException(string message)
        : base(message)
    {
    }

    public DataRootException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Creates the data root if needed and refuses one that another Windows account controls.</summary>
public interface IDataRootGuard
{
    /// <summary>
    /// The data root as the file system names it (links above it resolved). Throws
    /// <see cref="DataRootException"/> when the folder cannot be created or is not safe to use.
    /// The checks run once; later calls return the same answer.
    /// </summary>
    string EnsureReady();
}

/// <summary>
/// The data (images, masks, models) belongs to the Windows account that runs the application.
/// Before the first file is written, the root is created with explicit rights: only that
/// account, the administrators group and the system, nothing inherited from the parent folder.
/// A root that already exists is used only if it is a real folder, is owned by the current
/// account or by the administrators group, and gives no other account the right to change it.
/// Otherwise another account could plant files or links in it.
/// </summary>
internal sealed class DataRootGuard : IDataRootGuard, IDisposable
{
    private readonly string _configuredRoot;
    private readonly ILogger<DataRootGuard> _logger;
    private readonly Lazy<string> _ready;

    // Held open from the check until the application exits, so the folder that was checked
    // cannot be swapped for another one afterwards (Windows only).
    private Microsoft.Win32.SafeHandles.SafeFileHandle? _pin;

    public DataRootGuard(IOptions<StorageOptions> options, ILogger<DataRootGuard> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configuredRoot = options.Value.ResolveDataRoot();

        // A failure is cached too: the application does not start on a root it refused once.
        _ready = new Lazy<string>(Prepare, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string EnsureReady() => _ready.Value;

    public void Dispose()
    {
        _pin?.Dispose();
        _pin = null;
    }

    private string Prepare()
    {
        try
        {
            if (!Directory.Exists(_configuredRoot))
            {
                Create(_configuredRoot);
                _logger.DataRootCreated();
            }

            return OperatingSystem.IsWindows() ? PinAndVerifyOnWindows(_configuredRoot) : VerifyElsewhere(_configuredRoot);
        }
        catch (DataRootException ex)
        {
            _logger.DataRootRefused(ex.Message);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or InvalidOperationException)
        {
            _logger.DataRootRefused(ex.GetType().Name);
            throw new DataRootException("The data root could not be created or checked.", ex);
        }
    }

    private static void Create(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        if (OperatingSystem.IsWindows())
        {
            CreateOnWindows(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static string VerifyElsewhere(string path)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists)
        {
            throw new DataRootException("The data root does not exist.");
        }

        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new DataRootException("The data root is a link, not a folder.");
        }

        return SafeFile.CanonicalDirectory(path);
    }

    /// <summary>
    /// Opens the root first and checks it afterwards, through the open handle: what was checked
    /// is then exactly what stays in place, and what every later file access goes through.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private string PinAndVerifyOnWindows(string path)
    {
        var handle = SafeFile.PinDirectory(path);
        try
        {
            if ((File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
            {
                throw new DataRootException("The data root is a link, not a folder.");
            }

            // The handle was opened without following a link, so its path is the real location;
            // rights are read from there, not from a name that could lead elsewhere.
            var canonical = SafeFile.PathOf(handle);
            VerifyOnWindows(new DirectoryInfo(canonical));

            _pin = handle;
            return canonical;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CreateOnWindows(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new DataRootException("The current Windows account has no identifier.");

        const InheritanceFlags Children = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var security = new DirectorySecurity();

        // Protected: nothing is inherited from the parent folder.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        foreach (var account in new[]
                 {
                     user,
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                 })
        {
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, Children, PropagationFlags.None, AccessControlType.Allow));
        }

        // Created together with its rights, so the folder never exists with inherited ones.
        security.CreateDirectory(path);
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyOnWindows(DirectoryInfo info)
    {
        // Everything except looking: any other right, including the generic ones Windows turns
        // into real rights only when the folder is opened, lets an account add, replace or remove
        // things, or change who may.
        const FileSystemRights GenericRead = unchecked((FileSystemRights)0x80000000);
        const FileSystemRights GenericExecute = (FileSystemRights)0x20000000;
        const FileSystemRights LookOnly =
            FileSystemRights.ReadData
            | FileSystemRights.ReadExtendedAttributes
            | FileSystemRights.ReadAttributes
            | FileSystemRights.ReadPermissions
            | FileSystemRights.ExecuteFile
            | FileSystemRights.Synchronize
            | GenericRead
            | GenericExecute;

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new DataRootException("The current Windows account has no identifier.");

        var security = info.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsTrusted(owner, user, allowCreatorOwner: false))
        {
            throw new DataRootException("The data root is owned by another account.");
        }

        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow
                && (rule.FileSystemRights & ~LookOnly) != 0
                && !IsTrusted((SecurityIdentifier)rule.IdentityReference, user, allowCreatorOwner: true))
            {
                throw new DataRootException("The data root can be changed by another account.");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsTrusted(SecurityIdentifier account, SecurityIdentifier user, bool allowCreatorOwner) =>
        account.Equals(user)
        || account.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
        || account.IsWellKnown(WellKnownSidType.LocalSystemSid)

        // "Creator owner" stands for whoever creates an object below; only trusted accounts can.
        || (allowCreatorOwner && account.IsWellKnown(WellKnownSidType.CreatorOwnerSid));
}
