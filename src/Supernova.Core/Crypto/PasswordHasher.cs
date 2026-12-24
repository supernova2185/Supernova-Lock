using System.Security.Cryptography;

namespace Supernova.Core.Crypto;

/// <summary>口令派生与校验：PBKDF2-HMAC-SHA256。</summary>
public static class PasswordHasher
{
    /// <summary>迭代次数。弱防护定位下取安全性与响应速度的平衡。</summary>
    public const int Iterations = 210_000;

    public const int DefaultSaltSize = 32;

    public const int DefaultKeySize = 32;

    public static byte[] CreateSalt(int size = DefaultSaltSize) => RandomNumberGenerator.GetBytes(size);

    public static byte[] Derive(string password, byte[] salt, int iterations = Iterations, int keySize = DefaultKeySize)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(salt);
        using var pbkdf2 = new Rfc2898DeriveBytes(password, salt, iterations, HashAlgorithmName.SHA256);
        return pbkdf2.GetBytes(keySize);
    }

    /// <summary>校验口令，使用定长时间比较避免计时侧信道。</summary>
    public static bool Verify(string password, byte[] salt, byte[] expected, int iterations = Iterations)
    {
        var actual = Derive(password, salt, iterations, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static string ToBase64(byte[] data) => Convert.ToBase64String(data);

    public static byte[] FromBase64(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return Convert.FromBase64String(text);
    }
}
