using DBPilot.Domain.Entities;

namespace DBPilot.Domain.Interfaces;

public interface ISettingsService
{
    Task<UserSettings> GetSettingsAsync(CancellationToken cancellationToken = default);

    Task SaveThemeAsync(string theme, CancellationToken cancellationToken = default);
}
