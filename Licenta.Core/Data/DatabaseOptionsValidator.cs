using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Licenta.Core.Data;

/// <summary>
/// Rejects a missing or unencrypted connection string. Failure messages never contain the
/// connection string itself, which may hold a password.
/// </summary>
internal sealed class DatabaseOptionsValidator : IValidateOptions<DatabaseOptions>
{
    public ValidateOptionsResult Validate(string? name, DatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return ValidateOptionsResult.Fail("Database:ConnectionString is empty.");
        }

        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(options.ConnectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            return ValidateOptionsResult.Fail("Database:ConnectionString is not a valid SQL Server connection string.");
        }

        // The proof travels to the server, so the connection must be encrypted. Microsoft.Data.SqlClient
        // defaults to Mandatory when Encrypt is not given; only an explicit Encrypt=False/Optional is rejected.
        if (builder.Encrypt is null || builder.Encrypt.Equals(SqlConnectionEncryptOption.Optional))
        {
            return ValidateOptionsResult.Fail("Database:ConnectionString must enable encryption (Encrypt=True or Encrypt=Strict).");
        }

        return ValidateOptionsResult.Success;
    }
}
