using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Licenta.Core.Data;

/// <summary>Creates unopened connections from the validated <see cref="DatabaseOptions"/>.</summary>
internal sealed class SqlConnectionFactory
{
    private const string ApplicationName = "Licenta";

    private readonly string _connectionString;

    /// <exception cref="OptionsValidationException">The configured connection string is invalid.</exception>
    public SqlConnectionFactory(IOptions<DatabaseOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Reading Value runs DatabaseOptionsValidator, so a bad configuration fails when the
        // services are resolved, not at the first login.
        var builder = new SqlConnectionStringBuilder(options.Value.ConnectionString);
        if (string.IsNullOrEmpty(builder.ApplicationName) || builder.ApplicationName == new SqlConnectionStringBuilder().ApplicationName)
        {
            builder.ApplicationName = ApplicationName;
        }

        _connectionString = builder.ConnectionString;
    }

    public SqlConnection Create() => new(_connectionString);
}
