using DBPilot.Domain.Enums;
using DBPilot.Providers.Common;

namespace DBPilot.Providers.Oracle;

public class OracleProvider : StubDatabaseProviderBase
{
    public override DatabaseProviderType ProviderType => DatabaseProviderType.Oracle;
}
