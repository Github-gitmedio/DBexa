using System.Collections;
using System.Data;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;
using NpgsqlTypes;

namespace DBPilot.Presentation.ViewModels;

public enum ResultValueKind { Text, Json, Xml, Binary, Image, Array, Geometry, PostgreSql }

/// <summary>
/// Visor/editor compartido por Resultados y Propiedades de tabla &gt; Data. Cuando la grilla de
/// Data almacena tipos complejos como literales de texto, el editor devuelve el mismo formato
/// nativo para no alterar el flujo existente de INSERT/UPDATE.
/// </summary>
public partial class ResultValueViewerViewModel : ObservableObject
{
    private readonly DataRowView _row;
    private readonly DataColumn _column;
    private readonly object? _original;
    private readonly string? _postgresSqlType;
    private readonly bool _storesNativeLiteral;

    public ResultValueViewerViewModel(DataRowView row, DataColumn column, string? postgresSqlType = null)
    {
        _row = row;
        _column = column;
        _original = row[column.ColumnName] is DBNull ? null : row[column.ColumnName];
        _postgresSqlType = postgresSqlType;
        _storesNativeLiteral = column.DataType == typeof(string) && IsNativeLiteralType(postgresSqlType);
        Kind = DetectKind(_original, postgresSqlType);
        _text = Format(_original, Kind);
        Title = $"{column.ColumnName} · {KindLabel}";
        IsEditable = !column.ReadOnly;
        RefreshImagePreview();
    }

    public string Title { get; }
    public ResultValueKind Kind { get; }
    public bool IsEditable { get; }
    public bool IsSpecialized => Kind != ResultValueKind.Text;
    public bool HasBinaryActions => Kind is ResultValueKind.Binary or ResultValueKind.Image;
    public bool HasImagePreview => ImagePreview is not null;
    public bool WasApplied { get; private set; }

    public string KindLabel => Kind switch
    {
        ResultValueKind.Json => "JSON / JSONB",
        ResultValueKind.Xml => "XML",
        ResultValueKind.Binary => "BYTEA / BINARIO",
        ResultValueKind.Image => "IMAGEN BINARIA",
        ResultValueKind.Array => "ARRAY",
        ResultValueKind.Geometry => "GEOMETRÍA",
        ResultValueKind.PostgreSql => string.IsNullOrWhiteSpace(_postgresSqlType)
            ? "TIPO POSTGRESQL"
            : _postgresSqlType.ToUpperInvariant(),
        _ => "TEXTO"
    };

    public PackIconKind KindIcon => Kind switch
    {
        ResultValueKind.Json => PackIconKind.CodeJson,
        ResultValueKind.Xml => PackIconKind.CodeBlockXml,
        ResultValueKind.Binary => PackIconKind.FileCodeOutline,
        ResultValueKind.Image => PackIconKind.FileImageOutline,
        ResultValueKind.Array => PackIconKind.CodeArray,
        ResultValueKind.Geometry => PackIconKind.ShapeOutline,
        ResultValueKind.PostgreSql => PackIconKind.DatabaseEyeOutline,
        _ => PackIconKind.CodeBraces
    };

    public string SecondaryText
    {
        get
        {
            if (Kind is ResultValueKind.Binary or ResultValueKind.Image)
            {
                try
                {
                    var bytes = DecodeBinary(Text);
                    var image = Kind == ResultValueKind.Image ? " · imagen reconocida" : string.Empty;
                    return $"{_postgresSqlType ?? "bytea"} · {bytes.Length} byte(s){image} · edición hexadecimal";
                }
                catch
                {
                    return $"{_postgresSqlType ?? "bytea"} · contenido hexadecimal inválido";
                }
            }

            if (Kind == ResultValueKind.Array)
                return $"{_postgresSqlType ?? _original?.GetType().Name ?? "array"} · literal PostgreSQL o arreglo tipado";
            if (Kind == ResultValueKind.Geometry)
                return $"{_postgresSqlType ?? _original?.GetType().Name ?? "tipo geométrico"} · formato PostgreSQL";
            if (Kind == ResultValueKind.PostgreSql)
                return $"Tipo PostgreSQL: {_postgresSqlType} · edición como literal nativo";
            return _postgresSqlType ?? string.Empty;
        }
    }

