using System.Windows;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using Supernova.Core.Models;

namespace Supernova.App.Views;

/// <summary>拖放时选择「主密码 / 独立密码」并录入独立密码。</summary>
public partial class PasswordSetupWindow
{
    public PasswordSetupWindow(bool masterEnabled)
    {
        InitializeComponent();
        MasterRadio.IsEnabled = masterEnabled;
        if (!masterEnabled)
        {
            IndependentRadio.IsChecked = true;
        }

        MasterRadio.Checked += (_, _) => UpdateInputs();
        IndependentRadio.Checked += (_, _) => UpdateInputs();
        UpdateInputs();
    }

    public PasswordSource Source =>
        MasterRadio.IsChecked == true ? PasswordSource.Master : PasswordSource.Independent;

    public string Password => PasswordBox.Password;

    private void UpdateInputs()
    {
        var independent = IndependentRadio.IsChecked == true;
        PasswordBox.IsEnabled = independent;
        ConfirmBox.IsEnabled = independent;
        HintText.Text = independent
            ? "独立密码经 DPAPI 加密后保存在本机账本中；忘记密码仍可用命令行工具直接还原数据。"
            : "复用已设置的主密码；若忘记可用应急恢复码重设。";
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (Source == PasswordSource.Independent)
        {
            if (string.IsNullOrWhiteSpace(PasswordBox.Password))
            {
                MessageBox.Show(this, "请输入独立密码。", "Supernova Lock", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (PasswordBox.Password != ConfirmBox.Password)
            {
                MessageBox.Show(this, "两次输入的密码不一致。", "Supernova Lock", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
