using Licenta.Core.Data;

namespace Licenta.Core.Auth;

/// <summary>Maps <see cref="Role"/> to the values stored in <c>dbo.Users.Role</c>, explicitly rather than via enum names.</summary>
internal static class RoleNames
{
    public const string Admin = "Admin";
    public const string Operator = "Operator";

    public static string ToDatabase(Role role) => role switch
    {
        Role.Admin => Admin,
        Role.Operator => Operator,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown role."),
    };

    /// <exception cref="InvalidDataException">The database returned a role this build does not know.</exception>
    public static Role FromDatabase(string value) => value switch
    {
        Admin => Role.Admin,
        Operator => Role.Operator,
        _ => throw new InvalidDataException("Unknown role in the database."),
    };
}
