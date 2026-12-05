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

    /// <summary>
    /// Loads a model into an inspection session on the server (replacing any session it had) and
    /// warms it up; the first call can take tens of seconds. The request is not abandoned once
    /// it is sent: when <paramref name="cancellationToken"/> is cancelled meanwhile, the session
    /// that results is closed and <see cref="OperationCanceledException"/> is thrown, so no
    /// session is left that nobody knows about.
    /// </summary>
    /// <param name="modelDir">Folder of the model relative to the data root, <c>projects/&lt;32 hex&gt;/models/&lt;32 hex&gt;</c>.</param>
    /// <param name="hashes">The SHA-256 of the four files, as recorded in the database.</param>
    /// <exception cref="MlServerException"><see cref="MlErrorKind.Busy"/> while a job runs, <see cref="MlErrorKind.ModelUnavailable"/>,
    /// <see cref="MlErrorKind.TorchUnavailable"/>, <see cref="MlErrorKind.OutOfMemory"/>.</exception>
    Task<MlInferenceSession> OpenInferenceAsync(string modelDir, MlModelHashes hashes, CancellationToken cancellationToken = default);

    /// <summary>Predicts one working copy that is on disk, by its path relative to the data root.</summary>
    /// <exception cref="MlServerException"><see cref="MlErrorKind.SessionNotFound"/>, <see cref="MlErrorKind.InvalidImage"/> (also a missing file),
    /// <see cref="MlErrorKind.OutOfMemory"/>, <see cref="MlErrorKind.Rejected"/> for a path the server does not allow.</exception>
    Task<MlPrediction> PredictPathAsync(string sessionId, string relativePath, CancellationToken cancellationToken = default);

    /// <summary>Predicts one working copy sent in the request: a PNG of exactly 512 x 512, 8 bits per channel, at most 8 MiB. The bytes are not copied.</summary>
    Task<MlPrediction> PredictImageAsync(string sessionId, ReadOnlyMemory<byte> png, CancellationToken cancellationToken = default);

    /// <summary>Closes the session and frees the card; it waits for the prediction in progress. <see cref="MlErrorKind.SessionNotFound"/> when it is already gone.</summary>
    Task CloseInferenceAsync(string sessionId, CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="IMlClient"/>
public sealed class MlClient : IMlClient
{
    /// <summary>Time allowed for a call that only reads or changes state; none of them computes anything.</summary>
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How often a running job is asked for its progress.</summary>
    internal static readonly TimeSpan JobPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>Time allowed to load and warm up a model (the first load imports PyTorch).</summary>
    internal static readonly TimeSpan OpenInferenceTimeout = TimeSpan.FromSeconds(180);

    /// <summary>Time allowed for one prediction, including the wait for the ones before it.</summary>
    internal static readonly TimeSpan PredictTimeout = TimeSpan.FromSeconds(60);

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

    // No ConfigureAwait(false) after the request is sent, on purpose: the caller's context is
    // kept for what follows, like in RunJobAsync.
    public async Task<MlInferenceSession> OpenInferenceAsync(string modelDir, MlModelHashes hashes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        if (!IsModelDir(modelDir) || !hashes.IsWellFormed())
        {
            throw new ArgumentException("Not a model folder or not SHA-256 hashes.");
        }

        using JsonContent content = JsonContent.Create(new MlOpenSessionRequest(modelDir, hashes), MlJsonContext.Default.MlOpenSessionRequest);
        using IMlServerLease lease = await _host.AcquireAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // Not cancellable once it is sent, like a job: the server would finish loading anyway and
        // keep the card for a session nobody knows the id of. The call is bounded by its timeout.
        MlInferenceSession session = ValidatedSession(
            await _channel.SendAsync(lease.Connection, HttpMethod.Post, "inference/sessions", content, MlJsonContext.Default.MlInferenceSession, OpenInferenceTimeout, CancellationToken.None));
        if (cancellationToken.IsCancellationRequested)
        {
            await CloseQuietlyAsync(session.SessionId);
            cancellationToken.ThrowIfCancellationRequested();
        }

        _logger.MlInferenceSessionOpened(session.Device, session.LoadMs, session.WarmupMs);
        return session;
    }

    public async Task<MlPrediction> PredictPathAsync(string sessionId, string relativePath, CancellationToken cancellationToken = default)
    {
        string path = SessionPath(sessionId, "/predict");
        if (relativePath is not { Length: > 0 and <= MlApi.MaxInferencePathLength })
        {
            throw new ArgumentException("Not a path of a working copy.", nameof(relativePath));
        }

        using JsonContent content = JsonContent.Create(new MlPredictPathRequest(relativePath), MlJsonContext.Default.MlPredictPathRequest);
        MlPrediction prediction = await SendAsync(HttpMethod.Post, path, content, MlJsonContext.Default.MlPrediction, cancellationToken, PredictTimeout).ConfigureAwait(false);
        return ValidatedPrediction(prediction);
    }

    public async Task<MlPrediction> PredictImageAsync(string sessionId, ReadOnlyMemory<byte> png, CancellationToken cancellationToken = default)
    {
        string path = SessionPath(sessionId, "/predict");
        if (png.IsEmpty || png.Length > MlApi.MaxInferenceImageBytes)
        {
            throw new ArgumentException("Not a working copy of an acceptable size.", nameof(png));
        }

        // Sent from the caller's memory, not copied.
        using var content = new ReadOnlyMemoryContent(png);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        MlPrediction prediction = await SendAsync(HttpMethod.Post, path, content, MlJsonContext.Default.MlPrediction, cancellationToken, PredictTimeout).ConfigureAwait(false);
        return ValidatedPrediction(prediction);
    }

    public async Task CloseInferenceAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        MlInferenceClosed closed = await SendAsync(HttpMethod.Delete, SessionPath(sessionId, string.Empty), null, MlJsonContext.Default.MlInferenceClosed, cancellationToken).ConfigureAwait(false);
        if (!closed.Closed)
        {
            throw new MlServerException(MlErrorKind.InvalidResponse);
        }
    }

    private static string SessionPath(string sessionId, string suffix) =>
        MlApi.IsValidSessionId(sessionId) ? "inference/sessions/" + sessionId + suffix : throw new ArgumentException("Not a session id.", nameof(sessionId));

    /// <summary><c>projects/&lt;32 hex&gt;/models/&lt;32 hex&gt;</c>, the only form the server accepts.</summary>
    private static bool IsModelDir(string? modelDir) =>
        modelDir is { Length: 81 }
        && modelDir.StartsWith("projects/", StringComparison.Ordinal)
        && modelDir.AsSpan(41, 8).SequenceEqual("/models/")
        && MlApi.IsLowerHex(modelDir.Substring(9, 32), 32)
        && MlApi.IsLowerHex(modelDir.Substring(49, 32), 32);

    /// <summary>The server's answer is checked like any other input before the application relies on it.</summary>
    private static MlInferenceSession ValidatedSession(MlInferenceSession session)
    {
        if (!MlApi.IsValidSessionId(session.SessionId)
            || session.Device is not ("cuda" or "cpu")
            || !IsUnit(session.Threshold)
            || session.LoadMs < 0
            || session.WarmupMs < 0
            || session.Classes is not { Count: >= 1 and <= MlApi.MaxClassIndex })
        {
            throw new MlServerException(MlErrorKind.InvalidResponse);
        }

        var seen = new HashSet<int>();
        foreach (int classIndex in session.Classes)
        {
            if (classIndex is < 1 or > MlApi.MaxClassIndex || !seen.Add(classIndex))
            {
                throw new MlServerException(MlErrorKind.InvalidResponse);
            }
        }

        return session;
    }

    private static MlPrediction ValidatedPrediction(MlPrediction p)
    {
        bool valid =
            IsUnit(p.DefectProbability)
            && IsUnit(p.Threshold)
            && p.IsDefect == (p.DefectProbability >= p.Threshold)
            && p.Scores is not null
            && double.IsFinite(p.Scores.Patchcore) && p.Scores.Patchcore >= 0d
            && IsUnit(p.Scores.Segformer)
            && IsUnit(p.Scores.Unetpp)
            && p.DefectPixels is >= 0 and <= MlApi.MaxDefectPixels
            && p.InferenceMs is >= 0 and <= MlApi.MaxInferenceMs
            && IsValidDefectType(p)
            && IsValidMask(p);
        return valid ? p : throw new MlServerException(MlErrorKind.InvalidResponse);
    }

    /// <summary>A defect type belongs to a DEFECT verdict with defect pixels, and is a class index.</summary>
    private static bool IsValidDefectType(MlPrediction p) =>
        p.DefectType is not { } type || (p.IsDefect && p.DefectPixels > 0 && type is >= 1 and <= MlApi.MaxClassIndex);

    /// <summary>The map is there exactly when pixels are marked, and is base64 of a PNG within the size cap.</summary>
    private static bool IsValidMask(MlPrediction p)
    {
        if (p.MaskPng is null)
        {
            return p.DefectPixels == 0;
        }

        if (p.DefectPixels == 0 || p.MaskPng.Length == 0 || p.MaskPng.Length > (MlApi.MaxMaskBytes + 2) / 3 * 4)
        {
            return false;
        }

        // Nothing is decoded here and nothing is allocated (this runs for every frame of a live
        // view): the text is checked as base64 and for the size it decodes to, and only its first
        // twelve characters, which are the first nine bytes, are decoded, for the PNG signature.
        // The caller decodes the map once, with GetMaskBytes, when it uses it.
        if (!System.Buffers.Text.Base64.IsValid(p.MaskPng, out int decodedLength)
            || decodedLength < PngSignature.Length
            || decodedLength > MlApi.MaxMaskBytes)
        {
            return false;
        }

        Span<byte> head = stackalloc byte[9];
        return Convert.TryFromBase64Chars(p.MaskPng.AsSpan(0, 12), head, out int written)
            && written == head.Length
            && head[..PngSignature.Length].SequenceEqual(PngSignature);
    }

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static bool IsUnit(double value) => double.IsFinite(value) && value is >= 0d and <= 1d;

    private static string JobPath(string jobId) =>
        MlApi.IsValidJobId(jobId) ? "jobs/" + jobId : throw new ArgumentException("Not a job id.", nameof(jobId));

    /// <summary>What the server sends is checked like any other input before the application relies on it.</summary>
    private static MlJob Validated(MlJob job) =>
        MlApi.IsValidJobId(job.Id) && double.IsFinite(job.Progress) && Enum.IsDefined(job.State)
            ? job with { Progress = Math.Clamp(job.Progress, 0d, 1d) }
            : throw new MlServerException(MlErrorKind.InvalidResponse);

    private async Task<TResponse> SendAsync<TResponse>(HttpMethod method, string path, HttpContent? content, JsonTypeInfo<TResponse> responseType, CancellationToken cancellationToken, TimeSpan? timeout = null)
        where TResponse : class
    {
        using IMlServerLease lease = await _host.AcquireAsync(cancellationToken).ConfigureAwait(false);
        return await _channel.SendAsync(lease.Connection, method, path, content, responseType, timeout ?? CallTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A session that nobody wants any more must not keep the card. Never throws.</summary>
    private async Task CloseQuietlyAsync(string sessionId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(CancelTimeout);
            await CloseInferenceAsync(sessionId, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MlServerException or OperationCanceledException)
        {
            _logger.MlInferenceCloseFailed(ex);
        }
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
