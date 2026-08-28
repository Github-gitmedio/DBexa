using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using DBPilot.Application.AI;

namespace DBPilot.Infrastructure.Security;

/// <summary>
/// Encrypts connection passwords at rest using the Windows Data Protection API,
/// scoped to the current user, so plain-text credentials never touch disk.
/// </summary>
[SupportedOSPlatform("windows")]
public class DataProtectionService : ISecretProtectionService
{
    // Se conserva la entropía histórica para poder descifrar conexiones migradas desde DBPilot.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DBPilot.ConnectionPassword");

    public byte[] Protect(string plainText) =>
        ProtectedData.Protect(Encoding.UTF8.GetBytes(plainText), Entropy, DataProtectionScope.CurrentUser);

    public string Unprotect(byte[] cipherText) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(cipherText, Entropy, DataProtectionScope.CurrentUser));
}
