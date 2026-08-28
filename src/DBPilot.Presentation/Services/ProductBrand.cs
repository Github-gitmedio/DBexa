namespace DBPilot.Presentation.Services;

/// <summary>
/// Identidad pública de la aplicación. Los namespaces y contratos DBPilot.* se conservan
/// deliberadamente como API heredada para no invalidar plugins ni configuraciones existentes.
/// </summary>
public static class ProductBrand
{
    public const string Name = "DBexa";
    public const string AppDataDirectoryName = "DBexa";
    public const string LegacyAppDataDirectoryName = "DBPilot";
    public const string MetadataDatabaseFileName = "dbexa.db";
    public const string LegacyMetadataDatabaseFileName = "dbpilot.db";
}
