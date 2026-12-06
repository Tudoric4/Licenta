using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Licenta.Core;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Tests.Fakes;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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

/// <summary>Theory counterpart of <see cref="SqlFactAttribute"/>.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SqlTheoryAttribute : TheoryAttribute
{
    public SqlTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SqlFactAttribute.EnvironmentVariable)))
        {
            Skip = $"{SqlFactAttribute.EnvironmentVariable} is not set (no SQL Server for integration tests).";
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

    /// <param name="upToMigration">Applies only the migrations up to this number (an older schema, to test an upgrade).</param>
    public static async Task<SqlTestDatabase> CreateAsync(int? workFactor = null, int? upToMigration = null)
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
                // LocalDB (Windows development machines) cannot encrypt; see IsLocalDb.
                Encrypt = IsLocalDb(serverConnectionString) ? SqlConnectionEncryptOption.Optional : SqlConnectionEncryptOption.Mandatory,
                TrustServerCertificate = true,
            }.ConnectionString);

        try
        {
            await database.ApplyMigrationsAsync(upToMigration ?? int.MaxValue);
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

    /// <summary>
    /// Folder with the migrations to apply. Defaults to &lt;repo&gt;/db/migrations; the test-only
    /// variable LICENTA_TEST_MIGRATIONS_DIR points it elsewhere (used to run the suite against an
    /// older copy of the SQL, e.g. to confirm a regression test fails there).
    /// </summary>
    public static string MigrationsDirectory =>
        Environment.GetEnvironmentVariable("LICENTA_TEST_MIGRATIONS_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(FindRepositoryRoot(), "db", "migrations");

    /// <summary>
    /// True for a SQL Server LocalDB instance (<c>(localdb)\Name</c>). LocalDB is reachable only
    /// from the same machine, over shared memory or a local pipe, and has no TLS support, so the
    /// test connections to it are not encrypted. The application itself never accepts this:
    /// <see cref="DatabaseOptionsValidator"/> still rejects an unencrypted connection string.
    /// </summary>
    public static bool IsLocalDb(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString).DataSource.TrimStart().StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase);

    /// <summary>Services wired exactly as in the application, against the low-privilege login.</summary>
    public TestApp CreateApp(Action<IServiceCollection>? configure = null) => new(AppConnectionString, configure);

    // ----- Setup and inspection as sa (the only inline SQL besides the 229 check) -----

    public Task SetAttemptLifetimeSecondsAsync(int seconds) =>
        ExecuteAsAdminAsync("UPDATE dbo.AuthSettings SET AttemptLifetimeSeconds = @Seconds;", new SqlParameter("@Seconds", System.Data.SqlDbType.Int) { Value = seconds });

    public async Task EnableQueryStoreAsync()
    {
        // CAPTURE_MODE ALL: the default (AUTO) skips cheap queries, which would make the search vacuous.
        await ExecuteAsync(
            _adminConnectionString,
            $"ALTER DATABASE [{DatabaseName}] SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL);");
        await ExecuteAsAdminAsync("ALTER DATABASE CURRENT SET QUERY_STORE CLEAR;");
    }

    public Task FlushQueryStoreAsync() => ExecuteAsAdminAsync("EXEC sys.sp_query_store_flush_db;");

    /// <summary>Throws away the cached plans of this database only (what the server does by itself when it is short of memory).</summary>
    public Task ClearPlanCacheAsync() => ExecuteAsAdminAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;");

    /// <summary>
    /// Occurrences of <paramref name="needle"/> (case-insensitive) in this database's Query Store
    /// plans and query texts, and in its cached plans and their SQL text.
    /// <para>
    /// The search must never find itself. A plan records the value its parameters had when it was
    /// compiled, so a search compiled with the needle as a parameter (the first one, or any one
    /// after the server emptied its plan cache) used to find its own plan: a secret "found" that
    /// was only the search for it, and a sanity check satisfied by nothing. The needle is
    /// therefore copied to a local variable, whose value no plan records, and the plan of the
    /// running batch is left out.
    /// </para>
    /// </summary>
    public async Task<PlanSearch> SearchPlansAsync(string needle)
    {
        const string sql = """
            DECLARE @N nvarchar(400) = @Needle;
            DECLARE @Own varbinary(64) = (SELECT r.plan_handle FROM sys.dm_exec_requests AS r WHERE r.session_id = @@SPID);
            SELECT
              (SELECT COUNT(*) FROM sys.query_store_plan AS p
                WHERE CHARINDEX(@N, p.query_plan COLLATE Latin1_General_CI_AS) > 0),
              (SELECT COUNT(*) FROM sys.query_store_query_text AS t
                WHERE CHARINDEX(@N, t.query_sql_text COLLATE Latin1_General_CI_AS) > 0),
              (SELECT COUNT(*) FROM sys.dm_exec_cached_plans AS cp
                CROSS APPLY sys.dm_exec_query_plan(cp.plan_handle) AS qp
                WHERE qp.dbid = DB_ID() AND cp.plan_handle <> @Own
                  AND CHARINDEX(@N, CAST(qp.query_plan AS nvarchar(max)) COLLATE Latin1_General_CI_AS) > 0),
              (SELECT COUNT(*) FROM sys.dm_exec_cached_plans AS cp
                CROSS APPLY sys.dm_exec_text_query_plan(cp.plan_handle, DEFAULT, DEFAULT) AS tp
                WHERE tp.dbid = DB_ID() AND cp.plan_handle <> @Own
                  AND CHARINDEX(@N, tp.query_plan COLLATE Latin1_General_CI_AS) > 0),
              (SELECT COUNT(*) FROM sys.dm_exec_cached_plans AS cp
                CROSS APPLY sys.dm_exec_sql_text(cp.plan_handle) AS st
                WHERE st.dbid = DB_ID() AND cp.plan_handle <> @Own
                  AND CHARINDEX(@N, st.text COLLATE Latin1_General_CI_AS) > 0);
            """;
        var connection = new SqlConnection(AdminDatabaseConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
            command.Parameters.Add(new SqlParameter("@Needle", System.Data.SqlDbType.NVarChar, 400) { Value = needle });
            using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return new PlanSearch(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2) + reader.GetInt32(3), reader.GetInt32(4));
        }
    }

    /// <summary>
    /// For the sanity half of the "never reach Query Store or cached plans" tests only: searches until the
    /// source is populated (Query Store writes asynchronously; flushing covers that lag), up to
    /// ten attempts, and returns the last result. A cached plan can also be evicted under memory pressure
    /// while many test databases run in parallel; <paramref name="exercise"/> re-runs the calls whose plans
    /// are searched, before each new attempt. It is required: a search that depends on the plan cache
    /// and cannot refill it fails whenever the cache was emptied. Never use this method for the
    /// "secret not found" searches, which must run once and must not be retried.
    /// <para>
    /// Measured on the full suite (2026-12-06, the server's resource monitor ring buffer): the free
    /// memory of the machine falls under 1.5 GB and the server is told that memory is low for up to
    /// two minutes at a time. For that long it empties its plan cache continuously, and a plan made
    /// by <paramref name="exercise"/> is gone before the search, which starts on another connection
    /// and reads Query Store first, reaches the cache. When an attempt fails, a statement that uses
    /// what the needle names is therefore run and the cache searched in one batch
    /// (<see cref="SearchCacheAtOnceAsync"/>).
    /// </para>
    /// </summary>
    public async Task<PlanSearch> SearchPlansPopulatedAsync(string needle, Func<PlanSearch, bool> isPopulated, Func<Task> exercise)
    {
        var found = await SearchPlansAsync(needle);
        for (var attempt = 1; attempt < 10 && !isPopulated(found); attempt++)
        {
            // Make the plans again and search at once: under memory pressure a cached plan is
            // evicted within moments, and writing Query Store out first takes longer than that.
            // Only when that is not enough is Query Store written out and the search repeated.
            await Task.Delay(200);
            await exercise();
            found = await SearchPlansAsync(needle);
            if (!isPopulated(found))
            {
                await FlushQueryStoreAsync();
                found = await SearchPlansAsync(needle);
            }

            if (!isPopulated(found))
            {
                var (plans, texts) = await SearchCacheAtOnceAsync(needle);
                found = found with { CachedPlans = Math.Max(found.CachedPlans, plans), CachedSqlTexts = Math.Max(found.CachedSqlTexts, texts) };
            }
        }

        return found;
    }

    /// <summary>
    /// For <see cref="SearchPlansPopulatedAsync"/> only: shows that the plan cache of this database
    /// can be searched, when the server empties it faster than a call and a search on two
    /// connections can follow each other. In one batch it runs a statement that uses what
    /// <paramref name="needle"/> names and then searches the cache exactly as
    /// <see cref="SearchPlansAsync"/> does (plans, then SQL text; the running batch left out).
    /// A procedure of schema app is called with every parameter NULL (the call is refused, or
    /// fails; either way its plan was compiled) and only procedure plans count as its text; the
    /// rows of a table of schema dbo, or of the first table of schema dbo with a column of that
    /// name, are counted. Anything else runs nothing and finds nothing.
    /// </summary>
    internal async Task<(int Plans, int Texts)> SearchCacheAtOnceAsync(string needle)
    {
        // The statement is built from the catalog only (QUOTENAME of names found there, and the
        // parameter names of the procedure); the needle itself is never part of it.
        const string sql = """
            SET NOCOUNT ON;
            DECLARE @N nvarchar(400) = @Needle;
            DECLARE @Own varbinary(64) = (SELECT r.plan_handle FROM sys.dm_exec_requests AS r WHERE r.session_id = @@SPID);
            DECLARE @Procedure int = (SELECT o.object_id FROM sys.procedures AS o WHERE o.schema_id = SCHEMA_ID(N'app') AND o.name = @N);
            DECLARE @Table sysname = (SELECT o.name FROM sys.tables AS o WHERE o.schema_id = SCHEMA_ID(N'dbo') AND o.name = @N);
            DECLARE @Column sysname = NULL;
            DECLARE @Statement nvarchar(max) = NULL;

            IF @Procedure IS NOT NULL
                SET @Statement = N'EXEC app.' + QUOTENAME(OBJECT_NAME(@Procedure)) + ISNULL((
                    SELECT STRING_AGG(CAST(N' ' + p.name + N' = NULL' AS nvarchar(max)), N',') WITHIN GROUP (ORDER BY p.parameter_id)
                      FROM sys.parameters AS p
                      JOIN sys.types AS t ON t.user_type_id = p.user_type_id
                     WHERE p.object_id = @Procedure AND t.is_table_type = 0), N'') + N';';
            ELSE IF @Table IS NOT NULL
                SET @Statement = N'SELECT COUNT_BIG(*) AS Counted FROM dbo.' + QUOTENAME(@Table) + N';';
            ELSE
            BEGIN
                SELECT TOP (1) @Table = o.name, @Column = c.name
                  FROM sys.columns AS c
                  JOIN sys.tables AS o ON o.object_id = c.object_id
                 WHERE o.schema_id = SCHEMA_ID(N'dbo') AND c.name = @N
                 ORDER BY o.name;
                IF @Column IS NOT NULL
                    SET @Statement = N'SELECT COUNT_BIG(*) AS Counted FROM dbo.' + QUOTENAME(@Table) + N' WHERE ' + QUOTENAME(@Column) + N' IS NOT NULL;';
            END;

            DECLARE @Plans int = 0, @Texts int = 0;
            IF @Statement IS NOT NULL
            BEGIN
                BEGIN TRY
                    EXEC sys.sp_executesql @Statement;
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0 ROLLBACK;
                END CATCH;

                SELECT @Plans =
                    (SELECT COUNT(*) FROM sys.dm_exec_cached_plans AS cp
                      CROSS APPLY sys.dm_exec_query_plan(cp.plan_handle) AS qp
                      WHERE qp.dbid = DB_ID() AND cp.plan_handle <> @Own
                        AND CHARINDEX(@N, CAST(qp.query_plan AS nvarchar(max)) COLLATE Latin1_General_CI_AS) > 0)
                  + (SELECT COUNT(*) FROM sys.dm_exec_cached_plans AS cp
                      CROSS APPLY sys.dm_exec_text_query_plan(cp.plan_handle, DEFAULT, DEFAULT) AS tp
                      WHERE tp.dbid = DB_ID() AND cp.plan_handle <> @Own
                        AND CHARINDEX(@N, tp.query_plan COLLATE Latin1_General_CI_AS) > 0);
                SELECT @Texts = COUNT(*)
                  FROM sys.dm_exec_cached_plans AS cp
                 CROSS APPLY sys.dm_exec_sql_text(cp.plan_handle) AS st
                 WHERE st.dbid = DB_ID() AND cp.plan_handle <> @Own
                   AND (@Procedure IS NULL OR cp.objtype = N'Proc')
                   AND CHARINDEX(@N, st.text COLLATE Latin1_General_CI_AS) > 0;
            END;

            SELECT @Plans AS FoundPlans, @Texts AS FoundTexts;
            """;
        var connection = new SqlConnection(AdminDatabaseConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
            command.Parameters.Add(new SqlParameter("@Needle", System.Data.SqlDbType.NVarChar, 400) { Value = needle });
            using var reader = await command.ExecuteReaderAsync();

            // The statement may return result sets of its own; the counts are the last one.
            var found = (Plans: 0, Texts: 0);
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 2 && reader.GetName(0) == "FoundPlans")
                    {
                        found = (reader.GetInt32(0), reader.GetInt32(1));
                    }
                }
            }
            while (await reader.NextResultAsync());

            return found;
        }
    }

    public Task ExpireSessionsByIdleAsync(int userId) => ExecuteAsAdminAsync(
        """
        UPDATE dbo.Sessions
           SET LastSeenAt = DATEADD(minute, -(SELECT SessionIdleMinutes FROM dbo.AuthSettings) - 1, SYSUTCDATETIME())
         WHERE UserId = @UserId;
        """,
        UserIdParameter(userId));

    public Task ExpireSessionsAbsoluteAsync(int userId) => ExecuteAsAdminAsync(
        "UPDATE dbo.Sessions SET ExpiresAt = DATEADD(second, -1, SYSUTCDATETIME()) WHERE UserId = @UserId;",
        UserIdParameter(userId));

    public Task DeactivateUserAsync(int userId) =>
        ExecuteAsAdminAsync("UPDATE dbo.Users SET IsActive = 0 WHERE UserId = @UserId;", UserIdParameter(userId));

    public Task<int> CountUsersAsync() => ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Users;");

    public Task<int> CountAdminsAsync() => ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Users WHERE Role = 'Admin';");

    public Task<int> CountUsersNamedAsync(string username) => ScalarAsAdminAsync<int>(
        "SELECT COUNT(*) FROM dbo.Users WHERE UsernameKey = UPPER(@Username);",
        new SqlParameter("@Username", System.Data.SqlDbType.NVarChar, 100) { Value = username });

    public Task<long> CountAuditRowsAsync() => ScalarAsAdminAsync<long>("SELECT COUNT_BIG(*) FROM dbo.AuthAudit;");

    public Task<long> CountAuditRowsAsync(string eventType) => ScalarAsAdminAsync<long>(
        "SELECT COUNT_BIG(*) FROM dbo.AuthAudit WHERE EventType = @EventType;",
        new SqlParameter("@EventType", System.Data.SqlDbType.VarChar, 30) { Value = eventType });

    /// <summary>
    /// Rows of <paramref name="table"/> whose JSON rendering (every column) contains
    /// <paramref name="text"/>, ignoring case. The table name comes from a fixed list.
    /// </summary>
    public Task<int> CountRowsContainingAsync(string table, string text)
    {
        string[] allowed = ["dbo.LoginThrottle", "dbo.AuthAttempts", "dbo.AuthAudit", "dbo.Users", "dbo.Sessions"];
        Assert.Contains(table, allowed);
        return ScalarAsAdminAsync<int>(
            $"""
            SELECT COUNT(*) FROM {table} AS r
            WHERE CHARINDEX(UPPER(@Text), UPPER((SELECT r.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)) COLLATE Latin1_General_BIN2) > 0;
            """,
            new SqlParameter("@Text", System.Data.SqlDbType.NVarChar, 200) { Value = text });
    }

    /// <summary>
    /// Calls a procedure of schema app directly, as the low-privilege login, and returns the
    /// first row of its first result set (null when there is none).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, object?>?> CallAsAppAsync(string procedure, params SqlParameter[] parameters)
    {
        var connection = new SqlConnection(AppConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(procedure, connection) { CommandType = System.Data.CommandType.StoredProcedure, CommandTimeout = 60 };
            command.Parameters.AddRange(parameters);
            using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                return null;
            }

            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            return row;
        }
    }

    /// <summary>
    /// Calls a procedure of schema app directly, as the low-privilege login, and returns every
    /// result set with all its rows.
    /// </summary>
    public async Task<IReadOnlyList<IReadOnlyList<IReadOnlyDictionary<string, object?>>>> CallAsAppAllAsync(string procedure, params SqlParameter[] parameters)
    {
        var connection = new SqlConnection(AppConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(procedure, connection) { CommandType = System.Data.CommandType.StoredProcedure, CommandTimeout = 60 };
            command.Parameters.AddRange(parameters);
            using var reader = await command.ExecuteReaderAsync();
            var sets = new List<IReadOnlyList<IReadOnlyDictionary<string, object?>>>();
            do
            {
                var rows = new List<IReadOnlyDictionary<string, object?>>();
                while (await reader.ReadAsync())
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    }

                    rows.Add(row);
                }

                sets.Add(rows);
            }
            while (await reader.NextResultAsync());

            return sets;
        }
    }

    public async Task<int> GetUserIdAsync(string username)
    {
        var id = await ScalarAsAdminAsync<object?>(
            "SELECT UserId FROM dbo.Users WHERE UsernameKey = UPPER(@Username);",
            new SqlParameter("@Username", System.Data.SqlDbType.NVarChar, 100) { Value = username });
        return id is int value ? value : throw new InvalidOperationException("No such user.");
    }

    public Task<int> GetMaxUserIdAsync() => ScalarAsAdminAsync<int>("SELECT ISNULL(MAX(UserId), 0) FROM dbo.Users;");

    public async Task<bool> IsUserActiveAsync(int userId) =>
        await ScalarAsAdminAsync<bool>("SELECT IsActive FROM dbo.Users WHERE UserId = @UserId;", UserIdParameter(userId));

    /// <summary>Audit rows of <paramref name="eventType"/>, optionally only for a target user and / or an actor.</summary>
    public Task<long> CountAuditEventsAsync(string eventType, int? userId = null, int? actorUserId = null) => ScalarAsAdminAsync<long>(
        """
        SELECT COUNT_BIG(*) FROM dbo.AuthAudit
        WHERE EventType = @EventType
          AND (@UserId IS NULL OR UserId = @UserId)
          AND (@ActorUserId IS NULL OR ActorUserId = @ActorUserId);
        """,
        new SqlParameter("@EventType", System.Data.SqlDbType.VarChar, 30) { Value = eventType },
        new SqlParameter("@UserId", System.Data.SqlDbType.Int) { Value = (object?)userId ?? DBNull.Value },
        new SqlParameter("@ActorUserId", System.Data.SqlDbType.Int) { Value = (object?)actorUserId ?? DBNull.Value });

    /// <summary>Audit rows whose target or actor is <paramref name="userId"/>.</summary>
    public Task<long> CountAuditRowsForUserAsync(int userId) => ScalarAsAdminAsync<long>(
        "SELECT COUNT_BIG(*) FROM dbo.AuthAudit WHERE UserId = @UserId OR ActorUserId = @UserId;",
        UserIdParameter(userId));

    public Task<int> CountPreferencesRowsAsync() => ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.UserPreferences;");

    public Task<int> CountPreferencesRowsAsync(int userId) =>
        ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.UserPreferences WHERE UserId = @UserId;", UserIdParameter(userId));

    /// <summary>Sessions of the user that are not revoked (they may still be expired).</summary>
    public Task<int> CountUnrevokedSessionsAsync(int userId) =>
        ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Sessions WHERE UserId = @UserId AND RevokedAt IS NULL;", UserIdParameter(userId));

    /// <summary>Moves LastSeenAt of every session of the user <paramref name="minutes"/> minutes into the past.</summary>
    public Task SetSessionsLastSeenMinutesAgoAsync(int userId, int minutes) => ExecuteAsAdminAsync(
        "UPDATE dbo.Sessions SET LastSeenAt = DATEADD(minute, -@Minutes, SYSUTCDATETIME()) WHERE UserId = @UserId;",
        UserIdParameter(userId),
        new SqlParameter("@Minutes", System.Data.SqlDbType.Int) { Value = minutes });

    /// <summary>Seconds since the most recent LastSeenAt of the user's sessions.</summary>
    public Task<int> SecondsSinceLastSeenAsync(int userId) => ScalarAsAdminAsync<int>(
        "SELECT DATEDIFF(second, MAX(LastSeenAt), SYSUTCDATETIME()) FROM dbo.Sessions WHERE UserId = @UserId;",
        UserIdParameter(userId));

    public Task<int> GetSessionIdleMinutesAsync() => ScalarAsAdminAsync<int>("SELECT SessionIdleMinutes FROM dbo.AuthSettings;");

    public async Task<string> GetEnumerationSecretHexAsync() =>
        Convert.ToHexString(await ScalarAsAdminAsync<byte[]>("SELECT EnumerationSecret FROM dbo.AuthSettings;"));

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

    private async Task<T> ScalarAsAdminAsync<T>(string sql, params SqlParameter[] parameters)
    {
        var connection = new SqlConnection(AdminDatabaseConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
            command.Parameters.AddRange(parameters);
            return (T)(await command.ExecuteScalarAsync())!;
        }
    }

    private static SqlParameter UserIdParameter(int userId) => new("@UserId", System.Data.SqlDbType.Int) { Value = userId };

    /// <summary>
    /// Applies one migration on its own, in its own transaction, as db/setup.ps1 does for a
    /// database that is one version behind.
    /// </summary>
    public async Task ApplyMigrationAsync(int number)
    {
        var path = Directory.GetFiles(MigrationsDirectory, "*.sql").Single(p => MigrationNumber(Path.GetFileName(p)) == number);
        var connection = new SqlConnection(AdminDatabaseConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using (transaction.ConfigureAwait(false))
            {
                var script = await File.ReadAllTextAsync(path);
                foreach (var batch in GoSeparator().Split(script).Where(b => !string.IsNullOrWhiteSpace(b)))
                {
                    using var command = new SqlCommand(batch, connection, transaction) { CommandTimeout = 120 };
                    await command.ExecuteNonQueryAsync();
                }

                await transaction.CommitAsync();
            }
        }
    }

    private async Task ApplyMigrationsAsync(int upToMigration)
    {
        var migrations = Directory.GetFiles(MigrationsDirectory, "*.sql")
            .Select(path => (Path: path, Number: MigrationNumber(Path.GetFileName(path))))
            .Where(m => m.Number <= upToMigration)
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

/// <summary>Counts of a search through Query Store and the plan cache of one database.</summary>
internal sealed record PlanSearch(int QueryStorePlans, int QueryStoreTexts, int CachedPlans, int CachedSqlTexts)
{
    public int Total => QueryStorePlans + QueryStoreTexts + CachedPlans + CachedSqlTexts;
}

/// <summary>One "application instance": its own DI container, session and captured logs.</summary>
internal sealed class TestApp : IDisposable
{
    private readonly ServiceProvider _provider;

    /// <param name="configure">Runs before AddLicentaCore, so its registrations win (Core uses TryAdd).</param>
    public TestApp(string connectionString, Action<IServiceCollection>? configure = null)
    {
        Logs = new ListLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders().AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        configure?.Invoke(services);
        if (SqlTestDatabase.IsLocalDb(connectionString))
        {
            // Options.Create skips DatabaseOptionsValidator, which (rightly) refuses the
            // unencrypted connection LocalDB needs. Registered first, so Core's TryAdd keeps it.
            services.AddSingleton(new SqlConnectionFactory(Options.Create(new DatabaseOptions { ConnectionString = connectionString })));
        }

        services.AddLicentaCore(o => o.ConnectionString = connectionString);
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    public ListLoggerProvider Logs { get; }

    public IAuthService Auth => _provider.GetRequiredService<IAuthService>();

    public ISessionContext Session => _provider.GetRequiredService<ISessionContext>();

    public Core.App.IAppStateService AppState => _provider.GetRequiredService<Core.App.IAppStateService>();

    internal SessionContext SessionInternal => _provider.GetRequiredService<SessionContext>();

    internal IAuthRepository Repository => _provider.GetRequiredService<IAuthRepository>();

    public Core.Users.IUserAdminService Users => _provider.GetRequiredService<Core.Users.IUserAdminService>();

    public Core.Ui.IUserPreferencesService Preferences => _provider.GetRequiredService<Core.Ui.IUserPreferencesService>();

    internal IUserAdminRepository AdminRepository => _provider.GetRequiredService<IUserAdminRepository>();

    internal IPreferencesRepository PreferencesRepository => _provider.GetRequiredService<IPreferencesRepository>();

    public void Dispose()
    {
        _provider.Dispose();
        Logs.Dispose();
    }
}
