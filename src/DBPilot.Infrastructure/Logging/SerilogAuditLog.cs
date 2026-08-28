using DBPilot.Domain.Interfaces;
using Serilog;

namespace DBPilot.Infrastructure.Logging;

public sealed class SerilogAuditLog : IAuditLog
{
    // The "Audit" property is what SerilogConfigurator's audit sink filters on to split
    // these entries into their own audit-*.log file, separate from general app logging.
    private readonly ILogger _logger = Log.ForContext("Audit", true);

    public void Record(string action, string detail) =>
        _logger.Information("{Action} | {Detail}", action, detail);
}
