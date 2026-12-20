using System.Windows;
using System.Windows.Input;

namespace MomoView;

/// <summary>窗口内居中确认对话框（CenterOwner）：首次启动询问
/// 默认打开方式用，不跑到屏幕角落。Esc = 否，Enter = 是。</summary>
public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message,
        string yesText = "是", string noText = "否")
    {
        InitializeComponent();
        TitleText.Text = title;
        MessageText.Text = message;
        YesButton.Content = yesText;
        NoButton.Content = noText;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; }
            else if (e.Key == Key.Enter) { DialogResult = true; e.Handled = true; }
        };
    }

    private void Yes_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void No_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
