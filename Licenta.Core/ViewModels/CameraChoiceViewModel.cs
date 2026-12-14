using CommunityToolkit.Mvvm.ComponentModel;
using Licenta.Core.Camera;
using Licenta.Core.Dataset;
using Licenta.Core.Ui;

namespace Licenta.Core.ViewModels;

/// <summary>One camera the user can pick: a local one by its index, or a network one by its identifier.</summary>
/// <param name="Detail">The address of a network camera (never with credentials); null for a local one.</param>
public sealed record CameraOption(CameraSource Source, string Name, string? Detail)
{
    public override string ToString() => Name;
}

/// <summary>
/// The choice of camera on the Dataset and the Inspection pages: first the kind (local or
/// network), then one camera of that kind from a list of names. The lists are read again at every
/// visit of the page; what the user picked stays picked while it still exists.
/// </summary>
public sealed partial class CameraChoiceViewModel : ObservableObject
{
    private readonly ICameraService _camera;
    private readonly ILocalizer _localizer;

    /// <summary>True once the user picked a kind: the default no longer applies.</summary>
    private bool _chosen;
    private bool _synchronizing;

    /// <summary>False until the first refresh: before it, every network camera is "new".</summary>
    private bool _loaded;

    private CameraOption? _selectedLocal;
    private CameraOption? _selectedNetwork;

    /// <summary>The network camera last picked; kept while the list is empty for a moment.</summary>
    private CameraSource? _networkPick;
    private IReadOnlyList<LocalCameraInfo>? _localInfo = [];
    /// <summary>Every network camera seen by this page; identifiers are never reused.</summary>
    private readonly HashSet<Guid> _seenNetwork = [];

    /// <summary>The open camera whose state is shown; null when none is open.</summary>
    private ICameraSession? _watched;

    public CameraChoiceViewModel(ICameraService camera, ILocalizer localizer)
    {
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
    }

    /// <summary>True: a network camera of the station; false: a camera of this computer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocal), nameof(Options), nameof(SelectedOption), nameof(SelectedDetail), nameof(HasOptions), nameof(NoOptionsText))]
    public partial bool IsNetwork { get; set; }

    public bool IsLocal
    {
        get => !IsNetwork;
        set => IsNetwork = !value;
    }

    /// <summary>The cameras of this computer, in index order.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Options), nameof(HasOptions), nameof(NoOptionsText))]
    public partial IReadOnlyList<CameraOption> LocalCameras { get; private set; } = [];

    /// <summary>The network cameras of the station, ordered by name.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Options), nameof(HasNetworkCamera), nameof(NetworkHint), nameof(HasOptions), nameof(NoOptionsText))]
    public partial IReadOnlyList<CameraOption> NetworkCameras { get; private set; } = [];

    /// <summary>The cameras of the kind chosen: the list the user picks from.</summary>
    public IReadOnlyList<CameraOption> Options => IsNetwork ? NetworkCameras : LocalCameras;

    public bool HasOptions => Options.Count > 0;

    public bool HasNetworkCamera => NetworkCameras.Count > 0;

    /// <summary>Why the network kind cannot be chosen; null when it can.</summary>
    public string? NetworkHint => HasNetworkCamera ? null : _localizer[TextKeys.CameraNetworkNotSet];

    /// <summary>Shown instead of the list when it is empty; null otherwise.</summary>
    public string? NoOptionsText => HasOptions ? null : _localizer[IsNetwork ? TextKeys.CameraNetworkNotSet : TextKeys.CameraLocalNone];

    /// <summary>The camera picked in the list of the kind chosen.</summary>
    public CameraOption? SelectedOption
    {
        get => IsNetwork ? _selectedNetwork : _selectedLocal;
        set => Pick(value, IsNetwork);
    }

    /// <summary>
    /// The local camera picked. The pages bind one list per kind, so a change of kind never
    /// replaces the items of a list: a WPF list whose items are replaced clears its selection
    /// after the new value was shown, and the pick would look lost.
    /// </summary>
    public CameraOption? SelectedLocalOption
    {
        get => _selectedLocal;
        set => Pick(value, network: false);
    }

