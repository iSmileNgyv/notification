using System.Security.Cryptography;
using System.Text;
using Notifications.Core;

namespace Notifications.Host.Features.Admin;

internal sealed record StoredAccountConfig(string? Username, string? Address, bool Polling, string? Session,
    Dictionary<string, string> Credentials);

internal sealed class AccountCipher
{
    private const string Prefix = "v1:";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[]? key;

    public AccountCipher(IConfiguration configuration)
    {
        var raw = configuration["Notifications:EncryptionKey"];
        if (string.IsNullOrEmpty(raw))
        {
            key = null;
            return;
        }
        if (raw.Length < 32)
            throw new InvalidOperationException("Set Notifications:EncryptionKey (at least 32 characters).");
        key = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
    }

    public bool IsConfigured => key is not null;

    public string Encrypt(StoredAccountConfig value)
    {
        var activeKey = RequireKey();
        var plain = Encoding.UTF8.GetBytes(Wire.Write(value));
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(activeKey, TagSize);
        aes.Encrypt(nonce, plain, cipher, tag);
        var combined = new byte[NonceSize + TagSize + cipher.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, combined, NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, combined, NonceSize + TagSize, cipher.Length);
        return Prefix + Convert.ToBase64String(combined);
    }

    public StoredAccountConfig Decrypt(string protectedValue)
    {
        var activeKey = RequireKey();
        if (!protectedValue.StartsWith(Prefix, StringComparison.Ordinal))
            throw new CryptographicException("Unsupported ciphertext format.");
        var combined = Convert.FromBase64String(protectedValue[Prefix.Length..]);
        if (combined.Length < NonceSize + TagSize)
            throw new CryptographicException("Invalid ciphertext length.");
        var nonce = combined.AsSpan(0, NonceSize);
        var tag = combined.AsSpan(NonceSize, TagSize);
        var cipher = combined.AsSpan(NonceSize + TagSize);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(activeKey, TagSize);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Wire.Read<StoredAccountConfig>(Encoding.UTF8.GetString(plain));
    }

    private byte[] RequireKey() =>
        key ?? throw new InvalidOperationException("Set Notifications:EncryptionKey (at least 32 characters).");
}
