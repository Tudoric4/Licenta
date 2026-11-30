using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Licenta.Core.Storage;
using Licenta.Tests.Fakes;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Storage;

public sealed class DataRootGuardTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly ListLoggerProvider _logs = new();

    private readonly List<DataRootGuard> _guards = [];

    public void Dispose()
    {
        // A guard keeps its root open so that it cannot be replaced; the folder can go only after it.
        foreach (var guard in _guards)
        {
            guard.Dispose();
        }

        _logs.Dispose();
        _temp.Dispose();
    }

    private DataRootGuard Guard(string root)
    {
        var guard = new DataRootGuard(Options.Create(new StorageOptions { DataRoot = root }), _logs.CreateLogger<DataRootGuard>());
        _guards.Add(guard);
        return guard;
    }

    private static string WithoutPrefix(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    // ----- creation -----

    [Fact]
    public void A_missing_root_is_created_with_its_parents_and_returned_as_the_file_system_names_it()
    {
        var root = _temp.Combine("a", "b", "data");

        var ready = Guard(root).EnsureReady();

        Assert.True(Directory.Exists(root));
        Assert.Equal(root, WithoutPrefix(ready), ignoreCase: true);
        Assert.False(_logs.Entries.IsEmpty);
    }

    [Fact]
    public void The_answer_is_computed_once_and_returned_again()
    {
        var guard = Guard(_temp.Combine("data"));

        var first = guard.EnsureReady();
        var second = guard.EnsureReady();

        Assert.Equal(first, second);
    }

    /// <summary>
    /// Review finding: the root was checked once and then trusted by name, so a folder put in its
    /// place later was used without question. The checked folder is now held open.
    /// </summary>
    [WindowsFact]
    public void The_checked_root_cannot_be_moved_deleted_or_replaced_while_the_guard_lives()
    {
        var root = _temp.Combine("held", "data");
        var guard = Guard(root);
        guard.EnsureReady();

        Assert.ThrowsAny<IOException>(() => Directory.Move(root, _temp.Combine("held", "elsewhere")));
        Assert.ThrowsAny<IOException>(() => Directory.Delete(root));

        // The folder above it cannot be renamed either, which would move the root with it.
        Assert.ThrowsAny<IOException>(() => Directory.Move(_temp.Combine("held"), _temp.Combine("moved")));
        Assert.True(Directory.Exists(root));

        guard.Dispose();
        Directory.Move(root, _temp.Combine("held", "elsewhere"));
        Assert.False(Directory.Exists(root));
    }

    /// <summary>
    /// Review finding: a rule that grants only a "generic" right (which Windows turns into real
    /// rights when the folder is opened) was not seen as a right to change the folder.
    /// </summary>
    [WindowsTheory]
    [InlineData("(OI)(CI)(IO)(GA)")]
    [InlineData("(OI)(CI)(IO)(GW)")]
    [InlineData("(OI)(CI)(GA)")]
    public void A_root_that_gives_another_account_a_generic_right_to_change_it_is_refused(string rights)
    {
        var root = _temp.Combine("generic");
        Directory.CreateDirectory(root);
        Icacls(root, "/grant", "*S-1-1-0:" + rights);

        Assert.Throws<DataRootException>(() => Guard(root).EnsureReady());
    }

    [WindowsFact]
    public void A_root_that_only_lets_another_account_look_is_accepted()
    {
        var root = _temp.Combine("readable");
        Directory.CreateDirectory(root);
        Icacls(root, "/grant", "*S-1-1-0:(OI)(CI)(RX)");

        Guard(root).EnsureReady();
    }

    private static void Icacls(params string[] arguments)
    {
        var info = new System.Diagnostics.ProcessStartInfo("icacls.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(info)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public void An_existing_ordinary_folder_under_the_temp_directory_is_accepted()
    {
        // The temp folder lives in the user profile, which only that user, the system and the
        // administrators can change; a folder created there inherits exactly those rights, so the
        // guard accepts it. (A temp folder shared with other accounts would be refused: that is the point.)
        var root = _temp.Combine("existing");
        Directory.CreateDirectory(root);

        var ready = Guard(root).EnsureReady();

        Assert.Equal(root, WithoutPrefix(ready), ignoreCase: true);
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void A_created_root_has_a_protected_acl_with_rules_only_for_the_user_the_system_and_the_administrators()
    {
        var root = _temp.Combine("data");

        Guard(root).EnsureReady();

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var security = new DirectoryInfo(root).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected, "The root must not inherit rights from its parent.");
        Assert.Equal(user, security.GetOwner(typeof(SecurityIdentifier)));

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        Assert.All(rules, r => Assert.False(r.IsInherited));
        Assert.All(rules, r => Assert.Equal(AccessControlType.Allow, r.AccessControlType));
        Assert.All(rules, r => Assert.Equal(FileSystemRights.FullControl, r.FileSystemRights));
        Assert.All(rules, r => Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, r.InheritanceFlags));

        var identities = rules.Select(r => (SecurityIdentifier)r.IdentityReference).ToHashSet();
        Assert.Equal(
            new HashSet<SecurityIdentifier>
            {
                user,
                new(WellKnownSidType.LocalSystemSid, null),
                new(WellKnownSidType.BuiltinAdministratorsSid, null),
            },
            identities);
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void A_file_created_inside_the_root_inherits_only_those_rights()
    {
        var root = _temp.Combine("data");
        var ready = Guard(root).EnsureReady();

        var file = Path.Combine(WithoutPrefix(ready), "f.txt");
        File.WriteAllText(file, "x");

        using var identity = WindowsIdentity.GetCurrent();
        var known = new HashSet<SecurityIdentifier>
        {
            identity.User!,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
        };
        var rules = new FileInfo(file).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        Assert.All(rules, r => Assert.Contains((SecurityIdentifier)r.IdentityReference, known));
    }

    // ----- refusal -----

    [WindowsTheory]
    [SupportedOSPlatform("windows")]
    [InlineData(WellKnownSidType.WorldSid, FileSystemRights.Write)]
    [InlineData(WellKnownSidType.WorldSid, FileSystemRights.Modify)]
    [InlineData(WellKnownSidType.WorldSid, FileSystemRights.FullControl)]
    [InlineData(WellKnownSidType.BuiltinUsersSid, FileSystemRights.WriteData)]
    [InlineData(WellKnownSidType.BuiltinUsersSid, FileSystemRights.AppendData)]
    [InlineData(WellKnownSidType.BuiltinUsersSid, FileSystemRights.Delete)]
    [InlineData(WellKnownSidType.BuiltinUsersSid, FileSystemRights.DeleteSubdirectoriesAndFiles)]
    [InlineData(WellKnownSidType.BuiltinUsersSid, FileSystemRights.ChangePermissions)]
    [InlineData(WellKnownSidType.BuiltinUsersSid, FileSystemRights.TakeOwnership)]
    [InlineData(WellKnownSidType.AuthenticatedUserSid, FileSystemRights.Modify)]
    public void An_existing_root_that_another_account_may_change_is_refused(WellKnownSidType account, FileSystemRights rights)
    {
        var root = _temp.Combine("shared");
        Directory.CreateDirectory(root);
        var directory = new DirectoryInfo(root);
        var security = directory.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(account, null), rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);

        var guard = Guard(root);

        var ex = Assert.Throws<DataRootException>(() => guard.EnsureReady());
        Assert.DoesNotContain(_temp.Path, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("licenta-test", ex.Message, StringComparison.Ordinal);
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void Read_only_rights_for_other_accounts_do_not_make_a_root_unsafe()
    {
        var root = _temp.Combine("readable");
        Directory.CreateDirectory(root);
        var directory = new DirectoryInfo(root);
        var security = directory.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        directory.SetAccessControl(security);

        Guard(root).EnsureReady();
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void A_refusal_is_remembered_and_the_checks_do_not_run_again()
    {
        var root = _temp.Combine("shared");
        Directory.CreateDirectory(root);
        var directory = new DirectoryInfo(root);
        var security = directory.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
        var guard = Guard(root);

        var first = Assert.Throws<DataRootException>(() => guard.EnsureReady());
        var logged = _logs.Entries.Count;
        Assert.True(logged > 0);

        // Fixing the folder afterwards does not help: the application does not start on a root it refused once.
        security = directory.GetAccessControl();
        security.RemoveAccessRuleAll(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        directory.SetAccessControl(security);
        var second = Assert.Throws<DataRootException>(() => guard.EnsureReady());

        Assert.Same(first, second);
        Assert.Equal(logged, _logs.Entries.Count);
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void A_root_that_is_a_junction_is_refused()
    {
        using var target = new TempDirectory();
        var root = _temp.Combine("link");
        Links.Junction(root, target.Path);

        var ex = Assert.Throws<DataRootException>(() => Guard(root).EnsureReady());

        Assert.DoesNotContain(_temp.Path, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(target.Path, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFileSystemEntries(target.Path));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void A_junction_above_the_root_is_resolved_and_the_real_folder_is_returned()
    {
        using var real = new TempDirectory();
        var link = _temp.Combine("link");
        Links.Junction(link, real.Path);

        var guard = Guard(Path.Combine(link, "data"));
        var ready = guard.EnsureReady();

        Assert.True(Directory.Exists(Path.Combine(real.Path, "data")));
        Assert.Equal(Path.Combine(real.Path, "data"), WithoutPrefix(ready), ignoreCase: true);

        // The guard holds the root open; it must let go before the folder it lives in is removed.
        guard.Dispose();
    }

    [Fact]
    public void A_root_that_cannot_be_created_is_a_data_root_error_without_the_path()
    {
        var blocker = _temp.Combine("a-file");
        File.WriteAllText(blocker, "x");

        var ex = Assert.Throws<DataRootException>(() => Guard(Path.Combine(blocker, "data")).EnsureReady());

        Assert.DoesNotContain("a-file", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_temp.Path, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(ex.InnerException);
    }

    [Fact]
    public void A_root_that_is_an_existing_file_is_refused_without_the_path()
    {
        var file = _temp.Combine("data");
        File.WriteAllText(file, "x");

        var ex = Assert.Throws<DataRootException>(() => Guard(file).EnsureReady());

        Assert.DoesNotContain(_temp.Path, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_failure_is_remembered_for_a_root_that_cannot_be_created()
    {
        var blocker = _temp.Combine("a-file");
        File.WriteAllText(blocker, "x");
        var guard = Guard(Path.Combine(blocker, "data"));

        var first = Assert.Throws<DataRootException>(() => guard.EnsureReady());
        File.Delete(blocker);
        var second = Assert.Throws<DataRootException>(() => guard.EnsureReady());

        Assert.Same(first, second);
    }

    [Fact]
    public void On_other_systems_a_created_root_is_private_to_its_owner()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = _temp.Combine("data");

        Guard(root).EnsureReady();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(root));
    }

    // ----- construction -----

    [Fact]
    public void Constructing_the_guard_touches_nothing_on_disk()
    {
        var root = _temp.Combine("not", "yet");

        _ = Guard(root);

        Assert.False(Directory.Exists(_temp.Combine("not")));
    }

    [Fact]
    public void Null_arguments_are_refused()
    {
        Assert.Throws<ArgumentNullException>(() => new DataRootGuard(null!, _logs.CreateLogger<DataRootGuard>()));
        Assert.Throws<ArgumentNullException>(() => new DataRootGuard(Options.Create(new StorageOptions()), null!));
    }

    [Fact]
    public void The_data_root_exception_keeps_its_message_and_inner_exception()
    {
        var inner = new IOException("inner");

        Assert.Equal("m", new DataRootException("m").Message);
        Assert.Same(inner, new DataRootException("m", inner).InnerException);
    }
}

public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows only.";
        }
    }
}
