using CommunityToolkit.Mvvm.ComponentModel;
using Licenta.Core.Camera;
using Licenta.Core.Dataset;
using Licenta.Core.Ui;

namespace Licenta.Core.ViewModels;

/// <summary>
/// The choice between a local camera and the network camera of the station, as the Dataset and
/// the Inspection pages offer it. The address shown never contains credentials.
/// </summary>
public sealed partial class CameraChoiceViewModel : ObservableObject
{
    private readonly ICameraService _camera;
    private readonly ILocalizer _localizer;

    /// <summary>True once the user picked a kind: the default no longer applies.</summary>
    private bool _chosen;
    private bool _synchronizing;

    /// <summary>The open camera whose state is shown; null when none is open.</summary>
    private ICameraSession? _watched;

    public CameraChoiceViewModel(ICameraService camera, ILocalizer localizer)
    {
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
    }

    /// <summary>True: the network camera of the station; false: a local camera, by its number.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocal))]
    public partial bool IsNetwork { get; set; }

    public bool IsLocal
    {
        get => !IsNetwork;
        set => IsNetwork = !value;
    }

    /// <summary>The address of the network camera set on this station, without credentials; null when none is set.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNetworkCamera), nameof(NetworkText))]
    public partial string? NetworkAddress { get; private set; }

    public bool HasNetworkCamera => NetworkAddress is not null;

    /// <summary>The address, or the text that says no network camera is set.</summary>
    public string NetworkText => NetworkAddress ?? _localizer[TextKeys.CameraNetworkNotSet];

    /// <summary>
    /// True while the open camera's stream is broken and is being opened again: the picture on
    /// the screen is the last one received, not a live one.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReconnectingMessage))]
    public partial bool IsReconnecting { get; private set; }

    /// <summary>The notice shown while <see cref="IsReconnecting"/>; null otherwise.</summary>
    public string? ReconnectingMessage => IsReconnecting ? _localizer[TextKeys.CameraReconnecting] : null;

    /// <summary>The camera to open for the choice shown, with the number the page holds for a local one.</summary>
    public CameraSource ToSource(int localIndex) => IsNetwork ? CameraSource.Network : CameraSource.Local(localIndex);

    /// <summary>
    /// Reads what is set on the station. Until the user chooses, the network camera is offered
    /// first when one is set, and again whenever it is set anew or to another address; without
    /// one, the choice goes back to the local camera.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        NetworkCameraInfo? info;
        try
        {
            info = await _camera.GetNetworkCameraAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // A camera that was just set, or set to another address, is offered first again: the
        // earlier choice was made without it.
        if (!string.Equals(NetworkAddress, info?.Address, StringComparison.Ordinal))
        {
            _chosen = false;
        }

        NetworkAddress = info?.Address;
        if (!_chosen || info is null)
        {
            _synchronizing = true;
            IsNetwork = info is not null;
            _synchronizing = false;
        }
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

    /// <summary>After the interface language changed.</summary>
    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(NetworkText));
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
