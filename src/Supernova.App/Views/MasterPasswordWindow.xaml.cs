using System.Windows;
using System.Windows.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using Supernova.Core.Models;
using Supernova.Core.Security;
using Supernova.Core.Stores;
using Supernova.Platform.Windows;

namespace Supernova.App.Views;

/// <summary>主密码设置、恢复码重设与关闭。恢复码仅在设置成功后一次性明文展示。</summary>
public partial class MasterPasswordWindow
{
    private readonly MasterPasswordService _service;

    private readonly Ledger _ledger;

    public MasterPasswordWindow()
    {
        InitializeComponent();
        var store = new LedgerStore(SupernovaPaths.DataDirectory);
        _service = new MasterPasswordService(store);
        _ledger = store.Load().Ledger;

        ActionCombo.SelectionChanged += (_, _) => UpdateFields();
        ActionCombo.SelectedIndex = MasterPasswordService.IsEnabled(_ledger) ? 1 : 0;
        UpdateFields();
    }

    private string Action => (ActionCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "set";

    private void UpdateFields()
    {
        var isReset = Action == "reset";
        var isRemove = Action == "remove";

        CodeLabel.Visibility = CodeBox.Visibility = isReset ? Visibility.Visible : Visibility.Collapsed;
        PasswordBox.IsEnabled = ConfirmBox.IsEnabled = !isRemove;
        ConfirmLabel.Visibility = ConfirmBox.Visibility = isRemove ? Visibility.Collapsed :
            isReset ? Visibility.Visible : Visibility.Visible;
        PasswordLabel.Text = isRemove ? "输入主密码以确认关闭" : "主密码";

        HintText.Text = isRemove
            ? "关闭后，使用主密码的条目将无法凭密码打开；数据仍可用命令行工具直接还原，不会丢失。"
            : isReset
                ? "输入应急恢复码与新主密码。重设成功后旧恢复码立即作废，请保存新恢复码。"
                : "设置后将生成应急恢复码；忘记主密码时凭它重设。恢复码只显示这一次。";
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Action == "remove")
            {
                if (!_service.Verify(_ledger, PasswordBox.Password))
                {
                    MessageBox.Show(this, "主密码错误，未做任何改动。", "Supernova Lock", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (MessageBox.Show(this, "确认关闭主密码？使用主密码的条目将无法凭密码打开（数据不会丢失）。",
                        "Supernova Lock — 二次确认", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    return;
                }

                _service.Remove(_ledger);
                MessageBox.Show(this, "主密码已关闭。", "Supernova Lock", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                if (PasswordBox.Password != ConfirmBox.Password)
                {
                    MessageBox.Show(this, "两次输入的主密码不一致。", "Supernova Lock", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var result = Action == "reset"
                    ? _service.ResetWithRecoveryCode(_ledger, CodeBox.Text.Trim(), PasswordBox.Password)
                    : _service.Set(_ledger, PasswordBox.Password);

                MessageBox.Show(this,
                    $"应急恢复码：{result.RecoveryCode}\n\n请立即手抄或截图保存到安全位置！\n本窗口关闭后不再显示，忘记主密码时只能凭它重设。",
                    "请务必保存应急恢复码", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Supernova Lock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
