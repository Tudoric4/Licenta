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

    /// <summary>Adds a camera that must be stored, and returns its identifier.</summary>
    private async Task<Guid> AddAsync(string name, string address = Address, string? userName = "operator1", string? password = Password)
    {
        var result = await _store.SaveAsync(null, name, address, userName, password);
        Assert.Equal(NetworkCameraSaveStatus.Saved, result.Status);
        Assert.NotEqual(Guid.Empty, result.Id);
        return result.Id;
    }

    private async Task<NetworkCameraInfo> OnlyAsync() => Assert.Single(await _store.ListAsync());

    private void StoreDocument(string json, string path = NetworkCameraStore.RelativePath) =>
        _files.Files[path] = _protector.Protect(Encoding.UTF8.GetBytes(json));

    [Fact]
    public async Task Nothing_is_set_until_a_camera_is_saved()
    {
        Assert.Empty(await _store.ListAsync());
        Assert.Null(await _store.GetSettingsAsync(Guid.NewGuid()));
        Assert.Empty(_files.Files);
    }

    [Fact]
    public async Task A_saved_camera_is_read_back_and_the_pages_never_get_the_password()
    {
        var result = await _store.SaveAsync(null, "  Line 1  ", "  RTSP://192.168.1.50:8554/live ", " operator1 ", Password);
        Assert.Equal(NetworkCameraSaveStatus.Saved, result.Status);

        Assert.Equal(new NetworkCameraInfo(result.Id, "Line 1", Address, "operator1", HasPassword: true), await OnlyAsync());

        var settings = await _store.GetSettingsAsync(result.Id);
        Assert.NotNull(settings);
        Assert.Equal(Address, settings.Address.Text);
        Assert.Equal("operator1", settings.UserName);
        Assert.Equal(Password, settings.Password);
        Assert.Equal("rtsp://operator1:Tr1cky-P%40ss%3Aword@192.168.1.50:8554/live", settings.ToConnectionAddress());
        Assert.Equal(Address, settings.ToString());
    }

    [Fact]
    public async Task Several_cameras_are_kept_each_with_its_own_credentials_and_listed_by_name()
    {
        var b = await AddAsync("b line", "rtsp://10.0.0.2:554/b", "user-b", "pass-b");
        var a = await AddAsync("A line", "rtsp://10.0.0.1:554/a", null, null);
        var c = await AddAsync("C line", "rtsp://10.0.0.3:554/c", "user-c", "pass-c");

        var list = await _store.ListAsync();
        Assert.Equal(["A line", "b line", "C line"], list.Select(camera => camera.Name));
        Assert.Equal([a, b, c], list.Select(camera => camera.Id));

        Assert.Equal("pass-b", (await _store.GetSettingsAsync(b))!.Password);
        Assert.Null((await _store.GetSettingsAsync(a))!.Password);
        Assert.Equal("rtsp://user-c:pass-c@10.0.0.3:554/c", (await _store.GetSettingsAsync(c))!.ToConnectionAddress());
        Assert.Null(await _store.GetSettingsAsync(Guid.NewGuid()));

        // One file for all of them; nothing of the second name is left.
        Assert.Equal([NetworkCameraStore.RelativePath], _files.Files.Keys);
    }

    [Fact]
    public async Task The_file_on_disk_holds_nothing_in_clear_and_the_log_holds_none_of_it()
    {
        await AddAsync("Secret line");

        var stored = StoredFile;
        foreach (var secret in new[] { Password, "operator1", "192.168.1.50", "rtsp", "Secret line" })
        {
            Assert.True(stored.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) < 0, $"'{secret}' is readable in the stored file.");
            Assert.True(stored.AsSpan().IndexOf(Encoding.Unicode.GetBytes(secret)) < 0, $"'{secret}' is readable in the stored file.");
        }

        Assert.True(_logs.Contains(8100));
        foreach (var secret in new[] { Password, "operator1", "192.168.1.50", "Secret line" })
        {
            Assert.DoesNotContain(secret, _logs.AllText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_camera_without_credentials_is_stored_without_them()
    {
        var id = await AddAsync("Line 1", Address, "   ", string.Empty);

        Assert.Equal(new NetworkCameraInfo(id, "Line 1", Address, null, HasPassword: false), await OnlyAsync());
        Assert.Equal(Address, (await _store.GetSettingsAsync(id))!.ToConnectionAddress());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Line\n1")]
    [InlineData("Line\t1")]
    [InlineData("Line\u200b1")]
    [InlineData("Line\u20281")]
    public async Task A_camera_without_a_usable_name_is_refused_and_nothing_is_written(string name)
    {
        Assert.Equal(NetworkCameraSaveStatus.InvalidName, (await _store.SaveAsync(null, name, Address, null, null)).Status);

        Assert.Empty(_files.Files);
        Assert.Equal(0, _files.Writes);
    }

    [Fact]
    public async Task A_name_with_a_broken_character_is_refused()
    {
        // Built here: theory data would replace the lone half of the pair on its way to the test.
        var name = "Line " + '\ud800';

        Assert.Equal(NetworkCameraSaveStatus.InvalidName, (await _store.SaveAsync(null, name, Address, null, null)).Status);
        Assert.Empty(_files.Files);
    }

    [Fact]
    public async Task A_name_has_at_most_64_characters_and_any_language()
    {
        Assert.Equal(NetworkCameraSaveStatus.InvalidName, (await _store.SaveAsync(null, new string('x', NetworkCameraNames.MaxLength + 1), Address, null, null)).Status);

        await AddAsync(new string('x', NetworkCameraNames.MaxLength));
        await AddAsync("Linia 2 – capăt bandă", "rtsp://10.0.0.2/a");
        Assert.Contains(await _store.ListAsync(), camera => camera.Name == "Linia 2 – capăt bandă");
    }

    [Fact]
    public async Task Two_cameras_cannot_share_a_name_whatever_the_case()
    {
        var first = await AddAsync("Line 1");

        Assert.Equal(NetworkCameraSaveStatus.DuplicateName, (await _store.SaveAsync(null, " LINE 1 ", "rtsp://10.0.0.2/a", null, null)).Status);

        var second = await AddAsync("Line 2", "rtsp://10.0.0.2/a");
        Assert.Equal(NetworkCameraSaveStatus.DuplicateName, (await _store.SaveAsync(second, "line 1", "rtsp://10.0.0.2/a", null, null)).Status);

        // A camera keeps its own name, also written differently.
        Assert.Equal(NetworkCameraSaveStatus.Saved, (await _store.SaveAsync(first, "LINE 1", Address, "operator1", null)).Status);
        Assert.Equal(2, (await _store.ListAsync()).Count);
    }

    [Fact]
    public async Task A_station_keeps_at_most_16_cameras()
    {
        for (var i = 0; i < NetworkCameraStore.MaxCameras; i++)
        {
            await AddAsync($"Camera {i}", $"rtsp://10.0.0.{i + 1}/a", "user", new string('p', 128));
        }

        Assert.Equal(NetworkCameraSaveStatus.TooMany, (await _store.SaveAsync(null, "One more", Address, null, null)).Status);
        Assert.Equal(NetworkCameraStore.MaxCameras, (await _store.ListAsync()).Count);

        // A full station can still change a camera, and the file is far below its limit.
        var any = (await _store.ListAsync())[3];
        Assert.Equal(NetworkCameraSaveStatus.Saved, (await _store.SaveAsync(any.Id, "Renamed", any.Address, "user", null)).Status);
        Assert.True(StoredFile.Length < NetworkCameraStore.MaxFileBytes / 2);
    }

    [Fact]
    public async Task Changing_a_camera_keeps_its_identifier_and_leaves_the_others_alone()
    {
        var first = await AddAsync("Line 1");
        var second = await AddAsync("Line 2", "rtsp://10.0.0.2:554/b", "user-b", "pass-b");

        var result = await _store.SaveAsync(first, "Line 1 renamed", "rtsp://192.168.1.50:8554/other", "operator1", null);

        Assert.Equal(new NetworkCameraSaveResult(NetworkCameraSaveStatus.Saved, first), result);
        var list = await _store.ListAsync();
        Assert.Equal(["Line 1 renamed", "Line 2"], list.Select(camera => camera.Name));
        Assert.Equal("pass-b", (await _store.GetSettingsAsync(second))!.Password);
        Assert.Equal(Password, (await _store.GetSettingsAsync(first))!.Password);
    }

    [Fact]
    public async Task Changing_a_camera_that_was_removed_meanwhile_is_refused()
    {
        var id = await AddAsync("Line 1");
        await _store.RemoveAsync(id);

        Assert.Equal(NetworkCameraSaveStatus.NotFound, (await _store.SaveAsync(id, "Line 1", Address, null, null)).Status);
        Assert.Empty(await _store.ListAsync());
    }

    [Theory]
    [InlineData("http://192.168.1.50/stream")]
    [InlineData("C:\\clip.mp4")]
    [InlineData("rtsp://user:secret@192.168.1.50/stream")]
    [InlineData("")]
    public async Task An_address_that_is_not_plain_rtsp_is_refused_and_nothing_is_written(string address)
    {
        Assert.Equal(NetworkCameraSaveStatus.InvalidAddress, (await _store.SaveAsync(null, "Line 1", address, null, null)).Status);

        Assert.Empty(_files.Files);
        Assert.Equal(0, _files.Writes);
    }

    [Theory]
    [InlineData(null, "secret")]
    [InlineData("ad min", "secret")]
    [InlineData("admin", "se\ncret")]
    public async Task Credentials_that_cannot_be_used_are_refused_and_nothing_is_written(string? userName, string? password)
    {
        Assert.Equal(NetworkCameraSaveStatus.InvalidCredentials, (await _store.SaveAsync(null, "Line 1", Address, userName, password)).Status);

        Assert.Empty(_files.Files);
    }

    [Theory]
    [InlineData(Role.Operator)]
    [InlineData(null)]
    public async Task Only_an_administrator_adds_changes_or_removes_a_camera(Role? role)
    {
        var id = await AddAsync("Line 1");
        var before = StoredFile;
        _session.CurrentUser = role is { } r ? new AuthenticatedUser(2, "someone", r) : null;

        Assert.Equal(NetworkCameraSaveStatus.NotAuthorized, (await _store.SaveAsync(null, "Evil", "rtsp://evil.example/x", null, null)).Status);
        Assert.Equal(NetworkCameraSaveStatus.NotAuthorized, (await _store.SaveAsync(id, "Line 1", "rtsp://evil.example/x", null, null)).Status);
        Assert.Equal(NetworkCameraSaveStatus.NotAuthorized, await _store.RemoveAsync(id));

        Assert.Same(before, StoredFile);
        Assert.True(_logs.Contains(8102));
        Assert.DoesNotContain("evil.example", _logs.AllText, StringComparison.Ordinal);

        // Reading stays open to everyone: an operator inspects with it.
        Assert.Equal(Address, (await OnlyAsync()).Address);
        Assert.NotNull(await _store.GetSettingsAsync(id));
    }

    [Fact]
    public async Task The_stored_password_is_kept_for_the_same_endpoint_and_user_name()
    {
        var id = await AddAsync("Line 1");

        // Another path on the same camera, password box left empty.
        Assert.Equal(NetworkCameraSaveStatus.Saved, (await _store.SaveAsync(id, "Line 1", "rtsp://192.168.1.50:8554/other", "operator1", null)).Status);

        var settings = await _store.GetSettingsAsync(id);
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
        var id = await AddAsync("Line 1");

        Assert.Equal(NetworkCameraSaveStatus.Saved, (await _store.SaveAsync(id, "Line 1", address, userName, null)).Status);

        var settings = await _store.GetSettingsAsync(id);
        Assert.Null(settings!.Password);
        Assert.False((await OnlyAsync()).HasPassword);
        Assert.DoesNotContain("Tr1cky", settings.ToConnectionAddress(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_camera_never_gets_the_password_of_another_one()
    {
        await AddAsync("Line 1");

        // Same address and user name, empty password box: a new camera starts without a password.
        var copy = await AddAsync("Line 1 copy", Address, "operator1", null);

        Assert.Null((await _store.GetSettingsAsync(copy))!.Password);
    }

    [Fact]
    public async Task An_empty_password_stores_none_and_a_new_one_replaces_the_old()
    {
        var id = await AddAsync("Line 1");

        await _store.SaveAsync(id, "Line 1", Address, "operator1", "another one");
        Assert.Equal("another one", (await _store.GetSettingsAsync(id))!.Password);

        await _store.SaveAsync(id, "Line 1", Address, "operator1", string.Empty);
        Assert.Null((await _store.GetSettingsAsync(id))!.Password);
    }

    [Fact]
    public async Task Removing_the_user_name_removes_the_password_too()
    {
        var id = await AddAsync("Line 1");

        Assert.Equal(NetworkCameraSaveStatus.Saved, (await _store.SaveAsync(id, "Line 1", Address, null, null)).Status);

        Assert.Equal(new NetworkCameraInfo(id, "Line 1", Address, null, HasPassword: false), await OnlyAsync());
    }

    [Fact]
    public async Task Removing_forgets_one_camera_and_removing_nothing_is_not_an_error()
    {
        var first = await AddAsync("Line 1");
        var second = await AddAsync("Line 2", "rtsp://10.0.0.2/a");

        Assert.Equal(NetworkCameraSaveStatus.Saved, await _store.RemoveAsync(first));
        Assert.Equal(second, (await OnlyAsync()).Id);
        Assert.Null(await _store.GetSettingsAsync(first));
        Assert.True(_logs.Contains(8101));

        var writes = _files.Writes;
        Assert.Equal(NetworkCameraSaveStatus.Saved, await _store.RemoveAsync(first));
        Assert.Equal(writes, _files.Writes);

        Assert.Equal(NetworkCameraSaveStatus.Saved, await _store.RemoveAsync(second));
        Assert.Empty(await _store.ListAsync());
    }

    [Fact]
    public async Task A_file_of_the_first_version_is_read_as_one_camera_named_after_its_host()
    {
        StoreDocument("{\"v\":1,\"address\":\"rtsp://192.168.1.102:554/stream\",\"user\":\"cam\",\"password\":\"pw\"}");

        var only = await OnlyAsync();
        Assert.Equal(new NetworkCameraInfo(NetworkCameraStore.MigratedCameraId, "192.168.1.102", "rtsp://192.168.1.102:554/stream", "cam", HasPassword: true), only);
        Assert.Equal("pw", (await _store.GetSettingsAsync(only.Id))!.Password);

        // The next change writes the current form, the old camera with its password included.
        await AddAsync("Line 2", "rtsp://10.0.0.2/a");
        var list = await _store.ListAsync();
        Assert.Equal(["192.168.1.102", "Line 2"], list.Select(camera => camera.Name));
        Assert.Equal("pw", (await _store.GetSettingsAsync(NetworkCameraStore.MigratedCameraId))!.Password);
    }

    [Fact]
    public async Task A_write_that_stopped_after_removing_the_old_file_is_finished_by_the_next_read()
    {
        var id = await AddAsync("Line 1");

        // The second file is written, the old one removed, and then the disk refuses. The change
        // is already what every read gives, so it is reported as saved.
        _files.FailWritesAfter = _files.Writes + 1;
        Assert.Equal(NetworkCameraSaveStatus.Saved, (await _store.SaveAsync(null, "Line 2", "rtsp://10.0.0.2/a", null, null)).Status);
        Assert.False(_files.Files.ContainsKey(NetworkCameraStore.RelativePath));
        Assert.True(_logs.Contains(8104));

        // Nothing is lost: the complete new content is read from the second file.
        Assert.Equal(["Line 1", "Line 2"], (await _store.ListAsync()).Select(camera => camera.Name));
        Assert.Equal(Password, (await _store.GetSettingsAsync(id))!.Password);

        // And the next change puts everything back under the main name.
        _files.FailWritesAfter = null;
        await AddAsync("Line 3", "rtsp://10.0.0.3/a");
        Assert.Equal([NetworkCameraStore.RelativePath], _files.Files.Keys);
        Assert.Equal(3, (await _store.ListAsync()).Count);
    }

    [Fact]
    public async Task The_only_copy_left_by_a_stopped_write_is_never_removed_before_a_new_one_is_written()
    {
        await AddAsync("Line 1");
        _files.FailWritesAfter = _files.Writes + 1;
        await _store.SaveAsync(null, "Line 2", "rtsp://10.0.0.2/a", null, null);
        Assert.Equal([NetworkCameraStore.PendingRelativePath], _files.Files.Keys);

        // A disk that now refuses every write: the second file must survive the next attempts.
        _files.FailWritesAfter = 0;
        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, (await _store.SaveAsync(null, "Line 3", "rtsp://10.0.0.3/a", null, null)).Status);
        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, await _store.RemoveAsync((await _store.ListAsync())[0].Id));

        Assert.Equal(["Line 1", "Line 2"], (await _store.ListAsync()).Select(camera => camera.Name));
    }

    [Fact]
    public async Task A_stored_file_that_cannot_be_read_now_is_never_replaced()
    {
        var id = await AddAsync("Line 1");
        await AddAsync("Line 2", "rtsp://10.0.0.2/a");
        var before = StoredFile;
        _files.FailReadsOf = [NetworkCameraStore.RelativePath];

        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, (await _store.SaveAsync(null, "Line 3", "rtsp://10.0.0.3/a", null, null)).Status);
        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, await _store.RemoveAsync(id));
        Assert.Empty(await _store.ListAsync());

        _files.FailReadsOf = null;
        Assert.Same(before, StoredFile);
        Assert.Equal(2, (await _store.ListAsync()).Count);
    }

    [Fact]
    public async Task A_file_too_large_to_be_ours_is_replaced_by_the_next_save()
    {
        _files.Files[NetworkCameraStore.RelativePath] = new byte[NetworkCameraStore.MaxFileBytes + 1];

        await AddAsync("Line 1");

        Assert.Equal("Line 1", (await OnlyAsync()).Name);
        Assert.Equal([NetworkCameraStore.RelativePath], _files.Files.Keys);
    }

    [Fact]
    public async Task A_first_version_camera_with_a_long_host_name_gets_its_first_64_characters()
    {
        var host = new string('h', 40) + "." + new string('k', 40) + ".example";
        StoreDocument("{\"v\":1,\"address\":\"rtsp://" + host + ":554/a\"}");

        Assert.Equal(host[..NetworkCameraNames.MaxLength], (await OnlyAsync()).Name);
    }

    [Fact]
    public async Task A_disk_that_refuses_every_write_is_reported_and_the_cameras_stay()
    {
        await AddAsync("Line 1");
        _files.FailWritesAfter = 0;

        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, (await _store.SaveAsync(null, "Line 2", "rtsp://192.168.1.51/a", null, null)).Status);

        Assert.Equal("Line 1", (await OnlyAsync()).Name);
        Assert.True(_logs.Contains(8104));
        Assert.DoesNotContain("192.168.1.51", _logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_system_that_refuses_to_protect_is_reported_and_the_cameras_stay()
    {
        await AddAsync("Line 1");
        _protector.FailProtect = true;

        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, (await _store.SaveAsync(null, "Line 2", "rtsp://192.168.1.51/a", null, null)).Status);

        Assert.Equal("Line 1", (await OnlyAsync()).Name);
    }

    [Fact]
    public async Task A_disk_that_refuses_the_delete_is_reported_and_the_cameras_stay()
    {
        var id = await AddAsync("Line 1");
        _files.FailDeletes = true;

        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, await _store.RemoveAsync(id));
        Assert.Equal(NetworkCameraSaveStatus.StorageFailed, (await _store.SaveAsync(id, "Line 1", Address, null, null)).Status);
        Assert.Equal(Address, (await OnlyAsync()).Address);
    }

    [Fact]
    public async Task A_file_protected_for_another_account_counts_as_nothing_set()
    {
        var id = await AddAsync("Line 1");
        _protector.Account = 7;

        Assert.Empty(await _store.ListAsync());
        Assert.Null(await _store.GetSettingsAsync(id));
        Assert.True(_logs.Contains(8103));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[1,2]")]
    [InlineData("{\"v\":3,\"cameras\":[]}")]
    [InlineData("{\"v\":2}")]
    [InlineData("{\"v\":2,\"cameras\":{}}")]
    [InlineData("{\"v\":2,\"cameras\":[5]}")]
    [InlineData("{\"v\":2,\"cameras\":[{\"name\":\"A\",\"address\":\"rtsp://10.0.0.1:554/a\"}]}")]
    [InlineData("{\"v\":2,\"cameras\":[{\"id\":\"not a guid\",\"name\":\"A\",\"address\":\"rtsp://10.0.0.1:554/a\"}]}")]
    [InlineData("{\"v\":2,\"cameras\":[{\"id\":\"00000000-0000-0000-0000-000000000000\",\"name\":\"A\",\"address\":\"rtsp://10.0.0.1:554/a\"}]}")]
    [InlineData("{\"v\":2,\"cameras\":[{\"id\":\"9b1f3c8e-0000-4000-8000-000000000001\",\"address\":\"rtsp://10.0.0.1:554/a\"}]}")]
    [InlineData("{\"v\":2,\"cameras\":[{\"id\":\"9b1f3c8e-0000-4000-8000-000000000001\",\"name\":\" A\",\"address\":\"rtsp://10.0.0.1:554/a\"}]}")]
    [InlineData("{\"v\":2,\"cameras\":[{\"id\":\"9b1f3c8e-0000-4000-8000-000000000001\",\"name\":\"A\\n\",\"address\":\"rtsp://10.0.0.1:554/a\"}]}")]
    [InlineData("{\"v\":2,\"cameras\":[{\"id\":\"9b1f3c8e-0000-4000-8000-000000000001\",\"name\":\"A\",\"address\":\"http://10.0.0.1/a\"}]}")]
    [InlineData("{\"v\":2,\"cameras\":[{\"id\":\"9b1f3c8e-0000-4000-8000-000000000001\",\"name\":\"A\",\"address\":\"rtsp://10.0.0.1:554/a\",\"password\":\"x\"}]}")]
    [InlineData("{\"v\":2,\"cameras\":[{\"id\":\"9b1f3c8e-0000-4000-8000-000000000001\",\"name\":\"A\",\"address\":\"rtsp://10.0.0.1:554/a\"},{\"id\":\"9b1f3c8e-0000-4000-8000-000000000001\",\"name\":\"B\",\"address\":\"rtsp://10.0.0.2:554/a\"}]}")]
    [InlineData("{\"v\":2,\"cameras\":[{\"id\":\"9b1f3c8e-0000-4000-8000-000000000001\",\"name\":\"A\",\"address\":\"rtsp://10.0.0.1:554/a\"},{\"id\":\"9b1f3c8e-0000-4000-8000-000000000002\",\"name\":\"a\",\"address\":\"rtsp://10.0.0.2:554/a\"}]}")]
    [InlineData("{\"v\":1,\"address\":\"http://192.168.1.50/a\"}")]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50/a\"}")]
    [InlineData("{\"v\":1,\"address\":\"rtsp://192.168.1.50:554/a\",\"password\":\"x\"}")]
    [InlineData("{\"v\":\"2\",\"cameras\":[]}")]
    [InlineData("{\"v\":2,\"cameras\":[]} trailing")]
    public async Task A_file_with_unexpected_content_counts_as_nothing_set(string content)
    {
        // Protected by the right account, so only the content decides.
        StoreDocument(content);

        Assert.Empty(await _store.ListAsync());
        Assert.Null(await _store.GetSettingsAsync(new Guid("9b1f3c8e-0000-4000-8000-000000000001")));
    }

    [Fact]
    public async Task A_file_with_more_cameras_than_a_station_keeps_counts_as_nothing_set()
    {
        var cameras = Enumerable.Range(1, NetworkCameraStore.MaxCameras + 1)
            .Select(i => $"{{\"id\":\"{Guid.NewGuid():D}\",\"name\":\"C{i}\",\"address\":\"rtsp://10.0.0.{i}:554/a\"}}");
        StoreDocument("{\"v\":2,\"cameras\":[" + string.Join(',', cameras) + "]}");

        Assert.Empty(await _store.ListAsync());
    }

    [Fact]
    public async Task A_document_this_class_could_have_written_is_read_the_same_for_the_pages_and_for_opening()
    {
        StoreDocument("{\"cameras\":[{\"password\":\"p@ss\",\"extra\":[1],\"user\":\"u\",\"name\":\"A\",\"address\":\"rtsp://10.0.0.1:554/a\",\"id\":\"9b1f3c8e-0000-4000-8000-000000000001\"},"
            + "{\"id\":\"9b1f3c8e-0000-4000-8000-000000000002\",\"name\":\"B\",\"address\":\"rtsp://10.0.0.2:554/a\",\"user\":null,\"password\":null}],\"v\":2}");

        var list = await _store.ListAsync();
        Assert.Equal(
            [
                new NetworkCameraInfo(new Guid("9b1f3c8e-0000-4000-8000-000000000001"), "A", "rtsp://10.0.0.1:554/a", "u", HasPassword: true),
                new NetworkCameraInfo(new Guid("9b1f3c8e-0000-4000-8000-000000000002"), "B", "rtsp://10.0.0.2:554/a", null, HasPassword: false),
            ],
            list);
        Assert.Equal("p@ss", (await _store.GetSettingsAsync(list[0].Id))!.Password);
    }

    [Fact]
    public async Task A_stored_password_that_cannot_be_used_makes_the_file_count_as_nothing_set_for_every_read()
    {
        // Such a file cannot come from this class. The list and a save see the same thing, so a
        // save cannot drop cameras the list showed.
        StoreDocument("{\"v\":2,\"cameras\":[{\"id\":\"9b1f3c8e-0000-4000-8000-000000000001\",\"name\":\"A\",\"address\":\"rtsp://10.0.0.1:554/a\",\"user\":\"u\",\"password\":\"a\\nb\"}]}");

        Assert.Empty(await _store.ListAsync());
        Assert.Null(await _store.GetSettingsAsync(new Guid("9b1f3c8e-0000-4000-8000-000000000001")));
    }

    [Fact]
    public async Task A_file_that_is_too_large_or_not_protected_counts_as_nothing_set()
    {
        _files.Files[NetworkCameraStore.RelativePath] = new byte[NetworkCameraStore.MaxFileBytes + 1];
        Assert.Empty(await _store.ListAsync());

        _files.Files[NetworkCameraStore.RelativePath] = Encoding.UTF8.GetBytes("{\"v\":2,\"cameras\":[]}");
        Assert.Empty(await _store.ListAsync());
    }

    [Fact]
    public async Task Many_callers_at_once_leave_every_camera_readable()
    {
        var saves = Enumerable.Range(0, NetworkCameraStore.MaxCameras).Select(i => Task.Run(() => _store.SaveAsync(null, $"Camera {i}", $"rtsp://192.168.1.{i + 1}/a", "u", "p" + i)));
        var reads = Enumerable.Range(0, 40).Select(_ => Task.Run(() => _store.ListAsync()));

        var results = await Task.WhenAll(saves);
        await Task.WhenAll(reads);

        Assert.All(results, result => Assert.Equal(NetworkCameraSaveStatus.Saved, result.Status));
        Assert.Equal(NetworkCameraStore.MaxCameras, (await _store.ListAsync()).Count);
        foreach (var (result, i) in results.Select((result, i) => (result, i)))
        {
            Assert.Equal("p" + i, (await _store.GetSettingsAsync(result.Id))!.Password);
        }

        Assert.Single(_files.Files);
    }

    [Fact]
    public async Task A_cancelled_call_changes_nothing()
    {
        await AddAsync("Line 1");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.SaveAsync(null, "Line 2", "rtsp://192.168.1.51/a", null, null, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.ListAsync(cancelled.Token));

        Assert.Equal("Line 1", (await OnlyAsync()).Name);
    }

    [Fact]
    public async Task A_save_cancelled_before_the_files_are_touched_keeps_the_cameras()
    {
        var id = await AddAsync("Line 1");
        using var cancellation = new CancellationTokenSource();
        _protector.BeforeProtect = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.SaveAsync(id, "Line 1", "rtsp://192.168.1.51/a", null, null, cancellation.Token));

        _protector.BeforeProtect = null;
        Assert.Equal(Address, (await OnlyAsync()).Address);
        Assert.Equal(Password, (await _store.GetSettingsAsync(id))!.Password);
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
    [InlineData("Line 1", true, "Line 1")]
    [InlineData("  Line 1 ", true, "Line 1")]
    [InlineData("Cafe\u0301", true, "Café")]
    [InlineData("", false, "")]
    [InlineData(null, false, "")]
    [InlineData("a\u00adb", false, "")]
    public void Names_are_trimmed_composed_and_checked(string? name, bool valid, string normalized)
    {
        Assert.Equal(valid, NetworkCameraNames.TryNormalize(name, out var result));
        Assert.Equal(normalized, result);
    }
}
