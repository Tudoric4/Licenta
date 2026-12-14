using Licenta.Core.Dataset;

namespace Licenta.Core.Camera;

/// <summary>Where the pictures of a camera come from.</summary>
public enum CameraKind
{
    /// <summary>A camera of this computer (USB or built in), chosen by its number.</summary>
    Local = 0,

    /// <summary>The network camera of this station (RTSP), as an administrator set it in Settings.</summary>
    Network = 1,
}

/// <summary>
/// The camera to open. A network source carries no address: the camera service reads the address
/// and the credentials of the station itself, so a page never holds them.
/// </summary>
public readonly record struct CameraSource
{
    /// <summary>The largest index of a local camera the application tries.</summary>
    public const int MaxDeviceIndex = 9;

    private CameraSource(CameraKind kind, int deviceIndex)
    {
        Kind = kind;
        DeviceIndex = deviceIndex;
    }

    public CameraKind Kind { get; }

    /// <summary>Index of the local camera (0 is the first); 0 for a network source.</summary>
    public int DeviceIndex { get; }

    /// <summary>The network camera of this station.</summary>
    public static CameraSource Network { get; } = new(CameraKind.Network, 0);

    /// <summary>The local camera with the given index; an index outside 0..<see cref="MaxDeviceIndex"/> is brought into it.</summary>
    public static CameraSource Local(int deviceIndex) => new(CameraKind.Local, Math.Clamp(deviceIndex, 0, MaxDeviceIndex));
}

/// <summary>Why a camera was or was not opened.</summary>
public enum CameraOpenStatus
{
    Opened,

    /// <summary>There is no local camera with that index, or it cannot be opened (in use, unplugged).</summary>
    NotFound,

    /// <summary>No network camera is set on this station (or what is stored cannot be read by this Windows account).</summary>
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
