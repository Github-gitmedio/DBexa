namespace DBPilot.Presentation.Sql.Diagnostics;

/// <summary>
/// Códigos estables de diagnóstico. Indexan <see cref="SqlDiagnosticCatalog"/> para enriquecer
/// el tooltip (título, descripción, quick-fix) más allá del <c>Diagnostic</c> del fork.
/// </summary>
public static class SqlDiagnosticCodes
{
    public const string UnclosedString        = "SQL0001";
    public const string UnclosedBlockComment  = "SQL0002";
    public const string UnbalancedParen       = "SQL0003";
    public const string KeywordTypo           = "SQL0004";
    public const string MissingComma          = "SQL0005";
    public const string DoubleComma           = "SQL0006";
    public const string TrailingComma         = "SQL0007";
    public const string IncompleteOperator    = "SQL0008";
    public const string CaseWithoutEnd        = "SQL0009";
    public const string UnclosedFunctionCall  = "SQL0010";
    public const string EmptyClause           = "SQL0011";

    public const string UpdateWithoutWhere    = "SQL_W001";
    public const string DeleteWithoutWhere    = "SQL_W002";

    public const string MissingRelation       = "SQL_S001";
    public const string MissingAlias          = "SQL_S002";
    public const string MissingColumn         = "SQL_S003";
    public const string AmbiguousColumn       = "SQL_S004";
    public const string MissingFunctionOverload = "SQL_S005";
    public const string IncompatibleTypes      = "SQL_S006";
    public const string SetColumnCountMismatch = "SQL_S007";
    public const string CursorNotOpen          = "SQL_S008";
}
