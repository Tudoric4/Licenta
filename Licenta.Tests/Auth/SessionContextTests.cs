using Licenta.Core.Auth;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Auth;

public sealed class SessionContextTests
{
    private static readonly AuthenticatedUser Admin = new(1, "admin", Role.Admin);

    [Fact]
    public void Copies_are_independent_of_the_stored_token()
    {
        var session = new SessionContext();
        var token = FakeAuthRepository.NewToken();
        session.SignIn(Admin, token);

        var copy = session.CopyToken()!;
        copy[0] = 0;

        Assert.NotSame(token, copy);
        Assert.Equal(token, session.CopyToken());
    }

    [Fact]
    public void SignOut_returns_token_and_raises_changed_once()
    {
        var session = new SessionContext();
        var token = FakeAuthRepository.NewToken();
        session.SignIn(Admin, token);
        var changed = 0;
        session.Changed += (_, _) => changed++;

        Assert.Same(token, session.SignOut());
        Assert.Null(session.SignOut());
        Assert.Equal(1, changed);
        Assert.False(session.IsAuthenticated);
    }

    [Fact]
    public void Rejects_token_of_wrong_length() =>
        Assert.Throws<ArgumentException>(() => new SessionContext().SignIn(Admin, new byte[16]));

    [Fact]
    public void Token_is_not_reachable_through_the_public_interface()
    {
        var publicMembers = typeof(ISessionContext).GetMembers();

        Assert.DoesNotContain(publicMembers, m => m.Name.Contains("Token", StringComparison.OrdinalIgnoreCase));
        Assert.False(typeof(SessionContext).IsPublic);
    }

    [Fact]
    public async Task Concurrent_readers_and_writers_are_safe()
    {
        var session = new SessionContext();
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (var n = 0; n < 2000; n++)
            {
                if (i % 2 == 0)
                {
                    SessionContext.Zero(session.SignIn(new AuthenticatedUser(i, "user", Role.Operator), FakeAuthRepository.NewToken()));
                }
                else
                {
                    var copy = session.CopySession();
                    if (copy is { } c)
                    {
                        Assert.Equal(32, c.Token.Length);
                        SessionContext.Zero(c.Token);
                    }

                    SessionContext.Zero(session.SignOut());
                }
            }
        }));

        await Task.WhenAll(tasks);
    }
}
