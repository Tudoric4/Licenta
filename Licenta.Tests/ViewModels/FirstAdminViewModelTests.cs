using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.ViewModels;

public sealed class FirstAdminViewModelTests : IDisposable
{
    private const string Password = "correct horse battery";

    private readonly FakeAuthService _auth = new();
    private readonly FakeNavigator _navigator = new();
    private readonly FakeLocalizer _localizer = new();
    private readonly ViewScope _scope = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly FirstAdminViewModel _vm;

    public FirstAdminViewModelTests()
    {
        _vm = new FirstAdminViewModel(_auth, _navigator, _localizer, _scope, _logs.CreateLogger<FirstAdminViewModel>());
    }

    public void Dispose()
    {
        _scope.Dispose();
        _logs.Dispose();
    }

    // ----- Validation -----

    [Fact]
    public async Task CreateAsync_with_empty_username_shows_empty_fields_and_focuses_the_username()
    {
        _vm.Username = string.Empty;

        var result = await _vm.CreateAsync(Password, Password);

        Assert.False(result);
        Assert.Equal(TextKeys.ValidationEmptyFields, _vm.ErrorMessage);
        Assert.Equal(FormField.Username, _vm.FocusField);
        Assert.Empty(_auth.CreateFirstAdminCalls);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("", "x")]
    [InlineData("x", "")]
    public async Task CreateAsync_with_an_empty_password_field_shows_empty_fields_and_focuses_the_password(string password, string confirmation)
    {
        _vm.Username = "admin.user";

        var result = await _vm.CreateAsync(password, confirmation);

        Assert.False(result);
        Assert.Equal(TextKeys.ValidationEmptyFields, _vm.ErrorMessage);
        Assert.Equal(FormField.Password, _vm.FocusField);
        Assert.Empty(_auth.CreateFirstAdminCalls);
    }

    [Fact]
    public async Task CreateAsync_with_different_passwords_shows_the_mismatch_message()
    {
        _vm.Username = "admin.user";

        var result = await _vm.CreateAsync(Password, Password + "x");

        Assert.False(result);
        Assert.Equal(TextKeys.ValidationPasswordsDoNotMatch, _vm.ErrorMessage);
        Assert.Equal(FormField.Password, _vm.FocusField);
        Assert.Empty(_auth.CreateFirstAdminCalls);
    }

    [Fact]
    public async Task CreateAsync_rejects_null_arguments()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _vm.CreateAsync(null!, Password));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _vm.CreateAsync(Password, null!));
    }

    // ----- Outcomes -----

    [Fact]
    public async Task CreateAsync_created_goes_to_the_login_screen_with_the_administrator_created_notice()
    {
        _vm.Username = "  admin.user ";
        _auth.CreateFirstAdminResult = CreateUserStatus.Created;

        var result = await _vm.CreateAsync(Password, Password);

        Assert.True(result);
        Assert.Equal(LoginNotice.AdministratorCreated, Assert.Single(_navigator.LoginCalls));
        Assert.Equal(("admin.user", Password), Assert.Single(_auth.CreateFirstAdminCalls));
        Assert.Null(_vm.ErrorMessage);
    }

    [Fact]
    public async Task CreateAsync_already_initialized_goes_to_the_login_screen_with_that_notice()
    {
        _vm.Username = "admin.user";
        _auth.CreateFirstAdminResult = CreateUserStatus.AlreadyInitialized;

        var result = await _vm.CreateAsync(Password, Password);

        Assert.True(result);
        Assert.Equal(LoginNotice.AlreadyInitialized, Assert.Single(_navigator.LoginCalls));
    }

    [Fact]
    public async Task CreateAsync_invalid_username_stays_and_focuses_the_username()
    {
        _vm.Username = "a!";
        _auth.CreateFirstAdminResult = CreateUserStatus.InvalidUsername;

        var result = await _vm.CreateAsync(Password, Password);

        Assert.False(result);
        Assert.Equal(TextKeys.ValidationInvalidUsername, _vm.ErrorMessage);
        Assert.Equal(FormField.Username, _vm.FocusField);
        Assert.Empty(_navigator.LoginCalls);
    }

    [Fact]
    public async Task CreateAsync_invalid_password_stays_and_focuses_the_password()
    {
        _vm.Username = "admin.user";
        _auth.CreateFirstAdminResult = CreateUserStatus.InvalidPassword;

        var result = await _vm.CreateAsync(Password, Password);

        Assert.False(result);
        Assert.Equal(TextKeys.ValidationInvalidPassword, _vm.ErrorMessage);
        Assert.Equal(FormField.Password, _vm.FocusField);
        Assert.Empty(_navigator.LoginCalls);
    }

    [Theory]
    [InlineData(CreateUserStatus.UsernameTaken)]
    [InlineData(CreateUserStatus.NotAuthorized)]
    public async Task CreateAsync_a_status_that_cannot_happen_here_shows_the_generic_error(CreateUserStatus status)
    {
        _vm.Username = "admin.user";
        _auth.CreateFirstAdminResult = status;

        var result = await _vm.CreateAsync(Password, Password);

        Assert.False(result);
        Assert.Equal(TextKeys.ErrorGeneric, _vm.ErrorMessage);
        Assert.Empty(_navigator.LoginCalls);
    }

    [Fact]
    public async Task CreateAsync_database_error_shows_the_generic_database_message()
    {
        _vm.Username = "admin.user";
        _auth.CreateException = new DataAccessException("secret", new InvalidOperationException());

        var result = await _vm.CreateAsync(Password, Password);

        Assert.False(result);
        Assert.Equal(TextKeys.ErrorDatabase, _vm.ErrorMessage);
        Assert.False(_vm.IsBusy);
        Assert.Empty(_navigator.LoginCalls);
    }

    [Fact]
    public async Task CreateAsync_is_busy_only_while_the_call_is_in_flight_and_ignores_a_second_call()
    {
        _vm.Username = "admin.user";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _auth.Gate = gate;

        var first = _vm.CreateAsync(Password, Password);
        Assert.True(_vm.IsBusy);
        var second = await _vm.CreateAsync(Password, Password);
        gate.SetResult();
        var firstResult = await first;

        Assert.False(second);
        Assert.True(firstResult);
        Assert.False(_vm.IsBusy);
        Assert.Single(_auth.CreateFirstAdminCalls);
    }

    [Fact]
    public async Task CreateAsync_does_not_log_the_password()
    {
        _vm.Username = "admin.user";
        _auth.CreateException = new DataAccessException("db", new InvalidOperationException());

        await _vm.CreateAsync(Password, Password);

        Assert.DoesNotContain(Password, _logs.AllText, StringComparison.Ordinal);
    }
}
