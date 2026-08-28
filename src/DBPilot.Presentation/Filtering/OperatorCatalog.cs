namespace DBPilot.Presentation.Filtering;

/// <summary>
/// Catálogo compartido de operadores válidos por familia de datos. Evita ofrecer comparaciones
/// incoherentes (por ejemplo LIKE para booleanos) en cualquiera de las dos grillas.
/// </summary>
public static class OperatorCatalog
{
    private static readonly FilterOperator[] TextOperators =
    [
        FilterOperator.Equals, FilterOperator.NotEquals, FilterOperator.Like, FilterOperator.NotLike,
        FilterOperator.StartsWith, FilterOperator.EndsWith, FilterOperator.In, FilterOperator.NotIn,
        FilterOperator.IsEmpty, FilterOperator.IsNotEmpty, FilterOperator.IsNull, FilterOperator.IsNotNull
    ];

    private static readonly FilterOperator[] NumericOperators =
    [
        FilterOperator.Equals, FilterOperator.NotEquals, FilterOperator.GreaterThan, FilterOperator.LessThan,
        FilterOperator.GreaterOrEqual, FilterOperator.LessOrEqual, FilterOperator.Between,
        FilterOperator.In, FilterOperator.NotIn, FilterOperator.IsNull, FilterOperator.IsNotNull
    ];

    private static readonly FilterOperator[] DateOperators =
    [
        FilterOperator.Equals, FilterOperator.NotEquals, FilterOperator.GreaterThan, FilterOperator.LessThan,
        FilterOperator.GreaterOrEqual, FilterOperator.LessOrEqual, FilterOperator.Between,
        FilterOperator.Today, FilterOperator.LastNDays, FilterOperator.IsNull, FilterOperator.IsNotNull
    ];

    private static readonly FilterOperator[] BooleanOperators =
        [FilterOperator.Equals, FilterOperator.NotEquals, FilterOperator.IsNull, FilterOperator.IsNotNull];

    public static FilterOperator[] For(ColumnDataKind kind) => kind switch
    {
        ColumnDataKind.Text => TextOperators,
        ColumnDataKind.Numeric => NumericOperators,
        ColumnDataKind.Date => DateOperators,
        ColumnDataKind.Boolean => BooleanOperators,
        _ => TextOperators
    };

    public static string DisplayText(FilterOperator op) => op switch
    {
        FilterOperator.Equals => "Igual a (=)",
        FilterOperator.NotEquals => "Distinto de (<>)",
        FilterOperator.GreaterThan => "Mayor que (>)",
        FilterOperator.LessThan => "Menor que (<)",
        FilterOperator.GreaterOrEqual => "Mayor o igual (>=)",
        FilterOperator.LessOrEqual => "Menor o igual (<=)",
        FilterOperator.Like => "Contiene",
        FilterOperator.NotLike => "No contiene",
        FilterOperator.StartsWith => "Empieza con",
        FilterOperator.EndsWith => "Termina con",
        FilterOperator.In => "En la lista (IN)",
        FilterOperator.NotIn => "Fuera de la lista (NOT IN)",
        FilterOperator.Between => "Entre (BETWEEN)",
        FilterOperator.IsNull => "Es nulo",
        FilterOperator.IsNotNull => "No es nulo",
        FilterOperator.IsEmpty => "Está vacío",
        FilterOperator.IsNotEmpty => "No está vacío",
        FilterOperator.Today => "Es hoy",
        FilterOperator.LastNDays => "Últimos N días",
        _ => op.ToString()
    };
}
