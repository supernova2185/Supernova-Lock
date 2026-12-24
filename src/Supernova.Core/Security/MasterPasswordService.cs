using Supernova.Core.Crypto;
using Supernova.Core.Models;
using Supernova.Core.Stores;

namespace Supernova.Core.Security;

/// <summary>
/// 主密码与应急恢复码的配置与校验（F5 / 防呆 N4）。
/// 账本中只保存 PBKDF2 校验值，不保存任何明文密码；恢复码同样只存校验值。
/// </summary>
public sealed class MasterPasswordService
{
    /// <summary>弱防护定位下的最小口令长度。</summary>
    public const int MinPasswordLength = 4;

    private readonly LedgerStore _store;

    public MasterPasswordService(LedgerStore store)
    {
        _store = store;
    }

    /// <summary>是否已启用主密码（按传入账本判断，避免重复读盘）。</summary>
    public static bool IsEnabled(Ledger ledger) =>
        ledger.Master.Enabled
        && !string.IsNullOrWhiteSpace(ledger.Master.Salt)
        && !string.IsNullOrWhiteSpace(ledger.Master.Verifier);

    /// <summary>设置主密码并生成应急恢复码；恢复码仅在此处一次性明文返回给界面展示。</summary>
    public MasterSetupResult Set(Ledger ledger, string password)
    {
        if (IsEnabled(ledger)) throw new InvalidOperationException("请先验证当前主密码或使用恢复码");
        return Replace(ledger, password);
    }

    /// <summary>使用原密码确认变更并轮换恢复码。</summary>
    public MasterSetupResult Change(Ledger ledger, string current, string password)
    {
        if (!Verify(ledger, current)) throw new InvalidOperationException("当前主密码错误");
        return Replace(ledger, password);
    }

    private MasterSetupResult Replace(Ledger ledger, string password)
    {
        ValidatePassword(password);

        var salt = PasswordHasher.CreateSalt();
        var verifier = PasswordHasher.Derive(password, salt);
        var recoveryCode = RecoveryCode.Generate();
        var recoverySalt = PasswordHasher.CreateSalt();
        var recoveryVerifier = PasswordHasher.Derive(RecoveryCode.Normalize(recoveryCode), recoverySalt);

        ledger.Master = new Ledger.MasterConfig
        {
            Enabled = true,
            Salt = PasswordHasher.ToBase64(salt),
            Verifier = PasswordHasher.ToBase64(verifier),
            RecoverySalt = PasswordHasher.ToBase64(recoverySalt),
            RecoveryVerifier = PasswordHasher.ToBase64(recoveryVerifier),
        };
        _store.Save(ledger);
        return new MasterSetupResult(recoveryCode);
    }

    /// <summary>校验主密码。未配置或口令为空一律返回 false。</summary>
    public bool Verify(Ledger ledger, string password)
    {
        var master = ledger.Master;
        if (!IsEnabled(ledger) || string.IsNullOrWhiteSpace(password))
        {
            return false;
        }

        return Matches(password, master.Salt, master.Verifier);
    }

    /// <summary>校验应急恢复码（自动归一化手抄格式）。</summary>
    public bool VerifyRecoveryCode(Ledger ledger, string code)
    {
        var master = ledger.Master;
        if (!IsEnabled(ledger)
            || string.IsNullOrWhiteSpace(code)
            || !RecoveryCode.LooksValid(code)
            || string.IsNullOrWhiteSpace(master.RecoverySalt)
            || string.IsNullOrWhiteSpace(master.RecoveryVerifier))
        {
            return false;
        }

        return Matches(RecoveryCode.Normalize(code), master.RecoverySalt, master.RecoveryVerifier);
    }

    /// <summary>用应急恢复码重设主密码；成功后生成新的恢复码并作废旧码。</summary>
    public MasterSetupResult ResetWithRecoveryCode(Ledger ledger, string code, string newPassword)
    {
        if (!VerifyRecoveryCode(ledger, code))
        {
            throw new InvalidOperationException("恢复码错误或尚未配置恢复码");
        }

        return Replace(ledger, newPassword);
    }

    /// <summary>关闭主密码（清空全部派生值；不影响已有的独立密码条目）。</summary>
    public void Remove(Ledger ledger)
    {
        if (ledger.Items.Any(i => i.PasswordSource == PasswordSource.Master))
            throw new InvalidOperationException("仍有使用主密码的项目，请先解除这些项目的保护。");
        ledger.Master = new Ledger.MasterConfig();
        _store.Save(ledger);
    }

    private static bool Matches(string password, string? saltText, string? verifierText)
    {
        try
        {
            return PasswordHasher.Verify(
                password,
                PasswordHasher.FromBase64(saltText!),
                PasswordHasher.FromBase64(verifierText!));
        }
        catch (FormatException)
        {
            // 账本字段被手工改坏：视为校验失败，绝不因此放行
            return false;
        }
    }

    private static void ValidatePassword(string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        if (password.Length < MinPasswordLength)
        {
            throw new ArgumentException($"密码至少 {MinPasswordLength} 个字符", nameof(password));
        }
    }
}

/// <summary>主密码设置结果：仅含需要立即展示给用户的恢复码。</summary>
public sealed record MasterSetupResult(string RecoveryCode);