    [ObservableProperty] private string _text;
    [ObservableProperty] private string? _validationError;
    [ObservableProperty] private BitmapImage? _imagePreview;

    public event EventHandler? RequestClose;

    partial void OnTextChanged(string value)
    {
        ValidationError = null;
        OnPropertyChanged(nameof(SecondaryText));
        RefreshImagePreview();
    }

    [RelayCommand]
    private void Save()
    {
        if (!IsEditable) return;
        try
        {
            var parsed = Parse(Text, Kind, _original, _storesNativeLiteral, _postgresSqlType);
            _row.BeginEdit();
            _row[_column.ColumnName] = parsed ?? DBNull.Value;
            _row.EndEdit();
            WasApplied = true;
            RequestClose?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _row.CancelEdit();
            ValidationError = $"El valor no es válido: {ex.Message}";
        }
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void LoadBinaryFile()
    {
        if (!HasBinaryActions || !IsEditable) return;
        var dialog = new OpenFileDialog
        {
            Title = "Seleccionar archivo binario",
            Filter = "Todos los archivos (*.*)|*.*|Imágenes|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.tif;*.tiff;*.webp"
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            var bytes = File.ReadAllBytes(dialog.FileName);
            Text = "\\x" + Convert.ToHexString(bytes).ToLowerInvariant();
            ValidationError = $"Archivo cargado: {Path.GetFileName(dialog.FileName)} ({bytes.Length} byte(s)).";
        }
        catch (Exception ex)
        {
            ValidationError = $"No se pudo cargar el archivo: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SaveBinaryFile()
    {
        if (!HasBinaryActions) return;
        var dialog = new SaveFileDialog
        {
            Title = "Guardar contenido binario",
            FileName = Kind == ResultValueKind.Image ? "imagen" : "contenido.bin",
            Filter = Kind == ResultValueKind.Image
                ? "Imagen PNG (*.png)|*.png|Imagen JPEG (*.jpg)|*.jpg|Todos los archivos (*.*)|*.*"
                : "Archivo binario (*.bin)|*.bin|Todos los archivos (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            var bytes = DecodeBinary(Text);
            File.WriteAllBytes(dialog.FileName, bytes);
            ValidationError = $"Contenido exportado: {bytes.Length} byte(s).";
        }
        catch (Exception ex)
        {
            ValidationError = $"No se pudo guardar el archivo: {ex.Message}";
        }
    }

    public static bool IsSpecializedPostgresType(string? postgresSqlType) =>
        DetectKind(null, postgresSqlType) != ResultValueKind.Text;

    /// <summary>
    /// Clasificación compartida con las grillas. Exponerla evita que Resultados y Data diverjan
    /// del visor/editor al decidir qué valores PostgreSQL requieren una presentación especial.
    /// </summary>
    public static ResultValueKind DetectValueKind(object? value, string? postgresSqlType = null) =>
        DetectKind(value, postgresSqlType);

    private static ResultValueKind DetectKind(object? value, string? postgresSqlType)
    {
        var type = NormalizeType(postgresSqlType);
        if (IsBytea(type))
        {
            if (TryBinary(value, out var bytes) && IsSupportedImage(bytes))
                return ResultValueKind.Image;
            return ResultValueKind.Binary;
        }
        if (type is "json" or "jsonb") return ResultValueKind.Json;
        if (type == "xml") return ResultValueKind.Xml;
        if (IsArrayType(type)) return ResultValueKind.Array;
        if (IsGeometryType(type)) return ResultValueKind.Geometry;

        if (value is byte[] rawBytes)
            return IsSupportedImage(rawBytes) ? ResultValueKind.Image : ResultValueKind.Binary;
        if (value is JsonDocument or JsonElement) return ResultValueKind.Json;
        if (value is Array and not char[]) return ResultValueKind.Array;

        var clrTypeName = value?.GetType().FullName ?? string.Empty;
        if (clrTypeName.Contains("NpgsqlPoint", StringComparison.OrdinalIgnoreCase) ||
            clrTypeName.Contains("NpgsqlPolygon", StringComparison.OrdinalIgnoreCase) ||
            clrTypeName.Contains("NpgsqlPath", StringComparison.OrdinalIgnoreCase) ||
            clrTypeName.Contains("NpgsqlCircle", StringComparison.OrdinalIgnoreCase) ||
            clrTypeName.Contains("Geometry", StringComparison.OrdinalIgnoreCase) ||
            clrTypeName.Contains("NetTopologySuite", StringComparison.OrdinalIgnoreCase))
            return ResultValueKind.Geometry;

        // En Resultados no siempre existe metadata textual del tipo PostgreSQL. Npgsql sí
        // conserva tipos CLR propios para rangos/multirangos y .NET para red/bit, por lo que
        // pueden seguir abriéndose en el visor especializado sin depender del nombre SQL.
        if (value is BitArray or IPAddress or PhysicalAddress ||
            clrTypeName.StartsWith("NpgsqlTypes.", StringComparison.OrdinalIgnoreCase))
            return ResultValueKind.PostgreSql;

        if (value is string text)
        {
            try { using var _ = JsonDocument.Parse(text); return ResultValueKind.Json; }
            catch (JsonException) { }
            try { _ = XDocument.Parse(text); return ResultValueKind.Xml; }
            catch { }
        }

        return IsSpecialPostgresType(type) ? ResultValueKind.PostgreSql : ResultValueKind.Text;
    }

    private static string Format(object? value, ResultValueKind kind)
    {
        if (value is null) return string.Empty;
        return kind switch
        {
            ResultValueKind.Json when value is JsonDocument document =>
                JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true }),
            ResultValueKind.Json when value is JsonElement element =>
                JsonSerializer.Serialize(element, new JsonSerializerOptions { WriteIndented = true }),
            ResultValueKind.Json => JsonSerializer.Serialize(
                JsonDocument.Parse(Convert.ToString(value)!).RootElement,
                new JsonSerializerOptions { WriteIndented = true }),
            ResultValueKind.Xml => XDocument.Parse(Convert.ToString(value)!).ToString(),
            ResultValueKind.Binary or ResultValueKind.Image when value is byte[] bytes =>
                "\\x" + Convert.ToHexString(bytes).ToLowerInvariant(),
            ResultValueKind.Binary or ResultValueKind.Image => Convert.ToString(value) ?? string.Empty,
            ResultValueKind.Array when value is Array array => JsonSerializer.Serialize(
                ((IEnumerable)array).Cast<object?>(), new JsonSerializerOptions { WriteIndented = true }),
            ResultValueKind.Array => Convert.ToString(value) ?? string.Empty,
            ResultValueKind.Geometry when value is string => Convert.ToString(value) ?? string.Empty,
            ResultValueKind.Geometry => FormatGeometry(value),
            _ => Convert.ToString(value, System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty
        };
    }

    private static object? Parse(
        string text,
        ResultValueKind kind,
        object? original,
        bool storesNativeLiteral,
        string? postgresSqlType)
    {
        return kind switch
        {
            ResultValueKind.Json when original is JsonDocument => JsonDocument.Parse(text),
            ResultValueKind.Json when original is JsonElement => JsonDocument.Parse(text).RootElement.Clone(),
            ResultValueKind.Json => JsonDocument.Parse(text).RootElement.GetRawText(),
            ResultValueKind.Xml => XDocument.Parse(text).ToString(SaveOptions.DisableFormatting),
            ResultValueKind.Binary or ResultValueKind.Image when storesNativeLiteral =>
                "\\x" + Convert.ToHexString(DecodeBinary(text)).ToLowerInvariant(),
            ResultValueKind.Binary or ResultValueKind.Image => DecodeBinary(text),
            ResultValueKind.Array when storesNativeLiteral => ValidateArrayLiteral(text),
            ResultValueKind.Array => ParseArray(text, original as Array),
            ResultValueKind.Geometry when storesNativeLiteral => ValidateGeometryLiteral(text, postgresSqlType),
            ResultValueKind.Geometry => ParseGeometry(text, original),
            ResultValueKind.PostgreSql => text,
            _ => text
        };
    }

    private static string FormatGeometry(object value) => value switch
    {
        NpgsqlPoint point => PointText(point),
        NpgsqlLine line => $"{{{Number(line.A)},{Number(line.B)},{Number(line.C)}}}",
        NpgsqlLSeg segment => $"[{PointText(segment.Start)},{PointText(segment.End)}]",
        NpgsqlBox box => $"{PointText(box.UpperRight)},{PointText(box.LowerLeft)}",
        NpgsqlPath path => $"{(path.Open ? "[" : "(")}{string.Join(",", path.Select(PointText))}{(path.Open ? "]" : ")")}",
        NpgsqlPolygon polygon => $"({string.Join(",", polygon.Select(PointText))})",
        NpgsqlCircle circle => $"<{PointText(circle.Center)},{Number(circle.Radius)}>",
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty
    };

    private static object ParseGeometry(string text, object? original)
    {
        var numbers = GeometryNumbers(text);
        return original switch
        {
            NpgsqlPoint when numbers.Length == 2 => new NpgsqlPoint(numbers[0], numbers[1]),
            NpgsqlLine when numbers.Length == 3 => new NpgsqlLine(numbers[0], numbers[1], numbers[2]),
            NpgsqlLSeg when numbers.Length == 4 => new NpgsqlLSeg(numbers[0], numbers[1], numbers[2], numbers[3]),
            NpgsqlBox when numbers.Length == 4 => new NpgsqlBox(numbers[0], numbers[1], numbers[2], numbers[3]),
            NpgsqlCircle when numbers.Length == 3 => new NpgsqlCircle(numbers[0], numbers[1], numbers[2]),
            NpgsqlPath when numbers.Length >= 4 && numbers.Length % 2 == 0 =>
                new NpgsqlPath(ToPoints(numbers), text.TrimStart().StartsWith("[", StringComparison.Ordinal)),
            NpgsqlPolygon when numbers.Length >= 4 && numbers.Length % 2 == 0 =>
                new NpgsqlPolygon(ToPoints(numbers)),
            null => throw new FormatException("No se conoce el tipo geométrico original."),
            _ => throw new FormatException($"Formato inválido para {original.GetType().Name}.")
        };
    }

    private static string ValidateGeometryLiteral(string text, string? postgresSqlType)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
            throw new FormatException("El valor geométrico no puede estar vacío. Use NULL desde el menú de la celda si corresponde.");

        var type = NormalizeType(postgresSqlType);
        var numbers = GeometryNumbers(trimmed);
        var valid = type switch
        {
            "point" => numbers.Length == 2,
            "line" => numbers.Length == 3,
            "lseg" or "box" => numbers.Length == 4,
            "circle" => numbers.Length == 3,
            "path" or "polygon" => numbers.Length >= 4 && numbers.Length % 2 == 0,
            _ => true // PostGIS geometry/geography y tipos de extensión pueden usar WKT/EWKT.
        };
        if (!valid)
            throw new FormatException($"El literal no contiene la cantidad de coordenadas esperada para {postgresSqlType}.");
        return trimmed;
    }

    private static double[] GeometryNumbers(string text) => Regex.Matches(text,
            @"[-+]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][-+]?\d+)?",
            RegexOptions.CultureInvariant)
        .Select(match => double.Parse(match.Value, System.Globalization.CultureInfo.InvariantCulture))
        .ToArray();

    private static IEnumerable<NpgsqlPoint> ToPoints(IReadOnlyList<double> numbers)
    {
        for (var index = 0; index < numbers.Count; index += 2)
            yield return new NpgsqlPoint(numbers[index], numbers[index + 1]);
    }

    private static string PointText(NpgsqlPoint point) => $"({Number(point.X)},{Number(point.Y)})";
    private static string Number(double value) => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    private static object ParseArray(string text, Array? original)
    {
        var elementType = original?.GetType().GetElementType() ?? typeof(string);
        using var document = JsonDocument.Parse(text);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new FormatException("Se esperaba un arreglo JSON.");
        var items = document.RootElement.EnumerateArray().ToList();
        var array = Array.CreateInstance(elementType, items.Count);
        for (var index = 0; index < items.Count; index++)
        {
            var value = JsonSerializer.Deserialize(items[index].GetRawText(), elementType);
            array.SetValue(value, index);
        }
        return array;
    }

    private static string ValidateArrayLiteral(string text)
    {
        var trimmed = text.Trim();
        var opening = trimmed.IndexOf('{');
        if (opening < 0 || !trimmed.EndsWith('}'))
            throw new FormatException("Use el literal nativo de PostgreSQL, por ejemplo {valor1,valor2}.");
        return trimmed;
    }

    private static byte[] DecodeBinary(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("\\x", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];
        if (trimmed.Length % 2 != 0)
            throw new FormatException("El contenido hexadecimal debe tener una cantidad par de caracteres.");
        try
        {
            return Convert.FromHexString(trimmed);
        }
        catch (FormatException)
        {
            throw new FormatException("Use contenido hexadecimal válido, opcionalmente precedido por \\x.");
        }
    }

    private void RefreshImagePreview()
    {
        BitmapImage? preview = null;
        if (Kind == ResultValueKind.Image)
        {
            try
            {
                var bytes = DecodeBinary(Text);
                using var stream = new MemoryStream(bytes, writable: false);
                preview = new BitmapImage();
                preview.BeginInit();
                preview.CacheOption = BitmapCacheOption.OnLoad;
                preview.StreamSource = stream;
                preview.EndInit();
                preview.Freeze();
            }
            catch
            {
                preview = null;
            }
        }

        ImagePreview = preview;
        OnPropertyChanged(nameof(HasImagePreview));
    }

    private static bool TryBinary(object? value, out byte[] bytes)
    {
        if (value is byte[] raw)
        {
            bytes = raw;
            return true;
        }
        if (value is string text)
        {
            try
            {
                bytes = DecodeBinary(text);
                return true;
            }
            catch { }
        }
        bytes = [];
        return false;
    }

    private static bool IsSupportedImage(IReadOnlyList<byte> bytes) =>
        bytes.Count >= 8 &&
        ((bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) || // PNG
         (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) || // JPEG
         (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38) || // GIF
         (bytes[0] == 0x42 && bytes[1] == 0x4D) || // BMP
         (bytes[0] == 0x49 && bytes[1] == 0x49 && bytes[2] == 0x2A && bytes[3] == 0x00) || // TIFF LE
         (bytes[0] == 0x4D && bytes[1] == 0x4D && bytes[2] == 0x00 && bytes[3] == 0x2A)); // TIFF BE

    private static bool IsNativeLiteralType(string? postgresSqlType)
    {
        var type = NormalizeType(postgresSqlType);
        return IsBytea(type) || type is "json" or "jsonb" or "xml" || IsArrayType(type) ||
               IsGeometryType(type) || IsSpecialPostgresType(type);
    }

    private static string NormalizeType(string? postgresSqlType)
    {
        var type = (postgresSqlType ?? string.Empty).Trim().ToLowerInvariant();
        type = Regex.Replace(type, @"\s+", " ");
        return type;
    }

    private static bool IsBytea(string type) => type == "bytea";
    private static bool IsArrayType(string type) => type.EndsWith("[]", StringComparison.Ordinal) || type.StartsWith("array", StringComparison.Ordinal);
    private static bool IsGeometryType(string type)
    {
        var baseType = BaseType(type);
        return baseType is "point" or "line" or "lseg" or "box" or "path" or "polygon" or "circle" or
               "geometry" or "geography";
    }

    private static bool IsSpecialPostgresType(string type)
    {
        if (string.IsNullOrWhiteSpace(type)) return false;
        var baseType = BaseType(type);
        if (KnownScalarTypes.Contains(baseType)) return false;
        return true; // enum, domain, composite, range, red, bit, búsqueda, identificadores y extensiones.
    }

    private static string BaseType(string type)
    {
        var parenthesis = type.IndexOf('(');
        return (parenthesis >= 0 ? type[..parenthesis] : type).Trim();
    }

    private static readonly HashSet<string> KnownScalarTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "smallint", "integer", "bigint", "int2", "int4", "int8", "oid", "serial", "bigserial", "smallserial",
        "serial2", "serial4", "serial8", "numeric", "decimal", "real", "double precision", "float4", "float8",
        "money",
        "character", "character varying", "char", "varchar", "text", "name",
        "boolean", "bool", "date", "time", "time without time zone", "time with time zone",
        "timestamp", "timestamp without time zone", "timestamp with time zone"
    };
}
