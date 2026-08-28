using System.Collections.Concurrent;
using System.Text.Json;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;

namespace DBPilot.Providers.DataTypes;

/// <summary>
/// Loads Configuration/{Engine}/DataTypes.json (shipped as content, copied next to the
/// executable) instead of hardcoding the column type picker per tiposdata.txt. A missing or
/// malformed file degrades to an empty catalog rather than crashing the app.
/// </summary>
public class JsonDataTypeCatalogProvider : IDataTypeCatalogProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly ConcurrentDictionary<DatabaseProviderType, IReadOnlyList<DataTypeDefinition>> _cache = new();

    public Task<IReadOnlyList<DataTypeDefinition>> GetDataTypesAsync(DatabaseProviderType providerType, CancellationToken cancellationToken = default) =>
        Task.FromResult(_cache.GetOrAdd(providerType, Load));

    private static IReadOnlyList<DataTypeDefinition> Load(DatabaseProviderType providerType)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Configuration", FolderName(providerType), "DataTypes.json");
        if (!File.Exists(path))
            return [];

        try
        {
            var document = JsonSerializer.Deserialize<DataTypeCatalogDocument>(File.ReadAllText(path), JsonOptions);
            if (document?.DataTypes is null)
                return [];

            return document.DataTypes
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Name))
                .Select(entry => new DataTypeDefinition
                {
                    Name = entry.Name!,
                    Category = string.IsNullOrWhiteSpace(entry.Category) ? "Other" : entry.Category!,
                    Aliases = entry.Aliases ?? [],
                    SupportsLength = entry.SupportsLength,
                    SupportsPrecision = entry.SupportsPrecision,
                    SupportsScale = entry.SupportsScale,
                    SupportsArray = entry.SupportsArray,
                    Description = entry.Description,
                    Example = entry.Example,
                    MinVersion = entry.MinVersion
                })
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string FolderName(DatabaseProviderType providerType) => providerType switch
    {
        DatabaseProviderType.PostgreSql => "PostgreSQL",
        DatabaseProviderType.SqlServer => "SQLServer",
        DatabaseProviderType.MySql => "MySQL",
        DatabaseProviderType.Oracle => "Oracle",
        DatabaseProviderType.Sqlite => "SQLite",
        _ => providerType.ToString()
    };

    private sealed class DataTypeCatalogDocument
    {
        public string? DatabaseEngine { get; set; }
        public List<DataTypeEntry>? DataTypes { get; set; }
    }

    private sealed class DataTypeEntry
    {
        public string? Name { get; set; }
        public string? Category { get; set; }
        public List<string>? Aliases { get; set; }
        public bool SupportsLength { get; set; }
        public bool SupportsPrecision { get; set; }
        public bool SupportsScale { get; set; }
        public bool SupportsArray { get; set; }
        public string? Description { get; set; }
        public string? Example { get; set; }
        public string? MinVersion { get; set; }
    }
}
