using DBPilot.Domain.Enums;
using DBPilot.Providers.Common;

namespace DBPilot.Providers.Sqlite;

public class SqliteProvider : StubDatabaseProviderBase
{
    public override DatabaseProviderType ProviderType => DatabaseProviderType.Sqlite;
}
