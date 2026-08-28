using System.Collections.ObjectModel;
using System.Text.Json;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Nodo normalizado de EXPLAIN (FORMAT JSON). Conserva métricas de planes estimados y
/// ejecutados y calcula el peso relativo/ruta crítica sin depender de una versión concreta
/// de PostgreSQL.
/// </summary>
public sealed class ExecutionPlanNodeViewModel
{
    public string NodeType { get; init; } = "Plan";
    public string? Relation { get; init; }
    public string? Schema { get; init; }
    public string? Index { get; init; }
    public string? JoinType { get; init; }
    public string? Strategy { get; init; }
    public double StartupCost { get; init; }
    public double TotalCost { get; init; }
    public long EstimatedRows { get; init; }
    public long ActualRows { get; init; }
    public double ActualStartupTime { get; init; }
    public double ActualTime { get; init; }
    public long Loops { get; init; }
    public long RowsRemoved { get; init; }
    public long SharedHitBlocks { get; init; }
    public long SharedReadBlocks { get; init; }
    public long TempReadBlocks { get; init; }
    public long TempWrittenBlocks { get; init; }
    public long HeapFetches { get; init; }
    public string? SortMethod { get; init; }
    public long SortSpaceUsedKb { get; init; }
    public string? Filter { get; init; }
    public string? Warning { get; private set; }
    public bool HasActualStatistics { get; init; }
    public double ImpactPercentage { get; private set; }
    public double CostPercentage { get; private set; }
    public double TimePercentage { get; private set; }
    public bool IsCriticalPath { get; private set; }
    public ObservableCollection<ExecutionPlanNodeViewModel> Children { get; } = [];

    public string Title => string.Join(" · ", new[] { NodeType, QualifiedRelation, Index }
        .Where(x => !string.IsNullOrWhiteSpace(x)));
    public string? QualifiedRelation => Relation is null ? null : string.IsNullOrWhiteSpace(Schema) ? Relation : $"{Schema}.{Relation}";
    public string Metrics => HasActualStatistics
        ? $"cost {TotalCost:N2} · rows {EstimatedRows:N0}/{ActualRows:N0} · {ActualTime:N2} ms · loops {Loops:N0}"
        : $"cost {TotalCost:N2} · rows estimadas {EstimatedRows:N0}";
    public string Details => string.Join(Environment.NewLine, new[]
    {
        Filter,
        RowsRemoved > 0 ? $"Filas descartadas: {RowsRemoved:N0}" : null,
        SharedHitBlocks + SharedReadBlocks > 0 ? $"Buffers: {SharedHitBlocks:N0} hit / {SharedReadBlocks:N0} read" : null,
        TempReadBlocks + TempWrittenBlocks > 0 ? $"Temporales: {TempReadBlocks:N0} read / {TempWrittenBlocks:N0} written" : null,
        Warning
    }.Where(x => !string.IsNullOrWhiteSpace(x)));
    public string SearchableText => $"{Title} {Filter} {Warning} {JoinType} {Strategy}";
    public double EffectiveTime => ActualTime * Math.Max(1, Loops);

    public static IReadOnlyList<ExecutionPlanNodeViewModel> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            root = root[0];
        if (!root.TryGetProperty("Plan", out var plan))
            return [];

