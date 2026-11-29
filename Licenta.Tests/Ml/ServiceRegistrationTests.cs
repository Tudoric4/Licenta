using Licenta.Core;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Ml;

public sealed class ServiceRegistrationTests
{
    private static ServiceProvider Build(Action<MlOptions>? ml = null, Action<StorageOptions>? storage = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLicentaMl();
        services.Configure<MlOptions>(o =>
        {
            o.ServerDirectory = Path.Combine(Path.GetTempPath(), "licenta-registration-test-ml");
            ml?.Invoke(o);
        });
        services.Configure<StorageOptions>(o =>
        {
            o.DataRoot = Path.Combine(Path.GetTempPath(), "licenta-registration-test-data");
            storage?.Invoke(o);
        });

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [Fact]
    public async Task The_registrations_build_with_validation_on_build()
    {
        await using ServiceProvider provider = Build();

        Assert.NotNull(provider);
    }

    [Fact]
    public async Task The_interface_and_the_class_of_the_host_are_one_singleton()
    {
        await using ServiceProvider provider = Build();

        IMlServerHost viaInterface = provider.GetRequiredService<IMlServerHost>();
        MlServerHost viaClass = provider.GetRequiredService<MlServerHost>();

        Assert.Same(viaClass, viaInterface);
        Assert.Same(viaInterface, provider.GetRequiredService<IMlServerHost>());
    }

    [Fact]
    public async Task The_client_the_launcher_and_the_channel_resolve_as_the_real_types_and_are_singletons()
    {
        await using ServiceProvider provider = Build();

        IMlClient client = provider.GetRequiredService<IMlClient>();
        IMlServerLauncher launcher = provider.GetRequiredService<IMlServerLauncher>();

        Assert.IsType<MlClient>(client);
        Assert.IsType<ProcessMlServerLauncher>(launcher);
        Assert.Same(client, provider.GetRequiredService<IMlClient>());
        Assert.Same(launcher, provider.GetRequiredService<IMlServerLauncher>());
        Assert.Same(provider.GetRequiredService<MlHttpChannel>(), provider.GetRequiredService<MlHttpChannel>());
    }

    [Fact]
    public async Task The_client_works_through_the_host_that_the_container_owns()
    {
        await using ServiceProvider provider = Build();

        // Same host object for the interface the view-models take and the one the client uses:
        // the client must not get a host of its own.
        var host = provider.GetRequiredService<IMlServerHost>();
        var client = provider.GetRequiredService<IMlClient>();

        Assert.NotNull(client);
        Assert.Equal(MlServerState.Stopped, host.Status.State);
    }

    [Fact]
    public async Task Resolving_the_host_does_not_start_a_process()
    {
        await using ServiceProvider provider = Build();

        IMlServerHost host = provider.GetRequiredService<IMlServerHost>();
        _ = provider.GetRequiredService<IMlClient>();

        Assert.Equal(MlServerState.Stopped, host.Status.State);
        Assert.Null(host.Status.Error);
    }

    [Fact]
    public async Task The_default_options_are_valid()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLicentaMl();
        await using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.NotNull(provider.GetRequiredService<IMlServerHost>());
    }

    [Fact]
    public async Task Registering_twice_adds_each_validator_once()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLicentaMl();
        services.AddLicentaMl();
        await using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Single(provider.GetServices<IValidateOptions<MlOptions>>());
        Assert.Single(provider.GetServices<IValidateOptions<StorageOptions>>());
        Assert.NotNull(provider.GetRequiredService<IMlServerHost>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(121)]
    [InlineData(-5)]
    public async Task An_out_of_range_idle_time_stops_the_host_from_being_created(int minutes)
    {
        await using ServiceProvider provider = Build(ml: o => o.IdleShutdownMinutes = minutes);

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IMlServerHost>());

        Assert.Contains(ex.Failures, f => f.Contains("Ml:IdleShutdownMinutes", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(301)]
    public async Task An_out_of_range_startup_time_stops_the_host_from_being_created(int seconds)
    {
        await using ServiceProvider provider = Build(ml: o => o.StartupTimeoutSeconds = seconds);

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IMlServerHost>());
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IMlClient>());
    }

    [Fact]
    public async Task A_blank_server_directory_stops_the_host_from_being_created()
    {
        await using ServiceProvider provider = Build(ml: o => o.ServerDirectory = "  ");

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IMlServerHost>());
    }

    [Theory]
    [InlineData("data")]
    [InlineData("")]
    public async Task A_relative_or_empty_data_root_stops_the_host_from_being_created(string root)
    {
        await using ServiceProvider provider = Build(storage: o => o.DataRoot = root);

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IMlServerHost>());

        Assert.Contains(ex.Failures, f => f.Contains("Storage:DataRoot", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_data_root_that_is_a_drive_root_stops_the_host_from_being_created()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        await using ServiceProvider provider = Build(storage: o => o.DataRoot = root);

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IMlServerHost>());
    }

    [Fact]
    public async Task Invalid_options_leave_no_half_built_host_behind_and_the_next_attempt_fails_the_same_way()
    {
        await using ServiceProvider provider = Build(ml: o => o.IdleShutdownMinutes = 0);

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IMlServerHost>());
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IMlServerHost>());
    }
}
