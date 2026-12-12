using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Licenta.Core.Auth;
using Licenta.Core.Security;
using Microsoft.Data.SqlClient;

namespace Licenta.Core.Data;

/// <summary>
/// Calls the stored procedures of schema <c>app</c> (docs/auth.md). Only stored procedures
/// are executed, with explicitly typed and sized parameters; there is no SQL text here.
/// One connection per call, returned to the pool when the call ends.
/// </summary>
internal sealed partial class SqlAuthRepository : IAuthRepository
{
    internal const int CommandTimeoutSeconds = 30;
    internal const int SessionTokenLength = 32;

    private const int DeadlockVictimError = 1205;

    private const int UsernameParameterLength = 100;
    private const int ProofParameterLength = 100;
    private const int SaltLength = 29;
    private const int MachineLength = 64;
    private const int RoleLength = 20;

    private const string GetStateProcedure = "app.usp_App_GetState";
    private const string BeginProcedure = "app.usp_Auth_Begin";
    private const string CompleteProcedure = "app.usp_Auth_Complete";
    private const string LogoutProcedure = "app.usp_Auth_Logout";
    private const string SessionGetProcedure = "app.usp_Session_Get";
    private const string CreateFirstAdminProcedure = "app.usp_Users_CreateFirstAdmin";
    private const string CreateUserProcedure = "app.usp_Users_Create";
    private const string SetOwnPasswordProcedure = "app.usp_Users_SetOwnPassword";

    private readonly SqlConnectionFactory _connections;

