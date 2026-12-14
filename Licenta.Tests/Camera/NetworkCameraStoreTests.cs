using System.Text;
using Licenta.Core.Auth;
using Licenta.Core.Camera;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Camera;

public sealed class NetworkCameraStoreTests : IDisposable
{
    private const string Address = "rtsp://192.168.1.50:8554/live";
    private const string Password = "Tr1cky-P@ss:word";

    private readonly FakeProjectStore _files = new();
    private readonly FakeSecretProtector _protector = new();
    private readonly FakeSessionContext _session = new(new AuthenticatedUser(1, "admin", Role.Admin));
    private readonly ListLoggerProvider _logs = new();
    private readonly NetworkCameraStore _store;

    public NetworkCameraStoreTests()
    {
        _store = new NetworkCameraStore(_files, _protector, _session, _logs.CreateLogger<NetworkCameraStore>());
    }

    public void Dispose()
    {
        _store.Dispose();
        _logs.Dispose();
    }

    private byte[] StoredFile => _files.Files[NetworkCameraStore.RelativePath];

    [Fact]
    public async Task Nothing_is_set_until_a_camera_is_saved()
    {
        Assert.Null(await _store.GetInfoAsync());
        Assert.Null(await _store.GetSettingsAsync());
        Assert.Empty(_files.Files);
    }

    [Fact]
    public async Task A_saved_camera_is_read_back_and_the_pages_never_get_the_password()
    {
        Assert.Equal(NetworkCameraSaveStatus.Saved, await _store.SaveAsync("  RTSP://192.168.1.50:8554/live ", " operator1 ", Password));

        var info = await _store.GetInfoAsync();
        Assert.Equal(new NetworkCameraInfo(Address, "operator1", HasPassword: true), info);

        var settings = await _store.GetSettingsAsync();
        Assert.NotNull(settings);
        Assert.Equal(Address, settings.Address.Text);
        Assert.Equal("operator1", settings.UserName);
        Assert.Equal(Password, settings.Password);
        Assert.Equal("rtsp://operator1:Tr1cky-P%40ss%3Aword@192.168.1.50:8554/live", settings.ToConnectionAddress());
        Assert.Equal(Address, settings.ToString());
    }

    [Fact]
    public async Task The_file_on_disk_holds_nothing_in_clear_and_the_log_holds_none_of_it()
    {
        await _store.SaveAsync(Address, "operator1", Password);

        var stored = StoredFile;
        foreach (var secret in new[] { Password, "operator1", "192.168.1.50", "rtsp" })
        {
            Assert.True(stored.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) < 0, $"'{secret}' is readable in the stored file.");
            Assert.True(stored.AsSpan().IndexOf(Encoding.Unicode.GetBytes(secret)) < 0, $"'{secret}' is readable in the stored file.");
        }

