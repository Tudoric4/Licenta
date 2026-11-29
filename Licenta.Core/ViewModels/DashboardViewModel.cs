using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Auth;
using Licenta.Core.Logging;
using Licenta.Core.Ml;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Licenta.Core.ViewModels;

/// <summary>What the ML environment check is doing right now.</summary>
public enum MlCheckStage
{
    None,
    StartingServer,
    ReadingGpu,
    LoadingTorch,
    CheckingCuda,
    TestingGpu,
}

/// <summary>
/// Start page: the state of the ML server and, on request, of the graphics card and of PyTorch.
/// </summary>
/// <remarks>
/// Opening the page never starts the server; it only shows its state. "Check ML environment"
/// starts it, reads the card through NVML, runs the PyTorch check job and then lets go of the
/// server, which stops by itself after the idle period.
/// </remarks>
public sealed partial class DashboardViewModel : PageViewModel
{
    /// <summary>Every property whose text depends on the language or on the data of the last check.</summary>
    private static readonly string[] TextProperties =
    [
        nameof(WelcomeText), nameof(ServerStateText), nameof(IdleInfoText), nameof(LastCheckedText), nameof(StageText),
        nameof(ErrorText), nameof(HasGpu), nameof(GpuName), nameof(VramText), nameof(DriverText), nameof(CudaText),
        nameof(GpuWarningText), nameof(TorchOkText), nameof(TorchWarningText), nameof(IsProgressIndeterminate),
    ];

    private readonly IMlServerHost _server;
    private readonly IMlClient _client;
    private readonly TimeProvider _timeProvider;
    private readonly ViewScope _scope;
    private readonly ILogger<DashboardViewModel> _logger;
    private readonly SynchronizationContext? _uiContext;
    private readonly string _username;
    private readonly int _idleMinutes;

    private MlServerStatus _serverStatus;
    private MlGpuInfo? _gpu;
    private MlEnvironmentReport? _report;
    private DateTimeOffset? _checkedAt;
    private MlCheckStage _stage;
    private string? _errorKey;
    private bool _disposed;

    public DashboardViewModel(
        ISessionContext session,
        ILocalizer localizer,
        IMlServerHost server,
        IMlClient client,
        IOptions<MlOptions> options,
        TimeProvider timeProvider,
        ViewScope scope,
        ILogger<DashboardViewModel> logger)
        : base(localizer)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _username = session.CurrentUser?.Username ?? string.Empty;
        _idleMinutes = options.Value.IdleShutdownMinutes;

