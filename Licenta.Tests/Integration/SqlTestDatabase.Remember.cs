using System.Data;
using Microsoft.Data.SqlClient;

namespace Licenta.Tests.Integration;

/// <summary>What the tests of migration 012 read and change directly, as the administrator.</summary>
internal sealed partial class SqlTestDatabase
{
    public Task<int> CountRememberedLoginsAsync(int userId) => ScalarAsAdminAsync<int>(
        "SELECT COUNT(*) FROM dbo.RememberedLogins WHERE UserId = @UserId;", UserIdParameter(userId));

    public Task<int> CountAllRememberedLoginsAsync() => ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.RememberedLogins;");

    public Task<int> CountSessionsAsync(int userId) => ScalarAsAdminAsync<int>(
        "SELECT COUNT(*) FROM dbo.Sessions WHERE UserId = @UserId;", UserIdParameter(userId));

    /// <summary>The remembered login of the token, as its row says: (UserId, Machine), or null.</summary>
    public async Task<(int UserId, string? Machine)?> GetRememberedLoginAsync(byte[] token)
    {
        var connection = new SqlConnection(AdminDatabaseConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(
                "SELECT UserId, Machine FROM dbo.RememberedLogins WHERE TokenHash = CAST(HASHBYTES('SHA2_256', @Token) AS binary(32));",
                connection);
            command.Parameters.Add(new SqlParameter("@Token", SqlDbType.Binary, 32) { Value = token });
            using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                return null;
            }

            return (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        }
    }

    /// <summary>Moves the last use of every remembered login of the user this many days back.</summary>
    public Task AgeRememberedLoginsAsync(int userId, int days) => ExecuteAsAdminAsync(
        "UPDATE dbo.RememberedLogins SET LastUsedAt = DATEADD(day, -@Days, SYSUTCDATETIME()) WHERE UserId = @UserId;",
        UserIdParameter(userId),
        new SqlParameter("@Days", SqlDbType.Int) { Value = days });

    /// <summary>A statement about one user, run as the administrator (test set-up only).</summary>
    public Task ExecuteAsAdminForTestAsync(string sql, int userId) => ExecuteAsAdminAsync(sql, UserIdParameter(userId));

    public Task<T> ScalarAsAdminForTestAsync<T>(string sql) => ScalarAsAdminAsync<T>(sql);

    /// <summary>A statement run as the application login (to show what it may not do).</summary>
    public async Task CallAsAppTextAsync(string sql)
    {
        var connection = new SqlConnection(AppConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(sql, connection);
            await command.ExecuteScalarAsync();
        }
    }
}
