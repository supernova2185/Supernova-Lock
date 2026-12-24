using System.Windows;

namespace Supernova.App.Views;

/// <summary>双击 <c>.snvault</c> 触发器时弹出的本软件密码框（F5）。</summary>
public partial class PasswordPromptWindow
{
    public PasswordPromptWindow(string message)
    {
        InitializeComponent();
        MessageText.Text = message;
    }

    public string Password => PasswordBox.Password;

    private void OnOk(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
