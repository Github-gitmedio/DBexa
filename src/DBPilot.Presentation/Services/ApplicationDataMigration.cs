using System.IO;

namespace DBPilot.Presentation.Services;

/// <summary>
/// Migra de forma no destructiva los datos locales de DBPilot a DBexa. Nunca elimina la
/// instalación anterior y nunca sobrescribe archivos que DBexa ya haya creado.
/// </summary>
public static class ApplicationDataMigration
{
    public static string GetCurrentDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ProductBrand.AppDataDirectoryName);

    public static string GetLegacyDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ProductBrand.LegacyAppDataDirectoryName);

    public static void Migrate(string legacyDirectory, string currentDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentDirectory);

        Directory.CreateDirectory(currentDirectory);
        if (Directory.Exists(legacyDirectory) &&
            !PathsReferToSameDirectory(legacyDirectory, currentDirectory))
        {
            CopyMissingFiles(legacyDirectory, currentDirectory);
        }

        var currentDatabase = Path.Combine(currentDirectory, ProductBrand.MetadataDatabaseFileName);
        if (File.Exists(currentDatabase))
            return;

        var copiedLegacyDatabase = Path.Combine(currentDirectory, ProductBrand.LegacyMetadataDatabaseFileName);
        var originalLegacyDatabase = Path.Combine(legacyDirectory, ProductBrand.LegacyMetadataDatabaseFileName);
        var sourceDatabase = File.Exists(copiedLegacyDatabase)
            ? copiedLegacyDatabase
            : originalLegacyDatabase;

        if (File.Exists(sourceDatabase))
            File.Copy(sourceDatabase, currentDatabase, overwrite: false);
    }

    private static void CopyMissingFiles(string sourceDirectory, string destinationDirectory)
    {
        foreach (var sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDirectory, sourceFile);
            var destinationFile = Path.Combine(destinationDirectory, relativePath);
            if (File.Exists(destinationFile))
                continue;

            var destinationParent = Path.GetDirectoryName(destinationFile);
            if (!string.IsNullOrWhiteSpace(destinationParent))
                Directory.CreateDirectory(destinationParent);
            File.Copy(sourceFile, destinationFile, overwrite: false);
        }
    }

    private static bool PathsReferToSameDirectory(string first, string second) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
            StringComparison.OrdinalIgnoreCase);
}
