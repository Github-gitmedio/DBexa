using System.Collections.Generic;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics;

/// <summary>
/// Corrección sugerida para un diagnóstico. <see cref="Description"/> describe la edición;
/// Alt+Enter resuelve el código mediante <c>SqlQuickFixProvider</c> y aplica la acción ejecutable.
/// </summary>
public sealed record QuickFix(string Title, string Description);

/// <summary>
/// Metadatos ricos de un tipo de diagnóstico, indexados por <see cref="Code"/>.
/// El <c>Diagnostic</c> del fork solo lleva mensaje+código; aquí vivieron la descripción
/// detallada, la categoría y las correcciones sugeridas que muestra el tooltip.
/// </summary>
public sealed record SqlDiagnosticDescriptor(
    string Code,
    string Title,
    DiagnosticSeverity Severity,
    string Category,
    string Description,
    IReadOnlyList<QuickFix> QuickFixes);

/// <summary>
/// Catálogo central de descriptores de diagnóstico. Añadir uno nuevo = añadir una entrada aquí
/// y el <c>Code</c> en <see cref="SqlDiagnosticCodes"/>; no requiere tocar el tooltip.
/// </summary>
public static class SqlDiagnosticCatalog
{
    private static readonly QuickFix[] None = System.Array.Empty<QuickFix>();

