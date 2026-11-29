using Licenta.Core.Ml;
using Microsoft.Extensions.Hosting;

namespace Licenta.Services;

/// <summary>
/// Ties the ML server to the life of the application host: nothing happens at start (the server
/// is started on demand), and when the host stops the server process is stopped with it.
/// </summary>
internal sealed class MlServerShutdown(MlServerHost server) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => server.ShutdownAsync(cancellationToken);
}
