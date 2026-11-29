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
    [InlineData("Server=db.example.com;Database=Licenta;Integrated Security=True;Encrypt=True;TrustServerCertificate=True")]
    [InlineData("Server=tcp:db.example.com,1433;Database=Licenta;Integrated Security=True;Encrypt=True;TrustServerCertificate=True")]
    [InlineData("Server=10.0.0.5\\SQLEXPRESS;Database=Licenta;Integrated Security=True;Encrypt=True;TrustServerCertificate=True")]
    [InlineData("Server=localhost;Failover Partner=db2.example.com;Database=Licenta;Integrated Security=True;Encrypt=True;TrustServerCertificate=True")]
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
    [InlineData("Server=localhost\\SQLEXPRESS;Database=Licenta;Integrated Security=True;Encrypt=True;TrustServerCertificate=True")] // shipped default
    [InlineData("Server=db.example.com;Database=Licenta;Integrated Security=True;Encrypt=True")] // remote with a validated certificate
    public void Accepts_encrypted_connection_strings(string connectionString)
    {
        var result = new DatabaseOptionsValidator().Validate(null, new DatabaseOptions { ConnectionString = connectionString });

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData(".")]
    [InlineData("(local)")]
    [InlineData("(LOCAL)\\SQLEXPRESS")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1,1433")]
    [InlineData("::1")]
    [InlineData("[::1],1433")]
    [InlineData("tcp:localhost,1433")]
    [InlineData("TCP:127.0.0.1\\SQLEXPRESS")]
    [InlineData("tcp:::1,1433")]
    [InlineData("np:\\\\.\\pipe\\MSSQL$SQLEXPRESS\\sql\\query")]
    [InlineData("np:\\\\localhost\\pipe\\sql\\query")]
    [InlineData("lpc:(local)")]
    [InlineData("localhost\\SQLEXPRESS,1433")]
    public void Local_data_sources_are_recognised(string dataSource) =>
        Assert.True(DatabaseOptionsValidator.IsLocalDataSource(dataSource));

    [Theory]
    [InlineData("db.example.com")]
    [InlineData("tcp:db.example.com,1433")]
    [InlineData("10.0.0.5\\SQLEXPRESS")]
    [InlineData("127.0.0.2")]
    [InlineData("localhost.example.com")]
    [InlineData("np:\\\\fileserver\\pipe\\sql\\query")]
    [InlineData("fe80::1")]
    [InlineData("[2001:db8::1],1433")]
    [InlineData("")]
    [InlineData(",1433")]
    public void Remote_data_sources_are_not_local(string dataSource) =>
        Assert.False(DatabaseOptionsValidator.IsLocalDataSource(dataSource));

    [Fact]
    public void This_machine_name_is_local()
    {
        Assert.True(DatabaseOptionsValidator.IsLocalDataSource(Environment.MachineName + "\\SQLEXPRESS"));
        Assert.True(DatabaseOptionsValidator.IsLocalDataSource("tcp:" + Environment.MachineName.ToLowerInvariant() + ",1433"));
    }

    [Fact]
    public void Remote_trust_server_certificate_failure_does_not_leak_the_connection_string()
    {
        var result = new DatabaseOptionsValidator().Validate(
            null,
            new DatabaseOptions { ConnectionString = $"Server=db.example.com;User Id=sa;Password={Secret};Encrypt=True;TrustServerCertificate=True" });

        Assert.True(result.Failed);
        Assert.DoesNotContain(Secret, result.FailureMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("db.example.com", result.FailureMessage, StringComparison.Ordinal);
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
    [InlineData("$2b$10$ABCDEFGHIJKLMNOPQRSTU.")]
    [InlineData("$2y$16$0123456789/./abcdefghi")]
    public void Salt_format_is_accepted(string salt) => Assert.Equal(salt, SqlAuthRepository.ValidSalt(salt));

    [Theory]
    [InlineData("")]
    [InlineData("$2a$12$abcdefghijklmnopqrstu")]   // 21 characters
    [InlineData("$2a$12$abcdefghijklmnopqrstuvw")] // 23 characters
    [InlineData("$2x$12$abcdefghijklmnopqrstuv")]
    [InlineData("$2a$1a$abcdefghijklmnopqrstuv")]
    [InlineData("$2a$12$abcdefghijklmnopqrstu!")]
    [InlineData("$2a$12$abcdefghijklmnopqrstuv\n")]
    [InlineData("$2a$09$abcdefghijklmnopqrstuv")]  // cost below 10
    [InlineData("$2a$17$abcdefghijklmnopqrstuv")]  // cost above 16
    [InlineData("$2y$31$0123456789/./abcdefghi")]  // cost 31: days of CPU per attempt
    [InlineData("$2a$04$abcdefghijklmnopqrstuv")]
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
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(9)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(255)]
    public void Out_of_range_work_factor_is_rejected(byte workFactor) =>
        Assert.Throws<InvalidDataException>(() => SqlAuthRepository.ValidWorkFactor(workFactor));

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    [InlineData(16)]
    public void Allowed_work_factor_is_accepted(byte workFactor) =>
        Assert.Equal(workFactor, SqlAuthRepository.ValidWorkFactor(workFactor));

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
