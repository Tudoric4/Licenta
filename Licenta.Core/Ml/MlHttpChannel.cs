using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Licenta.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Ml;

/// <summary>
/// The only place that sends HTTP to the ML server: adds the token, bounds time and response
/// size, and turns every failure into an <see cref="MlServerException"/>.
/// </summary>
/// <remarks>
/// The token is put on each request, never on the shared client: it changes with every server
/// process. Proxies, redirects and cookies are off: the only peer is a process on this machine,
/// and a redirect must never carry the token somewhere else.
/// </remarks>
public sealed class MlHttpChannel : IDisposable
{
    /// <summary>Largest response body that is read. The largest planned answer is one inspection result with its mask.</summary>
    internal const int MaxResponseBytes = 16 * 1024 * 1024;

    /// <summary>Largest error body that is looked at.</summary>
    private const int MaxErrorBytes = 16 * 1024;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly ILogger<MlHttpChannel> _logger;

    public MlHttpChannel(ILogger<MlHttpChannel> logger)
        : this(CreateHandler(), logger)
    {
    }

    internal MlHttpChannel(HttpMessageHandler handler, ILogger<MlHttpChannel> logger)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _http = new HttpClient(handler, disposeHandler: true)
        {
            // Each call has its own limit, enforced in SendAsync.
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = MaxResponseBytes,
        };
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Sends one request and reads the JSON answer.</summary>
    /// <param name="relativePath">Path below the base address, built only from constants and validated ids.</param>
    /// <exception cref="MlServerException">Any failure other than cancellation by <paramref name="cancellationToken"/>.</exception>
    internal async Task<TResponse> SendAsync<TResponse>(
        MlServerConnection connection,
        HttpMethod method,
        string relativePath,
        HttpContent? content,
        JsonTypeInfo<TResponse> responseType,
        TimeSpan timeout,
        CancellationToken cancellationToken)
        where TResponse : class
    {
        ArgumentNullException.ThrowIfNull(connection);

        using var request = new HttpRequestMessage(method, new Uri(connection.BaseAddress, relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = content;

        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited.CancelAfter(timeout);

        try
        {
            // The whole body is read here, within the time and size limits.
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, limited.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw await CreateFailureAsync(response, limited.Token).ConfigureAwait(false);
            }

            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                // The contract answers in JSON only; anything else did not come from the server's own code.
                throw new MlServerException(MlErrorKind.InvalidResponse);
            }

            TResponse? body = await response.Content.ReadFromJsonAsync(responseType, limited.Token).ConfigureAwait(false);
            return body ?? throw new MlServerException(MlErrorKind.InvalidResponse);
        }
        catch (MlServerException ex)
        {
            _logger.MlRequestFailed(method.Method, relativePath, ex.Kind, ex.ErrorCode);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.MlRequestFailed(method.Method, relativePath, MlErrorKind.Timeout, null);
            throw new MlServerException(MlErrorKind.Timeout, ex);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            _logger.MlRequestFailed(method.Method, relativePath, MlErrorKind.InvalidResponse, null);
            throw new MlServerException(MlErrorKind.InvalidResponse, ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            _logger.MlRequestFailed(method.Method, relativePath, MlErrorKind.Unavailable, null);
            throw new MlServerException(MlErrorKind.Unavailable, ex);
        }
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = ConnectTimeout,

        // The port changes with every server process: connections to an old one are not kept.
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
    };

    private static async Task<MlServerException> CreateFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? code = null;
        try
        {
            if (response.Content.Headers.ContentLength is null or <= MaxErrorBytes)
            {
                MlErrorResponse? error = await response.Content.ReadFromJsonAsync(MlJsonContext.Default.MlErrorResponse, cancellationToken).ConfigureAwait(false);
                code = Sanitize(error?.Error.Code);
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Not the error body of the contract; the status code alone decides.
        }

        MlErrorKind kind = (response.StatusCode, code) switch
        {
            (HttpStatusCode.Conflict, _) => MlErrorKind.Busy,
            (HttpStatusCode.NotFound, "job_not_found") => MlErrorKind.NotFound,
            (HttpStatusCode.NotFound, "session_not_found") => MlErrorKind.SessionNotFound,
            (HttpStatusCode.UnprocessableEntity, "invalid_image") => MlErrorKind.InvalidImage,
            (HttpStatusCode.UnprocessableEntity, "model_unavailable") => MlErrorKind.ModelUnavailable,
            (HttpStatusCode.GatewayTimeout, "load_timeout") => MlErrorKind.Timeout,
            (HttpStatusCode.ServiceUnavailable, "pytorch_unavailable") => MlErrorKind.TorchUnavailable,
            (HttpStatusCode.InsufficientStorage, "out_of_memory") => MlErrorKind.OutOfMemory,
            (HttpStatusCode.ServiceUnavailable, _) => MlErrorKind.Unavailable,
            ( >= HttpStatusCode.InternalServerError, _) => MlErrorKind.ServerError,
            _ => MlErrorKind.Rejected,
        };

        return new MlServerException(kind, errorCode: code);
    }

    /// <summary>A code is a short lower-case identifier; anything else is not trusted enough to be logged.</summary>
    private static string? Sanitize(string? code)
    {
        if (code is not { Length: > 0 and <= 64 })
        {
            return null;
        }

        foreach (char c in code)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
            {
                return null;
            }
        }

        return code;
    }
}
