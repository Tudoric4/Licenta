using Licenta.Core;
using Licenta.Core.App;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Data;

public sealed class DatabaseOptionsTests
{
    private const string Secret = "Sup3r-Secret-Pw";

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Server=.;Database=Licenta;Integrated Security=True;Encrypt=False")]
    [InlineData("Server=.;Database=Licenta;Integrated Security=True;Encrypt=Optional")]
    [InlineData("Server=.;Database=Licenta;Integrated Security=True;Encrypt=no")]
    [InlineData("this is not a connection string")]
    [InlineData("Server=.;Bogus Keyword=1;Encrypt=True")]
    public void Rejects_invalid_connection_strings(string connectionString)
    {
        var result = new DatabaseOptionsValidator().Validate(null, new DatabaseOptions { ConnectionString = connectionString });

        Assert.True(result.Failed);
    }

    [Theory]
    [InlineData("Server=.\\SQLEXPRESS;Database=Licenta;Integrated Security=True;Encrypt=True;TrustServerCertificate=True")]
    [InlineData("Server=.;Database=Licenta;Integrated Security=True;Encrypt=Strict")]
    [InlineData("Server=.;Database=Licenta;Integrated Security=True;Encrypt=Mandatory")]
    [InlineData("Server=.;Database=Licenta;Integrated Security=True")] // SqlClient defaults to Encrypt=Mandatory
    public void Accepts_encrypted_connection_strings(string connectionString)
    {
        var result = new DatabaseOptionsValidator().Validate(null, new DatabaseOptions { ConnectionString = connectionString });

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Failure_message_does_not_contain_the_connection_string()
    {
        var result = new DatabaseOptionsValidator().Validate(
            null,
            new DatabaseOptions { ConnectionString = $"Server=.;User Id=sa;Password={Secret};Encrypt=False" });

        Assert.True(result.Failed);
        Assert.DoesNotContain(Secret, result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void AddLicentaCore_resolves_all_services_as_singletons()
    {
        using var provider = BuildProvider("Server=.;Database=Licenta;Integrated Security=True;Encrypt=True");

        Assert.Same(provider.GetRequiredService<IAuthService>(), provider.GetRequiredService<IAuthService>());
        Assert.Same(provider.GetRequiredService<IAppStateService>(), provider.GetRequiredService<IAppStateService>());
        Assert.Same(provider.GetRequiredService<ISessionContext>(), provider.GetRequiredService<SessionContext>());
        Assert.False(provider.GetRequiredService<ISessionContext>().IsAuthenticated);
    }

    [Fact]
    public void AddLicentaCore_fails_on_resolution_with_unencrypted_connection_string_without_leaking_it()
    {
        using var provider = BuildProvider($"Server=.;User Id=sa;Password={Secret};Encrypt=False");

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IAuthService>());
        Assert.DoesNotContain(Secret, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddLicentaCore_fails_on_resolution_with_empty_connection_string()
    {
        using var provider = BuildProvider(string.Empty);

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IAppStateService>());
    }

    private static ServiceProvider BuildProvider(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLicentaCore(o => o.ConnectionString = connectionString);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = false, ValidateScopes = true });
    }
}

public sealed class SqlAuthRepositoryContractTests
{
    [Theory]
    [InlineData("$2a$12$abcdefghijklmnopqrstuv")]
    [InlineData("$2b$04$ABCDEFGHIJKLMNOPQRSTU.")]
    [InlineData("$2y$31$0123456789/./abcdefghij")]
    public void Salt_format_is_accepted(string salt) => Assert.Equal(salt, SqlAuthRepository.ValidSalt(salt));

    [Theory]
    [InlineData("")]
    [InlineData("$2a$12$abcdefghijklmnopqrstu")]   // 21 characters
    [InlineData("$2a$12$abcdefghijklmnopqrstuvw")] // 23 characters
    [InlineData("$2x$12$abcdefghijklmnopqrstuv")]
    [InlineData("$2a$1a$abcdefghijklmnopqrstuv")]
    [InlineData("$2a$12$abcdefghijklmnopqrstu!")]
    [InlineData("$2a$12$abcdefghijklmnopqrstuv\n")]
    public void Malformed_salt_is_rejected(string salt) =>
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.ValidSalt(salt));

    [Fact]
    public void Unknown_status_code_is_rejected()
    {
        Assert.Equal(BeginLoginStatus.InvalidInput, SqlAuthRepository.ToEnum<BeginLoginStatus>(2));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.ToEnum<BeginLoginStatus>(3));
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.ToEnum<CreateUserDbStatus>(4));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(32)]
    public void Out_of_range_work_factor_is_rejected(byte workFactor) =>
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.ValidWorkFactor(workFactor));

    [Fact]
    public void Role_names_match_the_database()
    {
        Assert.Equal("Admin", RoleNames.ToDatabase(Role.Admin));
        Assert.Equal("Operator", RoleNames.ToDatabase(Role.Operator));
        Assert.Equal(Role.Admin, RoleNames.FromDatabase("Admin"));
        Assert.Throws<InvalidDataException>(() => RoleNames.FromDatabase("admin"));
        Assert.Throws<InvalidDataException>(() => RoleNames.FromDatabase("User"));
    }
}
