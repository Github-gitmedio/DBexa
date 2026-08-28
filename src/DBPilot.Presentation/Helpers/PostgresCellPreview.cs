using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DBPilot.Presentation.Converters;
using DBPilot.Presentation.ViewModels;

namespace DBPilot.Presentation.Helpers;

/// <summary>
/// Descripción liviana de un valor PostgreSQL para una celda virtualizada. Nunca sustituye el
/// valor de la <see cref="System.Data.DataRow"/>: solamente produce el texto corto que se pinta
/// en la grilla. El contenido completo continúa disponible para copiar y para el visor/editor.
/// </summary>
public readonly record struct PostgresCellPreviewInfo(
    ResultValueKind Kind,
    string Text,
    string Details);

public sealed record PostgresCellPreviewOptions(string? PostgreSqlType, ResultValueKind Kind);

public static class PostgresCellPreview
{
    public const int MaximumTextLength = 96;

    public static ResultValueKind DetectKind(object? value, string? postgresSqlType)
    {
        // Primero se usa el tipo declarado. Esto evita analizar un JSON/XML grande cuando la
        // metadata de Propiedades de tabla ya indica inequívocamente qué contiene la columna.
        var declaredKind = ResultValueViewerViewModel.DetectValueKind(null, postgresSqlType);
        if (declaredKind != ResultValueKind.Text)
        {
            if (declaredKind == ResultValueKind.Binary && LooksLikeImage(value))
                return ResultValueKind.Image;
            return declaredKind;
        }

        if (value is null or DBNull)
            return ResultValueKind.Text;
        if (value is byte[] bytes)
            return LooksLikeImage(bytes) ? ResultValueKind.Image : ResultValueKind.Binary;
        if (value is JsonDocument or JsonElement)
            return ResultValueKind.Json;
        if (value is Array and not char[])
            return ResultValueKind.Array;

        if (value is string text)
        {
            var trimmed = text.AsSpan().Trim();
            if (LooksLikeHexBytea(trimmed))
                return LooksLikeImage(text) ? ResultValueKind.Image : ResultValueKind.Binary;

            if (trimmed.Length > 1 && (trimmed[0] == '{' || trimmed[0] == '['))
            {
                try
                {
                    using var _ = JsonDocument.Parse(text);
                    return ResultValueKind.Json;
                }
                catch (JsonException)
                {
                    // Un array nativo PostgreSQL también puede comenzar con '{'. Sin metadata
                    // no se etiqueta como JSON si el documento no es JSON válido.
                }
            }

            if (trimmed.Length > 2 && trimmed[0] == '<')
                return ResultValueKind.Xml;
            return ResultValueKind.Text;
        }

        return ResultValueViewerViewModel.DetectValueKind(value, postgresSqlType);
    }

    public static PostgresCellPreviewInfo Create(
        object? value,
        string? postgresSqlType = null,
        ResultValueKind? knownKind = null)
    {
        var kind = knownKind ?? DetectKind(value, postgresSqlType);
        if (value is null or DBNull)
            return new PostgresCellPreviewInfo(kind, string.Empty, string.Empty);

        var text = kind switch
        {
            ResultValueKind.Binary or ResultValueKind.Image => BinaryText(value, kind),
            ResultValueKind.Array => ArrayText(value),
            ResultValueKind.Json when value is JsonDocument document =>
                NormalizeAndTruncate(document.RootElement.GetRawText()),
            ResultValueKind.Json when value is JsonElement element =>
                NormalizeAndTruncate(element.GetRawText()),
            _ => NormalizeAndTruncate(Convert.ToString(
                PostgresValueConverter.Instance.Convert(
                    value, typeof(string), null, CultureInfo.CurrentCulture),
                CultureInfo.CurrentCulture) ?? string.Empty)
        };

        return new PostgresCellPreviewInfo(kind, text, Details(value, postgresSqlType, kind));
    }

    private static string Details(object value, string? postgresSqlType, ResultValueKind kind)
    {
        var label = !string.IsNullOrWhiteSpace(postgresSqlType)
            ? postgresSqlType!.ToUpperInvariant()
            : kind switch
            {
                ResultValueKind.Json => "JSON / JSONB",
                ResultValueKind.Xml => "XML",
                ResultValueKind.Binary => "BYTEA / BINARIO",
                ResultValueKind.Image => "IMAGEN BINARIA",
                ResultValueKind.Array => "ARRAY",
                ResultValueKind.Geometry => "GEOMETRÍA",
                ResultValueKind.PostgreSql => "TIPO POSTGRESQL",
                _ => "TEXTO"
            };

        var size = TryBinaryLength(value, out var byteCount)
            ? $"{byteCount} byte(s)"
            : value is Array array
                ? $"{array.Length} elemento(s)"
                : value is string text
                    ? $"{text.Length} carácter(es)"
                    : string.Empty;
        var separator = size.Length == 0 ? string.Empty : $" · {size}";
        return $"{label}{separator} · Doble clic para abrir el contenido completo.";
    }

