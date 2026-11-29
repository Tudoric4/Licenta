using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Licenta.Core;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Tests.Fakes;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Licenta.Tests.Integration;

/// <summary>Marks a test that needs SQL Server; reported as skipped when LICENTA_TEST_SQL is not set.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SqlFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "LICENTA_TEST_SQL";

    public SqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvironmentVariable)))
        {
            Skip = $"{EnvironmentVariable} is not set (no SQL Server for integration tests).";
        }
    }
}

/// <summary>
/// A throw-away database with every migration applied and a login that is only a member of
/// <c>licenta_app</c>. The application services run under that login. Dropped on dispose.
/// </summary>
internal sealed partial class SqlTestDatabase : IAsyncDisposable
{
    private readonly string _adminConnectionString;
    private readonly string _loginName;

    private SqlTestDatabase(string adminConnectionString, string databaseName, string loginName, string appConnectionString)
    {
        _adminConnectionString = adminConnectionString;
        DatabaseName = databaseName;
        _loginName = loginName;
        AppConnectionString = appConnectionString;
    }

    public string DatabaseName { get; }

    /// <summary>Low-privilege connection string (member of licenta_app only).</summary>
    public string AppConnectionString { get; }

    public static async Task<SqlTestDatabase> CreateAsync(int? workFactor = null)
    {
        var serverConnectionString = Environment.GetEnvironmentVariable(SqlFactAttribute.EnvironmentVariable)
            ?? throw new InvalidOperationException($"{SqlFactAttribute.EnvironmentVariable} is not set.");

        // Names and password are built only from hex digits and fixed characters, so the DDL
        // below (which cannot take parameters) has nothing to escape.
        var id = Guid.NewGuid().ToString("N");
        var databaseName = "LicentaTest_" + id;
        var loginName = "licenta_test_" + id;
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) + "aA1!";

        await ExecuteAsync(serverConnectionString, $"CREATE DATABASE [{databaseName}];");
        var database = new SqlTestDatabase(
            serverConnectionString,
            databaseName,
            loginName,
            new SqlConnectionStringBuilder(serverConnectionString)
            {
                InitialCatalog = databaseName,
                UserID = loginName,
                Password = password,
                IntegratedSecurity = false,
                Encrypt = SqlConnectionEncryptOption.Mandatory,
                TrustServerCertificate = true,
            }.ConnectionString);

        try
        {
            await database.ApplyMigrationsAsync();
            await ExecuteAsync(serverConnectionString, $"CREATE LOGIN [{loginName}] WITH PASSWORD = N'{password}', CHECK_POLICY = ON, DEFAULT_DATABASE = [{databaseName}];");
            await database.ExecuteAsAdminAsync(
                $"CREATE USER [{loginName}] FOR LOGIN [{loginName}]; ALTER ROLE licenta_app ADD MEMBER [{loginName}];");
            if (workFactor is { } wf)
            {
                await database.SetWorkFactorAsync(wf);
            }
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }

        return database;
    }

    /// <summary>Services wired exactly as in the application, against the low-privilege login.</summary>
    public TestApp CreateApp() => new(AppConnectionString);

    public Task SetWorkFactorAsync(int workFactor) =>
        ExecuteAsAdminAsync("UPDATE dbo.AuthSettings SET BcryptWorkFactor = @WorkFactor;", new SqlParameter("@WorkFactor", System.Data.SqlDbType.TinyInt) { Value = (byte)workFactor });

    public async Task<string?> GetStoredSaltAsync(string username)
    {
        var connection = new SqlConnection(AdminDatabaseConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand("SELECT PasswordSalt FROM dbo.Users WHERE UsernameKey = UPPER(@Username);", connection);
            command.Parameters.Add(new SqlParameter("@Username", System.Data.SqlDbType.NVarChar, 50) { Value = username });
            return (string?)await command.ExecuteScalarAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        try
        {
            await ExecuteAsync(
                _adminConnectionString,
                $"IF DB_ID(N'{DatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DatabaseName}]; END;" +
                $"IF SUSER_ID(N'{_loginName}') IS NOT NULL DROP LOGIN [{_loginName}];");
        }
        catch (SqlException)
        {
            // Best effort: a leftover LicentaTest_* database is harmless and easy to spot.
        }
    }

    private string AdminDatabaseConnectionString =>
        new SqlConnectionStringBuilder(_adminConnectionString) { InitialCatalog = DatabaseName }.ConnectionString;

    private Task ExecuteAsAdminAsync(string sql, params SqlParameter[] parameters) =>
        ExecuteAsync(AdminDatabaseConnectionString, sql, parameters);

    private async Task ApplyMigrationsAsync()
    {
        var migrations = Directory.GetFiles(Path.Combine(FindRepositoryRoot(), "db", "migrations"), "*.sql")
            .Select(path => (Path: path, Number: MigrationNumber(Path.GetFileName(path))))
            .OrderBy(m => m.Number)
            .ToList();
        Assert.NotEmpty(migrations);

        var connection = new SqlConnection(AdminDatabaseConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using (transaction.ConfigureAwait(false))
            {
                foreach (var migration in migrations)
                {
                    var script = await File.ReadAllTextAsync(migration.Path);
                    foreach (var batch in GoSeparator().Split(script).Where(b => !string.IsNullOrWhiteSpace(b)))
                    {
                        using var command = new SqlCommand(batch, connection, transaction) { CommandTimeout = 120 };
                        await command.ExecuteNonQueryAsync();
                    }
                }

                await transaction.CommitAsync();
            }
        }
    }

    private static int MigrationNumber(string fileName)
    {
        var match = LeadingNumber().Match(fileName);
        Assert.True(match.Success, $"Migration file name must start with a number: {fileName}");
        return int.Parse(match.Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Licenta.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (folder with Licenta.slnx) not found.");
    }

    private static async Task ExecuteAsync(string connectionString, string sql, params SqlParameter[] parameters)
    {
        var connection = new SqlConnection(connectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
            command.Parameters.AddRange(parameters);
            await command.ExecuteNonQueryAsync();
        }
    }

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GoSeparator();

    [GeneratedRegex(@"^\d+", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingNumber();
}

/// <summary>One "application instance": its own DI container, session and captured logs.</summary>
internal sealed class TestApp : IDisposable
{
    private readonly ServiceProvider _provider;

    public TestApp(string connectionString)
    {
        Logs = new ListLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders().AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        services.AddLicentaCore(o => o.ConnectionString = connectionString);
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    public ListLoggerProvider Logs { get; }

    public IAuthService Auth => _provider.GetRequiredService<IAuthService>();

    public ISessionContext Session => _provider.GetRequiredService<ISessionContext>();

    public Core.App.IAppStateService AppState => _provider.GetRequiredService<Core.App.IAppStateService>();

    internal SessionContext SessionInternal => _provider.GetRequiredService<SessionContext>();

    internal IAuthRepository Repository => _provider.GetRequiredService<IAuthRepository>();

    public void Dispose()
    {
        _provider.Dispose();
        Logs.Dispose();
    }
}
