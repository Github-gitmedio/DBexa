namespace DBPilot.Domain.Entities;

public class UserSettings
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Theme { get; set; } = "Dark";
    public string FontFamily { get; set; } = "Consolas";
    public int FontSize { get; set; } = 13;
    public bool AutoCompleteEnabled { get; set; } = true;
    public int QueryTimeoutSeconds { get; set; } = 30;
    public Dictionary<string, string> Preferences { get; set; } = [];
}
