using System.Text.Json;
using Licenta.Core.Ml;

namespace Licenta.Tests.Fakes;

/// <summary>
/// An <see cref="IMlClient"/> whose answers the test sets. <see cref="RunJobAsync"/> reports the
/// scripted job states one by one, synchronously, then returns the last one.
/// </summary>
internal sealed class FakeMlClient : IMlClient
{
    public const string JobId = "0123456789abcdef0123456789abcdef";

    public MlGpuInfo Gpu { get; set; } = new(true, null, "Test GPU", 8188, 7000, 1188, "617.42", "13.0", 45, 2);

    public MlHealth Health { get; set; } = new("ok", MlApi.Version, "0.3.0", 1.5, false, null);

    /// <summary>The states <see cref="RunJobAsync"/> goes through; the last one is its result.</summary>
    public List<MlJob> JobStates { get; } = [];

    public Exception? GpuFailure { get; set; }

    public Exception? JobFailure { get; set; }

    /// <summary>When set, <see cref="RunJobAsync"/> waits for it (and for the caller's token) after reporting its states.</summary>
    public TaskCompletionSource? JobGate { get; set; }

    public List<string> Calls { get; } = [];

    /// <summary>A copy of the parameters each <see cref="RunJobAsync"/> call received (the caller disposes its own).</summary>
    public List<JsonElement> JobParameters { get; } = [];

    public static MlJob Job(MlJobState state, double progress = 0, string? stage = null, object? result = null, string kind = MlApi.EnvironmentCheckJob) =>
        new(
            JobId,
            kind,
            state,
            progress,
            stage,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            null,
            null,
            result is null ? null : JsonSerializer.SerializeToElement(result),
            state == MlJobState.Failed ? new MlError("internal_error", "The job failed.") : null);

    /// <summary>A succeeded environment check with the given result fields (snake_case, as on the wire).</summary>
    public static MlJob EnvironmentJob(bool torchInstalled = true, string? torchVersion = "2.15.0+cu130", bool? cudaAvailable = true, string? cudaVersion = "13.0", string? deviceName = "Test GPU", bool gpuTestPassed = true) =>
        Job(MlJobState.Succeeded, 1, null, new Dictionary<string, object?>
        {
            ["torch_installed"] = torchInstalled,
            ["torch_version"] = torchVersion,
            ["cuda_available"] = cudaAvailable,
            ["cuda_version"] = cudaVersion,
            ["device_name"] = deviceName,
            ["gpu_test_passed"] = gpuTestPassed,
        });

    public Task<MlHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetHealthAsync));
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Health);
    }

    public Task<MlGpuInfo> GetGpuAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetGpuAsync));
        cancellationToken.ThrowIfCancellationRequested();
        return GpuFailure is { } failure ? Task.FromException<MlGpuInfo>(failure) : Task.FromResult(Gpu);
    }

    public Task<MlJob> StartJobAsync(string kind, JsonElement? parameters = null, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(StartJobAsync) + ":" + kind);
        return Task.FromResult(JobStates.Count > 0 ? JobStates[0] : Job(MlJobState.Queued, kind: kind));
    }

    public Task<MlJob> GetJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetJobAsync));
        return Task.FromResult(JobStates.Count > 0 ? JobStates[^1] : Job(MlJobState.Succeeded, 1));
    }

    public Task<MlJob> CancelJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(CancelJobAsync));
        return Task.FromResult(Job(MlJobState.Cancelled));
    }

    // ----- inspection sessions

    public const string SessionId = "fedcba9876543210fedcba9876543210";

    /// <summary>What <see cref="OpenInferenceAsync"/> returns.</summary>
    public MlInferenceSession Session { get; set; } = new(SessionId, "cuda", [1, 2], 0.8956, 2140, 380);

    /// <summary>
    /// What the next predictions return, one per call: an <see cref="MlPrediction"/> or an
    /// <see cref="Exception"/> (thrown). When it is empty, <see cref="DefaultPrediction"/> is returned.
    /// </summary>
    public Queue<object> PredictResults { get; } = new();

    public MlPrediction DefaultPrediction { get; set; } = Prediction();

    public Exception? OpenFailure { get; set; }

    public Exception? CloseFailure { get; set; }

    /// <summary>When set, a prediction waits for it (and for the caller's token) before it answers.</summary>
    public TaskCompletionSource? PredictGate { get; set; }

    /// <summary>The model folder and hashes of each <see cref="OpenInferenceAsync"/> call.</summary>
    public List<(string ModelDir, MlModelHashes Hashes)> OpenedModels { get; } = [];

    /// <summary>The path of each <see cref="PredictPathAsync"/> call.</summary>
    public List<(string SessionId, string Path)> PredictedPaths { get; } = [];

    /// <summary>A copy of the bytes of each <see cref="PredictImageAsync"/> call (the caller may reuse its buffer).</summary>
    public List<(string SessionId, byte[] Png)> PredictedImages { get; } = [];

    public List<string> ClosedSessions { get; } = [];

    public static MlPrediction Prediction(
        bool isDefect = false,
        double probability = 0.1,
        double threshold = 0.8956,
        int? defectType = null,
        int defectPixels = 0,
        string? maskPng = null,
        int inferenceMs = 40) =>
        new(isDefect, probability, threshold, defectType, new MlModelScores(3.5, 0.2, 0.1), defectPixels, maskPng, inferenceMs);

    public Task<MlInferenceSession> OpenInferenceAsync(string modelDir, MlModelHashes hashes, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(OpenInferenceAsync));
        OpenedModels.Add((modelDir, hashes));
        cancellationToken.ThrowIfCancellationRequested();
        return OpenFailure is { } failure ? Task.FromException<MlInferenceSession>(failure) : Task.FromResult(Session);
    }

    public Task<MlPrediction> PredictPathAsync(string sessionId, string relativePath, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(PredictPathAsync));
        PredictedPaths.Add((sessionId, relativePath));
        return NextPredictionAsync(cancellationToken);
    }

    public Task<MlPrediction> PredictImageAsync(string sessionId, ReadOnlyMemory<byte> png, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(PredictImageAsync));
        PredictedImages.Add((sessionId, png.ToArray()));
        return NextPredictionAsync(cancellationToken);
    }

    public Task CloseInferenceAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(CloseInferenceAsync));
        ClosedSessions.Add(sessionId);
        return CloseFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    private async Task<MlPrediction> NextPredictionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (PredictGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        if (PredictResults.TryDequeue(out object? next))
        {
            return next switch
            {
                Exception failure => throw failure,
                MlPrediction prediction => prediction,
                _ => throw new InvalidOperationException("A scripted prediction is an MlPrediction or an Exception."),
            };
        }

        return DefaultPrediction;
    }

    public async Task<MlJob> RunJobAsync(string kind, JsonElement? parameters = null, IProgress<MlJob>? progress = null, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(RunJobAsync) + ":" + kind);
        if (parameters is { } received)
        {
            JobParameters.Add(received.Clone());
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (JobFailure is { } failure)
        {
            throw failure;
        }

        MlJob last = JobStates.Count > 0 ? JobStates[^1] : EnvironmentJob();
        foreach (MlJob state in JobStates)
        {
            progress?.Report(state);
        }

        if (JobGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        return last;
    }
}
