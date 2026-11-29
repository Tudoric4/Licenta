using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

internal sealed class FakeNavigator : IAppNavigator
{
    private readonly List<string>? _journal;

    public FakeNavigator(List<string>? journal = null) => _journal = journal;

    public List<LoginNotice> LoginCalls { get; } = [];

    public int ShowShellCount { get; private set; }

    public void ShowLogin(LoginNotice notice = LoginNotice.None)
    {
        LoginCalls.Add(notice);
        _journal?.Add("ShowLogin");
    }

    public void ShowShell()
    {
        ShowShellCount++;
        _journal?.Add("ShowShell");
    }
}
