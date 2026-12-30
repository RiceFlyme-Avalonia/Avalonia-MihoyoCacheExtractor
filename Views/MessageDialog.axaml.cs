using System.Text;
using Avalonia.Controls;
using Avalonia.Media;

namespace MihoyoCacheExtractor.Views;

public enum MessageKind
{
    Info,
    Warning,
    Error
}

public partial class MessageDialog : Window
{
    public MessageDialog()
    {
        InitializeComponent();
    }

    public static async Task ShowAsync(Window owner, string title, string message, MessageKind kind = MessageKind.Info)
    {
        // 无头自检：不显示模态窗口，把弹窗内容落盘后立即返回，避免自动化被“确定”按钮阻塞。
        if (ShotOptions.Headless)
        {
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "uicheck_dialogs.txt");
                string block = $"[{kind}] {title}{Environment.NewLine}{message}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
                File.AppendAllText(path, block, new UTF8Encoding(true));
            }
            catch { /* 自检落盘失败不影响主流程 */ }
            await Task.CompletedTask;
            return;
        }

        var dlg = new MessageDialog
        {
            Title = title
        };
        dlg.txtMessage.Text = message;

        (string glyph, IBrush bg) = kind switch
        {
            MessageKind.Error => ("!", new SolidColorBrush(Color.FromRgb(220, 38, 38))),
            MessageKind.Warning => ("!", new SolidColorBrush(Color.FromRgb(217, 119, 6))),
            _ => ("i", new SolidColorBrush(Color.FromRgb(37, 99, 235)))
        };
        dlg.iconText.Text = glyph;
        dlg.iconCircle.Background = bg;

        await dlg.ShowDialog(owner);
    }

    private void OnOk(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close();
}
