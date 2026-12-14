using System.Text;
using Licenta.Core;
using Licenta.Core.Auth;
using Licenta.Core.Camera;
using Licenta.Core.Security;
using Licenta.Core.Storage;
using Licenta.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Licenta.Tests.Camera;

/// <summary>The station store as the application registers it, over the real files below a data root.</summary>
public sealed class StationRegistrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "licenta-station-" + Guid.NewGuid().ToString("N"));
    private readonly FakeSessionContext _session = new(new AuthenticatedUser(1, "admin", Role.Admin));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISessionContext>(_session);
        services.AddSingleton<ISecretProtector, FakeSecretProtector>();
        services.Configure<StorageOptions>(o => o.DataRoot = _root);
        services.AddSingleton<IDataRootGuard, DataRootGuard>();
        services.AddSingleton<IProjectStore, ProjectStore>();
        services.AddLicentaStation();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [Fact]
    public async Task The_store_is_a_singleton_and_touches_no_file_until_it_is_used()
    {
        await using var provider = Build();

        var store = provider.GetRequiredService<INetworkCameraStore>();

        Assert.IsType<NetworkCameraStore>(store);
        Assert.Same(store, provider.GetRequiredService<INetworkCameraStore>());
        Assert.False(Directory.Exists(_root));
        Assert.Throws<ArgumentNullException>(() => ServiceCollectionExtensions.AddLicentaStation(null!));
    }

    [Fact]
    public async Task A_camera_is_kept_in_one_protected_file_below_the_data_root_and_survives_a_restart()
    {
        const string Password = "Tr1cky-P@ss:word";
        var file = Path.Combine(_root, "station", "network-camera.bin");
        await using (var first = Build())
        {
            var store = first.GetRequiredService<INetworkCameraStore>();
            Assert.Null(await store.GetInfoAsync());
            Assert.Equal(NetworkCameraSaveStatus.Saved, await store.SaveAsync("rtsp://192.168.1.50:8554/live", "operator1", Password));

            // Saved again: the one file is replaced, nothing is left beside it.
            Assert.Equal(NetworkCameraSaveStatus.Saved, await store.SaveAsync("rtsp://192.168.1.50:8554/live2", "operator1", null));
        }

        Assert.Equal([file], Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
        var stored = await File.ReadAllBytesAsync(file);
        Assert.True(stored.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Password)) < 0);
        Assert.True(stored.AsSpan().IndexOf("192.168.1.50"u8) < 0);

        await using var second = Build();
        var again = second.GetRequiredService<INetworkCameraStore>();
        var settings = await again.GetSettingsAsync();
        Assert.Equal("rtsp://192.168.1.50:8554/live2", settings!.Address.Text);
        Assert.Equal(Password, settings.Password);

        Assert.Equal(NetworkCameraSaveStatus.Saved, await again.RemoveAsync());
        Assert.False(File.Exists(file));
        Assert.Null(await again.GetInfoAsync());
    }

    [Fact]
    public async Task A_file_changed_on_disk_counts_as_nothing_set()
    {
        var file = Path.Combine(_root, "station", "network-camera.bin");
        await using var provider = Build();
        var store = provider.GetRequiredService<INetworkCameraStore>();
        await store.SaveAsync("rtsp://192.168.1.50:8554/live", null, null);

        await File.WriteAllTextAsync(file, "{\"v\":1,\"address\":\"rtsp://evil.example:554/x\"}");

        Assert.Null(await store.GetInfoAsync());
    }
}
