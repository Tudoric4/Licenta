using Licenta.Core.App;
using Licenta.Core.Auth;
using Licenta.Core.Camera;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Evaluation;
using Licenta.Core.Feedback;
using Licenta.Core.Inspection;
using Licenta.Core.Ml;
using Licenta.Core.Retraining;
using Licenta.Core.Security;
using Licenta.Core.Storage;
using Licenta.Core.Training;
using Licenta.Core.Ui;
using Licenta.Core.Users;
using Licenta.Core.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Licenta.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Core services as singletons: <see cref="Auth.IAuthService"/>,
    /// <see cref="Auth.ISessionContext"/>, <see cref="App.IAppStateService"/>,
    /// <see cref="Users.IUserAdminService"/> and <see cref="Ui.IUserPreferencesService"/>.
    /// The caller must also register logging.
    /// </summary>
    /// <remarks>
    /// The connection string is validated (not empty, parseable, encryption enabled) when the
    /// services are first resolved, or at host start-up when a generic host is used; an invalid
    /// one throws <see cref="OptionsValidationException"/>, whose message never contains the
    /// connection string.
    /// </remarks>
    public static IServiceCollection AddLicentaCore(this IServiceCollection services, Action<DatabaseOptions> configureDatabase)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureDatabase);

        services.AddOptions<DatabaseOptions>()
            .Configure(configureDatabase)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<DatabaseOptions>, DatabaseOptionsValidator>());

        services.TryAddSingleton<SqlConnectionFactory>();
        // One repository object behind several interfaces (it is stateless apart from the factory).
        services.TryAddSingleton<SqlAuthRepository>();
        services.TryAddSingleton<IAuthRepository>(static sp => sp.GetRequiredService<SqlAuthRepository>());
        services.TryAddSingleton<IUserAdminRepository>(static sp => sp.GetRequiredService<SqlAuthRepository>());
        services.TryAddSingleton<IPreferencesRepository>(static sp => sp.GetRequiredService<SqlAuthRepository>());
        services.TryAddSingleton<IDatasetRepository>(static sp => sp.GetRequiredService<SqlAuthRepository>());
        services.TryAddSingleton<IEvaluationRepository>(static sp => sp.GetRequiredService<SqlAuthRepository>());
        services.TryAddSingleton<ITrainingRepository>(static sp => sp.GetRequiredService<SqlAuthRepository>());
        services.TryAddSingleton<IInspectionRepository>(static sp => sp.GetRequiredService<SqlAuthRepository>());
        services.TryAddSingleton<IFeedbackRepository>(static sp => sp.GetRequiredService<SqlAuthRepository>());
        services.TryAddSingleton<IPasswordHasher, BCryptPasswordHasher>();

        services.TryAddSingleton<SessionContext>();
        services.TryAddSingleton<ISessionContext>(static sp => sp.GetRequiredService<SessionContext>());
        services.TryAddSingleton<IAuthService, AuthService>();
        services.TryAddSingleton<IAppStateService, AppStateService>();
        services.TryAddSingleton<IUserAdminService, UserAdminService>();
        services.TryAddSingleton<IUserPreferencesService, UserPreferencesService>();

        return services;
    }

    /// <summary>
    /// Registers projects, dataset, the files below the data root and training, as singletons. Nothing is
    /// touched on disk here: the data root is created and checked when
    /// <see cref="IDataRootGuard.EnsureReady"/> is first called, which the application does at
    /// start-up. The caller must configure <see cref="StorageOptions"/>, register logging and call
    /// <see cref="AddLicentaCore"/> and <see cref="AddLicentaMl"/> (the dataset evaluation and the
    /// training run on the ML server).
    /// </summary>
    public static IServiceCollection AddLicentaDataset(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<StorageOptions>().ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<StorageOptions>, StorageOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddSingleton<IDataRootGuard, DataRootGuard>();
        services.TryAddSingleton<IProjectStore, ProjectStore>();
        services.TryAddSingleton<IProjectService, ProjectService>();
        services.TryAddSingleton<IDatasetService, DatasetService>();
        services.TryAddSingleton<IDatasetEvaluationService, DatasetEvaluationService>();
        services.TryAddSingleton<InspectionActivity>();
        services.TryAddSingleton<ITrainingService, TrainingService>();
        services.TryAddSingleton<IInspectionService, InspectionService>();
        services.TryAddSingleton<IFeedbackService, FeedbackService>();
        services.TryAddSingleton<IRetrainingService, RetrainingService>();

        return services;
    }

    /// <summary>
    /// Registers what the application keeps for this computer alone, as singletons: the network
    /// cameras of the station (<see cref="INetworkCameraStore"/>) and the login kept on this
    /// computer (<see cref="IRememberedLoginService"/>), both stored encrypted below the data
    /// root, and the last project of each user (<see cref="ILastProjectStore"/>). The caller must call <see cref="AddLicentaCore"/> and <see cref="AddLicentaDataset"/>
    /// and register an <see cref="ISecretProtector"/> (the Windows application does, over DPAPI).
    /// </summary>
    public static IServiceCollection AddLicentaStation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<INetworkCameraStore, NetworkCameraStore>();

        // The login kept on this computer (migration 012).
        services.TryAddSingleton<IRememberedLoginRepository>(static sp => sp.GetRequiredService<SqlAuthRepository>());
        services.TryAddSingleton<RememberedLoginService>();
        services.TryAddSingleton<IRememberedLoginService>(static sp => sp.GetRequiredService<RememberedLoginService>());
        services.TryAddSingleton<ILastProjectStore, LastProjectStore>();
        return services;
    }

    /// <summary>
    /// Registers what owns and talks to the ML server process, as singletons: the process lives
    /// as long as the application needs it, across sign-ins. Nothing is started here; the server
    /// starts when <see cref="IMlServerHost"/> is first asked for it. The caller must configure
    /// <see cref="MlOptions"/> and <see cref="StorageOptions"/>, register logging, and call
    /// <see cref="MlServerHost.ShutdownAsync"/> when the application exits.
    /// </summary>
    public static IServiceCollection AddLicentaMl(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<MlOptions>().ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MlOptions>, MlOptionsValidator>());
        services.AddOptions<StorageOptions>().ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<StorageOptions>, StorageOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddSingleton<MlHttpChannel>();
        services.TryAddSingleton<IMlServerLauncher, ProcessMlServerLauncher>();
        services.TryAddSingleton<MlServerHost>();
        services.TryAddSingleton<IMlServerHost>(static sp => sp.GetRequiredService<MlServerHost>());
        services.TryAddSingleton<IMlClient, MlClient>();

        return services;
    }

    /// <summary>
    /// Registers the view-models and what they share. Everything is scoped: the application
    /// creates one scope per top-level window, so nothing of one sign-in survives into the next.
    /// The caller must also register <see cref="ILocalizer"/>, <see cref="IAppearanceService"/>,
    /// <see cref="IAppNavigator"/> and <see cref="IDialogService"/>, configure <see cref="UiOptions"/>, and call
    /// <see cref="AddLicentaMl"/>.
    /// </summary>
    public static IServiceCollection AddLicentaViewModels(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<UiOptions>().ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<UiOptions>, UiOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddScoped<ViewScope>();
        services.TryAddScoped(static sp => new InactivityMonitor(
            sp.GetRequiredService<TimeProvider>(),
            TimeSpan.FromMinutes(sp.GetRequiredService<IOptions<UiOptions>>().Value.AutoLockMinutes)));

        services.TryAddScoped<LoginViewModel>();
        services.TryAddScoped<FirstAdminViewModel>();
        services.TryAddScoped<ShellViewModel>();
        services.TryAddScoped<ISessionGuard>(static sp => sp.GetRequiredService<ShellViewModel>());
        services.TryAddScoped<IUserActivity>(static sp => sp.GetRequiredService<ShellViewModel>());
        services.TryAddSingleton<StartupSignIn>();
        services.TryAddScoped<IShellCommands>(static sp => sp.GetRequiredService<ShellViewModel>());
        services.TryAddScoped<DashboardViewModel>();
        services.TryAddScoped<MlEnvironmentViewModel>();
        services.TryAddScoped(static sp => new ProjectSelection(sp.GetRequiredService<ILastProjectStore>(), sp.GetRequiredService<ISessionContext>()));
        services.TryAddScoped<ProjectsViewModel>();
        services.TryAddScoped<DatasetViewModel>();
        services.TryAddScoped<TrainingViewModel>();
        services.TryAddScoped<IRetrainingTrigger>(static sp => sp.GetRequiredService<TrainingViewModel>());
        services.TryAddScoped<InspectionViewModel>();
        services.TryAddScoped<HistoryViewModel>();
        services.TryAddScoped<UsersViewModel>();
        services.TryAddScoped<CamerasViewModel>();
        services.TryAddScoped<SettingsViewModel>();

        return services;
    }
}
