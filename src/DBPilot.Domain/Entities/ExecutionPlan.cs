namespace DBPilot.Domain.Entities;

public class ExecutionPlan
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string PlanText { get; set; } = string.Empty;
    public bool IsXml { get; set; }
    public decimal? EstimatedCost { get; set; }
    public TimeSpan? ActualDuration { get; set; }
}
