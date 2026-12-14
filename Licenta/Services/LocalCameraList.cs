using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Licenta.Core.Camera;
using Microsoft.Extensions.Logging;

namespace Licenta.Services;

/// <summary>
/// The video capture devices of this computer as DirectShow lists them. OpenCV opens a local
/// camera through DirectShow by its position in this same list, so the position is the index.
/// </summary>
internal static partial class LocalCameraList
{
    /// <summary>A name longer than this is cut: it is only shown.</summary>
    internal const int MaxNameLength = 128;

    private static readonly Guid SystemDeviceEnumerator = new("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
    private static readonly Guid VideoInputDeviceCategory = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");

    /// <summary>The cameras, in index order; null when DirectShow could not be asked (the reason is logged).</summary>
    public static Task<IReadOnlyList<LocalCameraInfo>?> ReadAsync(ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(logger);

        // Asking the drivers can take a moment; never on the thread of the interface. The device
        // enumerator works in any apartment, so a pool thread will do.
        return Task.Run<IReadOnlyList<LocalCameraInfo>?>(() => Read(logger), cancellationToken);
    }

    private static List<LocalCameraInfo>? Read(ILogger logger)
    {
        object? created = null;
        IEnumMoniker? monikers = null;
        try
        {
            var type = Type.GetTypeFromCLSID(SystemDeviceEnumerator, throwOnError: true)!;
            created = Activator.CreateInstance(type);
            if (created is not ICreateDevEnum devices)
            {
                LogListFailed(logger, "no device enumerator");
                return null;
            }

            var category = VideoInputDeviceCategory;
            var result = devices.CreateClassEnumerator(ref category, out monikers, 0);
            if (result != 0 || monikers is null)
            {
                // S_FALSE: the category is empty, there is no camera.
                return [];
            }

            var cameras = new List<LocalCameraInfo>();
            var one = new IMoniker[1];
            while (cameras.Count <= CameraSource.MaxDeviceIndex && monikers.Next(1, one, IntPtr.Zero) == 0 && one[0] is { } moniker)
            {
                try
                {
                    // A device whose name cannot be read still takes its place: the indexes of
                    // the ones after it must stay the ones OpenCV uses.
                    cameras.Add(new LocalCameraInfo(cameras.Count, ReadName(moniker) ?? string.Empty));
                }
                finally
                {
                    Marshal.ReleaseComObject(moniker);
                    one[0] = null!;
                }
            }

            return cameras;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // COM failures arrive as many exception types (access denied, file not found, invalid
            // argument...); none of them may reach a page.
            LogListFailed(logger, ex.GetType().Name);
            return null;
        }
        finally
        {
            if (monikers is not null)
            {
                Marshal.ReleaseComObject(monikers);
            }

            if (created is not null && Marshal.IsComObject(created))
            {
                Marshal.ReleaseComObject(created);
            }
        }
    }

    /// <summary>The friendly name of the device, cleaned for display; null when it has none.</summary>
    private static string? ReadName(IMoniker moniker)
    {
        object? bagObject = null;
        try
        {
            var bagId = typeof(IPropertyBag).GUID;
            moniker.BindToStorage(null!, null, ref bagId, out bagObject);
            if (bagObject is not IPropertyBag bag)
            {
                return null;
            }

            object? value = null;
            return bag.Read("FriendlyName", ref value, IntPtr.Zero) == 0 && value is string name ? Clean(name) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A device unplugged meanwhile, or one without a readable name: it keeps its place
            // in the list without a name.
            return null;
        }
        finally
        {
            if (bagObject is not null && Marshal.IsComObject(bagObject))
            {
                Marshal.ReleaseComObject(bagObject);
            }
        }
    }

    /// <summary>Without control characters and at most <see cref="MaxNameLength"/> long; null when nothing is left.</summary>
    internal static string? Clean(string name)
    {
        var text = new string(name.Where(static c => !char.IsControl(c)).ToArray()).Trim();
        if (text.Length > MaxNameLength)
        {
            text = text[..MaxNameLength].TrimEnd();
        }

        return text.Length == 0 ? null : text;
    }

    [LoggerMessage(EventId = 8110, Level = LogLevel.Warning, Message = "The local cameras could not be listed ({Kind}); the first one is offered under a generic name.")]
    private static partial void LogListFailed(ILogger logger, string kind);

    [ComImport]
    [Guid("29840822-5B84-11D0-BD3B-00A0C911CE86")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDevEnum
    {
        [PreserveSig]
        int CreateClassEnumerator([In] ref Guid deviceClass, out IEnumMoniker? enumerator, int flags);
    }

    [ComImport]
    [Guid("55272A00-42CB-11CE-8135-00AA004BB851")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig]
        int Read([MarshalAs(UnmanagedType.LPWStr)] string propertyName, [In, Out, MarshalAs(UnmanagedType.Struct)] ref object? value, IntPtr errorLog);

        [PreserveSig]
        int Write([MarshalAs(UnmanagedType.LPWStr)] string propertyName, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
    }
}
