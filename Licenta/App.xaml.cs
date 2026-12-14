using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Licenta.Core;
using Licenta.Core.App;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Licenta.Core.Ml;
using Licenta.Core.Security;
using Licenta.Core.Storage;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Services;
using Licenta.Views;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Serilog;

namespace Licenta;

/// <summary>
/// Application entry. <see cref="ShutdownMode.OnExplicitShutdown"/> is set in App.xaml: the
/// process must not exit when the start-up check ends or when one window closes before the
/// next opens. Shutdown is requested explicitly by <see cref="FailStartup"/> and by
/// <see cref="WindowNavigator"/> when the last window is closed.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "The token source and the host are disposed in OnExit; Application is never disposed.")]
public partial class App : Application
{
    private const int RetainedLogFiles = 14;
    private static readonly TimeSpan HostStopTimeout = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _lifetime = new();
    private IHost? _host;
    private SingleInstance? _instance;
    private bool _startupComplete;
    private bool _errorDialogOpen;
    private bool _shuttingDown;

    /// <summary>
    /// Deliberately not async: log, configuration, language, theme and services are ready before
    /// the first await, so a failure in any of them is reported in a defined state.
    /// </summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        RegisterGlobalHandlers();

        IAppStateService? appState = Configure();
        if (appState is not null)
        {
            ShowFirstWindow(appState);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _shuttingDown = true;
        _lifetime.Cancel();

        if (_host is { } host)
        {
            _host = null;
            try
            {
                // On a pool thread: nothing in the stop path may wait for this (UI) thread.
                Task.Run(() => host.StopAsync(HostStopTimeout)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Stopping the host failed");
            }

            try
            {
                host.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Disposing the host failed");
            }
        }

        _instance?.Dispose();
        _instance = null;
        _lifetime.Dispose();
        Log.CloseAndFlush();
        base.OnExit(e);
    }

    /// <summary>
    /// Synchronous part of the start-up: log, configuration, services, language and theme.
    /// Returns null after reporting the failure when the application cannot start.
    /// </summary>
    private IAppStateService? Configure()
    {
        try
        {
            InitializeLogging();
        }
        catch (Exception)
        {
            // No log is available: the user still gets the generic message.
            FailStartup(TextKeys.ErrorGeneric);
            return null;
        }

        try
        {
            _host = BuildHost();

            // Resolved here on purpose: the configuration sections and the connection string are
            // validated when these services are first created, and an invalid configuration must
            // be reported as a configuration error.
            var appearance = _host.Services.GetRequiredService<IAppearanceService>();
            appearance.Apply(appearance.Defaults);

            // After the language and the theme, so that the refusal is shown like any other message.
            if (!_host.Services.GetRequiredService<IOptions<UiOptions>>().Value.AllowMultipleInstances)
            {
                _instance = SingleInstance.TryAcquire();
                if (_instance is null)
                {
                    Log.Information("The application is already running on this computer; this copy does not start");
                    FailStartup(TextKeys.ErrorAlreadyRunning);
                    return null;
                }
            }

            // Validates the "Ml" and "Storage" sections. Creating the host starts no process.
            _host.Services.GetRequiredService<IMlServerHost>();
            return _host.Services.GetRequiredService<IAppStateService>();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Invalid configuration or service set-up");
            FailStartup(TextKeys.ErrorConfig);
            return null;
        }
    }

    private async void ShowFirstWindow(IAppStateService appState)
    {
        try
        {
            await StartAsync(appState);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // The application is exiting.
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Start-up failed");
            FailStartup(TextKeys.ErrorGeneric);
        }
    }

    private async Task StartAsync(IAppStateService appState)
    {
        IHost host = _host!;
        await host.StartAsync(_lifetime.Token);

        // Before anything can be stored: the data root exists and no other Windows account
        // controls it. The reason for a refusal is in the log.
        try
        {
            IDataRootGuard dataRoot = host.Services.GetRequiredService<IDataRootGuard>();
            await Task.Run(dataRoot.EnsureReady, _lifetime.Token);
        }
        catch (DataRootException)
        {
            FailStartup(TextKeys.ErrorDataRoot);
            return;
        }

        DatabaseState state = await appState.GetDatabaseStateAsync(_lifetime.Token);
        WindowNavigator navigator = host.Services.GetRequiredService<WindowNavigator>();

        switch (state.Status)
        {
            case DatabaseStatus.Ready:
                // The account kept signed in on this computer opens without the login screen.
                if (await host.Services.GetRequiredService<StartupSignIn>().TryAsync(_lifetime.Token))
                {
                    navigator.ShowShell();
                }
                else
                {
                    navigator.ShowLogin();
                }

                break;
            case DatabaseStatus.FirstRun:
                navigator.ShowFirstAdmin();
                break;
            case DatabaseStatus.SchemaMismatch:
                Log.Error("Database schema version {Version} does not match expected {Expected}", state.SchemaVersion, SchemaInfo.ExpectedVersion);
                FailStartup(TextKeys.ErrorSchemaMismatch);
                return;
            case DatabaseStatus.Unreachable:
                Log.Error("The database is unreachable at start-up");
                FailStartup(TextKeys.ErrorDatabase);
                return;
            default:
                Log.Error("Unknown database status {Status}", state.Status);
                FailStartup(TextKeys.ErrorGeneric);
                return;
        }

        _startupComplete = true;
    }

    private static void InitializeLogging()
    {
        string logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Licenta",
            "logs",
            "licenta-.log");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(logPath, formatProvider: CultureInfo.InvariantCulture, rollingInterval: RollingInterval.Day, retainedFileCountLimit: RetainedLogFiles)
            .CreateLogger();
    }

