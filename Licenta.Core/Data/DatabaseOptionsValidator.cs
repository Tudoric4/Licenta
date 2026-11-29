using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Licenta.Core.Data;

/// <summary>
/// Rejects a missing or unencrypted connection string, and one that skips certificate
/// validation for a server on another machine. Failure messages never contain the connection
/// string itself, which may hold a password.
/// </summary>
internal sealed class DatabaseOptionsValidator : IValidateOptions<DatabaseOptions>
{
    private static readonly string[] LocalHosts = ["localhost", ".", "(local)", "127.0.0.1", "::1"];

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

        // Without certificate validation, anyone on the network path can intercept the proof.
        // Acceptable only when the traffic never leaves this machine.
        if (builder.TrustServerCertificate
            && (!IsLocalDataSource(builder.DataSource)
                || (!string.IsNullOrWhiteSpace(builder.FailoverPartner) && !IsLocalDataSource(builder.FailoverPartner))))
        {
            return ValidateOptionsResult.Fail(
                "Database:ConnectionString may use TrustServerCertificate=True only for a server on this computer; a network server needs a valid certificate.");
        }

        return ValidateOptionsResult.Success;
    }

    /// <summary>
    /// True when the data source names this machine: the host, after removing a
    /// <c>tcp:</c>/<c>np:</c>/<c>lpc:</c>/<c>admin:</c> prefix, a <c>,port</c> and a
    /// <c>\instance</c>, is a loopback name or address or <see cref="Environment.MachineName"/>.
    /// </summary>
    internal static bool IsLocalDataSource(string? dataSource)
    {
        if (string.IsNullOrWhiteSpace(dataSource))
        {
            return false;
        }

        var source = dataSource.Trim();
        var colon = source.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0 && source[..colon] is var prefix
            && (prefix.Equals("tcp", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("np", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("lpc", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("admin", StringComparison.OrdinalIgnoreCase)))
        {
            source = source[(colon + 1)..];
        }

        // Named pipe path: \\host\pipe\...
        if (source.StartsWith(@"\\", StringComparison.Ordinal))
        {
            source = source[2..];
        }

        var comma = source.IndexOf(',', StringComparison.Ordinal);
        if (comma >= 0)
        {
            source = source[..comma];
        }

        var backslash = source.IndexOf('\\', StringComparison.Ordinal);
        if (backslash >= 0)
        {
            source = source[..backslash];
        }

        var host = source.Trim();
        if (host.Length > 2 && host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
        }

        if (host.Length == 0)
        {
            return false;
        }

        foreach (var local in LocalHosts)
        {
            if (host.Equals(local, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return host.Equals(GetMachineName(), StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetMachineName()
    {
        try
        {
            return Environment.MachineName;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
