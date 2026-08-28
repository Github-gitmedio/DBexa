namespace DBPilot.Domain.Interfaces;

/// <summary>
/// Records that the user requested an administrative action (e.g. dropped/truncated/renamed a
/// table) - DBPilot never executes DDL directly, so this logs "the user asked for this and the
/// script was opened for review," not a confirmed execution.
/// </summary>
public interface IAuditLog
{
    void Record(string action, string detail);
}
