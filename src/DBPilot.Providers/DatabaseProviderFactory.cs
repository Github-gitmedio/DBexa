using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Providers.MySql;
using DBPilot.Providers.Oracle;
using DBPilot.Providers.Postgres;
using DBPilot.Providers.SqlServer;
using DBPilot.Providers.Sqlite;

namespace DBPilot.Providers;

public class DatabaseProviderFactory : IDatabaseProviderFactory
{
    public IDatabaseProvider Create(DatabaseProviderType providerType) => providerType switch
    {
        DatabaseProviderType.PostgreSql => new PostgreSqlProvider(),
        DatabaseProviderType.SqlServer => new SqlServerProvider(),
        DatabaseProviderType.MySql => new MySqlProvider(),
        DatabaseProviderType.Oracle => new OracleProvider(),
        DatabaseProviderType.Sqlite => new SqliteProvider(),
        _ => throw new NotSupportedException($"Unknown provider type: {providerType}")
    };
}