    /// <summary>The network camera picked; see <see cref="SelectedLocalOption"/>.</summary>
    public CameraOption? SelectedNetworkOption
    {
        get => _selectedNetwork;
        set => Pick(value, network: true);
    }

    /// <summary>
    /// A list control may set null while its items are replaced; that is not a choice of the user
    /// and is ignored, as is a camera of another list.
    /// </summary>
    private void Pick(CameraOption? value, bool network)
    {
        var list = network ? NetworkCameras : LocalCameras;
        var current = network ? _selectedNetwork : _selectedLocal;
        if (value is null && current is not null && SynchronizationContext.Current is { } ui)
        {
            // The list cleared itself while its items were replaced (new names after a language
            // change, for example): the pick is shown again once it has finished.
            ui.Post(_ => NotifyPicks(), null);
        }

        if (value is null || !list.Contains(value) || Equals(value, current))
        {
            return;
        }

        if (network)
        {
            _selectedNetwork = value;
            _networkPick = value.Source;
        }
        else
        {
            _selectedLocal = value;
        }

        NotifyPicks();
    }

    private void NotifyPicks()
    {
        OnPropertyChanged(nameof(SelectedLocalOption));
        OnPropertyChanged(nameof(SelectedNetworkOption));
        OnPropertyChanged(nameof(SelectedOption));
        OnPropertyChanged(nameof(SelectedDetail));
    }

    /// <summary>The address of the network camera picked; null for a local one.</summary>
    public string? SelectedDetail => SelectedOption?.Detail;

    /// <summary>
    /// True while the open camera's stream is broken and is being opened again: the picture on
    /// the screen is the last one received, not a live one.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReconnectingMessage))]
    public partial bool IsReconnecting { get; private set; }

    /// <summary>The notice shown while <see cref="IsReconnecting"/>; null otherwise.</summary>
    public string? ReconnectingMessage => IsReconnecting ? _localizer[TextKeys.CameraReconnecting] : null;

    /// <summary>The camera to open for the choice shown; null when the list is empty.</summary>
    public CameraSource? ToSource() => SelectedOption?.Source;

    /// <summary>
    /// Reads the cameras of this computer and of the station. Until the user chooses a kind, a
    /// network camera is offered first when there is one, and again whenever one is added: the
    /// new one is then the one picked. Without network cameras the choice goes back to the local
    /// ones.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<LocalCameraInfo>? local;
        IReadOnlyList<NetworkCameraInfo> network;
        try
        {
            var localTask = _camera.ListLocalCamerasAsync(cancellationToken);
            network = await _camera.ListNetworkCamerasAsync(cancellationToken);
            local = await localTask;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Compared with every camera seen so far, not only the last list: a list that came back
        // empty once (a file that could not be read) does not make all cameras look new.
        var added = _loaded
            ? network.FirstOrDefault(camera => !_seenNetwork.Contains(camera.Id))
            : null;
        _loaded = true;
        _localInfo = local;
        foreach (var camera in network)
        {
            _seenNetwork.Add(camera.Id);
        }

        var previousLocal = _selectedLocal?.Source;
        var previousNetwork = added is not null ? CameraSource.Network(added.Id) : _selectedNetwork?.Source ?? _networkPick;
        LocalCameras = BuildLocal(local, _localizer);
        NetworkCameras = BuildNetwork(network);
        _selectedLocal = LocalCameras.FirstOrDefault(option => option.Source == previousLocal) ?? (LocalCameras.Count > 0 ? LocalCameras[0] : null);
        _selectedNetwork = NetworkCameras.FirstOrDefault(option => option.Source == previousNetwork) ?? (NetworkCameras.Count > 0 ? NetworkCameras[0] : null);
        if (_selectedNetwork is not null)
        {
            _networkPick = _selectedNetwork.Source;
        }

        if (added is not null)
        {
            // The earlier choice was made without this camera.
            _chosen = false;
        }

        if (!_chosen || !HasNetworkCamera)
        {
            _synchronizing = true;
            IsNetwork = HasNetworkCamera;
            _synchronizing = false;
        }

        NotifyPicks();
    }

