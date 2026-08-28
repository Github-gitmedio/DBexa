using System.Collections.Generic;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics;

/// <summary>
/// Contrato de una regla de diagnóstico. Cada implementación es responsable de una familia de
/// comprobaciones y emite <see cref="Diagnostic"/> del fork (con su <c>Code</c> del catálogo).
/// Añadir reglas nuevas no requiere tocar el motor ni las existentes (Open/Closed).
/// </summary>
public interface ISqlDiagnosticRule
{
    IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx);
}
