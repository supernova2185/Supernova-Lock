namespace Supernova.Core.Security;

/// <summary>
/// 机密（如条目独立密码）保护抽象。Windows 实现见 <c>Supernova.Platform.Windows</c> 的 DPAPI 实现。
/// 定义在 Core 层是为了让账本逻辑不依赖具体平台能力。
/// </summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] plaintext, byte[]? entropy = null);

    byte[] Unprotect(byte[] protectedData, byte[]? entropy = null);
}
