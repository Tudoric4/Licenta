using Licenta.Core.Ui;

namespace Licenta.Tests.Ui;

public sealed class SingleInstanceTests
{
    private static string NewName() => "Licenta.Tests.SingleInstance." + Guid.NewGuid().ToString("N");

    [Fact]
    public void The_first_holder_gets_the_name_and_a_second_one_is_refused_until_the_first_lets_go()
    {
        var name = NewName();

        using var first = SingleInstance.TryAcquire(name);
        Assert.NotNull(first);
        Assert.Null(SingleInstance.TryAcquire(name));
        Assert.Null(SingleInstance.TryAcquire(name));

        first.Dispose();
        first.Dispose();

        using var later = SingleInstance.TryAcquire(name);
        Assert.NotNull(later);
    }

    [Fact]
    public void Different_names_do_not_exclude_each_other()
    {
        using var one = SingleInstance.TryAcquire(NewName());
        using var other = SingleInstance.TryAcquire(NewName());

        Assert.NotNull(one);
        Assert.NotNull(other);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void An_empty_name_is_refused(string name)
    {
        Assert.Throws<ArgumentException>(() => SingleInstance.TryAcquire(name));
    }

    [Fact]
    public void The_default_name_is_machine_wide()
    {
        Assert.StartsWith(@"Global\", SingleInstance.DefaultName, StringComparison.Ordinal);
    }
}
