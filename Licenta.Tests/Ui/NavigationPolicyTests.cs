using Licenta.Core.Auth;
using Licenta.Core.Ui;

namespace Licenta.Tests.Ui;

public sealed class NavigationPolicyTests
{
    private static readonly AppPage[] AdminOrder =
    [
        AppPage.Dashboard,
        AppPage.Projects,
        AppPage.Dataset,
        AppPage.Training,
        AppPage.Inspection,
        AppPage.History,
        AppPage.Cameras,
        AppPage.Users,
        AppPage.Settings,
    ];

    private static readonly AppPage[] OperatorOrder =
    [
        AppPage.Dashboard,
        AppPage.Inspection,
        AppPage.History,
        AppPage.Settings,
    ];

    public static TheoryData<Role, AppPage, bool> AllRolePageCombinations()
    {
        var data = new TheoryData<Role, AppPage, bool>();
        foreach (var role in Enum.GetValues<Role>())
        {
            var allowed = role == Role.Admin ? AdminOrder : OperatorOrder;
            foreach (var page in Enum.GetValues<AppPage>())
            {
                data.Add(role, page, allowed.Contains(page));
            }
        }

        return data;
    }

    [Fact]
    public void PagesFor_admin_returns_all_nine_pages_in_menu_order()
    {
        Assert.Equal(AdminOrder, NavigationPolicy.PagesFor(Role.Admin));
        Assert.Equal(Enum.GetValues<AppPage>().Length, NavigationPolicy.PagesFor(Role.Admin).Count);
    }

    [Fact]
    public void PagesFor_operator_returns_exactly_dashboard_inspection_history_settings()
    {
        Assert.Equal(OperatorOrder, NavigationPolicy.PagesFor(Role.Operator));
    }

    [Fact]
    public void PagesFor_undefined_role_returns_no_pages()
    {
        Assert.Empty(NavigationPolicy.PagesFor((Role)99));
    }

    [Theory]
    [MemberData(nameof(AllRolePageCombinations))]
    public void CanAccess_matches_the_documented_table(Role role, AppPage page, bool expected)
    {
        Assert.Equal(expected, NavigationPolicy.CanAccess(role, page));
    }

    [Fact]
    public void CanAccess_undefined_role_is_refused_for_every_page()
    {
        foreach (var page in Enum.GetValues<AppPage>())
        {
            Assert.False(NavigationPolicy.CanAccess((Role)99, page));
        }
    }

    [Fact]
    public void CanAccess_undefined_page_is_refused_for_every_role()
    {
        foreach (var role in Enum.GetValues<Role>())
        {
            Assert.False(NavigationPolicy.CanAccess(role, (AppPage)99));
        }
    }

    [Theory]
    [InlineData(Role.Admin)]
    [InlineData(Role.Operator)]
    public void StartPage_is_accessible_to_every_role(Role role)
    {
        Assert.True(NavigationPolicy.CanAccess(role, NavigationPolicy.StartPage));
        Assert.Equal(AppPage.Dashboard, NavigationPolicy.StartPage);
    }

    [Theory]
    [InlineData(AppPage.Users)]
    [InlineData(AppPage.Projects)]
    [InlineData(AppPage.Dataset)]
    [InlineData(AppPage.Training)]
    public void Operator_cannot_access_administrator_pages(AppPage page)
    {
        Assert.False(NavigationPolicy.CanAccess(Role.Operator, page));
    }
}
