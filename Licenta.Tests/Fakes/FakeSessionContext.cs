using Licenta.Core.Auth;

namespace Licenta.Tests.Fakes;

/// <summary>An <see cref="ISessionContext"/> whose user the test sets directly.</summary>
internal sealed class FakeSessionContext : ISessionContext
{
    public FakeSessionContext(AuthenticatedUser? user = null) => CurrentUser = user;

    public AuthenticatedUser? CurrentUser { get; set; }

    public bool IsAuthenticated => CurrentUser is not null;

    public event EventHandler? Changed;

    public bool IsInRole(Role role) => CurrentUser?.Role == role;

    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