        var result = FromJson(plan);
        ApplyRelativeMetrics(result, result.TotalCost, result.EffectiveTime);
        MarkCriticalPath(result);
        return [result];
    }

    public static IReadOnlyList<string> BuildRecommendations(IEnumerable<ExecutionPlanNodeViewModel> roots)
    {
        var recommendations = new List<string>();
        foreach (var node in Flatten(roots))
        {
            if (node.NodeType.Contains("Seq Scan", StringComparison.OrdinalIgnoreCase) && node.EstimatedRows >= 1_000)
                AddUnique(recommendations, $"Revise un índice selectivo para {node.QualifiedRelation ?? "el escaneo secuencial"}; PostgreSQL estima {node.EstimatedRows:N0} filas.");
            if (node.EstimatedRows > 0 && node.ActualRows > 0 &&
                (node.ActualRows >= node.EstimatedRows * 10 || node.EstimatedRows >= node.ActualRows * 10))
                AddUnique(recommendations, $"Actualice estadísticas con ANALYZE en {node.QualifiedRelation ?? node.NodeType}: la estimación difiere más de 10× de las filas reales.");
            if (node.RowsRemoved > Math.Max(1, node.ActualRows) * 4)
                AddUnique(recommendations, $"El operador {node.NodeType} descarta muchas filas ({node.RowsRemoved:N0}); revise el predicado o un índice parcial/compuesto.");
            if (node.TempReadBlocks + node.TempWrittenBlocks > 0 ||
                node.SortMethod?.Contains("external", StringComparison.OrdinalIgnoreCase) == true)
                AddUnique(recommendations, "Hay uso de disco temporal; revise work_mem y el volumen procesado por Sort/Hash.");
            if (node.HeapFetches > Math.Max(100, node.ActualRows / 2))
                AddUnique(recommendations, "El Index Only Scan realizó muchas lecturas del heap; revise VACUUM y el mapa de visibilidad.");
            if (node.Loops >= 1_000 && node.NodeType.Contains("Loop", StringComparison.OrdinalIgnoreCase))
                AddUnique(recommendations, "Nested Loop tiene muchas iteraciones; compruebe índices de las claves de unión o compare con Hash/Merge Join.");
        }

        if (recommendations.Count == 0)
            recommendations.Add("No se detectaron alertas evidentes. Valide el plan con datos representativos y estadísticas actualizadas.");
        return recommendations;
    }

    public static IEnumerable<ExecutionPlanNodeViewModel> Flatten(IEnumerable<ExecutionPlanNodeViewModel> roots)
    {
        foreach (var root in roots)
        {
            yield return root;
            foreach (var child in Flatten(root.Children))
                yield return child;
        }
    }

    private static ExecutionPlanNodeViewModel FromJson(JsonElement node)
    {
        var estimate = Long(node, "Plan Rows");
        var actual = Long(node, "Actual Rows");
        var type = Text(node, "Node Type") ?? "Plan";
        var hasActual = node.TryGetProperty("Actual Total Time", out _) || node.TryGetProperty("Actual Rows", out _);
        var viewModel = new ExecutionPlanNodeViewModel
        {
            NodeType = type,
            Relation = Text(node, "Relation Name") ?? Text(node, "Alias"),
            Schema = Text(node, "Schema"),
            Index = Text(node, "Index Name"),
            JoinType = Text(node, "Join Type"),
            Strategy = Text(node, "Strategy"),
            StartupCost = Number(node, "Startup Cost"),
            TotalCost = Number(node, "Total Cost"),
            EstimatedRows = estimate,
            ActualRows = actual,
            ActualStartupTime = Number(node, "Actual Startup Time"),
            ActualTime = Number(node, "Actual Total Time"),
            Loops = Long(node, "Actual Loops"),
            RowsRemoved = Long(node, "Rows Removed by Filter") + Long(node, "Rows Removed by Join Filter") + Long(node, "Rows Removed by Index Recheck"),
            SharedHitBlocks = Long(node, "Shared Hit Blocks"),
            SharedReadBlocks = Long(node, "Shared Read Blocks"),
            TempReadBlocks = Long(node, "Temp Read Blocks"),
            TempWrittenBlocks = Long(node, "Temp Written Blocks"),
            HeapFetches = Long(node, "Heap Fetches"),
            SortMethod = Text(node, "Sort Method"),
            SortSpaceUsedKb = Long(node, "Sort Space Used"),
            HasActualStatistics = hasActual,
            Filter = Text(node, "Filter") ?? Text(node, "Index Cond") ?? Text(node, "Hash Cond") ?? Text(node, "Merge Cond")
        };
        viewModel.Warning = BuildWarning(viewModel);
        if (node.TryGetProperty("Plans", out var children))
            foreach (var child in children.EnumerateArray())
                viewModel.Children.Add(FromJson(child));
        return viewModel;
    }

    private static void ApplyRelativeMetrics(ExecutionPlanNodeViewModel node, double rootCost, double rootTime)
    {
        node.CostPercentage = Percent(node.TotalCost, rootCost);
        node.TimePercentage = Percent(node.EffectiveTime, rootTime);
        node.ImpactPercentage = rootTime > 0 ? node.TimePercentage : node.CostPercentage;
        foreach (var child in node.Children)
            ApplyRelativeMetrics(child, rootCost, rootTime);
    }

    private static void MarkCriticalPath(ExecutionPlanNodeViewModel node)
    {
        node.IsCriticalPath = true;
        if (node.Children.Count == 0)
            return;
        var criticalChild = node.Children.MaxBy(child => node.HasActualStatistics ? child.EffectiveTime : child.TotalCost);
        if (criticalChild is not null)
            MarkCriticalPath(criticalChild);
    }

    private static string? BuildWarning(ExecutionPlanNodeViewModel node)
    {
        if (node.NodeType.Contains("Seq Scan", StringComparison.OrdinalIgnoreCase))
            return "Atención: escaneo secuencial; revise selectividad e índices.";
        if (node.EstimatedRows > 0 && node.ActualRows > node.EstimatedRows * 10)
            return "Filas reales muy superiores a la estimación.";
        if (node.TempReadBlocks + node.TempWrittenBlocks > 0)
            return "El operador utilizó almacenamiento temporal.";
        return null;
    }

    private static double Percent(double value, double total) => total <= 0 ? 0 : Math.Clamp(value / total * 100, 0, 100);
    private static void AddUnique(ICollection<string> items, string value)
    {
        if (!items.Contains(value, StringComparer.OrdinalIgnoreCase))
            items.Add(value);
    }
    private static string? Text(JsonElement node, string property) => node.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static long Long(JsonElement node, string property) => node.TryGetProperty(property, out var value) && value.TryGetInt64(out var number) ? number : 0;
    private static double Number(JsonElement node, string property) => node.TryGetProperty(property, out var value) && value.TryGetDouble(out var number) ? number : 0;
}
