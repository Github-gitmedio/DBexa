namespace DBPilot.Domain.ValueObjects;

public sealed record QueryText
{
    public string Value { get; }

    public QueryText(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Query text cannot be null or whitespace.", nameof(value));

        Value = value;
    }

    public bool IsBatch => Value.Contains(';', StringComparison.Ordinal);

    public override string ToString() => Value;

    public static implicit operator string(QueryText query) => query.Value;
}
