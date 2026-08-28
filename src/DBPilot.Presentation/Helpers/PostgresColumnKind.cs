namespace DBPilot.Presentation.Helpers;

/// <summary>
/// Clasifica una columna por su tipo PostgreSQL (el <c>data_type</c> de <c>information_schema.columns</c>)
/// para elegir el editor y el modo de almacenamiento de la celda en la grilla.
/// Es versión-agnóstica: se basa en los strings estándar de <c>information_schema</c>, presentes en
/// todas las versiones de PostgreSQL (incluida la 18 y anteriores).
/// </summary>
public enum ColumnEditorKind
{
    Boolean,
    Integer,
    Decimal,
    Float,
    Text,
    Date,
    Time,
    TimeTz,
    Timestamp,
    TimestampTz,
    /// <summary>
    /// Tipos complejos (interval, uuid, bytea, ARRAY, USER-DEFINED, json, jsonb, xml, bit, redes,
    /// tsvector/tsquery, pg_lsn, geométricos, rangos, multirangos, enum, dominio, composite,
    /// txid_snapshot, etc.): se almacenan y se editan como TEXTO (literal nativo de PostgreSQL).
    /// Al guardar se envía entre comillas y PostgreSQL lo interpreta según el tipo de la columna.
    /// </summary>
    StringBacked
}

public static class PostgresColumnKind
{
    public static ColumnEditorKind Classify(string? dataType)
    {
        var t = (dataType ?? string.Empty).Trim().ToLowerInvariant();
        return t switch
        {
            "boolean" => ColumnEditorKind.Boolean,
            "smallint" or "integer" or "bigint" or "oid" => ColumnEditorKind.Integer,
            "numeric" or "decimal" or "money" => ColumnEditorKind.Decimal,
            "real" or "double precision" => ColumnEditorKind.Float,
            "character" or "character varying" or "text" or "name" or "char" or "varchar" => ColumnEditorKind.Text,
            "date" => ColumnEditorKind.Date,
            "time without time zone" => ColumnEditorKind.Time,
            // timetz (DateTimeOffset) y timestamp*tz se editan como texto; ver enum.
            "timestamp without time zone" => ColumnEditorKind.Timestamp,
            "timestamp with time zone" => ColumnEditorKind.TimestampTz,
            // Todo lo demás se edita como texto literal de PostgreSQL (ver enum).
            _ => ColumnEditorKind.StringBacked
        };
    }

    /// <summary>True si el tipo se almacena/edita como texto (StringBacked).</summary>
    public static bool IsStringBacked(string? dataType) => Classify(dataType) == ColumnEditorKind.StringBacked;
}
