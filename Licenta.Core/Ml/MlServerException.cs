namespace Licenta.Core.Ml;

/// <summary>Why an operation of the ML server failed. The interface picks its message from this, never from server text.</summary>
public enum MlErrorKind
{
    /// <summary>The virtual environment of the server does not exist: <c>ml/setup.ps1</c> was not run.</summary>
    NotInstalled,

    /// <summary>The process did not start or did not answer in time.</summary>
    StartFailed,

    /// <summary>The process failed too many times in a short while; it is not started again for now.</summary>
    RestartLimit,

    /// <summary>The server could not be reached, or it is shutting down.</summary>
    Unavailable,

    /// <summary>The server did not answer within the time allowed for the call.</summary>
    Timeout,

    /// <summary>Another job (or an inspection session) is using the GPU.</summary>
    Busy,

    /// <summary>The job does not exist (any more).</summary>
    NotFound,

    /// <summary>The server refused the request (4xx): a bug on one of the two sides.</summary>
    Rejected,

    /// <summary>The answer does not follow the contract.</summary>
    InvalidResponse,

    /// <summary>The server reported an internal error (5xx).</summary>
    ServerError,

    /// <summary>The application is closing; the server is not started any more.</summary>
    HostStopped,

    /// <summary>The inspection session is not known to the server (closed, replaced, or the server restarted).</summary>
    SessionNotFound,

    /// <summary>The image was refused: not a valid 512 x 512 working copy.</summary>
    InvalidImage,

    /// <summary>The model cannot be loaded: a file is missing, differs from its hash or is invalid.</summary>
    ModelUnavailable,

    /// <summary>PyTorch is not installed (or cannot be loaded) on the server.</summary>
    TorchUnavailable,

    /// <summary>The graphics card or the computer ran out of memory.</summary>
    OutOfMemory,
}

/// <summary>
/// The only exception the ML layer lets through, besides <see cref="OperationCanceledException"/>
/// for a cancelled call. Its message is generic; <see cref="ErrorCode"/> is the stable code sent
/// by the server, when there was one.
/// </summary>
public sealed class MlServerException : Exception
{
    public MlServerException()
        : this(MlErrorKind.Unavailable)
    {
    }

    public MlServerException(string message)
        : base(message)
    {
        Kind = MlErrorKind.Unavailable;
    }

    public MlServerException(string message, Exception innerException)
        : base(message, innerException)
    {
        Kind = MlErrorKind.Unavailable;
    }

    public MlServerException(MlErrorKind kind, Exception? innerException = null, string? errorCode = null)
        : base($"ML server operation failed ({kind}).", innerException)
    {
        Kind = kind;
        ErrorCode = errorCode;
    }

    public MlErrorKind Kind { get; }

    public string? ErrorCode { get; }
}
