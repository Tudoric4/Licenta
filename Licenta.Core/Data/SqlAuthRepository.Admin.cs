using System.Data;
using Licenta.Core.Auth;
using Licenta.Core.Ui;
using Microsoft.Data.SqlClient;

namespace Licenta.Core.Data;

/// <summary>User administration and preferences (migration 002, docs/auth.md).</summary>
internal sealed partial class SqlAuthRepository : IUserAdminRepository, IPreferencesRepository
{
    private const int LanguageLength = 5;
    private const int ThemeLength = 10;

    private const string ListUsersProcedure = "app.usp_Users_List";
    private const string SetUserActiveProcedure = "app.usp_Users_SetActive";
    private const string ResetPasswordProcedure = "app.usp_Users_ResetPassword";
    private const string UnlockUserProcedure = "app.usp_Users_Unlock";
    private const string GetPreferencesProcedure = "app.usp_Preferences_Get";
    private const string SetPreferencesProcedure = "app.usp_Preferences_Set";

    public Task<UserListRecord> ListUsersAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunReaderAsync(
            ListUsersProcedure,
            p => p.Add(tokenParameter),
            static async (reader, ct) =>
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException("The procedure returned no row.");
                }

                var status = ToEnum<ListUsersDbStatus>(Required(reader, "Status", static (r, i) => r.GetByte(i)));
                if (status != ListUsersDbStatus.Ok)
                {
                    return new UserListRecord(status, []);
                }

                if (!await reader.NextResultAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException("The user list is missing.");
                }

                // Ordinals are resolved once, not per row.
                var userId = reader.GetOrdinal("UserId");
                var username = reader.GetOrdinal("Username");
                var role = reader.GetOrdinal("Role");
                var isActive = reader.GetOrdinal("IsActive");
                var createdAt = reader.GetOrdinal("CreatedAt");
                var lastLoginAt = reader.GetOrdinal("LastLoginAt");
                var pausedSeconds = reader.GetOrdinal("PausedSeconds");

                var users = new List<UserRow>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    users.Add(new UserRow(
                        reader.GetInt32(userId),
                        ValidUsername(reader.GetString(username)),
                        RoleNames.FromDatabase(reader.GetString(role)),
                        reader.GetBoolean(isActive),
                        Utc(reader.GetDateTime(createdAt)),
                        reader.IsDBNull(lastLoginAt) ? null : Utc(reader.GetDateTime(lastLoginAt)),
                        reader.IsDBNull(pausedSeconds) ? null : reader.GetInt32(pausedSeconds)));
                }

                return new UserListRecord(status, users);
            },
            cancellationToken);
    }

    public Task<SetUserActiveDbStatus> SetUserActiveAsync(byte[] sessionToken, int userId, bool isActive, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunStatusAsync<SetUserActiveDbStatus>(
            SetUserActiveProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@UserId", userId));
                p.Add(new SqlParameter("@IsActive", SqlDbType.Bit) { Value = isActive });
            },
            cancellationToken);
    }

    public Task<ResetPasswordDbStatus> ResetPasswordAsync(byte[] sessionToken, int userId, string salt, string proof, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(salt);
        ArgumentNullException.ThrowIfNull(proof);

        return RunStatusAsync<ResetPasswordDbStatus>(
            ResetPasswordProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@UserId", userId));
                p.Add(VarChar("@Salt", SaltLength, salt));
                p.Add(VarChar("@Proof", ProofParameterLength, proof));
            },
            cancellationToken);
    }

    public Task<UnlockUserDbStatus> UnlockUserAsync(byte[] sessionToken, int userId, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunStatusAsync<UnlockUserDbStatus>(
            UnlockUserProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(Int("@UserId", userId));
            },
            cancellationToken);
    }

    public Task<PreferencesRecord?> GetPreferencesAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunAsync<PreferencesRecord?>(
            GetPreferencesProcedure,
            p => p.Add(tokenParameter),
            static reader =>
            {
                var language = reader.GetOrdinal("Language");
                var theme = reader.GetOrdinal("Theme");
                if (reader.IsDBNull(language) || reader.IsDBNull(theme))
                {
                    return new PreferencesRecord(null);
                }

                if (!PreferenceNames.TryParseLanguage(reader.GetString(language), out var parsedLanguage)
                    || !PreferenceNames.TryParseTheme(reader.GetString(theme), out var parsedTheme))
                {
                    throw new InvalidDataException("Unknown language or theme in the database.");
                }

                return new PreferencesRecord(new UserPreferences(parsedLanguage, parsedTheme));
            },
            RowMode.Optional,
            cancellationToken);
    }

    public Task<SetPreferencesDbStatus> SetPreferencesAsync(byte[] sessionToken, UserPreferences preferences, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(preferences);
        var language = PreferenceNames.ToCode(preferences.Language);
        var theme = PreferenceNames.ToName(preferences.Theme);

        return RunStatusAsync<SetPreferencesDbStatus>(
            SetPreferencesProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(VarChar("@Language", LanguageLength, language));
                p.Add(VarChar("@Theme", ThemeLength, theme));
            },
            cancellationToken);
    }

    /// <summary>
    /// Executes one stored procedure and hands the open reader to <paramref name="read"/>, for
    /// procedures that return more than one row or result set. Remaining results are drained so
    /// errors raised after the last row still surface. Same failure contract as <see cref="RunAsync{T}"/>.
    /// </summary>
    private async Task<T> RunReaderAsync<T>(
        string procedure,
        Action<SqlParameterCollection> addParameters,
        Func<SqlDataReader, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        try
        {
            return await RunReaderOnceAsync(procedure, addParameters, read, cancellationToken).ConfigureAwait(false);
        }
        catch (DataAccessException ex) when (IsDeadlockVictim(ex) && !cancellationToken.IsCancellationRequested)
        {
            // See RunAsync: a deadlock victim is run once more.
            return await RunReaderOnceAsync(procedure, addParameters, read, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<T> RunReaderOnceAsync<T>(
        string procedure,
        Action<SqlParameterCollection> addParameters,
        Func<SqlDataReader, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        try
        {
            var connection = _connections.Create();
            await using (connection.ConfigureAwait(false))
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

                var command = connection.CreateCommand();
                await using (command.ConfigureAwait(false))
                {
                    command.CommandType = CommandType.StoredProcedure;
                    command.CommandText = procedure;
                    command.CommandTimeout = CommandTimeoutSeconds;
                    addParameters(command.Parameters);

                    try
                    {
                        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        await using (reader.ConfigureAwait(false))
                        {
                            var result = await read(reader, cancellationToken).ConfigureAwait(false);

                            while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                            {
                                // Drain: an error raised after the rows is only reported here.
                            }

                            return result;
                        }
                    }
                    finally
                    {
                        command.Parameters.Clear();
                    }
                }
            }
        }
        catch (Exception ex) when (IsDataFailure(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new DataAccessException(FailureMessage(procedure, ex), ex, IsTransientFailure(ex));
        }
    }

    private static SqlParameter Int(string name, int value) => new(name, SqlDbType.Int) { Value = value };

    // datetime2 values are UTC in this schema (SYSUTCDATETIME); SqlClient returns them as Unspecified.
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