    /// <summary>The message for a camera that was not opened.</summary>
    public string ErrorText(CameraOpenStatus status) => _localizer[status switch
    {
        CameraOpenStatus.NotConfigured => TextKeys.CameraErrorNotConfigured,
        CameraOpenStatus.Unreachable => TextKeys.CameraErrorUnreachable,
        _ => TextKeys.DatasetErrorCamera,
    }];

    /// <summary>The message for a camera that stopped delivering pictures while it was in use.</summary>
    public string LostText => _localizer[TextKeys.CameraErrorLost];

    /// <summary>After the interface language changed: the generic names of local cameras are texts too.</summary>
    public void RefreshTexts()
    {
        var previousLocal = _selectedLocal?.Source;
        LocalCameras = BuildLocal(_localInfo, _localizer);
        _selectedLocal = LocalCameras.FirstOrDefault(option => option.Source == previousLocal) ?? (LocalCameras.Count > 0 ? LocalCameras[0] : null);
        NotifyPicks();
        OnPropertyChanged(nameof(NetworkHint));
        OnPropertyChanged(nameof(NoOptionsText));
        OnPropertyChanged(nameof(ReconnectingMessage));
    }

    /// <summary>
    /// Shows the state of a camera that was just opened, until <see cref="Unwatch"/> or until it
    /// is lost. Called on the thread of the interface, which is where the state is then changed.
    /// </summary>
    public void Watch(ICameraSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _watched = session;
        _ = FollowAsync(session);
    }

    /// <summary>The camera was closed: its state is no longer shown.</summary>
    public void Unwatch()
    {
        _watched = null;
        IsReconnecting = false;
    }

    /// <summary>
    /// One option per camera Windows lists. A camera without a name, and the only option offered
    /// when Windows could not be asked, get a generic one; two cameras with the same name are told
    /// apart by their number.
    /// </summary>
    internal static CameraOption[] BuildLocal(IReadOnlyList<LocalCameraInfo>? cameras, ILocalizer localizer)
    {
        cameras ??= [new LocalCameraInfo(0, string.Empty)];
        return cameras
            .Select(camera =>
            {
                var generic = localizer.Format(TextKeys.CameraLocalGeneric, camera.Index + 1);
                if (camera.Name.Length == 0)
                {
                    return new CameraOption(CameraSource.Local(camera.Index), generic, null);
                }

                var shared = cameras.Count(other => string.Equals(other.Name, camera.Name, StringComparison.OrdinalIgnoreCase)) > 1;
                return new CameraOption(CameraSource.Local(camera.Index), shared ? $"{camera.Name} ({camera.Index + 1})" : camera.Name, null);
            })
            .ToArray();
    }

    private static CameraOption[] BuildNetwork(IReadOnlyList<NetworkCameraInfo> cameras) =>
        cameras.Select(static camera => new CameraOption(CameraSource.Network(camera.Id), camera.Name, camera.Address)).ToArray();

    private async Task FollowAsync(ICameraSession session)
    {
        while (ReferenceEquals(_watched, session))
        {
            // The task first, the state after it: a change in between completes the task taken.
            var changed = session.ReconnectingChanged;
            IsReconnecting = session.IsReconnecting;
            await Task.WhenAny(changed, session.Lost);
            if (session.Lost.IsCompleted)
            {
                break;
            }
        }

        // Lost: the page closes it and says so. A session that was replaced is not this one's to reset.
        if (ReferenceEquals(_watched, session))
        {
            IsReconnecting = false;
        }
    }

    partial void OnIsNetworkChanged(bool value)
    {
        if (!_synchronizing)
        {
            _chosen = true;
        }
    }
}
