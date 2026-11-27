using System.Security.Cryptography;

namespace TeamsFast.Platform;

/// <summary>
/// Stores the per-account cache encryption key wrapped with Windows DPAPI (CurrentUser scope),
/// so only the same Windows user on the same machine can decrypt the local cache.
/// </summary>
public static class DpapiKeyStore
{
    private static readonly byte[] Entropy = "TeamsFast.CacheKey.v1"u8.ToArray();

    public static byte[] GetOrCreateKey(string keyFilePath)
    {
        if (File.Exists(keyFilePath))
        {
            try
            {
                var wrapped = File.ReadAllBytes(keyFilePath);
                var key = ProtectedData.Unprotect(wrapped, Entropy, DataProtectionScope.CurrentUser);
                if (key.Length == 32)
                {
                    return key;
                }
            }
            catch (CryptographicException)
            {
                // Profile changed or file corrupted: generate a new key. Old cache becomes unreadable and is re-synced.
            }
        }

        var fresh = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(Path.GetDirectoryName(keyFilePath)!);
        var tmp = keyFilePath + ".tmp";
        File.WriteAllBytes(tmp, ProtectedData.Protect(fresh, Entropy, DataProtectionScope.CurrentUser));
        File.Move(tmp, keyFilePath, overwrite: true);
        return fresh;
    }
}
