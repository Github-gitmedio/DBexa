using System.Windows.Media;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql;

/// <summary>
/// Aspecto visual (color + glifo + etiqueta) por severidad de diagnóstico, para que
/// el margen y el tooltip muestren iconos amigables y consistentes.
/// </summary>
internal static class SqlDiagnosticsVisuals
{
    public static Color SeverityColor(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error   => Color.FromRgb(0xE4, 0x53, 0x53), // rojo
        DiagnosticSeverity.Warning => Color.FromRgb(0xCC, 0xA7, 0x00), // ámbar
        DiagnosticSeverity.Info    => Color.FromRgb(0x3B, 0x82, 0xF6), // azul
        _                          => Color.FromRgb(0x9A, 0x9A, 0x9A)  // gris (hint)
    };

    /// <summary>Glifo monocromático blanco que se dibuja sobre el badge circular.</summary>
    public static string Glyph(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error   => "✕",
        DiagnosticSeverity.Warning => "!",
        DiagnosticSeverity.Info    => "i",
        _                          => "•"
    };

    /// <summary>Etiqueta legible en español para el tooltip.</summary>
    public static string Label(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error   => "Error",
        DiagnosticSeverity.Warning => "Advertencia",
        DiagnosticSeverity.Info    => "Información",
        _                          => "Sugerencia"
    };
}
