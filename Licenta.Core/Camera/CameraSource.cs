using Licenta.Core.Dataset;

namespace Licenta.Core.Camera;

/// <summary>Where the pictures of a camera come from.</summary>
public enum CameraKind
{
    /// <summary>A camera of this computer (USB or built in), chosen by its number.</summary>
    Local = 0,

    /// <summary>One of the network cameras of this station (RTSP), as an administrator set it on the Cameras page.</summary>
    Network = 1,
}

/// <summary>
/// The camera to open. A network source carries only the identifier of the camera: the camera
/// service reads its address and credentials itself, so a page never holds them.
/// </summary>
public readonly record struct CameraSource
{
    /// <summary>The largest index of a local camera the application tries.</summary>
    public const int MaxDeviceIndex = 9;

    private CameraSource(CameraKind kind, int deviceIndex, Guid networkId)
    {
        Kind = kind;
        DeviceIndex = deviceIndex;
        NetworkId = networkId;
    }

    public CameraKind Kind { get; }

    /// <summary>Index of the local camera (0 is the first); 0 for a network source.</summary>
    public int DeviceIndex { get; }

    /// <summary>Identifier of the network camera (<see cref="NetworkCameraInfo.Id"/>); empty for a local source.</summary>
    public Guid NetworkId { get; }

    /// <summary>The network camera of this station with the given identifier.</summary>
    public static CameraSource Network(Guid id) => new(CameraKind.Network, 0, id);

    /// <summary>The local camera with the given index; an index outside 0..<see cref="MaxDeviceIndex"/> is brought into it.</summary>
    public static CameraSource Local(int deviceIndex) => new(CameraKind.Local, Math.Clamp(deviceIndex, 0, MaxDeviceIndex), Guid.Empty);
}

/// <summary>A camera of this computer, as Windows names it; <see cref="Index"/> is the one to open it with.</summary>
public sealed record LocalCameraInfo(int Index, string Name);

/// <summary>Why a camera was or was not opened.</summary>
public enum CameraOpenStatus
{
    Opened,

    /// <summary>There is no local camera with that index, or it cannot be opened (in use, unplugged).</summary>
    NotFound,

    /// <summary>That network camera is not set on this station (removed meanwhile, or what is stored cannot be read by this Windows account).</summary>
    NotConfigured,

    /// <summary>The network camera did not answer in time, refused the credentials or sent nothing usable.</summary>
    Unreachable,
}

/// <summary>The answer of <see cref="ICameraService.OpenAsync"/>; <see cref="Session"/> is set exactly when the status is Opened.</summary>
public sealed record CameraOpenResult(CameraOpenStatus Status, ICameraSession? Session)
{
    public static CameraOpenResult Failed(CameraOpenStatus status) => new(status, null);

    public static CameraOpenResult Opened(ICameraSession session) => new(CameraOpenStatus.Opened, session ?? throw new ArgumentNullException(nameof(session)));
}