    /// <summary>
    /// The host is used as the composition root (configuration, logging, dependency injection).
    /// It is built empty on purpose: no environment variables, no command line, no console or
    /// event-log providers. The only configuration sources are the two JSON files next to the
    /// executable.
    /// </summary>
    private static IHost BuildHost()
    {
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Configuration
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

        DatabaseOptions database = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>() ?? new DatabaseOptions();
        if (string.IsNullOrWhiteSpace(database.ConnectionString))
        {
            throw new InvalidOperationException("Database:ConnectionString is not configured.");
        }

        builder.Logging.AddSerilog(Log.Logger, dispose: false);

        IServiceCollection services = builder.Services;
        services.AddSingleton<IHostLifetime, WindowLifetime>();

        services.AddLicentaCore(o => o.ConnectionString = database.ConnectionString);
        services.AddLicentaViewModels();
        services.Configure<UiOptions>(builder.Configuration.GetSection(UiOptions.SectionName));

        // The ML server is started on demand; the hosted service only stops it when the host stops.
        services.AddLicentaMl();
        services.Configure<MlOptions>(builder.Configuration.GetSection(MlOptions.SectionName));
        services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));
        services.AddHostedService<MlServerShutdown>();

        // Projects, dataset and the files below the data root.
        services.AddLicentaDataset();
        services.AddSingleton<FilePicker>();
        services.AddSingleton<IFilePicker>(static sp => sp.GetRequiredService<FilePicker>());
        services.AddSingleton<ISaveFilePicker>(static sp => sp.GetRequiredService<FilePicker>());
        services.AddSingleton<ISecretProtector, DpapiSecretProtector>();
        services.AddLicentaStation();
        services.AddSingleton<ICameraService, OpenCvCameraService>();

        // A training runs as long as it needs: the computer does not go to sleep under it.
        services.AddSingleton<ISystemAwake, SystemAwake>();

        services.AddSingleton<Localizer>();
        services.AddSingleton<ILocalizer>(static sp => sp.GetRequiredService<Localizer>());
        services.AddSingleton<IAppearanceService, AppearanceService>();
        services.AddSingleton<WindowNavigator>();
        services.AddSingleton<IAppNavigator>(static sp => sp.GetRequiredService<WindowNavigator>());

        // One scope per top-level window (see WindowNavigator).
        services.AddScoped<DialogService>();
        services.AddScoped<IDialogService>(static sp => sp.GetRequiredService<DialogService>());
        services.AddScoped<LoginWindow>();
        services.AddScoped<FirstAdminWindow>();
        services.AddScoped<ShellWindow>();
        services.AddScoped<DashboardPage>();
        services.AddScoped<ProjectsPage>();
        services.AddScoped<DatasetPage>();
        services.AddScoped<TrainingPage>();
        services.AddScoped<InspectionPage>();
        services.AddScoped<HistoryPage>();
        services.AddScoped<UsersPage>();
        services.AddScoped<CamerasPage>();
        services.AddScoped<SettingsPage>();

        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        }));

        return builder.Build();
    }

    private void RegisterGlobalHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled UI exception");
        e.Handled = true;

        if (_errorDialogOpen || _shuttingDown)
        {
            return;
        }

        _errorDialogOpen = true;
        try
        {
            MessageWindow.ShowError(TextKeys.ErrorGeneric);
        }
        finally
        {
            _errorDialogOpen = false;
        }

        if (!_startupComplete)
        {
            Shutdown();
        }
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception (terminating: {IsTerminating})", e.IsTerminating);
        if (e.IsTerminating)
        {
            Log.CloseAndFlush();
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unobserved task exception");
        e.SetObserved();
    }

    private void FailStartup(string messageKey)
    {
        if (_shuttingDown)
        {
            return;
        }

        _shuttingDown = true;
        try
        {
            MessageWindow.ShowError(messageKey);
        }
        finally
        {
            // With OnExplicitShutdown the process would otherwise stay alive without a window.
            Shutdown();
        }
    }

    /// <summary>
    /// Replaces the console lifetime the host registers by default: this is a window application,
    /// its lifetime is the WPF application's, and Ctrl+C or console signals mean nothing to it.
    /// </summary>
    private sealed class WindowLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