        Assert.Equal(1, _protector.Protected);
        Assert.True(_logs.Contains(8100));
        Assert.DoesNotContain(Password, _logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("operator1", _logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("192.168.1.50", _logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_camera_without_credentials_is_stored_without_them()
    {
        Assert.Equal(NetworkCameraSaveStatus.Saved, await _store.SaveAsync(Address, "   ", string.Empty));

        Assert.Equal(new NetworkCameraInfo(Address, null, HasPassword: false), await _store.GetInfoAsync());
        Assert.Equal(Address, (await _store.GetSettingsAsync())!.ToConnectionAddress());
    }

    [Theory]
    [InlineData("http://192.168.1.50/stream")]
    [InlineData("C:\\clip.mp4")]
    [InlineData("rtsp://user:secret@192.168.1.50/stream")]
    [InlineData("")]
    public async Task An_address_that_is_not_plain_rtsp_is_refused_and_nothing_is_written(string address)
    {
        Assert.Equal(NetworkCameraSaveStatus.InvalidAddress, await _store.SaveAsync(address, null, null));

        Assert.Empty(_files.Files);
        Assert.Equal(0, _files.Writes);
    }

    [Theory]
    [InlineData(null, "secret")]
    [InlineData("ad min", "secret")]
    [InlineData("admin", "se\ncret")]
    public async Task Credentials_that_cannot_be_used_are_refused_and_nothing_is_written(string? userName, string? password)
    {
        Assert.Equal(NetworkCameraSaveStatus.InvalidCredentials, await _store.SaveAsync(Address, userName, password));

        Assert.Empty(_files.Files);
    }

    [Theory]
    [InlineData(Role.Operator)]
    [InlineData(null)]
    public async Task Only_an_administrator_sets_or_removes_the_camera(Role? role)
    {
        await _store.SaveAsync(Address, "operator1", Password);
        var before = StoredFile;
        _session.CurrentUser = role is { } r ? new AuthenticatedUser(2, "someone", r) : null;

        Assert.Equal(NetworkCameraSaveStatus.NotAuthorized, await _store.SaveAsync("rtsp://evil.example/x", null, null));
        Assert.Equal(NetworkCameraSaveStatus.NotAuthorized, await _store.RemoveAsync());

        Assert.Same(before, StoredFile);
        Assert.True(_logs.Contains(8102));
        Assert.DoesNotContain("evil.example", _logs.AllText, StringComparison.Ordinal);

        // Reading stays open to everyone who is signed in or not: an operator inspects with it.
        Assert.Equal(Address, (await _store.GetInfoAsync())!.Address);
    }

    [Fact]
    public async Task The_stored_password_is_kept_for_the_same_endpoint_and_user_name()
    {
        await _store.SaveAsync(Address, "operator1", Password);

        // Another path on the same camera, password box left empty.
        Assert.Equal(NetworkCameraSaveStatus.Saved, await _store.SaveAsync("rtsp://192.168.1.50:8554/other", "operator1", null));

        var settings = await _store.GetSettingsAsync();
        Assert.Equal("rtsp://192.168.1.50:8554/other", settings!.Address.Text);
        Assert.Equal(Password, settings.Password);
    }

    [Theory]
    [InlineData("rtsp://192.168.1.51:8554/live", "operator1")]
    [InlineData("rtsp://192.168.1.50:554/live", "operator1")]
    [InlineData("rtsps://192.168.1.50:8554/live", "operator1")]
    [InlineData("rtsp://192.168.1.50:8554/live", "Operator1")]
    [InlineData("rtsp://192.168.1.50:8554/live", "other")]
    public async Task The_stored_password_never_goes_to_another_endpoint_or_user_name(string address, string userName)
    {
        await _store.SaveAsync(Address, "operator1", Password);

        Assert.Equal(NetworkCameraSaveStatus.Saved, await _store.SaveAsync(address, userName, null));

        var settings = await _store.GetSettingsAsync();
        Assert.Null(settings!.Password);
        Assert.False((await _store.GetInfoAsync())!.HasPassword);
        Assert.DoesNotContain("Tr1cky", settings.ToConnectionAddress(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_password_stores_none_and_a_new_one_replaces_the_old()
    {
        await _store.SaveAsync(Address, "operator1", Password);

        await _store.SaveAsync(Address, "operator1", "another one");
        Assert.Equal("another one", (await _store.GetSettingsAsync())!.Password);

        await _store.SaveAsync(Address, "operator1", string.Empty);
        Assert.Null((await _store.GetSettingsAsync())!.Password);
    }

    [Fact]
    public async Task Removing_the_user_name_removes_the_password_too()
    {
        await _store.SaveAsync(Address, "operator1", Password);

        Assert.Equal(NetworkCameraSaveStatus.Saved, await _store.SaveAsync(Address, null, null));

        Assert.Equal(new NetworkCameraInfo(Address, null, HasPassword: false), await _store.GetInfoAsync());
    }

    [Fact]
    public async Task Removing_forgets_the_camera_and_removing_nothing_is_not_an_error()
    {
        await _store.SaveAsync(Address, "operator1", Password);

        Assert.Equal(NetworkCameraSaveStatus.Saved, await _store.RemoveAsync());
        Assert.Null(await _store.GetInfoAsync());
        Assert.Empty(_files.Files);
        Assert.True(_logs.Contains(8101));

        Assert.Equal(NetworkCameraSaveStatus.Saved, await _store.RemoveAsync());
    }

    [Fact]
    public async Task A_file_protected_for_another_account_counts_as_nothing_set()
    {
        await _store.SaveAsync(Address, "operator1", Password);
        _protector.Account = 7;

        Assert.Null(await _store.GetInfoAsync());
        Assert.Null(await _store.GetSettingsAsync());
        Assert.True(_logs.Contains(8103));

        // And the password of that file is not carried into a new one.
        Assert.Equal(NetworkCameraSaveStatus.Saved, await _store.SaveAsync(Address, "operator1", null));
        Assert.Null((await _store.GetSettingsAsync())!.Password);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[1,2]")]
    [InlineData("{\"v\":2,\"address\":\"rtsp://192.168.1.50:554/a\"}")]
    [InlineData("{\"v\":1,\"address\":\"http://192.168.1.50/a\"}")]
    [InlineData("{\"v\":1,\"address\":\"C:\\\\clip.mp4\"}")]
    [InlineData("{\"v\":1,\"address\":\"rtsp://user:pw@192.168.1.50:554/a\"}")]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50/a\"}")]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\",\"password\":\"x\"}")]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\",\"user\":\"a b\"}")]
    [InlineData("{\"v\":1,\"address\":5}")]
    public async Task A_file_with_unexpected_content_counts_as_nothing_set(string content)
    {
        // Protected by the right account, so only the content decides.
        _files.Files[NetworkCameraStore.RelativePath] = _protector.Protect(Encoding.UTF8.GetBytes(content));

        Assert.Null(await _store.GetSettingsAsync());
        Assert.Null(await _store.GetInfoAsync());
    }

    [Fact]
    public async Task A_file_that_is_too_large_or_not_protected_counts_as_nothing_set()
    {
        _files.Files[NetworkCameraStore.RelativePath] = new byte[NetworkCameraStore.MaxFileBytes + 1];
        Assert.Null(await _store.GetInfoAsync());

        _files.Files[NetworkCameraStore.RelativePath] = Encoding.UTF8.GetBytes("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\"}");
        Assert.Null(await _store.GetInfoAsync());
    }

    [Fact]
    public async Task A_disk_that_refuses_the_write_is_reported_and_leaves_no_camera()
    {
        await _store.SaveAsync(Address, "operator1", Password);
        _files.FailWritesAfter = 0;

        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, await _store.SaveAsync("rtsp://192.168.1.51/a", null, null));

        Assert.Null(await _store.GetInfoAsync());
        Assert.True(_logs.Contains(8104));
        Assert.DoesNotContain("192.168.1.51", _logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_system_that_refuses_to_protect_is_reported_and_the_old_camera_stays()
    {
        await _store.SaveAsync(Address, "operator1", Password);
        _protector.FailProtect = true;

        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, await _store.SaveAsync("rtsp://192.168.1.51/a", null, null));

        Assert.Equal(Address, (await _store.GetInfoAsync())!.Address);
    }

    [Fact]
    public async Task A_disk_that_refuses_the_delete_is_reported()
    {
        await _store.SaveAsync(Address, "operator1", Password);
        _files.FailDeletes = true;

        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, await _store.RemoveAsync());
        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, await _store.SaveAsync(Address, null, null));
        Assert.Equal(Address, (await _store.GetInfoAsync())!.Address);
    }

    [Fact]
    public async Task Many_callers_at_once_leave_one_readable_camera()
    {
        var saves = Enumerable.Range(0, 40).Select(i => Task.Run(() => _store.SaveAsync($"rtsp://192.168.1.{i + 1}/a", "u", "p" + i)));
        var reads = Enumerable.Range(0, 40).Select(_ => Task.Run(() => _store.GetSettingsAsync()));

        var statuses = await Task.WhenAll(saves);
        await Task.WhenAll(reads);

        Assert.All(statuses, s => Assert.Equal(NetworkCameraSaveStatus.Saved, s));
        var settings = await _store.GetSettingsAsync();
        Assert.NotNull(settings);
        Assert.StartsWith("rtsp://192.168.1.", settings.Address.Text, StringComparison.Ordinal);
        Assert.Single(_files.Files);
    }

    [Fact]
    public async Task A_cancelled_call_changes_nothing()
    {
        await _store.SaveAsync(Address, "operator1", Password);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.SaveAsync("rtsp://192.168.1.51/a", null, null, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.GetInfoAsync(cancelled.Token));

        Assert.Equal(Address, (await _store.GetInfoAsync())!.Address);
    }

    [Fact]
    public void The_dependencies_are_required()
    {
        var logger = _logs.CreateLogger<NetworkCameraStore>();

        Assert.Throws<ArgumentNullException>(() => new NetworkCameraStore(null!, _protector, _session, logger));
        Assert.Throws<ArgumentNullException>(() => new NetworkCameraStore(_files, null!, _session, logger));
        Assert.Throws<ArgumentNullException>(() => new NetworkCameraStore(_files, _protector, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new NetworkCameraStore(_files, _protector, _session, null!));
        Assert.Throws<ArgumentNullException>(() => new NetworkCameraSettings(null!, null, null));
    }

    [Theory]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\",\"user\":\"u\",\"password\":5}")]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\",\"user\":5}")]
    [InlineData("{\"v\":\"1\",\"address\":\"rtsp://192.168.1.50:554/a\"}")]
    [InlineData("{\"v\":1.5,\"address\":\"rtsp://192.168.1.50:554/a\"}")]
    [InlineData("{\"v\":1,\"address\":null}")]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\"} trailing")]
    [InlineData("\"rtsp://192.168.1.50:554/a\"")]
    public async Task A_document_with_a_field_of_the_wrong_kind_counts_as_nothing_set(string content)
    {
        _files.Files[NetworkCameraStore.RelativePath] = _protector.Protect(Encoding.UTF8.GetBytes(content));

        Assert.Null(await _store.GetInfoAsync());
        Assert.Null(await _store.GetSettingsAsync());
    }

    [Theory]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\"}", null, false)]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\",\"user\":null,\"password\":null}", null, false)]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\",\"user\":\"\",\"password\":\"\"}", null, false)]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\",\"user\":\"u\",\"password\":\"\"}", "u", false)]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\",\"user\":\"u\",\"password\":\"p\\u0040ss\"}", "u", true)]
    [InlineData("{\"password\":\"p@ss\",\"extra\":[1],\"user\":\"u\",\"address\":\"rtsp://192.168.1.50:554/a\",\"v\":1}", "u", true)]
    public async Task A_document_this_class_could_have_written_is_read_the_same_for_the_pages_and_for_opening(string content, string? user, bool hasPassword)
    {
        _files.Files[NetworkCameraStore.RelativePath] = _protector.Protect(Encoding.UTF8.GetBytes(content));

        Assert.Equal(new NetworkCameraInfo("rtsp://192.168.1.50:554/a", user, hasPassword), await _store.GetInfoAsync());

        var settings = await _store.GetSettingsAsync();
        Assert.NotNull(settings);
        Assert.Equal(user, settings.UserName);
        Assert.Equal(hasPassword ? "p@ss" : null, settings.Password);
    }

    [Fact]
    public async Task A_stored_password_that_cannot_be_used_is_found_when_the_camera_is_opened()
    {
        // The pages are told only that a password exists; its content is read, and checked, only
        // for opening. Such a file cannot come from this class.
        var content = "{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\",\"user\":\"u\",\"password\":\"a\\nb\"}";
        _files.Files[NetworkCameraStore.RelativePath] = _protector.Protect(Encoding.UTF8.GetBytes(content));

        Assert.True((await _store.GetInfoAsync())!.HasPassword);
        Assert.Null(await _store.GetSettingsAsync());
    }

    [Fact]
    public async Task A_save_cancelled_before_the_old_file_is_touched_keeps_the_old_camera()
    {
        await _store.SaveAsync(Address, "operator1", Password);
        using var cancellation = new CancellationTokenSource();
        _protector.BeforeProtect = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.SaveAsync("rtsp://192.168.1.51/a", null, null, cancellation.Token));

        _protector.BeforeProtect = null;
        Assert.Equal(Address, (await _store.GetInfoAsync())!.Address);
        Assert.Equal(Password, (await _store.GetSettingsAsync())!.Password);
    }
}
