namespace DBPilot.Domain.ValueObjects;

public sealed record ObjectName
{
    public string Value { get; }

    public ObjectName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Object name cannot be null or whitespace.", nameof(value));

        Value = value;
    }

    public override string ToString() => Value;

    public static implicit operator string(ObjectName name) => name.Value;
}