    public SqlAuthRepository(SqlConnectionFactory connections)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
    }

    public Task<AppStateRecord> GetAppStateAsync(CancellationToken cancellationToken) =>
        RunAsync(
            GetStateProcedure,
            static _ => { },
            static reader => new AppStateRecord(
                Required(reader, "SchemaVersion", static (r, i) => r.GetInt32(i)),
                Required(reader, "HasUsers", static (r, i) => r.GetBoolean(i)),
                ValidWorkFactor(Required(reader, "BcryptWorkFactor", static (r, i) => r.GetByte(i)))),
            RowMode.Required,
            cancellationToken);

    public Task<BeginLoginRecord> BeginLoginAsync(string username, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(username);

        return RunAsync(
            BeginProcedure,
            p => p.Add(NVarChar("@Username", UsernameParameterLength, username)),
            static reader =>
            {
                var status = ToEnum<BeginLoginStatus>(Required(reader, "Status", static (r, i) => r.GetByte(i)));
                var retryAfter = Optional(reader, "RetryAfterSeconds", static (r, i) => r.GetInt32(i));
                if (status != BeginLoginStatus.Continue)
                {
                    return new BeginLoginRecord(status, null, null, retryAfter);
                }

                var attemptId = Required(reader, "AttemptId", static (r, i) => r.GetGuid(i));
                var salt = ValidSalt(Required(reader, "Salt", static (r, i) => r.GetString(i)));
                return new BeginLoginRecord(status, attemptId, salt, retryAfter);
            },
            RowMode.Required,
            cancellationToken);
    }

    public Task<CompleteLoginRecord> CompleteLoginAsync(Guid attemptId, string proof, string? machine, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proof);

        return RunAsync(
            CompleteProcedure,
            p =>
            {
                p.Add(new SqlParameter("@AttemptId", SqlDbType.UniqueIdentifier) { Value = attemptId });
                p.Add(VarChar("@Proof", ProofParameterLength, proof));
                p.Add(NVarChar("@Machine", MachineLength, machine));
            },
            static reader =>
            {
                var status = ToEnum<CompleteLoginStatus>(Required(reader, "Status", static (r, i) => r.GetByte(i)));
                var retryAfter = Optional(reader, "RetryAfterSeconds", static (r, i) => r.GetInt32(i));
                if (status != CompleteLoginStatus.Succeeded)
                {
                    return new CompleteLoginRecord(status, null, null, false, retryAfter);
                }

                var token = ValidToken(Required(reader, "SessionToken", static (r, i) => r.GetFieldValue<byte[]>(i)));
                var user = ReadUser(reader);
                var needsRehash = Required(reader, "NeedsRehash", static (r, i) => r.GetBoolean(i));
                return new CompleteLoginRecord(status, token, user, needsRehash, retryAfter);
            },
            RowMode.Required,
            cancellationToken);
    }

    public Task LogoutAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunAsync<object?>(
            LogoutProcedure,
            p => p.Add(tokenParameter),
            map: null,
            RowMode.NoResultSet,
            cancellationToken);
    }

    public Task<SessionRecord?> GetSessionAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunAsync<SessionRecord?>(
            SessionGetProcedure,
            p => p.Add(tokenParameter),
            static reader => new SessionRecord(
                ReadUser(reader),
                ValidSalt(Required(reader, "PasswordSalt", static (r, i) => r.GetString(i)))),
            RowMode.Optional,
            cancellationToken);
    }

    public Task<CreateFirstAdminDbStatus> CreateFirstAdminAsync(string username, string salt, string proof, string? machine, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(salt);
        ArgumentNullException.ThrowIfNull(proof);

        return RunStatusAsync<CreateFirstAdminDbStatus>(
            CreateFirstAdminProcedure,
            p =>
            {
                p.Add(NVarChar("@Username", UsernameParameterLength, username));
                p.Add(VarChar("@Salt", SaltLength, salt));
                p.Add(VarChar("@Proof", ProofParameterLength, proof));
                p.Add(NVarChar("@Machine", MachineLength, machine));
            },
            cancellationToken);
    }

    public Task<CreateUserDbStatus> CreateUserAsync(byte[] sessionToken, string username, Role role, string salt, string proof, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(salt);
        ArgumentNullException.ThrowIfNull(proof);
        var roleName = RoleNames.ToDatabase(role);

        return RunStatusAsync<CreateUserDbStatus>(
            CreateUserProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(NVarChar("@Username", UsernameParameterLength, username));
                p.Add(VarChar("@Role", RoleLength, roleName));
                p.Add(VarChar("@Salt", SaltLength, salt));
                p.Add(VarChar("@Proof", ProofParameterLength, proof));
            },
            cancellationToken);
    }

    public Task<SetOwnPasswordRecord> SetOwnPasswordAsync(byte[] sessionToken, string currentProof, string newSalt, string newProof, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        ArgumentNullException.ThrowIfNull(currentProof);
        ArgumentNullException.ThrowIfNull(newSalt);
        ArgumentNullException.ThrowIfNull(newProof);

        return RunAsync(
            SetOwnPasswordProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(VarChar("@CurrentProof", ProofParameterLength, currentProof));
                p.Add(VarChar("@NewSalt", SaltLength, newSalt));
                p.Add(VarChar("@NewProof", ProofParameterLength, newProof));
            },
            static reader => new SetOwnPasswordRecord(
                ToEnum<SetOwnPasswordDbStatus>(Required(reader, "Status", static (r, i) => r.GetByte(i))),
                Optional(reader, "RetryAfterSeconds", static (r, i) => r.GetInt32(i))),
            RowMode.Required,
            cancellationToken);
    }

    private Task<TStatus> RunStatusAsync<TStatus>(string procedure, Action<SqlParameterCollection> addParameters, CancellationToken cancellationToken)
        where TStatus : struct, Enum =>
        RunAsync(
            procedure,
            addParameters,
            static reader => ToEnum<TStatus>(Required(reader, "Status", static (r, i) => r.GetByte(i))),
            RowMode.Required,
            cancellationToken);

    private enum RowMode
    {
        /// <summary>The procedure returns no result set.</summary>
        NoResultSet,

        /// <summary>Exactly one row is expected.</summary>
        Required,

        /// <summary>Zero or one row; zero yields <c>default</c>.</summary>
        Optional,
    }

    /// <summary>
    /// Executes one stored procedure. <paramref name="map"/> reads the first row of the first
    /// result set. Remaining results are drained so errors raised after the row still surface.
    /// </summary>
    private async Task<T> RunAsync<T>(
        string procedure,
        Action<SqlParameterCollection> addParameters,
        Func<SqlDataReader, T>? map,
        RowMode rowMode,
        CancellationToken cancellationToken)
    {
        try
        {
            return await RunOnceAsync(procedure, addParameters, map, rowMode, cancellationToken).ConfigureAwait(false);
        }
        catch (DataAccessException ex) when (IsDeadlockVictim(ex) && !cancellationToken.IsCancellationRequested)
        {
            // SQL Server rolled this call back completely to break a deadlock; it asks for exactly
            // this: run it again. Once is enough to get out of the way of the other call.
            return await RunOnceAsync(procedure, addParameters, map, rowMode, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>SQL Server error 1205: this call was chosen as the victim of a deadlock and rolled back.</summary>
    internal static bool IsDeadlockVictim(DataAccessException exception) =>
        exception.InnerException is SqlException { Number: DeadlockVictimError };

    private async Task<T> RunOnceAsync<T>(
        string procedure,
        Action<SqlParameterCollection> addParameters,
        Func<SqlDataReader, T>? map,
        RowMode rowMode,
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
                        if (rowMode == RowMode.NoResultSet || map is null)
                        {
                            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                            return default!;
                        }

                        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        await using (reader.ConfigureAwait(false))
                        {
                            T result = default!;
                            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                result = map(reader);
                            }
                            else if (rowMode == RowMode.Required)
                            {
                                throw new InvalidDataException("The procedure returned no row.");
                            }

                            while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                            {
                                // Drain: an error raised after the first result set is only reported here.
                            }

                            return result;
                        }
                    }
                    finally
                    {
                        // A parameter object can belong to one command only; a retry adds it to a new one.
                        command.Parameters.Clear();
                    }
                }
            }
        }
        catch (Exception ex) when (IsDataFailure(ex))
        {
            // SqlClient may report a cancelled command as a SqlException; surface it as cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            throw new DataAccessException(FailureMessage(procedure, ex), ex, IsTransientFailure(ex));
        }
    }

    private static bool IsDataFailure(Exception ex) =>
        ex is SqlException
            or InvalidOperationException // pool exhausted, connection broken
            or InvalidCastException      // column type differs from the contract
            or IndexOutOfRangeException  // column missing
            or InvalidDataException      // value outside the contract
            or IOException
            or TimeoutException;

    /// <summary>
    /// Whether a data failure is one of reaching the database, so that the same call may succeed
    /// a little later (<see cref="DataAccessException.IsTransient"/>). A result that does not
    /// match the contract and an error raised by the procedure itself are not: they would
    /// repeat. A doubtful case counts as transient: a repetition that fails again costs a wait,
    /// a failure taken for permanent costs the result.
    /// </summary>
    internal static bool IsTransientFailure(Exception ex) => ex switch
    {
        InvalidCastException or IndexOutOfRangeException or InvalidDataException => false,
        SqlException sql => IsTransientSqlError(sql.Number, sql.Class),

        // The pool is exhausted, the connection broke under the call, the network or a timer gave up.
        _ => true,
    };

    /// <summary>
    /// Severity 17 and above is the server or the connection (out of resources, an internal
    /// error, a connection that was lost or never made), never the statement. Below that, the
    /// few numbers that mean "not now": the command timed out (-2), a deadlock victim (1205), a
    /// lock that was not granted in time (1222), a database that cannot be opened or is still
    /// recovering (4060, 921), a server that is shutting down or being upgraded (6005, 18401).
    /// </summary>
    internal static bool IsTransientSqlError(int number, byte severity) =>
        severity >= 17 || number is -2 or DeadlockVictimError or 1222 or 4060 or 921 or 6005 or 18401;

    // Safe to log: procedure name and SQL error number only. Never the connection string or parameter values.
    private static string FailureMessage(string procedure, Exception ex) => ex switch
    {
        SqlException sql => string.Create(CultureInfo.InvariantCulture, $"Database call {procedure} failed (SQL error {sql.Number})."),
        InvalidCastException or IndexOutOfRangeException or InvalidDataException =>
            string.Create(CultureInfo.InvariantCulture, $"Database call {procedure} returned a result that does not match the contract."),
        _ => string.Create(CultureInfo.InvariantCulture, $"Database call {procedure} failed."),
    };

    private static AuthenticatedUser ReadUser(SqlDataReader reader) => new(
        Required(reader, "UserId", static (r, i) => r.GetInt32(i)),
        ValidUsername(Required(reader, "Username", static (r, i) => r.GetString(i))),
        RoleNames.FromDatabase(Required(reader, "Role", static (r, i) => r.GetString(i))));

    private static TValue Required<TValue>(SqlDataReader reader, string column, Func<SqlDataReader, int, TValue> get)
    {
        var ordinal = reader.GetOrdinal(column);
        if (reader.IsDBNull(ordinal))
        {
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Column {column} is null."));
        }

        return get(reader, ordinal);
    }

    private static int? Optional(SqlDataReader reader, string column, Func<SqlDataReader, int, int> get)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : get(reader, ordinal);
    }

    internal static TEnum ToEnum<TEnum>(byte value)
        where TEnum : struct, Enum
    {
        var status = (TEnum)Enum.ToObject(typeof(TEnum), value);
        if (!Enum.IsDefined(status))
        {
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Unknown status {value}."));
        }

        return status;
    }

    // A value outside the cost range is a contract violation: it must never reach BCrypt
    // (cost 31 would pin a CPU core for days, uncancellable).
    internal static int ValidWorkFactor(byte value) =>
        BcryptCost.IsAllowed(value) ? value : throw new InvalidDataException("BcryptWorkFactor is out of range.");

    internal static string ValidSalt(string salt) =>
        SaltPattern().IsMatch(salt) && BcryptCost.TryGetAllowedCost(salt, out _)
            ? salt
            : throw new InvalidDataException("The salt does not have the BCrypt format or its cost is out of range.");

    private static string ValidUsername(string username) =>
        username.Length is > 0 and <= UsernameRules.MaxLength ? username : throw new InvalidDataException("Username is out of range.");

    private static byte[] ValidToken(byte[] token) =>
        token.Length == SessionTokenLength ? token : throw new InvalidDataException("The session token has the wrong length.");

    private static SqlParameter Token(byte[] sessionToken)
    {
        ArgumentNullException.ThrowIfNull(sessionToken);
        if (sessionToken.Length != SessionTokenLength)
        {
            throw new ArgumentException("The session token must be 32 bytes.", nameof(sessionToken));
        }

        // The array is shared with the caller on purpose: zeroing it after the call also clears the parameter.
        return new SqlParameter("@SessionToken", SqlDbType.Binary, SessionTokenLength) { Value = sessionToken };
    }

    private static SqlParameter NVarChar(string name, int size, string? value) =>
        new(name, SqlDbType.NVarChar, size) { Value = (object?)value ?? DBNull.Value };

    private static SqlParameter VarChar(string name, int size, string value) =>
        new(name, SqlDbType.VarChar, size) { Value = value };

    // $2a$/$2b$/$2y$, two-digit cost, '$', 22 characters of the BCrypt alphabet (docs/auth.md).
    [GeneratedRegex(@"^\$2[aby]\$[0-9]{2}\$[./A-Za-z0-9]{22}\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex SaltPattern();
}
