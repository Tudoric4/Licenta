using Licenta.Core;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Dataset;

public sealed class DatasetRegistrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "licenta-registration-dataset-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ServiceProvider Build(Action<StorageOptions>? configure = null, bool validate = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDatasetRepository>(new FakeDatasetRepository());

        // The SQL implementation of IEvaluationRepository is registered by AddLicentaCore once it exists.
        services.AddSingleton<IEvaluationRepository>(new FakeEvaluationRepository());
        services.AddSingleton<ITrainingRepository>(new FakeTrainingRepository());
        services.AddSingleton<IInspectionRepository>(new FakeInspectionRepository());
        services.AddSingleton<IFeedbackRepository>(new FakeFeedbackRepository());
        services.AddSingleton<SessionContext>();
        services.AddLicentaMl();
        services.Configure<MlOptions>(o => o.ServerDirectory = Path.Combine(Path.GetTempPath(), "licenta-registration-test-ml"));
        services.Configure<StorageOptions>(o =>
        {
            o.DataRoot = _root;
            configure?.Invoke(o);
        });
        services.AddLicentaDataset();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = validate, ValidateScopes = validate });
    }

    [Fact]
    public async Task The_registrations_build_with_validation_on_build_and_resolve_to_the_real_types()
    {
        await using var provider = Build();

        Assert.IsType<ProjectService>(provider.GetRequiredService<IProjectService>());
        Assert.IsType<DatasetService>(provider.GetRequiredService<IDatasetService>());
        Assert.IsType<DatasetEvaluationService>(provider.GetRequiredService<IDatasetEvaluationService>());
        Assert.IsType<Licenta.Core.Training.TrainingService>(provider.GetRequiredService<Licenta.Core.Training.ITrainingService>());
        Assert.IsType<ProjectStore>(provider.GetRequiredService<IProjectStore>());
        Assert.IsType<DataRootGuard>(provider.GetRequiredService<IDataRootGuard>());
        Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
    }

    [Fact]
    public async Task Every_service_is_a_singleton()
    {
        await using var provider = Build();

        Assert.Same(provider.GetRequiredService<IProjectService>(), provider.GetRequiredService<IProjectService>());
        Assert.Same(provider.GetRequiredService<IDatasetService>(), provider.GetRequiredService<IDatasetService>());
        Assert.Same(provider.GetRequiredService<IDatasetEvaluationService>(), provider.GetRequiredService<IDatasetEvaluationService>());
        Assert.Same(provider.GetRequiredService<Licenta.Core.Training.ITrainingService>(), provider.GetRequiredService<Licenta.Core.Training.ITrainingService>());
        Assert.Same(provider.GetRequiredService<IProjectStore>(), provider.GetRequiredService<IProjectStore>());
        Assert.Same(provider.GetRequiredService<IDataRootGuard>(), provider.GetRequiredService<IDataRootGuard>());
    }

    [Fact]
    public async Task Registering_and_resolving_touch_nothing_on_disk()
    {
        await using var provider = Build();

        _ = provider.GetRequiredService<IProjectService>();
        _ = provider.GetRequiredService<IDatasetService>();
        _ = provider.GetRequiredService<IDatasetEvaluationService>();
        _ = provider.GetRequiredService<IProjectStore>();
        _ = provider.GetRequiredService<IDataRootGuard>();
        _ = provider.GetRequiredService<IOptions<StorageOptions>>().Value;

        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task The_data_root_is_created_only_when_the_guard_is_asked_for_it()
    {
        await using var provider = Build();

        var ready = provider.GetRequiredService<IDataRootGuard>().EnsureReady();

        Assert.True(Directory.Exists(_root));
        Assert.EndsWith(Path.GetFileName(_root), ready, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/data")]
    [InlineData("%LICENTA_UNDEFINED_VARIABLE_FOR_TEST%/data")]
    public async Task An_invalid_data_root_is_refused_when_the_options_are_read(string root)
    {
        await using var provider = Build(o => o.DataRoot = root);

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<StorageOptions>>().Value);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void Registering_twice_does_not_duplicate_services_or_validators()
    {
        var services = new ServiceCollection();
        services.AddLicentaDataset();
        services.AddLicentaDataset();

        Assert.Single(services, d => d.ServiceType == typeof(IProjectService));
        Assert.Single(services, d => d.ServiceType == typeof(IDatasetService));
        Assert.Single(services, d => d.ServiceType == typeof(IDatasetEvaluationService));
        Assert.Single(services, d => d.ServiceType == typeof(IProjectStore));
        Assert.Single(services, d => d.ServiceType == typeof(IDataRootGuard));
        Assert.Single(services, d => d.ServiceType == typeof(IValidateOptions<StorageOptions>));
    }

    [Fact]
    public void Registering_with_the_ml_services_keeps_one_storage_validator()
    {
        var services = new ServiceCollection();
        services.AddLicentaDataset();
        services.AddLicentaMl();

        Assert.Single(services, d => d.ServiceType == typeof(IValidateOptions<StorageOptions>));
    }

    [Fact]
    public async Task The_evaluation_service_resolves_with_core_ml_and_dataset_registered()
    {
        // Nothing is faked: the repository is the SQL one registered by AddLicentaCore (no connection is opened here).
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLicentaCore(o => o.ConnectionString = "Server=localhost;Database=Licenta;Integrated Security=True;Encrypt=True;TrustServerCertificate=True");
        services.AddLicentaMl();
        services.AddLicentaDataset();
        services.Configure<MlOptions>(o => o.ServerDirectory = Path.Combine(Path.GetTempPath(), "licenta-registration-test-ml"));
        services.Configure<StorageOptions>(o => o.DataRoot = _root);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var service = provider.GetRequiredService<IDatasetEvaluationService>();

        Assert.IsType<DatasetEvaluationService>(service);
        Assert.Same(service, provider.GetRequiredService<IDatasetEvaluationService>());
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void A_null_collection_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => ServiceCollectionExtensions.AddLicentaDataset(null!));
    }

    [Fact]
    public async Task The_project_selection_is_shared_inside_a_window_and_never_between_windows()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var store = new FakeLastProjectStore();
        services.AddSingleton<ILastProjectStore>(store);
        services.AddSingleton<ISessionContext>(new FakeSessionContext(new AuthenticatedUser(7, "operator", Role.Operator)));
        services.AddLicentaViewModels();
        await using var provider = services.BuildServiceProvider();

        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        var a = first.ServiceProvider.GetRequiredService<ProjectSelection>();
        a.ProjectId = 5;
        Assert.Same(a, first.ServiceProvider.GetRequiredService<ProjectSelection>());
        Assert.NotSame(a, second.ServiceProvider.GetRequiredService<ProjectSelection>());
        Assert.Null(second.ServiceProvider.GetRequiredService<ProjectSelection>().ProjectId);
        Assert.Equal([(7, 5)], store.Saves);
    }

    [Fact]
    public void The_two_dataset_pages_are_registered_per_window()
    {
        var services = new ServiceCollection();
        services.AddLicentaViewModels();

        Assert.Equal(ServiceLifetime.Scoped, Assert.Single(services, d => d.ServiceType == typeof(ProjectsViewModel)).Lifetime);
        Assert.Equal(ServiceLifetime.Scoped, Assert.Single(services, d => d.ServiceType == typeof(DatasetViewModel)).Lifetime);
        Assert.Equal(ServiceLifetime.Scoped, Assert.Single(services, d => d.ServiceType == typeof(ProjectSelection)).Lifetime);
    }
}
