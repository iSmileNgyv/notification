using System.Security.Cryptography;

namespace Notifications.Core;

/// <summary>Generates prefixed ULID identifiers such as <c>ten_01J...</c>.</summary>
public interface IPrefixedIdGenerator
{
    string Create(string prefix);
}

/// <summary>ULID (48-bit timestamp + 80-bit randomness, Crockford base32) with a type prefix.</summary>
public sealed class PrefixedIdGenerator(TimeProvider clock) : IPrefixedIdGenerator
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int UlidLength = 26;

    public string Create(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        Span<byte> bytes = stackalloc byte[16];
        var millis = clock.GetUtcNow().ToUnixTimeMilliseconds();
        for (var i = 5; i >= 0; i--)
        {
            bytes[i] = (byte)(millis & 0xFF);
            millis >>= 8;
        }

        RandomNumberGenerator.Fill(bytes[6..]);

        // 128 bits -> 26 base32 characters (the first one carries only 3 bits).
        Span<char> chars = stackalloc char[UlidLength];
        var value = new System.Numerics.BigInteger(bytes, isUnsigned: true, isBigEndian: true);
        for (var i = UlidLength - 1; i >= 0; i--)
        {
            chars[i] = Alphabet[(int)(value & 31)];
            value >>= 5;
        }

        return string.Concat(prefix, "_", chars);
    }
}
