using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Filters;
using ILogger = Serilog.ILogger;

namespace DBPilot.Infrastructure.Logging;

public static class SerilogConfigurator
{
    public static ILogger CreateLogger(string logDirectory) =>
        new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console()
            .WriteTo.Debug()
            .WriteTo.File(
                Path.Combine(logDirectory, "dbpilot-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14)
            // Administrative actions (Drop/Truncate/Rename table, etc.) are tagged with the
            // "Audit" property by SerilogAuditLog and split into their own file here, kept
            // longer than the general app log since it's a record of what was requested, not
            // just a debugging trail.
            .WriteTo.Logger(audit => audit
                .Filter.ByIncludingOnly(Matching.WithProperty("Audit"))
                .WriteTo.File(
                    Path.Combine(logDirectory, "audit-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 90))
            .CreateLogger();

    public static ILoggingBuilder AddDBPilotLogging(this ILoggingBuilder builder, string logDirectory)
    {
        Log.Logger = CreateLogger(logDirectory);
        return builder.AddSerilog(Log.Logger, dispose: true);
    }
}
