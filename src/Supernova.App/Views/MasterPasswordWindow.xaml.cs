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

        bool changing = Action == "set" && MasterPasswordService.IsEnabled(_ledger);
        CodeLabel.Text = changing ? "当前主密码" : "应急恢复码";
        CodeBox.Clear();
        PasswordBox.Clear();
        ConfirmBox.Clear();
        CodeLabel.Visibility = CodeBox.Visibility = isReset || changing ? Visibility.Visible : Visibility.Collapsed;
        PasswordBox.IsEnabled = true;
        ConfirmBox.IsEnabled = !isRemove;
        ConfirmLabel.Visibility = ConfirmBox.Visibility = isRemove ? Visibility.Collapsed :
            isReset ? Visibility.Visible : Visibility.Visible;
        PasswordLabel.Text = isRemove ? "输入主密码以确认关闭" : "主密码";

        HintText.Text = isRemove
            ? "仍有使用主密码的项目时不能关闭。请先解除这些项目的保护。"
            : isReset
                ? "输入应急恢复码与新主密码。重设成功后旧恢复码立即作废，请保存新恢复码。"
                : "设置后将生成应急恢复码；忘记主密码时凭它重设。恢复码只显示这一次。";
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        try
        {
            var affected = _ledger.Items.Where(i => i.PasswordSource == PasswordSource.Master)
                .Select(i => i.OriginalPath).ToList();
            if (Action == "remove" && affected.Count != 0)
                throw new InvalidOperationException("请先解除以下项目的保护：\n" + string.Join("\n", affected));
            if (Action == "remove")
            {
                if (!_service.Verify(_ledger, PasswordBox.Password))
                {
                    MessageBox.Show(this, "主密码错误，未做任何改动。", "Supernova Lock", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (MessageBox.Show(this, "确认关闭主密码并作废当前恢复码？",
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

                bool changing = MasterPasswordService.IsEnabled(_ledger);
                if (changing && MessageBox.Show(this,
                    "此操作会作废旧密码及恢复码。确认更改？\n受影响的项目：\n" + string.Join("\n", affected),
                    "确认修改", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                var result = Action == "reset"
                    ? _service.ResetWithRecoveryCode(_ledger, CodeBox.Password.Trim(), PasswordBox.Password)
                    : changing ? _service.Change(_ledger, CodeBox.Password, PasswordBox.Password)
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
