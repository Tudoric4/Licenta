using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Licenta.Core;
using Licenta.Core.App;
using Licenta.Core.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Licenta;

/// <summary>
/// Application entry. <see cref="ShutdownMode.OnExplicitShutdown"/> is set in App.xaml: the
/// process must not exit when the start-up check ends or when one window closes before the
/// next opens. Shutdown is requested explicitly by <see cref="FailStartup"/> and by
/// <see cref="WindowNavigator"/> when the last window is closed.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "The token source is disposed in OnExit; Application is never disposed.")]
public partial class App : Application
{
    private const string DefaultLanguage = "en";
    private const int RetainedLogFiles = 14;

    private readonly CancellationTokenSource _lifetime = new();
    private ServiceProvider? _services;
    private bool _startupComplete;
    private bool _errorDialogOpen;
    private bool _shuttingDown;

    /// <summary>
    /// Deliberately not async: <see cref="CultureInfo.CurrentUICulture"/> is an AsyncLocal, so a
    /// culture set inside an async method is dropped when that method returns and every later
    /// event handler and window would fall back to the system language.
    /// </summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Until the configuration is read, the UI language is English.
        ApplyCulture(DefaultLanguage);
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

        try
        {
            _services?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Disposing the service provider failed");
        }

        _services = null;
        _lifetime.Dispose();
        Log.CloseAndFlush();
        base.OnExit(e);
    }

    /// <summary>
    /// Synchronous part of the start-up: log, configuration, UI language, services. Returns null
    /// after reporting the failure when the application cannot start.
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
            FailStartup("Error_Generic");
            return null;
        }

        try
        {
            IConfigurationRoot configuration = LoadConfiguration();
            ApplyCulture(configuration["Ui:Language"]);
            _services = BuildServices(configuration);

            // Resolved here on purpose: the connection string is validated when the Core services
            // are first created, and an invalid one must be reported as a configuration error.
            return _services.GetRequiredService<IAppStateService>();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Invalid configuration or service set-up");
            FailStartup("Error_Config");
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
            FailStartup("Error_Generic");
        }
    }

    private async Task StartAsync(IAppStateService appState)
    {
        DatabaseState state = await appState.GetDatabaseStateAsync(_lifetime.Token);
        WindowNavigator navigator = _services!.GetRequiredService<WindowNavigator>();

        switch (state.Status)
        {
            case DatabaseStatus.Ready:
                navigator.Show<LoginWindow>();
                break;
            case DatabaseStatus.FirstRun:
                navigator.Show<FirstAdminWindow>();
                break;
            case DatabaseStatus.SchemaMismatch:
                Log.Error("Database schema version {Version} does not match expected {Expected}", state.SchemaVersion, SchemaInfo.ExpectedVersion);
                FailStartup("Error_SchemaMismatch");
                return;
            case DatabaseStatus.Unreachable:
                Log.Error("The database is unreachable at start-up");
                FailStartup("Error_Database");
                return;
            default:
                Log.Error("Unknown database status {Status}", state.Status);
                FailStartup("Error_Generic");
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

    private static IConfigurationRoot LoadConfiguration()
    {
        return new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false)
            .Build();
    }

    private static ServiceProvider BuildServices(IConfiguration configuration)
    {
        DatabaseOptions database = configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>() ?? new DatabaseOptions();
        if (string.IsNullOrWhiteSpace(database.ConnectionString))
        {
            throw new InvalidOperationException("Database:ConnectionString is not configured.");
        }

        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddSerilog(Log.Logger, dispose: false));
        services.AddLicentaCore(o => o.ConnectionString = database.ConnectionString);
        services.AddSingleton<WindowNavigator>();
        services.AddTransient<LoginWindow>();
        services.AddTransient<FirstAdminWindow>();
        services.AddTransient<MainWindow>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static void ApplyCulture(string? language)
    {
        string name = string.Equals(language, "ro", StringComparison.OrdinalIgnoreCase) ? "ro" : DefaultLanguage;
        var culture = CultureInfo.GetCultureInfo(name);
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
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
            Dialogs.ShowError("Error_Generic");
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
            Dialogs.ShowError(messageKey);
        }
        finally
        {
            // With OnExplicitShutdown the process would otherwise stay alive without a window.
            Shutdown();
        }
    }
}
