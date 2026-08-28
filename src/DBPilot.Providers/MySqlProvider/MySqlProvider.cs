using DBPilot.Domain.Enums;
using DBPilot.Providers.Common;

namespace DBPilot.Providers.MySql;

public class MySqlProvider : StubDatabaseProviderBase
{
    public override DatabaseProviderType ProviderType => DatabaseProviderType.MySql;
}
