using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

/// <summary>
/// Records <see cref="Apply"/> calls. Like the real service it raises the language-changed event
/// of the linked localizer synchronously, inside <see cref="Apply"/>, when the language changes.
/// </summary>
internal sealed class FakeAppearanceService : IAppearanceService
{
    private readonly FakeLocalizer? _localizer;
    private readonly List<string>? _journal;

    public FakeAppearanceService(FakeLocalizer? localizer = null, List<string>? journal = null)
    {
        _localizer = localizer;
        _journal = journal;
    }

    public UserPreferences Current { get; set; } = new(AppLanguage.English, AppTheme.Light);

    public UserPreferences Defaults { get; set; } = new(AppLanguage.English, AppTheme.Light);

    public List<UserPreferences> Applied { get; } = [];

    public void Apply(UserPreferences preferences)
    {
        Applied.Add(preferences);
        _journal?.Add("Apply");
        var languageChanged = preferences.Language != Current.Language;
        Current = preferences;
        if (_localizer is not null && languageChanged)
        {
            _localizer.Language = preferences.Language;
            _localizer.RaiseLanguageChanged();
        }
    }
}
