using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Auth;
using Licenta.Core.Camera;
using Licenta.Core.Dataset;
using Licenta.Core.Ui;

namespace Licenta.Core.ViewModels;

/// <summary>
/// The Cameras page (administrators only): the network cameras of this station, each with a name
/// the user picks it by, and the cameras of this computer as Windows lists them. Every change is
/// checked again by the store (role) after the session is verified with the database.
/// </summary>
public sealed partial class CamerasViewModel : PageViewModel
{
    /// <summary>How long "Test" waits for the first picture of a camera that did open.</summary>
    internal static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private readonly INetworkCameraStore _store;
    private readonly ICameraService _camera;
    private readonly ISessionGuard _guard;
    private readonly IDialogService _dialogs;
    private readonly TimeProvider _time;
    private readonly ViewScope _scope;

    private IReadOnlyList<LocalCameraInfo>? _localInfo = [];

    /// <summary>True while the fields are filled from the camera picked: that is not an edit.</summary>
    private bool _loadingEditor;

    public CamerasViewModel(
        INetworkCameraStore store,
        ICameraService camera,
        ISessionGuard guard,
        ISessionContext session,
        IDialogService dialogs,
        TimeProvider time,
        ILocalizer localizer,
        ViewScope scope)
        : base(localizer)
    {
        ArgumentNullException.ThrowIfNull(session);
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        IsAdministrator = session.IsInRole(Role.Admin);
    }

    public override AppPage Page => AppPage.Cameras;

    /// <summary>
    /// Raised whenever the editor is filled anew (another camera picked, a new one, cancel, after a
    /// save): the page empties the password box, which the view-model never holds.
    /// </summary>
    public event EventHandler? EditorReset;

