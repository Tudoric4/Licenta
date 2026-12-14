using Licenta.Core.Auth;

namespace Licenta.Core.Ui;

/// <summary>The pages of the main window, in menu order.</summary>
public enum AppPage
{
    Dashboard,
    Projects,
    Dataset,
    Training,
    Inspection,
    History,
    Cameras,
    Users,
    Settings,
}

/// <summary>
/// The single place that says which role sees which page. It only decides what the interface
/// shows: every privileged operation behind a page is authorized again by the database from
/// the session, never from this table.
/// </summary>
public static class NavigationPolicy
{
    private static readonly AppPage[] AdminPages =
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

    private static readonly AppPage[] OperatorPages =
    [
        AppPage.Dashboard,
        AppPage.Inspection,
        AppPage.History,
        AppPage.Settings,
    ];

    /// <summary>The page opened after sign-in; every role can access it.</summary>
    public const AppPage StartPage = AppPage.Dashboard;

    /// <summary>Pages the role may open, in menu order. An unknown role gets none.</summary>
    public static IReadOnlyList<AppPage> PagesFor(Role role) => role switch
    {
        Role.Admin => AdminPages,
        Role.Operator => OperatorPages,
        _ => [],
    };

    public static bool CanAccess(Role role, AppPage page) => PagesFor(role).Contains(page);
}
