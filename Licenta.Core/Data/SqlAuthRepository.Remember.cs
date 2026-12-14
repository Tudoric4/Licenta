using System.Data;
using Licenta.Core.Auth;
using Microsoft.Data.SqlClient;

namespace Licenta.Core.Data;

/// <summary>The procedures of migration 012: a login kept on this computer (docs/auth.md).</summary>
internal sealed partial class SqlAuthRepository : IRememberedLoginRepository
{
    private const string RememberCreateProcedure = "app.usp_Remember_Create";
    private const string RememberResumeProcedure = "app.usp_Remember_Resume";
    private const string RememberForgetProcedure = "app.usp_Remember_Forget";

    public Task<byte[]?> CreateRememberedLoginAsync(byte[] sessionToken, CancellationToken cancellationToken)
    {
        var tokenParameter = Token(sessionToken);
        return RunAsync<byte[]?>(
            RememberCreateProcedure,
            p => p.Add(tokenParameter),
            static reader => Required(reader, "Status", static (r, i) => r.GetByte(i)) switch
            {
                0 => ValidToken(Required(reader, "RememberToken", static (r, i) => r.GetFieldValue<byte[]>(i))),
                1 => null,
                _ => throw new InvalidDataException("Unknown status."),
            },
            RowMode.Required,
            cancellationToken);
    }

    public Task<ResumedSessionRecord?> ResumeRememberedLoginAsync(byte[] rememberToken, string? machine, CancellationToken cancellationToken)
    {
        var tokenParameter = RememberToken(rememberToken);
        return RunAsync<ResumedSessionRecord?>(
            RememberResumeProcedure,
            p =>
            {
                p.Add(tokenParameter);
                p.Add(NVarChar("@Machine", MachineLength, machine));
            },
            static reader => Required(reader, "Status", static (r, i) => r.GetByte(i)) switch
            {
                0 => new ResumedSessionRecord(
                    ValidToken(Required(reader, "SessionToken", static (r, i) => r.GetFieldValue<byte[]>(i))),
                    ReadUser(reader)),
                1 => null,
                _ => throw new InvalidDataException("Unknown status."),
            },
            RowMode.Required,
            cancellationToken);
    }

    public Task ForgetRememberedLoginAsync(byte[] rememberToken, CancellationToken cancellationToken)
    {
        var tokenParameter = RememberToken(rememberToken);
        return RunAsync<object?>(
            RememberForgetProcedure,
            p => p.Add(tokenParameter),
            static _ => null,
            RowMode.Required,
            cancellationToken);
    }

    private static SqlParameter RememberToken(byte[] rememberToken)
    {
        ArgumentNullException.ThrowIfNull(rememberToken);
        if (rememberToken.Length != SessionTokenLength)
        {
            throw new ArgumentException("The remembered login token must be 32 bytes.", nameof(rememberToken));
        }

        // Shared with the caller on purpose: zeroing it after the call also clears the parameter.
        return new SqlParameter("@RememberToken", SqlDbType.Binary, SessionTokenLength) { Value = rememberToken };
    }
}
