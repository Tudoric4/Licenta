using System.Runtime.InteropServices;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Licenta.Services;

/// <summary>
/// Keeps Windows from going to sleep by itself while long work runs, with a power request of
/// type "system required" (the same mechanism a media player or a backup uses). The display may
/// still turn off, and a sleep the user asks for (closing the lid, the power button, the Start
/// menu) is not prevented. The request is visible to an administrator in <c>powercfg /requests</c>.
/// </summary>
/// <remarks>
/// Thread-safe: every call makes a request of its own, and Windows counts them. A request ends
/// when its handle is closed, which also happens when the process ends, however it ends.
/// </remarks>
internal sealed partial class SystemAwake : ISystemAwake
{
    /// <summary>
    /// Shown by <c>powercfg /requests</c> next to the name of the application, not by the
    /// interface: a fixed text, not a resource.
    /// </summary>
    private const string Reason = "A model training is running.";

    private const uint PowerRequestContextVersion = 0;
    private const uint PowerRequestContextSimpleString = 0x1;

    /// <summary>POWER_REQUEST_TYPE.PowerRequestSystemRequired: the system does not sleep after its idle time.</summary>
    private const int PowerRequestSystemRequired = 1;

    private readonly ILogger<SystemAwake> _logger;

    public SystemAwake(ILogger<SystemAwake> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public IDisposable KeepAwake()
    {
        try
        {
            SafeFileHandle handle = CreateRequest(out int error);
            if (!handle.IsInvalid)
            {
                if (PowerSetRequest(handle, PowerRequestSystemRequired))
                {
                    return new Request(handle, _logger);
                }

                error = Marshal.GetLastPInvokeError();
            }

            handle.Dispose();
            AwakeLog.RequestFailed(_logger, error);
            return Inert.Instance;
        }
        catch (Exception ex)
        {
            // Whatever it is (a missing entry point, no memory for the text, a marshalling error):
            // this is a best-effort protection, and the work that asked for it must go on. It
            // still runs; it is only not protected from sleep.
            AwakeLog.RequestUnavailable(_logger, ex);
            return Inert.Instance;
        }
    }

    /// <param name="error">The Win32 error when the returned handle is invalid; 0 otherwise.</param>
    private static SafeFileHandle CreateRequest(out int error)
    {
        // The system copies the text during the call; the buffer is only needed until it returns.
        IntPtr reason = Marshal.StringToCoTaskMemUni(Reason);
        try
        {
            var context = new ReasonContext
            {
                Version = PowerRequestContextVersion,
                Flags = PowerRequestContextSimpleString,
                SimpleReasonString = reason,
            };
            SafeFileHandle handle = PowerCreateRequest(ref context);
            error = handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
            return handle;
        }
        finally
        {
            Marshal.FreeCoTaskMem(reason);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle powerRequest, int requestType);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(SafeFileHandle powerRequest, int requestType);

    // REASON_CONTEXT of minwinbase.h. Its second half is a union of a simple string and of a
    // "detailed" reason (module, id, count, strings); the fields below are the detailed layout,
    // whose first pointer is where the simple string goes. Sequential layout reproduces the
    // native padding on x86, x64 and ARM64.
    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public IntPtr SimpleReasonString;
        public uint LocalizedReasonId;
        public uint ReasonStringCount;
        public IntPtr ReasonStrings;
    }

    /// <summary>One request to stay awake; disposing it twice clears it once. Never throws.</summary>
    private sealed class Request(SafeFileHandle handle, ILogger logger) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (!PowerClearRequest(handle, PowerRequestSystemRequired))
            {
                // Closing the handle below ends the request anyway.
                AwakeLog.ClearFailed(logger, Marshal.GetLastPInvokeError());
            }

            handle.Dispose();
        }
    }

    /// <summary>What is returned when the request could not be made: nothing to release.</summary>
    private sealed class Inert : IDisposable
    {
        public static readonly Inert Instance = new();

        public void Dispose()
        {
        }
    }

    private static partial class AwakeLog
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Windows refused the request to keep the computer awake (error {Win32Error}); long work is not protected from sleep.")]
        public static partial void RequestFailed(ILogger logger, int win32Error);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The request to keep the computer awake could not be made; long work is not protected from sleep.")]
        public static partial void RequestUnavailable(ILogger logger, Exception ex);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The request to keep the computer awake could not be cleared (error {Win32Error}); closing its handle ends it.")]
        public static partial void ClearFailed(ILogger logger, int win32Error);
    }
}