    /// <summary>The page is offered to administrators only; this keeps its buttons off for anyone else.</summary>
    public bool IsAdministrator { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(AddCameraCommand), nameof(TestCameraCommand), nameof(RemoveCameraCommand), nameof(RefreshLocalCommand), nameof(TestLocalCommand))]
    public partial bool IsBusy { get; private set; }

    public bool CanEdit => IsAdministrator && !IsBusy;

    // ----- network cameras -----

    public ObservableCollection<NetworkCameraInfo> NetworkCameras { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    [NotifyCanExecuteChangedFor(nameof(AddCameraCommand))]
    public partial int NetworkCount { get; private set; }

    /// <summary>"3 of 16 cameras".</summary>
    public string CountText => Localizer.Format(TextKeys.CamerasCount, NetworkCount, NetworkCameraStore.MaxCameras);

    public bool HasNoNetworkCamera => NetworkCount == 0;

    /// <summary>The camera shown in the editor; null while a new one is being added or nothing is picked.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCameraCommand), nameof(RemoveCameraCommand))]
    public partial NetworkCameraInfo? SelectedNetworkCamera { get; set; }

    /// <summary>True while the editor is open: for the camera picked, or for a new one.</summary>
    [ObservableProperty]
    public partial bool IsEditorOpen { get; private set; }

    /// <summary>True while the editor holds a camera that is not stored yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditorTitle))]
    public partial bool IsNewCamera { get; private set; }

    public string EditorTitle => Localizer[IsNewCamera ? TextKeys.CamerasNewTitle : TextKeys.CamerasEditTitle];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestHint))]
    [NotifyCanExecuteChangedFor(nameof(TestCameraCommand))]
    public partial string CameraName { get; set; } = string.Empty;

    /// <summary>As typed: <c>rtsp://host[:port]/path</c>, without user name and password.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestHint))]
    [NotifyCanExecuteChangedFor(nameof(TestCameraCommand))]
    public partial string CameraAddress { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestHint))]
    [NotifyCanExecuteChangedFor(nameof(TestCameraCommand))]
    public partial string CameraUserName { get; set; } = string.Empty;

    /// <summary>True when the camera in the editor has a stored password. The password itself is never read back.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraPasswordHint))]
    public partial bool CameraHasPassword { get; private set; }

    /// <summary>Ticked to store the camera without the password it has now; offered only when it has one.</summary>
    [ObservableProperty]
    public partial bool ClearCameraPassword { get; set; }

    public string CameraPasswordHint => Localizer[CameraHasPassword ? TextKeys.CamerasPasswordKept : TextKeys.CamerasPasswordNone];

    /// <summary>Why "Test" is not offered: the fields hold what is not stored yet. Null when it is offered.</summary>
    public string? TestHint => IsEditorOpen && (IsNewCamera || IsEdited) ? Localizer[TextKeys.CamerasTestSaveFirst] : null;

    [ObservableProperty]
    public partial string? NetworkError { get; private set; }

    [ObservableProperty]
    public partial string? NetworkInfo { get; private set; }

    // ----- local cameras -----

    /// <summary>The cameras of this computer, by the names the other pages show.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LocalEmptyText))]
    public partial IReadOnlyList<CameraOption> LocalCameras { get; private set; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestLocalCommand))]
    public partial CameraOption? SelectedLocalCamera { get; set; }

    /// <summary>Shown instead of the list: none found, or Windows could not be asked. Null when the list has cameras Windows named.</summary>
    public string? LocalEmptyText => _localInfo is null
        ? Localizer[TextKeys.CamerasLocalListFailed]
        : _localInfo.Count == 0 ? Localizer[TextKeys.CameraLocalNone] : null;

    [ObservableProperty]
    public partial string? LocalError { get; private set; }

    [ObservableProperty]
    public partial string? LocalInfo { get; private set; }

    /// <summary>True when the fields differ from the camera stored.</summary>
    private bool IsEdited => SelectedNetworkCamera is { } stored
        && (!string.Equals(CameraName.Trim(), stored.Name, StringComparison.Ordinal)
            || !string.Equals(CameraAddress.Trim(), stored.Address, StringComparison.Ordinal)
            || !string.Equals(CameraUserName.Trim(), stored.UserName ?? string.Empty, StringComparison.Ordinal));

    public override async Task OnNavigatedToAsync()
    {
        ClearMessages();
        if (!IsAdministrator || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var local = ReadLocalAsync(_scope.Token);
            try
            {
                await LoadNetworkAsync(SelectedNetworkCamera?.Id, _scope.Token);
            }
            finally
            {
                // Awaited also when the network list failed, so its outcome is never left unobserved.
                await local;
            }
        }
        catch (OperationCanceledException)
        {
            // The window was closed meanwhile.
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Opens an empty editor for a new camera.</summary>
    [RelayCommand(CanExecute = nameof(CanAddCamera))]
    public void AddCamera()
    {
        ClearMessages();
        _loadingEditor = true;
        SelectedNetworkCamera = null;
        _loadingEditor = false;
        Fill(null);
        IsNewCamera = true;
        IsEditorOpen = true;
        OnPropertyChanged(nameof(TestHint));
    }

    /// <summary>
    /// Stores the camera in the editor, new or changed. An empty <paramref name="password"/> keeps
    /// the stored one (same host, port and user name only) unless <see cref="ClearCameraPassword"/>
    /// asks for none. Returns true when it was stored.
    /// </summary>
    public async Task<bool> SaveCameraAsync(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (!CanEdit || !IsEditorOpen)
        {
            return false;
        }

        ClearMessages();
        if (!NetworkCameraNames.TryNormalize(CameraName, out _))
        {
            // Said before anything is sent: a camera is picked by its name, so one is required.
            NetworkError = Localizer[TextKeys.CamerasErrorName];
            return false;
        }

        IsBusy = true;
        try
        {
            // The role is the one the database knows now, not the one of the login.
            await _guard.VerifySessionAsync(_scope.Token);
            var editing = IsNewCamera ? null : SelectedNetworkCamera;
            var hadPassword = editing?.HasPassword ?? false;
            var clear = ClearCameraPassword && password.Length == 0;
            var result = await _store.SaveAsync(
                editing?.Id,
                CameraName,
                CameraAddress,
                CameraUserName,
                password.Length != 0 ? password : clear ? string.Empty : null,
                _scope.Token);
            if (result.Status != NetworkCameraSaveStatus.Saved)
            {
                NetworkError = Localizer[ErrorKey(result.Status)];
                if (result.Status == NetworkCameraSaveStatus.NotFound)
                {
                    await LoadNetworkAsync(null, _scope.Token);
                }

                return false;
            }

            await LoadNetworkAsync(result.Id, _scope.Token);

            // Said in words: a camera that suddenly asks for its password again would otherwise
            // look like a fault.
            var dropped = hadPassword && password.Length == 0 && !clear && !CameraHasPassword && CameraUserName.Length != 0;
            NetworkInfo = Localizer[dropped ? TextKeys.CamerasSavedPasswordDropped : TextKeys.CamerasSaved];
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Closes the editor of a new camera without storing it, or puts back what is stored.</summary>
    [RelayCommand]
    public void CancelEdit()
    {
        ClearMessages();
        if (IsNewCamera)
        {
            IsNewCamera = false;
            IsEditorOpen = false;
            Fill(null);
        }
        else
        {
            Fill(SelectedNetworkCamera);
        }

        OnPropertyChanged(nameof(TestHint));
    }

    /// <summary>Opens the stored camera picked, waits for one picture and says what arrived.</summary>
    [RelayCommand(CanExecute = nameof(CanTestCamera))]
    public async Task TestCameraAsync()
    {
        if (!CanTestCamera() || SelectedNetworkCamera is not { } camera)
        {
            return;
        }

        ClearMessages();
        IsBusy = true;
        try
        {
            var (error, info) = await TestAsync(CameraSource.Network(camera.Id), _scope.Token);
            NetworkError = error;
            NetworkInfo = info;
        }
        catch (OperationCanceledException)
        {
            // The window was closed while the camera was answering.
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Forgets the camera picked and its credentials, after the user confirms.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveCamera))]
    public async Task RemoveCameraAsync()
    {
        if (!CanRemoveCamera() || SelectedNetworkCamera is not { } camera)
        {
            return;
        }

        ClearMessages();
        IsBusy = true;
        try
        {
            if (!await _dialogs.ConfirmAsync(
                    Localizer[TextKeys.CamerasRemoveConfirmTitle],
                    Localizer.Format(TextKeys.CamerasRemoveConfirmMessage, camera.Name),
                    Localizer[TextKeys.CamerasRemove],
                    Localizer[TextKeys.CommonCancel],
                    _scope.Token))
            {
                return;
            }

            await _guard.VerifySessionAsync(_scope.Token);
            var status = await _store.RemoveAsync(camera.Id, _scope.Token);
            if (status != NetworkCameraSaveStatus.Saved)
            {
                NetworkError = Localizer[ErrorKey(status)];
                return;
            }

            await LoadNetworkAsync(null, _scope.Token);
            NetworkInfo = Localizer.Format(TextKeys.CamerasRemoved, camera.Name);
        }
        catch (OperationCanceledException)
        {
            // The window was closed meanwhile.
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Asks Windows again: a camera plugged in after the page was opened.</summary>
    [RelayCommand(CanExecute = nameof(CanUseLocal))]
    public async Task RefreshLocalAsync()
    {
        ClearMessages();
        IsBusy = true;
        try
        {
            await ReadLocalAsync(_scope.Token);
        }
        catch (OperationCanceledException)
        {
            // The window was closed meanwhile.
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Opens the local camera picked, waits for one picture and says what arrived.</summary>
    [RelayCommand(CanExecute = nameof(CanTestLocal))]
    public async Task TestLocalAsync()
    {
        if (!CanTestLocal() || SelectedLocalCamera is not { } camera)
        {
            return;
        }

        ClearMessages();
        IsBusy = true;
        try
        {
            var (error, info) = await TestAsync(camera.Source, _scope.Token);
            LocalError = error;
            LocalInfo = info;
        }
        catch (OperationCanceledException)
        {
            // The window was closed while the camera was answering.
        }
        finally
        {
            IsBusy = false;
        }
    }

    protected override void OnUiLanguageChanged()
    {
        LocalCameras = CameraChoiceViewModel.BuildLocal(_localInfo, Localizer);
        SelectedLocalCamera = LocalCameras.FirstOrDefault(option => option.Source == SelectedLocalCamera?.Source) ?? (LocalCameras.Count > 0 ? LocalCameras[0] : null);
        OnPropertyChanged(nameof(EditorTitle));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(CameraPasswordHint));
        OnPropertyChanged(nameof(TestHint));
        OnPropertyChanged(nameof(LocalEmptyText));
        ClearMessages();
    }

    partial void OnSelectedNetworkCameraChanged(NetworkCameraInfo? value)
    {
        if (_loadingEditor)
        {
            return;
        }

        // Picking a camera in the list leaves a new one that was being typed.
        ClearMessages();
        IsNewCamera = false;
        Fill(value);
        IsEditorOpen = value is not null;
        OnPropertyChanged(nameof(TestHint));
    }

    partial void OnNetworkCountChanged(int value) => OnPropertyChanged(nameof(HasNoNetworkCamera));

    private bool CanAddCamera() => CanEdit && NetworkCount < NetworkCameraStore.MaxCameras;

    private bool CanTestCamera() => CanEdit && SelectedNetworkCamera is not null && !IsNewCamera && !IsEdited;

    private bool CanRemoveCamera() => CanEdit && SelectedNetworkCamera is not null && !IsNewCamera;

    private bool CanUseLocal() => CanEdit;

    private bool CanTestLocal() => CanEdit && SelectedLocalCamera is not null;

    /// <summary>Reads the list again and picks <paramref name="select"/> when it is still there.</summary>
    private async Task LoadNetworkAsync(Guid? select, CancellationToken token)
    {
        var cameras = await _store.ListAsync(token);
        _loadingEditor = true;
        try
        {
            NetworkCameras.Clear();
            foreach (var camera in cameras)
            {
                NetworkCameras.Add(camera);
            }

            NetworkCount = cameras.Count;
            SelectedNetworkCamera = select is { } id ? cameras.FirstOrDefault(camera => camera.Id == id) : null;
        }
        finally
        {
            _loadingEditor = false;
        }

        IsNewCamera = false;
        Fill(SelectedNetworkCamera);
        IsEditorOpen = SelectedNetworkCamera is not null;
        OnPropertyChanged(nameof(TestHint));
        TestCameraCommand.NotifyCanExecuteChanged();
    }

    private async Task ReadLocalAsync(CancellationToken token)
    {
        var previous = SelectedLocalCamera?.Source;
        _localInfo = await _camera.ListLocalCamerasAsync(token);
        LocalCameras = CameraChoiceViewModel.BuildLocal(_localInfo, Localizer);
        SelectedLocalCamera = LocalCameras.FirstOrDefault(option => option.Source == previous) ?? (LocalCameras.Count > 0 ? LocalCameras[0] : null);
        OnPropertyChanged(nameof(LocalEmptyText));
    }

    private void Fill(NetworkCameraInfo? camera)
    {
        // A password typed for one camera never stays in the box for another.
        EditorReset?.Invoke(this, EventArgs.Empty);
        CameraName = camera?.Name ?? string.Empty;
        CameraAddress = camera?.Address ?? string.Empty;
        CameraUserName = camera?.UserName ?? string.Empty;
        CameraHasPassword = camera?.HasPassword ?? false;
        ClearCameraPassword = false;
    }

    private void ClearMessages()
    {
        NetworkError = null;
        NetworkInfo = null;
        LocalError = null;
        LocalInfo = null;
    }

    private static string ErrorKey(NetworkCameraSaveStatus status) => status switch
    {
        NetworkCameraSaveStatus.InvalidName => TextKeys.CamerasErrorName,
        NetworkCameraSaveStatus.DuplicateName => TextKeys.CamerasErrorDuplicateName,
        NetworkCameraSaveStatus.TooMany => TextKeys.CamerasErrorTooMany,
        NetworkCameraSaveStatus.NotFound => TextKeys.CamerasErrorNotFound,
        NetworkCameraSaveStatus.InvalidAddress => TextKeys.CamerasErrorAddress,
        NetworkCameraSaveStatus.InvalidCredentials => TextKeys.CamerasErrorCredentials,
        NetworkCameraSaveStatus.NotAuthorized => TextKeys.ErrorNotAuthorized,
        _ => TextKeys.CamerasErrorStorage,
    };

    /// <summary>Opens the camera, waits for its first picture and closes it: (error, info), one of them set.</summary>
    private async Task<(string? Error, string? Info)> TestAsync(CameraSource source, CancellationToken token)
    {
        var opened = await _camera.OpenAsync(source, token);
        if (opened.Session is not { } session)
        {
            return (Localizer[opened.Status switch
            {
                CameraOpenStatus.NotConfigured => TextKeys.CameraErrorNotConfigured,
                CameraOpenStatus.Unreachable => TextKeys.CameraErrorUnreachable,
                _ => TextKeys.DatasetErrorCamera,
            }], null);
        }

        await using (session)
        {
            return await WaitForPictureAsync(session, token) is { } frame
                ? (null, Localizer.Format(TextKeys.CamerasTestOk, frame.Width, frame.Height))
                : (Localizer[TextKeys.CamerasTestNoPicture], null);
        }
    }

    /// <summary>The first picture of the session, or null when none arrived in time or the camera stopped.</summary>
    private async Task<CameraFrame?> WaitForPictureAsync(ICameraSession session, CancellationToken token)
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(object? sender, EventArgs e) => arrived.TrySetResult();
        session.FrameAvailable += OnFrame;
        try
        {
            if (session.GetLatestFrame() is { } ready)
            {
                return ready;
            }

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
            var timeout = Task.Delay(TestTimeout, _time, waiting.Token);
            var first = await Task.WhenAny(arrived.Task, session.Lost, timeout);
            await waiting.CancelAsync();
            token.ThrowIfCancellationRequested();
            return ReferenceEquals(first, arrived.Task) ? session.GetLatestFrame() : null;
        }
        finally
        {
            session.FrameAvailable -= OnFrame;
        }
    }
}
