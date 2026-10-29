using System;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Licenta.Services
{
    public enum LoginStatus { Success, InvalidCredentials, LockedOut }

    public record UserInfo(int UserId, string Username, string Role);

    public class AuthService
    {
        private const string ConnectionString =
            "Server=localhost\\SQLEXPRESS;Database=LicentaDb;" +
            "Trusted_Connection=True;TrustServerCertificate=True;";

        private const int WorkFactor = 12;
        private const int MaxFailedAttempts = 5;
        private const int LockoutMinutes = 15;

        // Hash fals, folosit când utilizatorul nu există, ca timpul de răspuns
        // să fie similar și să nu se poată afla ce conturi există.
        private static readonly string DummyHash =
            BCrypt.Net.BCrypt.EnhancedHashPassword("parola-fictiva", WorkFactor);

        public async Task<(LoginStatus Status, UserInfo? User)> LoginAsync(
            string username, string password)
        {
            await using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();

            int id; string hash, role; bool active; DateTime? lockoutEnd;

            await using (var cmd = new SqlCommand(
                @"SELECT UserId, PasswordHash, Role, IsActive, LockoutEnd
                  FROM dbo.Users WHERE Username = @u", conn))
            {
                cmd.Parameters.Add("@u", SqlDbType.NVarChar, 50).Value = username;
                await using var r = await cmd.ExecuteReaderAsync();

                if (!await r.ReadAsync())
                {
                    BCrypt.Net.BCrypt.EnhancedVerify(password, DummyHash);
                    return (LoginStatus.InvalidCredentials, null);
                }

                id = r.GetInt32(0);
                hash = r.GetString(1);
                role = r.GetString(2);
                active = r.GetBoolean(3);
                lockoutEnd = r.IsDBNull(4) ? null : r.GetDateTime(4);
            }

            if (lockoutEnd.HasValue && lockoutEnd.Value > DateTime.UtcNow)
                return (LoginStatus.LockedOut, null);

            bool ok = BCrypt.Net.BCrypt.EnhancedVerify(password, hash);

            if (!ok || !active)
            {
                await using var fail = new SqlCommand(
                    @"UPDATE dbo.Users SET
                        FailedAttempts = CASE WHEN FailedAttempts + 1 >= @max
                                              THEN 0 ELSE FailedAttempts + 1 END,
                        LockoutEnd = CASE WHEN FailedAttempts + 1 >= @max
                                          THEN DATEADD(MINUTE, @mins, SYSUTCDATETIME())
                                          ELSE LockoutEnd END
                      WHERE UserId = @id", conn);
                fail.Parameters.Add("@max", SqlDbType.Int).Value = MaxFailedAttempts;
                fail.Parameters.Add("@mins", SqlDbType.Int).Value = LockoutMinutes;
                fail.Parameters.Add("@id", SqlDbType.Int).Value = id;
                await fail.ExecuteNonQueryAsync();
                return (LoginStatus.InvalidCredentials, null);
            }

            await using (var success = new SqlCommand(
                @"UPDATE dbo.Users
                  SET FailedAttempts = 0, LockoutEnd = NULL, LastLoginAt = SYSUTCDATETIME()
                  WHERE UserId = @id", conn))
            {
                success.Parameters.Add("@id", SqlDbType.Int).Value = id;
                await success.ExecuteNonQueryAsync();
            }

            return (LoginStatus.Success, new UserInfo(id, username, role));
        }

        public async Task<bool> CreateUserAsync(string username, string password, string role = "User")
        {
            string hash = BCrypt.Net.BCrypt.EnhancedHashPassword(password, WorkFactor);

            await using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(
                @"INSERT INTO dbo.Users (Username, PasswordHash, Role)
                  VALUES (@u, @h, @r)", conn);
            cmd.Parameters.Add("@u", SqlDbType.NVarChar, 50).Value = username;
            cmd.Parameters.Add("@h", SqlDbType.NVarChar, 100).Value = hash;
            cmd.Parameters.Add("@r", SqlDbType.NVarChar, 20).Value = role;

            try
            {
                await cmd.ExecuteNonQueryAsync();
                return true;
            }
            catch (SqlException ex) when (ex.Number is 2627 or 2601)
            {
                return false; // username deja existent
            }
        }
    }
}
