using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DBPilot.Presentation.ViewModels;

/// <summary>Estado independiente de una sentencia actualmente ejecutada por una consola SQL.</summary>
public partial class SqlQueryExecutionProgressViewModel : ObservableObject
{
    private readonly long _startedTimestamp = Stopwatch.GetTimestamp();

    public SqlQueryExecutionProgressViewModel(
        Guid id,
        Guid sessionId,
        Guid batchId,
        int ordinal,
        string sql,
        int startOffset)
    {
        Id = id;
        SessionId = sessionId;
        BatchId = batchId;
        Ordinal = ordinal;
        Sql = sql;
        StartOffset = Math.Max(0, startOffset);
        StartedAt = DateTimeOffset.Now;
    }

    public Guid Id { get; }
    public Guid SessionId { get; }
    public Guid BatchId { get; }
    public int Ordinal { get; }
    public string Sql { get; }
    public int StartOffset { get; }
    public DateTimeOffset StartedAt { get; }

    [ObservableProperty] private string _statusText = "Preparando consulta";
    [ObservableProperty] private string _elapsedText = "00:00.0";
    [ObservableProperty] private double _visualTop;
    [ObservableProperty] private double _visualWidth;
    [ObservableProperty] private bool _isAnchorVisible = true;

    public string ToolTipText => $"Ejecución {Ordinal} · {StatusText} · {ElapsedText}";

    public void UpdateElapsed()
    {
        var elapsed = Stopwatch.GetElapsedTime(_startedTimestamp);
        ElapsedText = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}.{elapsed.Milliseconds / 100}";
        OnPropertyChanged(nameof(ToolTipText));
    }

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(ToolTipText));
}
