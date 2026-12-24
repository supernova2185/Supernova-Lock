using System.Security.Cryptography;
using System.Text;

namespace Supernova.Core.Crypto;

/// <summary>应急恢复码：忘记主密码时的兜底手段（防呆要求 N4）。</summary>
public static class RecoveryCode
{
    // 去掉易混淆字符 I / L / O / U / 0 / 1
    private const string Alphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";

    private const int ByteLength = 12;

    /// <summary>生成形如 XXXX-XXXX-XXXX 的恢复码。</summary>
    public static string Generate()
    {
        var bytes = RandomNumberGenerator.GetBytes(ByteLength);
        // 前 12 个字节各取一个字符，不足部分对 16 取余；仅用于兜底用途，非密钥材料
        var sb = new StringBuilder(14);
        for (var i = 0; i < 12; i++)
        {
            if (i > 0 && i % 4 == 0)
            {
                sb.Append('-');
            }

            sb.Append(Alphabet[bytes[i] % Alphabet.Length]);
        }

        return sb.ToString();
    }

    /// <summary>归一化：去分隔符、去空白、转大写，便于用户手抄后容错。</summary>
    public static string Normalize(string code)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return new string(code.Where(c => c is not ('-' or ' ')).ToArray()).ToUpperInvariant();
    }

    public static bool LooksValid(string code)
    {
        var normalized = Normalize(code);
        return normalized.Length == 12 && normalized.All(Alphabet.Contains);
    }
}
