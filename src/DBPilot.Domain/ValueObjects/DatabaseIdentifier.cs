namespace DBPilot.Domain.ValueObjects;

/// <summary>
/// Fully qualified reference to a database object: [Schema].[Object].
/// </summary>
public sealed record DatabaseIdentifier
{
    public SchemaName Schema { get; }
    public ObjectName Name { get; }

    public DatabaseIdentifier(SchemaName schema, ObjectName name)
    {
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        Name = name ?? throw new ArgumentNullException(nameof(name));
    }

    public override string ToString() => $"{Schema}.{Name}";
}
