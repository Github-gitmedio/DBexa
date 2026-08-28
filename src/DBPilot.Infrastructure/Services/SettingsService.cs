using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Infrastructure.Repositories;

namespace DBPilot.Infrastructure.Services;

public class SettingsService(IRepository<UserSettings> repository) : ISettingsService
{
    public async Task<UserSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        var all = await repository.GetAllAsync(cancellationToken);
        if (all.Count > 0)
            return all[0];

        var settings = new UserSettings();
        await repository.AddAsync(settings, cancellationToken);
        await repository.SaveChangesAsync(cancellationToken);
        return settings;
    }

    public async Task SaveThemeAsync(string theme, CancellationToken cancellationToken = default)
    {
        var settings = await GetSettingsAsync(cancellationToken);
        settings.Theme = theme;
        repository.Update(settings);
        await repository.SaveChangesAsync(cancellationToken);
    }
}
