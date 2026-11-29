using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Ui;

internal sealed class UserPreferencesService : IUserPreferencesService
{
    private readonly IPreferencesRepository _repository;
    private readonly SessionContext _session;
    private readonly ILogger<UserPreferencesService> _logger;

    public UserPreferencesService(IPreferencesRepository repository, SessionContext session, ILogger<UserPreferencesService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<UserPreferences?> LoadAsync(CancellationToken cancellationToken = default)
    {
        var token = _session.CopyToken();
        if (token is null)
        {
            return null;
        }

        try
        {
            var record = await _repository.GetPreferencesAsync(token, cancellationToken).ConfigureAwait(false);
            return record?.Preferences;
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }

    public async Task<bool> SaveAsync(UserPreferences preferences, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        if (!Enum.IsDefined(preferences.Language) || !Enum.IsDefined(preferences.Theme))
        {
            throw new ArgumentOutOfRangeException(nameof(preferences), "Unknown language or theme.");
        }

        var token = _session.CopyToken();
        if (token is null)
        {
            return false;
        }

        try
        {
            var status = await _repository.SetPreferencesAsync(token, preferences, cancellationToken).ConfigureAwait(false);
            switch (status)
            {
                case SetPreferencesDbStatus.Saved:
                    return true;
                case SetPreferencesDbStatus.Unauthorized:
                    _logger.PreferencesNotAuthorized();
                    return false;
                default:
                    _logger.ServerRejectedValidatedInput(nameof(SaveAsync));
                    return false;
            }
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }
}
