using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DBPilot.Plugins;

/// <summary>Valida compatibilidad, dependencias, hash y firma antes de ejecutar código externo.</summary>
public static class PluginManifestValidator
{
    public static string? ValidateStructure(PluginManifest manifest, string assemblyPath, Version hostVersion)
    {
        if (string.IsNullOrWhiteSpace(manifest.Id) || manifest.Id.Any(char.IsWhiteSpace))
            return "El manifiesto requiere un identificador sin espacios.";
        if (string.IsNullOrWhiteSpace(manifest.Name) || string.IsNullOrWhiteSpace(manifest.EntryAssembly))
            return "El manifiesto requiere Name y EntryAssembly.";
        if (!Version.TryParse(manifest.Version, out _))
            return "La versión del complemento no es válida.";
        if (!Version.TryParse(manifest.MinimumDbPilotVersion, out var minimum) || Normalize(hostVersion) < Normalize(minimum))
            return $"Requiere DBexa {manifest.MinimumDbPilotVersion} o superior.";
        if (!string.IsNullOrWhiteSpace(manifest.MaximumDbPilotVersion) &&
            (!Version.TryParse(manifest.MaximumDbPilotVersion, out var maximum) || Normalize(hostVersion) > Normalize(maximum)))
            return $"Solo es compatible hasta DBexa {manifest.MaximumDbPilotVersion}.";
        if (!File.Exists(assemblyPath))
            return "No se encontró la DLL principal indicada en EntryAssembly.";
        if (Path.GetExtension(assemblyPath) is not ".dll")
            return "La DLL principal debe tener extensión .dll.";

        if (!string.IsNullOrWhiteSpace(manifest.Sha256))
        {
            var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assemblyPath)));
            if (!string.Equals(actual, manifest.Sha256.Replace(" ", string.Empty), StringComparison.OrdinalIgnoreCase))
                return "El hash SHA-256 de la DLL no coincide con el manifiesto.";
        }

        if (!string.IsNullOrWhiteSpace(manifest.SigningCertificateThumbprint))
        {
            try
            {
#pragma warning disable SYSLIB0057 // Authenticode se lee desde el ejecutable firmado; no existe API de reemplazo equivalente.
                var certificate = X509Certificate.CreateFromSignedFile(assemblyPath);
#pragma warning restore SYSLIB0057
                var actual = certificate.GetCertHashString();
                if (!string.Equals(actual, manifest.SigningCertificateThumbprint.Replace(" ", string.Empty), StringComparison.OrdinalIgnoreCase))
                    return "El certificado de firma no coincide con el manifiesto.";
            }
            catch (CryptographicException)
            {
                return "La DLL no contiene una firma Authenticode verificable.";
            }
        }

        return null;
    }

    public static string SignatureWarning(PluginManifest manifest) =>
        string.IsNullOrWhiteSpace(manifest.Sha256) && string.IsNullOrWhiteSpace(manifest.SigningCertificateThumbprint)
            ? "Complemento sin hash ni firma declarados; revise su procedencia."
            : string.Empty;

    public static Version Normalize(Version version) => new(
        version.Major,
        Math.Max(0, version.Minor),
        Math.Max(0, version.Build),
        Math.Max(0, version.Revision));
}