    private static readonly Dictionary<string, SqlDiagnosticDescriptor> _byCode = new()
    {
        [SqlDiagnosticCodes.UnclosedString] = new(
            SqlDiagnosticCodes.UnclosedString, "Cadena sin cerrar", DiagnosticSeverity.Error, "Sintaxis",
            "Una cadena de texto se abrió con ', \" o $tag$ y nunca se cerró antes del fin de línea o del documento.",
            new[] { new QuickFix("Cerrar la cadena", "Añade la comilla o el cierre de etiqueta correspondiente al final de la cadena.") }),

        [SqlDiagnosticCodes.UnclosedBlockComment] = new(
            SqlDiagnosticCodes.UnclosedBlockComment, "Comentario de bloque sin cerrar", DiagnosticSeverity.Error, "Sintaxis",
            "Un comentario abierto con /* no se cerró con */ antes del fin del documento.",
            new[] { new QuickFix("Cerrar el comentario", "Añade */ donde debe terminar el comentario.") }),

        [SqlDiagnosticCodes.UnbalancedParen] = new(
            SqlDiagnosticCodes.UnbalancedParen, "Paréntesis desbalanceado", DiagnosticSeverity.Error, "Sintaxis",
            "Los paréntesis '(' y ')' no están balanceados en la sentencia.",
            new[] { new QuickFix("Cerrar el paréntesis", "Inserta el ')' que falta en la posición adecuada.") }),

        [SqlDiagnosticCodes.KeywordTypo] = new(
            SqlDiagnosticCodes.KeywordTypo, "Posible error de escritura en palabra clave", DiagnosticSeverity.Warning, "Sintaxis",
            "El identificador se parece mucho a una palabra clave de SQL; podría ser un error tipográfico.",
            new[] { new QuickFix("Reemplazar por la palabra clave", "Sustituye el identificador por la palabra clave sugerida.") }),

        [SqlDiagnosticCodes.MissingComma] = new(
            SqlDiagnosticCodes.MissingComma, "Posible coma faltante", DiagnosticSeverity.Warning, "Sintaxis",
            "Dos identificadores consecutivos sin coma ni operador entre ellos. Suele indicar una coma omitida (o un alias sin AS).",
            new[] { new QuickFix("Insertar coma", "Añade ',' entre los dos elementos de la lista.") }),

        [SqlDiagnosticCodes.DoubleComma] = new(
            SqlDiagnosticCodes.DoubleComma, "Coma duplicada", DiagnosticSeverity.Error, "Sintaxis",
            "Aparecen dos comas seguidas; sobra una.",
            new[] { new QuickFix("Eliminar la coma sobrante", "Borra la segunda coma.") }),

        [SqlDiagnosticCodes.TrailingComma] = new(
            SqlDiagnosticCodes.TrailingComma, "Coma final", DiagnosticSeverity.Error, "Sintaxis",
            "Hay una coma inmediatamente antes del cierre de la lista (FROM, ')' o fin de sentencia).",
            new[] { new QuickFix("Eliminar la coma final", "Borra la coma que precede al cierre.") }),

        [SqlDiagnosticCodes.IncompleteOperator] = new(
            SqlDiagnosticCodes.IncompleteOperator, "Operador incompleto", DiagnosticSeverity.Error, "Sintaxis",
            "Un operador binario (=, >, <, +, ...) no tiene operando derecho antes del final de la expresión.",
            new[] { new QuickFix("Completar el operando", "Añade el valor o expresión que falta a la derecha del operador.") }),

        [SqlDiagnosticCodes.CaseWithoutEnd] = new(
            SqlDiagnosticCodes.CaseWithoutEnd, "CASE sin END", DiagnosticSeverity.Error, "Sintaxis",
            "Una expresión CASE no se cerró con la palabra clave END.",
            new[] { new QuickFix("Cerrar el CASE", "Añade END al final de la expresión CASE.") }),

        [SqlDiagnosticCodes.UnclosedFunctionCall] = new(
            SqlDiagnosticCodes.UnclosedFunctionCall, "Llamada a función sin cerrar", DiagnosticSeverity.Error, "Sintaxis",
            "Una llamada a función abrió '(' pero no cerró ')' antes del fin de la sentencia.",
            new[] { new QuickFix("Cerrar la llamada", "Inserta ')' al final de la lista de argumentos.") }),

        [SqlDiagnosticCodes.EmptyClause] = new(
            SqlDiagnosticCodes.EmptyClause, "Cláusula vacía", DiagnosticSeverity.Error, "Sintaxis",
            "La cláusula no tiene expresión: falta el contenido después de la palabra clave.",
            new[] { new QuickFix("Completar la expresión", "Añade la expresión o condición que requiere la cláusula.") }),

        [SqlDiagnosticCodes.UpdateWithoutWhere] = new(
            SqlDiagnosticCodes.UpdateWithoutWhere, "UPDATE sin WHERE", DiagnosticSeverity.Warning, "Semántico",
            "Un UPDATE sin cláusula WHERE modificará todas las filas de la tabla.",
            new[] { new QuickFix("Añadir WHERE", "Restringe las filas afectadas con una cláusula WHERE.") }),

        [SqlDiagnosticCodes.DeleteWithoutWhere] = new(
            SqlDiagnosticCodes.DeleteWithoutWhere, "DELETE sin WHERE", DiagnosticSeverity.Warning, "Semántico",
            "Un DELETE sin cláusula WHERE eliminará todas las filas de la tabla.",
            new[] { new QuickFix("Añadir WHERE", "Restringe las filas eliminadas con una cláusula WHERE.") }),

        [SqlDiagnosticCodes.MissingRelation] = new(
            SqlDiagnosticCodes.MissingRelation, "Relación no resuelta", DiagnosticSeverity.Error, "Resolución semántica",
            "La tabla, vista o CTE no existe, no está visible mediante search_path o no coincide en mayúsculas/minúsculas con un identificador entrecomillado.",
            new[] { new QuickFix("Generar el objeto inexistente", "Inserta un CREATE TABLE mínimo y revisable antes de la consulta.") }),

        [SqlDiagnosticCodes.MissingAlias] = new(
            SqlDiagnosticCodes.MissingAlias, "Alias no resuelto", DiagnosticSeverity.Error, "Resolución semántica",
            "La referencia cualificada usa un alias que no está visible en el ámbito actual ni en un ámbito exterior correlacionable.",
            new[] { new QuickFix("Agregar el alias", "Crea el alias sobre la relación visible y actualiza sus referencias enlazadas.") }),

        [SqlDiagnosticCodes.MissingColumn] = new(
            SqlDiagnosticCodes.MissingColumn, "Columna inexistente", DiagnosticSeverity.Error, "Resolución semántica",
            "La columna no forma parte de la relación resuelta. El diagnóstico se emite únicamente cuando el catálogo detallado está disponible.",
            new[] { new QuickFix("Generar la columna", "Inserta un ALTER TABLE ADD COLUMN revisable antes de la consulta.") }),

        [SqlDiagnosticCodes.AmbiguousColumn] = new(
            SqlDiagnosticCodes.AmbiguousColumn, "Columna ambigua", DiagnosticSeverity.Error, "Resolución semántica",
            "Más de una relación visible contiene la columna. Cualifícala con el alias correcto.",
            new[] { new QuickFix("Calificar identificador", "Añade el alias de la relación seleccionada para eliminar la ambigüedad.") }),

        [SqlDiagnosticCodes.MissingFunctionOverload] = new(
            SqlDiagnosticCodes.MissingFunctionOverload, "Sobrecarga no encontrada", DiagnosticSeverity.Error, "Resolución semántica",
            "No existe una función visible con ese nombre y una firma compatible con los argumentos inferidos.",
            new[] { new QuickFix("Generar la sobrecarga", "Inserta una función SQL mínima con los tipos de argumentos inferidos.") }),

        [SqlDiagnosticCodes.IncompatibleTypes] = new(
            SqlDiagnosticCodes.IncompatibleTypes, "Tipos incompatibles", DiagnosticSeverity.Error, "Resolución semántica",
            "Los operandos, argumentos o columnas de una operación no poseen tipos compatibles según las reglas de PostgreSQL.", None),

        [SqlDiagnosticCodes.SetColumnCountMismatch] = new(
            SqlDiagnosticCodes.SetColumnCountMismatch, "Cantidad de columnas incompatible", DiagnosticSeverity.Error, "Resolución semántica",
            "Cada rama de UNION, INTERSECT o EXCEPT debe producir exactamente la misma cantidad de columnas.", None),

        [SqlDiagnosticCodes.CursorNotOpen] = new(
            SqlDiagnosticCodes.CursorNotOpen, "Cursor posiblemente no abierto", DiagnosticSeverity.Warning, "Flujo de cursores",
            "FETCH, MOVE o CLOSE utiliza un cursor que no fue abierto previamente por DECLARE CURSOR, OPEN o una función refcursor visible en el script.", None),
    };

    public static SqlDiagnosticDescriptor? Find(string? code)
        => code is not null && _byCode.TryGetValue(code, out var d) ? d : null;

    public static IReadOnlyList<QuickFix> QuickFixesFor(string? code)
        => Find(code)?.QuickFixes ?? None;
}