        // The view-model is created on the UI thread; the server reports from other threads.
        _uiContext = SynchronizationContext.Current;
        _serverStatus = _server.Status;
        _server.StatusChanged += OnServerStatusChanged;
    }

    public override AppPage Page => AppPage.Dashboard;

    public string WelcomeText => Localizer.Format(TextKeys.DashboardWelcome, _username);

    public string ServerStateText => Localizer[TextKeys.ForMlServerState(_serverStatus.State)];

    public string IdleInfoText => Localizer.Format(TextKeys.DashboardMlIdleInfo, _idleMinutes);

    public string LastCheckedText => _checkedAt is { } at
        ? Localizer.Format(TextKeys.DashboardMlLastChecked, TimeZoneInfo.ConvertTime(at, _timeProvider.LocalTimeZone).ToString("g", Localizer.Culture))
        : Localizer[TextKeys.DashboardMlNotChecked];

    /// <summary>True while the check is running.</summary>
    [ObservableProperty]
    public partial bool IsChecking { get; private set; }

    /// <summary>Progress of the PyTorch job, 0 to 1.</summary>
    [ObservableProperty]
    public partial double CheckProgress { get; private set; }

    /// <summary>True in the stages that have no measurable progress (the server starting, NVML).</summary>
    public bool IsProgressIndeterminate => _stage is MlCheckStage.StartingServer or MlCheckStage.ReadingGpu;

    public string? StageText => _stage switch
    {
        MlCheckStage.StartingServer => Localizer[TextKeys.DashboardMlStageStartingServer],
        MlCheckStage.ReadingGpu => Localizer[TextKeys.DashboardMlStageReadingGpu],
        MlCheckStage.LoadingTorch => Localizer[TextKeys.DashboardMlStageLoadingTorch],
        MlCheckStage.CheckingCuda => Localizer[TextKeys.DashboardMlStageCheckingCuda],
        MlCheckStage.TestingGpu => Localizer[TextKeys.DashboardMlStageTestingGpu],
        _ => null,
    };

    /// <summary>Why the last check failed or, without one, why the server is in the error state.</summary>
    public string? ErrorText
    {
        get
        {
            string? key = _errorKey ?? (_serverStatus.Error is { } kind && !IsChecking ? TextKeys.ForMlError(kind) : null);
            return key is null ? null : Localizer[key];
        }
    }

    /// <summary>True when the last check found an NVIDIA card; the rows below are shown only then.</summary>
    public bool HasGpu => _gpu is { Available: true };

    public string? GpuName => HasGpu ? _gpu!.Name : null;

    public string? VramText => _gpu is { Available: true, VramFreeMb: { } free, VramTotalMb: { } total }
        ? Localizer.Format(TextKeys.DashboardMlVramValue, free, total)
        : null;

    public string? DriverText => HasGpu ? _gpu!.DriverVersion : null;

    public string? CudaText => HasGpu ? _gpu!.CudaDriverVersion : null;

    public string? GpuWarningText => _gpu is { Available: false } ? Localizer[TextKeys.DashboardMlNoGpu] : null;

    /// <summary>Set when PyTorch computed on the graphics card.</summary>
    public string? TorchOkText => _report is { TorchInstalled: true, CudaAvailable: true, GpuTestPassed: true } report
        ? Localizer.Format(TextKeys.DashboardMlTorchOk, report.TorchVersion, report.CudaVersion)
        : null;

    /// <summary>Set when PyTorch is missing or cannot use the graphics card.</summary>
    public string? TorchWarningText => _report switch
    {
        null => null,
        { TorchInstalled: false } => Localizer[TextKeys.DashboardMlTorchMissing],
        { CudaAvailable: not true } report => Localizer.Format(TextKeys.DashboardMlTorchCpuOnly, report.TorchVersion),
        { GpuTestPassed: false } report => Localizer.Format(TextKeys.DashboardMlTorchGpuFailed, report.TorchVersion),
        _ => null,
    };

    /// <summary>
    /// Starts the server if needed, reads the graphics card and runs the PyTorch check. Can be
    /// cancelled (the generated <c>CheckEnvironmentCancelCommand</c>) and is cancelled when the
    /// window closes.
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task CheckEnvironmentAsync(CancellationToken cancellationToken)
    {
        if (IsChecking || _disposed)
        {
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _scope.Token);
        CancellationToken token = linked.Token;

        _errorKey = null;
        CheckProgress = 0;
        IsChecking = true;
        SetStage(MlCheckStage.StartingServer);
        try
        {
            // Held for the whole check, so the server is not stopped between its steps.
            using IMlServerLease lease = await _server.AcquireAsync(token);

            SetStage(MlCheckStage.ReadingGpu);
            _gpu = await _client.GetGpuAsync(token);
            _report = null;
            _checkedAt = _timeProvider.GetUtcNow();

            SetStage(MlCheckStage.LoadingTorch);
            MlJob job = await _client.RunJobAsync(MlApi.EnvironmentCheckJob, null, new JobProgress(this), token);
            if (job.ReadEnvironmentReport() is { } report)
            {
                _report = report;
            }
            else
            {
                _logger.MlCheckJobNotSucceeded(job.State, job.Error?.Code);
                _errorKey = TextKeys.MlErrorGeneric;
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the user or by the window closing: there is nothing to report.
        }
        catch (MlServerException ex)
        {
            _logger.MlCheckFailed(ex.Kind, ex);
            _errorKey = TextKeys.ForMlError(ex.Kind);
        }
        finally
        {
            IsChecking = false;
            CheckProgress = 0;
            SetStage(MlCheckStage.None);
        }
    }

    protected override void OnUiLanguageChanged() => RaiseTextsChanged();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _server.StatusChanged -= OnServerStatusChanged;
        }

        base.Dispose(disposing);
    }

    private void OnServerStatusChanged(object? sender, EventArgs e)
    {
        if (_uiContext is null)
        {
            ApplyServerStatus();
        }
        else
        {
            _uiContext.Post(static state => ((DashboardViewModel)state!).ApplyServerStatus(), this);
        }
    }

    /// <summary>Reads the current status, not the one of the notification: notifications may arrive late.</summary>
    private void ApplyServerStatus()
    {
        if (_disposed)
        {
            return;
        }

        _serverStatus = _server.Status;
        OnPropertyChanged(nameof(ServerStateText));
        OnPropertyChanged(nameof(ErrorText));
    }

    private void OnJobProgress(MlJob job)
    {
        CheckProgress = job.Progress;
        MlCheckStage stage = job.Stage switch
        {
            MlApi.StageLoadingTorch => MlCheckStage.LoadingTorch,
            MlApi.StageCheckingCuda => MlCheckStage.CheckingCuda,
            MlApi.StageTestingGpu => MlCheckStage.TestingGpu,
            _ => _stage,
        };

        if (stage != _stage && !job.IsFinished)
        {
            SetStage(stage);
        }
    }

    private void SetStage(MlCheckStage stage)
    {
        _stage = stage;
        RaiseTextsChanged();
    }

    private void RaiseTextsChanged()
    {
        foreach (string property in TextProperties)
        {
            OnPropertyChanged(property);
        }
    }

    /// <summary>Reports on the calling thread; <see cref="Progress{T}"/> would go through the thread pool when there is no UI context.</summary>
    private sealed class JobProgress(DashboardViewModel owner) : IProgress<MlJob>
    {
        public void Report(MlJob value) => owner.OnJobProgress(value);
    }
}
