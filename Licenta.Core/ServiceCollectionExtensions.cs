using Licenta.Core.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Licenta.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Core services as singletons: <see cref="Auth.IAuthService"/>,
    /// <see cref="Auth.ISessionContext"/> and <see cref="App.IAppStateService"/>.
    /// The caller must also register logging.
    /// </summary>
    public static IServiceCollection AddLicentaCore(this IServiceCollection services, Action<DatabaseOptions> configureDatabase)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureDatabase);

        // Implemented in step 1 by the Core work package.
        throw new NotImplementedException();
    }
}
