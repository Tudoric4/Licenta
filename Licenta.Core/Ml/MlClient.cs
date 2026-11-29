using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Licenta.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Ml;

/// <summary>
/// Typed client of the ML server (docs/api.md). Every call first asks <see cref="IMlServerHost"/>
/// for the server, which starts it when it is not running; callers never deal with ports,
/// tokens or the process.
/// </summary>
public interface IMlClient
{
    Task<MlHealth> GetHealthAsync(CancellationToken cancellationToken = default);

    Task<MlGpuInfo> GetGpuAsync(CancellationToken cancellationToken = default);

    /// <exception cref="MlServerException"><see cref="MlErrorKind.Busy"/> when another job is active.</exception>
    Task<MlJob> StartJobAsync(string kind, JsonElement? parameters = null, CancellationToken cancellationToken = default);

    /// <exception cref="MlServerException"><see cref="MlErrorKind.NotFound"/> when the server does not know the job (any more).</exception>
    Task<MlJob> GetJobAsync(string jobId, CancellationToken cancellationToken = default);

    /// <summary>Asks for the job to be cancelled; it reaches the cancelled state a little later.</summary>
    Task<MlJob> CancelJobAsync(string jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a job and follows it to a final state, keeping the server running meanwhile.
    /// <paramref name="progress"/> is called on the caller's context with every state read.
    /// When <paramref name="cancellationToken"/> is cancelled the job is cancelled on the server
    /// too, then <see cref="OperationCanceledException"/> is thrown.
    /// </summary>
    Task<MlJob> RunJobAsync(string kind, JsonElement? parameters = null, IProgress<MlJob>? progress = null, CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="IMlClient"/>
public sealed class MlClient : IMlClient
{
    /// <summary>Time allowed for a call that only reads or changes state; none of them computes anything.</summary>
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How often a running job is asked for its progress.</summary>
    internal static readonly TimeSpan JobPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>Time allowed to tell the server that a job was cancelled by the user.</summary>
    internal static readonly TimeSpan CancelTimeout = TimeSpan.FromSeconds(5);

    private readonly IMlServerHost _host;
    private readonly MlHttpChannel _channel;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MlClient> _logger;

    public MlClient(IMlServerHost host, MlHttpChannel channel, TimeProvider timeProvider, ILogger<MlClient> logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<MlHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, "health", null, MlJsonContext.Default.MlHealth, cancellationToken);

    public Task<MlGpuInfo> GetGpuAsync(CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, "gpu", null, MlJsonContext.Default.MlGpuInfo, cancellationToken);

    public async Task<MlJob> StartJobAsync(string kind, JsonElement? parameters = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);

        using JsonContent content = JsonContent.Create(new MlStartJobRequest(kind, parameters), MlJsonContext.Default.MlStartJobRequest);
        MlJob job = await SendAsync(HttpMethod.Post, "jobs", content, MlJsonContext.Default.MlJob, cancellationToken).ConfigureAwait(false);
        return Validated(job);
    }

    public async Task<MlJob> GetJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        MlJob job = await SendAsync(HttpMethod.Get, JobPath(jobId), null, MlJsonContext.Default.MlJob, cancellationToken).ConfigureAwait(false);
        return Validated(job);
    }

    public async Task<MlJob> CancelJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        MlJob job = await SendAsync(HttpMethod.Delete, JobPath(jobId), null, MlJsonContext.Default.MlJob, cancellationToken).ConfigureAwait(false);
        return Validated(job);
    }

    // No ConfigureAwait(false) in this method, on purpose: progress is reported on the caller's
    // context (the UI thread for a view-model), without a hop through the thread pool.
    public async Task<MlJob> RunJobAsync(string kind, JsonElement? parameters = null, IProgress<MlJob>? progress = null, CancellationToken cancellationToken = default)
    {
        // The job is the reason the server keeps running; the lease is given up on every way out.
        using IMlServerLease lease = await _host.AcquireAsync(cancellationToken);

        // Not cancellable once it is sent: a job created by a request that was abandoned half-way
        // would keep the GPU busy with nobody knowing its id. The call is bounded by CallTimeout,
        // and a cancellation that arrived meanwhile is honoured right below, by id.
        cancellationToken.ThrowIfCancellationRequested();
        MlJob job = await StartJobAsync(kind, parameters, CancellationToken.None);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(job);
            while (!job.IsFinished)
            {
                await Task.Delay(JobPollInterval, _timeProvider, cancellationToken);
                job = await GetJobAsync(job.Id, cancellationToken);
                progress?.Report(job);
            }

            return job;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CancelQuietlyAsync(job.Id);
            throw;
        }
        catch (MlServerException ex) when (ex.Kind != MlErrorKind.NotFound)
        {
            // (A job the server no longer knows has nothing left to cancel.)
            // The job can no longer be followed (a poll timed out or was refused). Leaving it
            // running would keep the GPU busy with nobody waiting for it, while the lease that
            // keeps the server alive for it is given up below.
            await CancelQuietlyAsync(job.Id);
            throw;
        }
    }

    private static string JobPath(string jobId) =>
        MlApi.IsValidJobId(jobId) ? "jobs/" + jobId : throw new ArgumentException("Not a job id.", nameof(jobId));

    /// <summary>What the server sends is checked like any other input before the application relies on it.</summary>
    private static MlJob Validated(MlJob job) =>
        MlApi.IsValidJobId(job.Id) && double.IsFinite(job.Progress) && Enum.IsDefined(job.State)
            ? job with { Progress = Math.Clamp(job.Progress, 0d, 1d) }
            : throw new MlServerException(MlErrorKind.InvalidResponse);

    private async Task<TResponse> SendAsync<TResponse>(HttpMethod method, string path, HttpContent? content, JsonTypeInfo<TResponse> responseType, CancellationToken cancellationToken)
        where TResponse : class
    {
        using IMlServerLease lease = await _host.AcquireAsync(cancellationToken).ConfigureAwait(false);
        return await _channel.SendAsync(lease.Connection, method, path, content, responseType, CallTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The user gave up waiting: the job must not keep the GPU busy. Never throws.</summary>
    private async Task CancelQuietlyAsync(string jobId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(CancelTimeout);
            await CancelJobAsync(jobId, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MlServerException or OperationCanceledException)
        {
            _logger.MlJobCancelFailed(ex);
        }
    }
}
