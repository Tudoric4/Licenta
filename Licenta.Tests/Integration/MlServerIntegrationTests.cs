using System.Net;
using System.Net.Http.Headers;
using Licenta.Core;
using Licenta.Core.Ml;
using Licenta.Core.Storage;
using Licenta.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Licenta.Tests.Integration;

/// <summary>
/// Runs only when <c>LICENTA_TEST_ML</c> holds the path of the <c>ml</c> folder with an installed
/// virtual environment (<c>ml/setup.ps1</c>); otherwise the test is reported as skipped.
/// </summary>
public sealed class MlFactAttribute : FactAttribute
{
    public const string Variable = "LICENTA_TEST_ML";

    public MlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = $"{Variable} is not set: the real ML server is not started.";
        }
    }
}

/// <summary>
/// The collection of every test class that starts the real Python server. xUnit runs the
/// classes of one collection one after another, so only one server (PyTorch, and CUDA when the
/// machine has it) is loaded at a time: started side by side, as separate classes are by
/// default, they need about 6 GB of memory together and fail by timeouts on a laptop GPU.
/// <see cref="CollectionDefinitionAttribute.DisableParallelization"/> also keeps the collection
/// away from the rest of the suite: xUnit runs it after the parallel collections have finished,
/// so the time limits of these tests are not spent waiting for a processor busy with other tests.
/// The other test classes still run in parallel with each other. A new class with an
/// <see cref="MlFactAttribute"/> must be put in this collection
/// (<c>MlServerCollectionTests</c> fails otherwise).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MlServerTests
{
    public const string Name = "ML server";
}

