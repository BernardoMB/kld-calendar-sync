using System.Security.Cryptography;
using System.Text;

namespace KldSync.Core.Security;

/// <summary>DPAPI, LocalMachine scope + app-specific entropy, so both the service (SYSTEM) and the tray (user) can read.</summary>
public static class SecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("KldCalendarSync/2026/7c1f2e8a-secret-entropy");

    public static byte[] Protect(string plain) =>
        ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.LocalMachine);

    public static string Unprotect(byte[] cipher) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.LocalMachine));

    public static void WriteFile(string path, string plain)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, Protect(plain));
        File.Move(tmp, path, overwrite: true);
    }

    public static string? ReadFile(string path)
    {
        if (!File.Exists(path)) return null;
        try { return Unprotect(File.ReadAllBytes(path)); }
        catch (CryptographicException) { return null; }
    }
}