    private static string BinaryText(object value, ResultValueKind kind)
    {
        TryBinaryLength(value, out var byteCount);
        if (kind == ResultValueKind.Image)
            return $"Imagen · {byteCount} byte(s)";

        var hex = value switch
        {
            byte[] bytes => Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 10))),
            string text => HexPayload(text)[..Math.Min(HexPayload(text).Length, 20)].ToString().ToUpperInvariant(),
            _ => string.Empty
        };
        var ellipsis = byteCount > 10 ? "…" : string.Empty;
        return $"\\x{hex}{ellipsis} · {byteCount} byte(s)";
    }

    private static string ArrayText(object value)
    {
        if (value is string literal)
            return NormalizeAndTruncate(literal);
        if (value is not IEnumerable values)
            return NormalizeAndTruncate(Convert.ToString(value, CultureInfo.CurrentCulture) ?? string.Empty);

        var items = new List<string>(5);
        var hasMore = false;
        foreach (var item in values)
        {
            if (items.Count == 4)
            {
                hasMore = true;
                break;
            }
            items.Add(NormalizeAndTruncate(Convert.ToString(item, CultureInfo.CurrentCulture) ?? "NULL", 20));
        }
        return "{" + string.Join(", ", items) + (hasMore ? ", …" : string.Empty) + "}";
    }

    public static bool LooksLikeImage(object? value)
    {
        if (value is byte[] bytes)
            return HasImageSignature(bytes);
        if (value is not string text)
            return false;

        var payload = HexPayload(text);
        if (payload.Length < 16)
            return false;
        Span<byte> signature = stackalloc byte[12];
        var count = Math.Min(signature.Length, payload.Length / 2);
        for (var index = 0; index < count; index++)
        {
            if (!byte.TryParse(payload.Slice(index * 2, 2), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out signature[index]))
                return false;
        }
        return HasImageSignature(signature[..count]);
    }

    private static bool HasImageSignature(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 &&
        ((bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) ||
         (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) ||
         (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38) ||
         (bytes[0] == 0x42 && bytes[1] == 0x4D) ||
         (bytes[0] == 0x49 && bytes[1] == 0x49 && bytes[2] == 0x2A && bytes[3] == 0x00) ||
         (bytes[0] == 0x4D && bytes[1] == 0x4D && bytes[2] == 0x00 && bytes[3] == 0x2A) ||
         (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 &&
          bytes[3] == 0x46 && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50));

    private static bool TryBinaryLength(object value, out int length)
    {
        if (value is byte[] bytes)
        {
            length = bytes.Length;
            return true;
        }
        if (value is string text && LooksLikeHexBytea(text.AsSpan().Trim()))
        {
            length = HexPayload(text).Length / 2;
            return true;
        }
        length = 0;
        return false;
    }

    private static bool LooksLikeHexBytea(ReadOnlySpan<char> text) =>
        text.Length >= 2 && text[0] == '\\' && (text[1] == 'x' || text[1] == 'X');

    private static ReadOnlySpan<char> HexPayload(string text)
    {
        var span = text.AsSpan().Trim();
        return LooksLikeHexBytea(span) ? span[2..] : span;
    }

    private static string NormalizeAndTruncate(string text, int maximumLength = MaximumTextLength)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var builder = new StringBuilder(Math.Min(text.Length, maximumLength + 1));
        var previousWasWhitespace = false;
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character))
            {
                if (previousWasWhitespace || builder.Length == 0)
                    continue;
                previousWasWhitespace = true;
                builder.Append(' ');
            }
            else
            {
                previousWasWhitespace = false;
                builder.Append(character);
            }

            if (builder.Length > maximumLength)
                break;
        }

        if (builder.Length <= maximumLength)
            return builder.ToString().TrimEnd();
        builder.Length = Math.Max(0, maximumLength - 1);
        return builder.ToString().TrimEnd() + "…";
    }
}
