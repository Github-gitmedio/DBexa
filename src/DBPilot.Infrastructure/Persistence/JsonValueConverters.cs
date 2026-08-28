using System.Text.Json;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace DBPilot.Infrastructure.Persistence;

internal static class JsonValueConverters
{
    public static ValueConverter<Dictionary<string, string>, string> StringDictionary { get; } = new(
        dictionary => JsonSerializer.Serialize(dictionary, (JsonSerializerOptions?)null),
        json => JsonSerializer.Deserialize<Dictionary<string, string>>(json, (JsonSerializerOptions?)null) ?? new());

    public static ValueConverter<List<Guid>, string> GuidList { get; } = new(
        list => JsonSerializer.Serialize(list, (JsonSerializerOptions?)null),
        json => JsonSerializer.Deserialize<List<Guid>>(json, (JsonSerializerOptions?)null) ?? new());
}
