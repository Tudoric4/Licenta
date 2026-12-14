using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

public sealed class FakeShellCommands : IShellCommands
{
    public List<AppPage> Opened { get; } = [];

    public int SignOuts { get; private set; }

    public bool Allow { get; set; } = true;

    public bool OpenPage(AppPage page)
    {
        if (!Allow)
        {
            return false;
        }

        Opened.Add(page);
        return true;
    }

    public Task SignOutAsync()
    {
        SignOuts++;
        return Task.CompletedTask;
    }
}
