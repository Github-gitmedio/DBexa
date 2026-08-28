namespace DBPilot.Domain.ValueObjects;

/// <summary>
/// Tipo elegido por el usuario para un parámetro del editor. El contrato permanece
/// independiente de Npgsql; cada provider traduce este valor a su tipo nativo.
/// </summary>
public enum SqlQueryParameterType
{
    Auto,
    Text,
    Integer,
    Bigint,
    Decimal,
    Boolean,
    Date,
    Timestamp,
    TimestampWithTimeZone,
    Uuid,
    Json,
    Null
}

/// <summary>Valor enlazado a un marcador seguro del comando SQL.</summary>
public sealed record SqlQueryParameter(
    string Name,
    object? Value,
    SqlQueryParameterType Type = SqlQueryParameterType.Auto);
