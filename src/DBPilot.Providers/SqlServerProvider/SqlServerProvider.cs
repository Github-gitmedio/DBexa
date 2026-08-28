using DBPilot.Domain.Enums;
using DBPilot.Providers.Common;

namespace DBPilot.Providers.SqlServer;

public class SqlServerProvider : StubDatabaseProviderBase
{
    public override DatabaseProviderType ProviderType => DatabaseProviderType.SqlServer;
}
