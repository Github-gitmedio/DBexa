namespace DBPilot.Domain.Interfaces;

public interface ISchemaProvider
{
    Task<IEnumerable<string>> GetSchemasAsync(CancellationToken cancellationToken = default);

    Task<bool> SchemaExistsAsync(string schemaName, CancellationToken cancellationToken = default);
}
