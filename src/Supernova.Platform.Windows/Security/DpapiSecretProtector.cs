using System.Security.Cryptography;
using System.Text;
using Supernova.Core.Security;

namespace Supernova.Platform.Windows.Security;

/// <summary>使用 DPAPI（CurrentUser）加密小段机密：绑定本机 + 当前 Windows 用户。</summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    /// <summary>附加熵，避免同机其它应用解出本机密。等于产品标识串。</summary>
    private static readonly byte[] _entropy = Encoding.UTF8.GetBytes("Supernova.Lock/v1");

    public byte[] Protect(byte[] plaintext, byte[]? entropy = null)
        => ProtectedData.Protect(plaintext, entropy ?? _entropy, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] protectedData, byte[]? entropy = null)
        => ProtectedData.Unprotect(protectedData, entropy ?? _entropy, DataProtectionScope.CurrentUser);
}
