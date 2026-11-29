using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Ui;
using Licenta.Core.Users;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class UsersViewModelTests : IDisposable
{
    private const string Password = "a long enough password";

    private static readonly AuthenticatedUser Me = new(1, "Admin.User", Role.Admin);

    private readonly FakeUserAdminService _users = new();
    private readonly FakeAuthService _auth = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeSessionGuard _guard = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly UsersViewModel _vm;

    public UsersViewModelTests()
    {
        _vm = new UsersViewModel(
            _users,
            _auth,
            new FakeSessionContext(Me),
            _dialogs,
            _guard,
            _localizer,
            _scope,
            _logs.CreateLogger<UsersViewModel>());
    }

    public void Dispose()
    {
        _vm.Dispose();
        _scope.Dispose();
        _logs.Dispose();
    }

    private static UserSummary[] DefaultList() =>
    [
        FakeUserAdminService.Summary(1, "Admin.User", Role.Admin),
        FakeUserAdminService.Summary(2, "op"),
        FakeUserAdminService.Summary(3, "off", isActive: false),
        FakeUserAdminService.Summary(4, "paused", pausedFor: TimeSpan.FromSeconds(90)),
    ];

    private async Task LoadAsync(params UserSummary[] list)
    {
        _users.ListResult = new UserListResult(true, list.Length == 0 ? DefaultList() : list);
        await _vm.OnNavigatedToAsync();
    }

    private UserItemViewModel Item(int userId) => _vm.Users.Single(u => u.UserId == userId);

    private void AssertNoPublicPropertyHolds(string secret)
    {
        foreach (var property in typeof(UsersViewModel).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length != 0)
            {
                continue;
            }

            var value = property.GetValue(_vm);
            Assert.False(value is string text && text.Contains(secret, StringComparison.Ordinal), property.Name);
        }
    }

    // ----- Loading -----

    [Fact]
    public async Task OnNavigatedToAsync_loads_the_list_and_marks_the_current_user()
    {
        await LoadAsync();

        Assert.Equal([1, 2, 3, 4], _vm.Users.Select(u => u.UserId));
        Assert.True(Item(1).IsCurrentUser);
        Assert.Equal("Users_You|Admin.User", Item(1).DisplayName);
        Assert.False(Item(2).IsCurrentUser);
        Assert.Equal("op", Item(2).DisplayName);
        Assert.Null(_vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task OnNavigatedToAsync_when_not_authorized_empties_the_list_shows_the_message_and_asks_the_guard()
    {
        await LoadAsync();
        _users.ListResult = new UserListResult(false, []);

        await _vm.OnNavigatedToAsync();

        Assert.Empty(_vm.Users);
        Assert.Null(_vm.SelectedUser);
        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.Equal(1, _guard.Calls);
    }

    [Fact]
    public async Task OnNavigatedToAsync_database_error_shows_the_generic_database_message()
    {
        _users.Exception = new DataAccessException("secret detail", new InvalidOperationException());

        await _vm.OnNavigatedToAsync();

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
        Assert.Equal(0, _guard.Calls);
    }

    [Fact]
    public async Task OnNavigatedToAsync_clears_messages_from_an_earlier_visit()
    {
        await LoadAsync();
        _users.UnlockResult = UserAdminStatus.Done;
        _vm.SelectedUser = Item(4);
        await _vm.UnlockAsync();
        Assert.NotNull(_vm.InfoMessage);

        await _vm.OnNavigatedToAsync();

        Assert.Null(_vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public void Page_is_users()
    {
        Assert.Equal(AppPage.Users, _vm.Page);
    }

    // ----- Item texts -----

    [Theory]
    [InlineData(1, "Users_Status_Paused|1")]
    [InlineData(60, "Users_Status_Paused|1")]
    [InlineData(61, "Users_Status_Paused|2")]
    [InlineData(90, "Users_Status_Paused|2")]
    [InlineData(900, "Users_Status_Paused|15")]
    public async Task Status_of_a_paused_account_shows_whole_minutes_rounded_up_and_at_least_one(int seconds, string expected)
    {
        await LoadAsync(FakeUserAdminService.Summary(2, "op", pausedFor: TimeSpan.FromSeconds(seconds)));

        Assert.Equal(expected, Item(2).StatusText);
        Assert.True(Item(2).IsPaused);
    }

    [Fact]
    public async Task Status_of_a_sub_second_pause_is_still_one_minute()
    {
        await LoadAsync(FakeUserAdminService.Summary(2, "op", pausedFor: TimeSpan.FromMilliseconds(200)));

        Assert.Equal("Users_Status_Paused|1", Item(2).StatusText);
    }

    [Fact]
    public async Task Status_text_is_active_disabled_or_paused()
    {
        await LoadAsync();

        Assert.Equal(TextKeys.UsersStatusActive, Item(2).StatusText);
        Assert.Equal(TextKeys.UsersStatusDisabled, Item(3).StatusText);
        Assert.StartsWith(TextKeys.UsersStatusPaused, Item(4).StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_of_a_disabled_account_wins_over_a_pause()
    {
        await LoadAsync(FakeUserAdminService.Summary(2, "op", isActive: false, pausedFor: TimeSpan.FromMinutes(3)));

        Assert.Equal(TextKeys.UsersStatusDisabled, Item(2).StatusText);
    }

    [Fact]
    public async Task Role_text_uses_the_role_key()
    {
        await LoadAsync();

        Assert.Equal(TextKeys.RoleAdmin, Item(1).RoleText);
        Assert.Equal(TextKeys.RoleOperator, Item(2).RoleText);
    }

    [Fact]
    public async Task Last_login_text_is_never_when_the_account_has_not_signed_in()
    {
        await LoadAsync(FakeUserAdminService.Summary(2, "op", lastLoginUtc: null));

        Assert.Equal(TextKeys.CommonNever, Item(2).LastLoginText);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("ro-RO")]
    public async Task Times_are_shown_as_local_time_in_the_culture_of_the_localizer(string culture)
    {
        _localizer.Culture = CultureInfo.GetCultureInfo(culture);
        var created = new DateTime(2026, 1, 15, 10, 30, 0, DateTimeKind.Utc);
        var login = new DateTime(2026, 6, 20, 23, 45, 0, DateTimeKind.Utc);
        await LoadAsync(FakeUserAdminService.Summary(2, "op", lastLoginUtc: login));

        Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(created, TimeZoneInfo.Local).ToString("g", _localizer.Culture), Item(2).CreatedText);
        Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(login, TimeZoneInfo.Local).ToString("g", _localizer.Culture), Item(2).LastLoginText);
    }

    [Fact]
    public async Task Times_of_unspecified_kind_are_treated_as_utc()
    {
        var unspecified = new DateTime(2026, 1, 15, 10, 30, 0, DateTimeKind.Unspecified);
        var summary = FakeUserAdminService.Summary(2, "op", lastLoginUtc: unspecified);
        await LoadAsync(summary);

        var expected = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(unspecified, DateTimeKind.Utc), TimeZoneInfo.Local)
            .ToString("g", _localizer.Culture);
        Assert.Equal(expected, Item(2).LastLoginText);
    }

    // ----- Command availability -----

    [Fact]
    public async Task Commands_are_disabled_with_no_selection()
    {
        await LoadAsync();

        Assert.False(_vm.ToggleActiveCommand.CanExecute(null));
        Assert.False(_vm.OpenResetFormCommand.CanExecute(null));
        Assert.False(_vm.UnlockCommand.CanExecute(null));
        Assert.True(_vm.RefreshCommand.CanExecute(null));
        Assert.True(_vm.OpenCreateFormCommand.CanExecute(null));
    }

    [Fact]
    public async Task Toggle_and_reset_are_disabled_for_the_current_users_own_row()
    {
        await LoadAsync();

        _vm.SelectedUser = Item(1);

        Assert.False(_vm.ToggleActiveCommand.CanExecute(null));
        Assert.False(_vm.OpenResetFormCommand.CanExecute(null));
        Assert.False(_vm.UnlockCommand.CanExecute(null));
    }

    [Fact]
    public async Task Toggle_and_reset_are_enabled_for_another_account_and_unlock_only_for_a_paused_one()
    {
        await LoadAsync();

        _vm.SelectedUser = Item(2);
        Assert.True(_vm.ToggleActiveCommand.CanExecute(null));
        Assert.True(_vm.OpenResetFormCommand.CanExecute(null));
        Assert.False(_vm.UnlockCommand.CanExecute(null));

        _vm.SelectedUser = Item(4);
        Assert.True(_vm.ToggleActiveCommand.CanExecute(null));
        Assert.True(_vm.OpenResetFormCommand.CanExecute(null));
        Assert.True(_vm.UnlockCommand.CanExecute(null));
    }

    [Fact]
    public async Task Every_command_is_disabled_while_busy()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(4);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _users.Gate = gate;

        var refresh = _vm.RefreshAsync();

        Assert.True(_vm.IsBusy);
        Assert.False(_vm.RefreshCommand.CanExecute(null));
        Assert.False(_vm.OpenCreateFormCommand.CanExecute(null));
        Assert.False(_vm.ToggleActiveCommand.CanExecute(null));
        Assert.False(_vm.OpenResetFormCommand.CanExecute(null));
        Assert.False(_vm.UnlockCommand.CanExecute(null));
        gate.SetResult();
        await refresh;
        Assert.False(_vm.IsBusy);
        Assert.True(_vm.UnlockCommand.CanExecute(null));
    }

    [Fact]
    public async Task ToggleActiveText_follows_the_selected_accounts_state()
    {
        await LoadAsync();
        var changed = new List<string?>();
        ((INotifyPropertyChanged)_vm).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _vm.SelectedUser = Item(3);
        Assert.Equal(TextKeys.UsersEnable, _vm.ToggleActiveText);

        _vm.SelectedUser = Item(2);
        Assert.Equal(TextKeys.UsersDisable, _vm.ToggleActiveText);
        Assert.Contains(nameof(UsersViewModel.ToggleActiveText), changed);
    }

    // ----- Create form -----

    [Fact]
    public async Task OpenCreateForm_opens_a_clean_form_and_CloseForms_closes_it()
    {
        await LoadAsync();
        _vm.NewUsername = "left over";
        _vm.NewRole = Role.Admin;

        _vm.OpenCreateForm();

        Assert.True(_vm.IsCreateFormOpen);
        Assert.Equal(string.Empty, _vm.NewUsername);
        Assert.Equal(Role.Operator, _vm.NewRole);

        _vm.CloseForms();

        Assert.False(_vm.IsCreateFormOpen);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task CreateUserAsync_when_the_form_is_closed_does_nothing()
    {
        await LoadAsync();
        _vm.NewUsername = "someone";

        var result = await _vm.CreateUserAsync(Password, Password);

        Assert.False(result);
        Assert.Empty(_auth.CreateUserCalls);
    }

    [Theory]
    [InlineData("", Password, Password)]
    [InlineData("   ", Password, Password)]
    [InlineData("someone", "", "")]
    [InlineData("someone", Password, "")]
    [InlineData("someone", "", Password)]
    public async Task CreateUserAsync_with_empty_fields_shows_the_message_without_calling_auth(string username, string password, string confirmation)
    {
        await LoadAsync();
        _vm.OpenCreateForm();
        _vm.NewUsername = username;

        var result = await _vm.CreateUserAsync(password, confirmation);

        Assert.False(result);
        Assert.Equal(TextKeys.ValidationEmptyFields, _vm.ErrorMessage);
        Assert.Empty(_auth.CreateUserCalls);
        Assert.True(_vm.IsCreateFormOpen);
    }

    [Fact]
    public async Task CreateUserAsync_with_different_passwords_shows_the_mismatch_message_without_calling_auth()
    {
        await LoadAsync();
        _vm.OpenCreateForm();
        _vm.NewUsername = "someone";

        var result = await _vm.CreateUserAsync(Password, Password + "x");

        Assert.False(result);
        Assert.Equal(TextKeys.ValidationPasswordsDoNotMatch, _vm.ErrorMessage);
        Assert.Empty(_auth.CreateUserCalls);
    }

    [Fact]
    public async Task CreateUserAsync_created_closes_the_form_reloads_the_list_and_reports_the_name()
    {
        await LoadAsync();
        var listCountBefore = _users.ListCount;
        _vm.OpenCreateForm();
        _vm.NewUsername = "  new.person ";
        _vm.NewRole = Role.Admin;

        var result = await _vm.CreateUserAsync(Password, Password);

        Assert.True(result);
        Assert.False(_vm.IsCreateFormOpen);
        Assert.Equal(listCountBefore + 1, _users.ListCount);
        Assert.Equal("Users_Msg_Created|new.person", _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.Equal(("new.person", Password, Role.Admin), Assert.Single(_auth.CreateUserCalls));
        Assert.Equal(string.Empty, _vm.NewUsername);
    }

    [Theory]
    [InlineData(CreateUserStatus.InvalidUsername, TextKeys.ValidationInvalidUsername)]
    [InlineData(CreateUserStatus.InvalidPassword, TextKeys.ValidationInvalidPassword)]
    [InlineData(CreateUserStatus.UsernameTaken, TextKeys.UsersErrorUsernameTaken)]
    [InlineData(CreateUserStatus.AlreadyInitialized, TextKeys.ErrorGeneric)]
    public async Task CreateUserAsync_failure_keeps_the_form_open_with_the_matching_message(CreateUserStatus status, string expectedKey)
    {
        await LoadAsync();
        var listCountBefore = _users.ListCount;
        _vm.OpenCreateForm();
        _vm.NewUsername = "someone";
        _auth.CreateUserResult = status;

        var result = await _vm.CreateUserAsync(Password, Password);

        Assert.False(result);
        Assert.True(_vm.IsCreateFormOpen);
        Assert.Equal(expectedKey, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
        Assert.Equal(listCountBefore, _users.ListCount);
    }

    [Fact]
    public async Task CreateUserAsync_not_authorized_shows_the_message_and_asks_the_guard()
    {
        await LoadAsync();
        _vm.OpenCreateForm();
        _vm.NewUsername = "someone";
        _auth.CreateUserResult = CreateUserStatus.NotAuthorized;

        var result = await _vm.CreateUserAsync(Password, Password);

        Assert.False(result);
        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.Equal(1, _guard.Calls);
    }

    [Fact]
    public async Task CreateUserAsync_database_error_shows_the_generic_message_and_keeps_the_form()
    {
        await LoadAsync();
        _vm.OpenCreateForm();
        _vm.NewUsername = "someone";
        _auth.CreateException = new DataAccessException("db", new InvalidOperationException());

        var result = await _vm.CreateUserAsync(Password, Password);

        Assert.False(result);
        Assert.True(_vm.IsCreateFormOpen);
        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task CreateUserAsync_does_not_keep_the_password_in_any_public_property()
    {
        await LoadAsync();
        _vm.OpenCreateForm();
        _vm.NewUsername = "someone";
        _auth.CreateUserResult = CreateUserStatus.InvalidPassword;
        await _vm.CreateUserAsync(Password, Password);
        AssertNoPublicPropertyHolds(Password);

        _auth.CreateUserResult = CreateUserStatus.Created;
        await _vm.CreateUserAsync(Password, Password);
        AssertNoPublicPropertyHolds(Password);
        AssertNoPublicPropertyHolds(Password + "x");
    }

    // ----- Disable / enable -----

    [Fact]
    public async Task Disabling_asks_for_confirmation_naming_the_account()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);

        await _vm.ToggleActiveAsync();

        var call = Assert.Single(_dialogs.Calls);
        Assert.Equal(TextKeys.UsersDisableConfirmTitle, call.Title);
        Assert.Equal("Users_Disable_ConfirmMessage|op", call.Message);
        Assert.Equal(TextKeys.UsersDisable, call.ConfirmText);
        Assert.Equal(TextKeys.CommonCancel, call.CancelText);
    }

    [Fact]
    public async Task Disabling_does_nothing_when_the_user_declines()
    {
        await LoadAsync();
        var listCountBefore = _users.ListCount;
        _vm.SelectedUser = Item(2);
        _dialogs.Answer = false;

        await _vm.ToggleActiveAsync();

        Assert.Empty(_users.SetActiveCalls);
        Assert.Equal(listCountBefore, _users.ListCount);
        Assert.Null(_vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Disabling_when_confirmed_calls_the_service_reloads_and_reports()
    {
        await LoadAsync();
        var listCountBefore = _users.ListCount;
        _vm.SelectedUser = Item(2);

        await _vm.ToggleActiveAsync();

        Assert.Equal((2, false), Assert.Single(_users.SetActiveCalls));
        Assert.Equal(listCountBefore + 1, _users.ListCount);
        Assert.Equal("Users_Msg_Disabled|op", _vm.InfoMessage);
    }

    [Fact]
    public async Task Enabling_does_not_ask_for_confirmation()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(3);

        await _vm.ToggleActiveAsync();

        Assert.Empty(_dialogs.Calls);
        Assert.Equal((3, true), Assert.Single(_users.SetActiveCalls));
        Assert.Equal("Users_Msg_Enabled|off", _vm.InfoMessage);
    }

    [Fact]
    public async Task Toggle_not_found_reloads_and_shows_the_not_found_message()
    {
        await LoadAsync();
        var listCountBefore = _users.ListCount;
        _vm.SelectedUser = Item(3);
        _users.SetActiveResult = UserAdminStatus.NotFound;

        await _vm.ToggleActiveAsync();

        Assert.Equal(listCountBefore + 1, _users.ListCount);
        Assert.Equal(TextKeys.UsersErrorNotFound, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
    }

    [Fact]
    public async Task Toggle_own_account_status_shows_the_own_account_message()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(3);
        _users.SetActiveResult = UserAdminStatus.OwnAccount;

        await _vm.ToggleActiveAsync();

        Assert.Equal(TextKeys.UsersErrorOwnAccount, _vm.ErrorMessage);
    }

    [Fact]
    public async Task Toggle_not_authorized_shows_the_message_and_asks_the_guard()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(3);
        _users.SetActiveResult = UserAdminStatus.NotAuthorized;

        await _vm.ToggleActiveAsync();

        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.Equal(1, _guard.Calls);
    }

    [Fact]
    public async Task Toggle_database_error_shows_the_generic_message()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(3);
        _users.Exception = new DataAccessException("db", new InvalidOperationException());

        await _vm.ToggleActiveAsync();

        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Toggle_on_the_own_row_is_refused_before_any_call()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(1);

        await _vm.ToggleActiveAsync();

        Assert.Empty(_users.SetActiveCalls);
        Assert.Empty(_dialogs.Calls);
    }

    // ----- Reset password -----

    [Fact]
    public async Task OpenResetForm_sets_the_target_and_title_and_closes_the_create_form()
    {
        await LoadAsync();
        _vm.OpenCreateForm();
        _vm.SelectedUser = Item(2);

        _vm.OpenResetForm();

        Assert.False(_vm.IsCreateFormOpen);
        Assert.True(_vm.IsResetFormOpen);
        Assert.Same(Item(2), _vm.ResetTarget);
        Assert.Equal("Users_Reset_Title|op", _vm.ResetTitle);
    }

    [Fact]
    public async Task OpenCreateForm_closes_the_reset_form()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);
        _vm.OpenResetForm();

        _vm.OpenCreateForm();

        Assert.False(_vm.IsResetFormOpen);
        Assert.Null(_vm.ResetTarget);
        Assert.Equal(string.Empty, _vm.ResetTitle);
    }

    [Fact]
    public async Task OpenResetForm_for_the_own_account_does_nothing()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(1);

        _vm.OpenResetForm();

        Assert.Null(_vm.ResetTarget);
    }

    [Fact]
    public async Task ResetPasswordAsync_without_an_open_form_does_nothing()
    {
        await LoadAsync();

        var result = await _vm.ResetPasswordAsync(Password, Password);

        Assert.False(result);
        Assert.Empty(_users.ResetCalls);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData(Password, "")]
    [InlineData("", Password)]
    public async Task ResetPasswordAsync_with_empty_fields_shows_the_message_without_calling_the_service(string password, string confirmation)
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);
        _vm.OpenResetForm();

        var result = await _vm.ResetPasswordAsync(password, confirmation);

        Assert.False(result);
        Assert.Equal(TextKeys.ValidationEmptyFields, _vm.ErrorMessage);
        Assert.Empty(_users.ResetCalls);
        Assert.True(_vm.IsResetFormOpen);
    }

    [Fact]
    public async Task ResetPasswordAsync_with_different_passwords_shows_the_mismatch_message()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);
        _vm.OpenResetForm();

        var result = await _vm.ResetPasswordAsync(Password, Password + "x");

        Assert.False(result);
        Assert.Equal(TextKeys.ValidationPasswordsDoNotMatch, _vm.ErrorMessage);
        Assert.Empty(_users.ResetCalls);
    }

    [Fact]
    public async Task ResetPasswordAsync_invalid_password_keeps_the_form_open_with_the_validation_message()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);
        _vm.OpenResetForm();
        _users.ResetResult = UserAdminStatus.InvalidPassword;

        var result = await _vm.ResetPasswordAsync(Password, Password);

        Assert.False(result);
        Assert.True(_vm.IsResetFormOpen);
        Assert.Equal(TextKeys.ValidationInvalidPassword, _vm.ErrorMessage);
        Assert.Null(_vm.InfoMessage);
    }

    [Fact]
    public async Task ResetPasswordAsync_done_closes_the_form_reloads_and_reports()
    {
        await LoadAsync();
        var listCountBefore = _users.ListCount;
        _vm.SelectedUser = Item(2);
        _vm.OpenResetForm();

        var result = await _vm.ResetPasswordAsync(Password, Password);

        Assert.True(result);
        Assert.False(_vm.IsResetFormOpen);
        Assert.Equal((2, "op", Password), Assert.Single(_users.ResetCalls));
        Assert.Equal(listCountBefore + 1, _users.ListCount);
        Assert.Equal("Users_Msg_PasswordReset|op", _vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task ResetPasswordAsync_not_authorized_shows_the_message_and_asks_the_guard()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);
        _vm.OpenResetForm();
        _users.ResetResult = UserAdminStatus.NotAuthorized;

        var result = await _vm.ResetPasswordAsync(Password, Password);

        Assert.False(result);
        Assert.Equal(TextKeys.ErrorNotAuthorized, _vm.ErrorMessage);
        Assert.Equal(1, _guard.Calls);
    }

    [Fact]
    public async Task ResetPasswordAsync_database_error_shows_the_generic_message()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);
        _vm.OpenResetForm();
        _users.Exception = new DataAccessException("db", new InvalidOperationException());

        var result = await _vm.ResetPasswordAsync(Password, Password);

        Assert.False(result);
        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task ResetPasswordAsync_does_not_keep_the_password_in_any_public_property()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);
        _vm.OpenResetForm();
        _users.ResetResult = UserAdminStatus.InvalidPassword;
        await _vm.ResetPasswordAsync(Password, Password);
        AssertNoPublicPropertyHolds(Password);

        _users.ResetResult = UserAdminStatus.Done;
        await _vm.ResetPasswordAsync(Password, Password);
        AssertNoPublicPropertyHolds(Password);
    }

    // ----- Unlock -----

    [Fact]
    public async Task Unlock_done_reloads_and_reports_the_name()
    {
        await LoadAsync();
        var listCountBefore = _users.ListCount;
        _vm.SelectedUser = Item(4);

        await _vm.UnlockAsync();

        Assert.Equal(4, Assert.Single(_users.UnlockCalls));
        Assert.Equal(listCountBefore + 1, _users.ListCount);
        Assert.Equal("Users_Msg_Unlocked|paused", _vm.InfoMessage);
    }

    [Fact]
    public async Task Unlock_of_an_account_that_is_not_paused_is_refused_before_any_call()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);

        await _vm.UnlockAsync();

        Assert.Empty(_users.UnlockCalls);
    }

    [Fact]
    public async Task Unlock_not_found_reloads_and_shows_the_not_found_message()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(4);
        _users.UnlockResult = UserAdminStatus.NotFound;

        await _vm.UnlockAsync();

        Assert.Equal(TextKeys.UsersErrorNotFound, _vm.ErrorMessage);
    }

    // ----- Selection across reloads -----

    [Fact]
    public async Task Reload_keeps_the_selection_by_user_id_on_the_new_item_instance()
    {
        await LoadAsync();
        var before = Item(2);
        _vm.SelectedUser = before;

        await _vm.RefreshAsync();

        Assert.NotNull(_vm.SelectedUser);
        Assert.Equal(2, _vm.SelectedUser.UserId);
        Assert.NotSame(before, _vm.SelectedUser);
        Assert.Same(Item(2), _vm.SelectedUser);
    }

    [Fact]
    public async Task Reload_drops_the_selection_when_that_user_disappeared()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);

        await LoadAsync(FakeUserAdminService.Summary(1, "Admin.User", Role.Admin), FakeUserAdminService.Summary(3, "off", isActive: false));

        Assert.Null(_vm.SelectedUser);
    }

    [Fact]
    public async Task Reload_keeps_the_reset_form_pointing_at_the_new_item_and_closes_it_when_the_user_disappeared()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);
        _vm.OpenResetForm();

        await _vm.RefreshAsync();
        Assert.Same(Item(2), _vm.ResetTarget);

        await LoadAsync(FakeUserAdminService.Summary(1, "Admin.User", Role.Admin));
        Assert.Null(_vm.ResetTarget);
        Assert.False(_vm.IsResetFormOpen);
    }

    // ----- Language -----

    [Fact]
    public async Task Language_change_refreshes_item_texts_updates_roles_in_place_and_clears_messages()
    {
        await LoadAsync();
        var roles = _vm.Roles.ToList();
        _vm.SelectedUser = Item(4);
        await _vm.UnlockAsync();
        Assert.NotNull(_vm.InfoMessage);
        var itemChanged = new List<string?>();
        ((INotifyPropertyChanged)Item(2)).PropertyChanged += (_, e) => itemChanged.Add(e.PropertyName);
        _localizer.Suffix = "!";

        _localizer.RaiseLanguageChanged();

        Assert.Contains(string.Empty, itemChanged);
        Assert.Equal(roles, _vm.Roles);
        Assert.Same(roles[0], _vm.Roles[0]);
        Assert.Equal(TextKeys.RoleOperator + "!", _vm.Roles.Single(r => r.Value == Role.Operator).Name);
        Assert.Equal(TextKeys.RoleAdmin + "!", _vm.Roles.Single(r => r.Value == Role.Admin).Name);
        Assert.Equal(TextKeys.RoleOperator + "!", Item(2).RoleText);
        Assert.Null(_vm.InfoMessage);
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task Language_change_refreshes_the_toggle_text_and_reset_title()
    {
        await LoadAsync();
        _vm.SelectedUser = Item(2);
        _vm.OpenResetForm();
        var changed = new List<string?>();
        ((INotifyPropertyChanged)_vm).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _localizer.RaiseLanguageChanged();

        Assert.Contains(nameof(UsersViewModel.ToggleActiveText), changed);
        Assert.Contains(nameof(UsersViewModel.ResetTitle), changed);
    }

    [Fact]
    public void Roles_offer_operator_and_admin_with_localized_names()
    {
        Assert.Equal([Role.Operator, Role.Admin], _vm.Roles.Select(r => r.Value));
        Assert.Equal([TextKeys.RoleOperator, TextKeys.RoleAdmin], _vm.Roles.Select(r => r.Name));
    }

    [Fact]
    public void Dispose_unsubscribes_from_language_changes()
    {
        var before = _localizer.Subscribers;

        _vm.Dispose();

        Assert.Equal(before - 1, _localizer.Subscribers);
    }
}
