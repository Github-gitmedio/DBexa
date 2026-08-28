namespace DBPilot.Domain.ValueObjects;

public sealed record SchemaName
{
    public string Value { get; }

    public SchemaName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Schema name cannot be null or whitespace.", nameof(value));

        Value = value;
    }

    public override string ToString() => Value;

    public static implicit operator string(SchemaName name) => name.Value;
}
