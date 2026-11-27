using System.Security.Cryptography;
using TeamsFast.Core.Abstractions;

namespace TeamsFast.Storage;

/// <summary>
/// AES-256-GCM protection for cached rows. Layout: version(1) | nonce(12) | tag(16) | ciphertext.
/// The key is supplied by the platform layer (DPAPI-wrapped on Windows) and never written in plaintext.
/// </summary>
public sealed class AesGcmCacheProtector : ICacheProtector, IDisposable
{
    private const byte Version = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly AesGcm _aes;

    public AesGcmCacheProtector(ReadOnlySpan<byte> key)
    {
        if (key.Length != 32)
        {
            throw new ArgumentException("Key must be 256 bits.", nameof(key));
        }

        _aes = new AesGcm(key, TagSize);
    }

    public static byte[] GenerateKey() => RandomNumberGenerator.GetBytes(32);

    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[1 + NonceSize + TagSize + plaintext.Length];
        output[0] = Version;
        var nonce = output.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        _aes.Encrypt(nonce, plaintext, output.AsSpan(1 + NonceSize + TagSize), output.AsSpan(1 + NonceSize, TagSize));
        return output;
    }

    public byte[] Unprotect(ReadOnlySpan<byte> protectedData)
    {
        if (protectedData.Length < 1 + NonceSize + TagSize || protectedData[0] != Version)
        {
            throw new CryptographicException("Unsupported cache payload.");
        }

        var plaintext = new byte[protectedData.Length - 1 - NonceSize - TagSize];
        _aes.Decrypt(
            protectedData.Slice(1, NonceSize),
            protectedData[(1 + NonceSize + TagSize)..],
            protectedData.Slice(1 + NonceSize, TagSize),
            plaintext);
        return plaintext;
    }

    public void Dispose() => _aes.Dispose();
}