/// <summary>
/// The C# side against the real Python server: the process is started by
/// <see cref="ProcessMlServerLauncher"/>, exactly as the application starts it.
/// </summary>
[Collection(MlServerTests.Name)]
public sealed class MlServerIntegrationTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "licenta-ml-test-" + Guid.NewGuid().ToString("N"));
    private readonly ListLoggerProvider _logs = new();

    public void Dispose()
    {
        _logs.Dispose();
        if (Directory.Exists(_dataRoot))
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
    }

    [MlFact]
    public async Task The_server_starts_on_demand_answers_and_is_gone_after_shutdown()
    {
        await using ServiceProvider services = BuildServices(TimeProvider.System);
        var host = services.GetRequiredService<MlServerHost>();
        var client = services.GetRequiredService<IMlClient>();
        using var limit = new CancellationTokenSource(Limit);

        Assert.Equal(MlServerState.Stopped, host.Status.State);

        Uri address;
        using (IMlServerLease lease = await host.AcquireAsync(limit.Token))
        {
            address = lease.Connection.BaseAddress;
            Assert.Equal(IPAddress.Loopback.ToString(), address.Host);
            Assert.Equal(MlServerState.Running, host.Status.State);

            MlHealth health = await client.GetHealthAsync(limit.Token);
            Assert.Equal("ok", health.Status);
            Assert.Equal(MlApi.Version, health.ApiVersion);
            Assert.False(health.TorchLoaded, "A fresh server must not have loaded PyTorch.");
            Assert.Null(health.ActiveJobId);

            MlGpuInfo gpu = await client.GetGpuAsync(limit.Token);
            Assert.Equal(gpu.Available, gpu.Name is not null);

            // /gpu goes through NVML only: PyTorch is still not loaded.
            Assert.False((await client.GetHealthAsync(limit.Token)).TorchLoaded);
        }

        await host.ShutdownAsync(limit.Token);
        Assert.Equal(MlServerState.Stopped, host.Status.State);
        await AssertNothingListensAsync(address);
    }

    [MlFact]
    public async Task The_environment_check_job_runs_to_the_end_and_reports_progress()
    {
        await using ServiceProvider services = BuildServices(TimeProvider.System);
        var client = services.GetRequiredService<IMlClient>();
        using var limit = new CancellationTokenSource(Limit);

        var seen = new List<MlJob>();
        MlJob job = await client.RunJobAsync(MlApi.EnvironmentCheckJob, null, new ListProgress(seen), limit.Token);

        Assert.Equal(MlJobState.Succeeded, job.State);
        Assert.Equal(1d, job.Progress);
        MlEnvironmentReport? report = job.ReadEnvironmentReport();
        Assert.NotNull(report);
        if (report.TorchInstalled)
        {
            Assert.False(string.IsNullOrEmpty(report.TorchVersion));
            Assert.NotNull(report.CudaAvailable);
        }
        else
        {
            Assert.False(report.GpuTestPassed);
        }

        Assert.NotEmpty(seen);
        Assert.All(seen, j => Assert.Equal(job.Id, j.Id));
        Assert.Equal(seen.Select(j => j.Progress).Order(), seen.Select(j => j.Progress));

        // The finished job can still be read, and a second one may start: the first no longer holds the GPU.
        Assert.Equal(MlJobState.Succeeded, (await client.GetJobAsync(job.Id, limit.Token)).State);
        Assert.Equal(MlJobState.Succeeded, (await client.RunJobAsync(MlApi.EnvironmentCheckJob, null, null, limit.Token)).State);
    }

    [MlFact]
    public async Task Requests_without_the_token_of_this_process_are_refused()
    {
        await using ServiceProvider services = BuildServices(TimeProvider.System);
        var host = services.GetRequiredService<MlServerHost>();
        using var limit = new CancellationTokenSource(Limit);
        using IMlServerLease lease = await host.AcquireAsync(limit.Token);
        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(handler);

        foreach (string path in new[] { "health", "gpu", "jobs", "no-such-route" })
        {
            using HttpResponseMessage anonymous = await http.GetAsync(new Uri(lease.Connection.BaseAddress, path), limit.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(lease.Connection.BaseAddress, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new string('0', 64));
            using HttpResponseMessage wrong = await http.SendAsync(request, limit.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var shutdown = new HttpRequestMessage(HttpMethod.Post, new Uri(lease.Connection.BaseAddress, "shutdown"));
        using HttpResponseMessage refused = await http.SendAsync(shutdown, limit.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        // The refused shutdown did nothing: the server still answers its owner.
        Assert.Equal("ok", (await services.GetRequiredService<IMlClient>().GetHealthAsync(limit.Token)).Status);
    }

    [MlFact]
    public async Task Each_process_gets_a_new_token_and_the_idle_shutdown_stops_the_real_process()
    {
        var clock = new ManualTimeProvider();
        await using ServiceProvider services = BuildServices(clock);
        var host = services.GetRequiredService<MlServerHost>();
        using var limit = new CancellationTokenSource(Limit);

        Uri first;
        string firstToken;
        using (IMlServerLease lease = await host.AcquireAsync(limit.Token))
        {
            first = lease.Connection.BaseAddress;
            firstToken = lease.Connection.Token;
        }

        // Nothing holds the server any more: the idle period ends, the process must go away.
        clock.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => host.Status.State == MlServerState.Stopped, limit.Token);
        await AssertNothingListensAsync(first);

        using (IMlServerLease lease = await host.AcquireAsync(limit.Token))
        {
            Assert.Equal(MlServerState.Running, host.Status.State);

            // The port may be handed out again by the system; the token never repeats.
            Assert.Equal(64, lease.Connection.Token.Length);
            Assert.NotEqual(firstToken, lease.Connection.Token);

            // The token of the first process means nothing to the second one.
            using var handler = new SocketsHttpHandler { UseProxy = false };
            using var http = new HttpClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(lease.Connection.BaseAddress, "health"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", firstToken);
            using HttpResponseMessage stale = await http.SendAsync(request, limit.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        }

        await host.ShutdownAsync(limit.Token);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(50, cancellationToken);
        }
    }

    private static async Task AssertNothingListensAsync(Uri address)
    {
        using var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) };
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(new Uri(address, "health")));
    }

    private ServiceProvider BuildServices(TimeProvider timeProvider)
    {
        string serverDirectory = Environment.GetEnvironmentVariable(MlFactAttribute.Variable)!;
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(_logs).SetMinimumLevel(LogLevel.Debug));
        services.AddSingleton(timeProvider);
        services.AddLicentaMl();
        services.Configure<MlOptions>(o =>
        {
            o.ServerDirectory = serverDirectory;
            o.IdleShutdownMinutes = 1;
        });
        services.Configure<StorageOptions>(o => o.DataRoot = _dataRoot);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    private sealed class ListProgress(List<MlJob> seen) : IProgress<MlJob>
    {
        public void Report(MlJob value) => seen.Add(value);
    }
}
