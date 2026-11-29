using Licenta.Core.App;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Licenta.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Core services as singletons: <see cref="Auth.IAuthService"/>,
    /// <see cref="Auth.ISessionContext"/> and <see cref="App.IAppStateService"/>.
    /// The caller must also register logging.
    /// </summary>
    /// <remarks>
    /// The connection string is validated (not empty, parseable, encryption enabled) when the
    /// services are first resolved, or at host start-up when a generic host is used; an invalid
    /// one throws <see cref="OptionsValidationException"/>, whose message never contains the
    /// connection string.
    /// </remarks>
    public static IServiceCollection AddLicentaCore(this IServiceCollection services, Action<DatabaseOptions> configureDatabase)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureDatabase);

        services.AddOptions<DatabaseOptions>()
            .Configure(configureDatabase)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<DatabaseOptions>, DatabaseOptionsValidator>());

        services.TryAddSingleton<SqlConnectionFactory>();
        services.TryAddSingleton<IAuthRepository, SqlAuthRepository>();
        services.TryAddSingleton<IPasswordHasher, BCryptPasswordHasher>();

        services.TryAddSingleton<SessionContext>();
        services.TryAddSingleton<ISessionContext>(static sp => sp.GetRequiredService<SessionContext>());
        services.TryAddSingleton<IAuthService, AuthService>();
        services.TryAddSingleton<IAppStateService, AppStateService>();

        return services;
    }
}
