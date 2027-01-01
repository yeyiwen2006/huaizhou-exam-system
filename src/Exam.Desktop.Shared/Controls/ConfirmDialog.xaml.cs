using System.Windows;
using System.Windows.Controls;

namespace Exam.Desktop.Shared.Controls;

/// <summary>
/// 统一确认弹窗。ShowAsync 返回用户是否确认。
/// IsDanger=true 时确认按钮使用红色（提交答卷 / 退出系统等）。
/// </summary>
public partial class ConfirmDialog : Window
{
    private TaskCompletionSource<bool> _tcs = new();

    public ConfirmDialog()
    {
        if (Application.Current is null) Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri("pack://application:,,,/Exam.Desktop.Shared;component/Themes/Theme.xaml") });
        InitializeComponent();
        Closed += (_, _) => _tcs.TrySetResult(false);
    }

    public static Task<bool> ShowAsync(
        Window owner,
        string title,
        object body,
        string confirmText = "确定",
        string? cancelText = "取消",
        bool isDanger = false,
        bool defaultToCancel = false) =>
        Create(owner, title, body, confirmText, cancelText, isDanger, defaultToCancel).ShowDialogAsync();

    /// <summary>只提示手动操作的失败。已有窗口时保留页内提示，不排队，也不等待用户关闭。</summary>
    public static void ShowNotice(Window owner, string title, string message, bool centerTitle = false)
    {
        if (!owner.IsVisible || !owner.IsEnabled || owner.OwnedWindows.OfType<Window>().Any(w => w.IsVisible)) return;
        var dialog = Create(owner, title, message, "确定", null, false, false);
        if (centerTitle) dialog.TitleText.TextAlignment = TextAlignment.Center;
        dialog.ConfirmButton.IsDefault = true;
        dialog.Show();
    }

    private static ConfirmDialog Create(Window owner, string title, object body, string confirmText,
        string? cancelText, bool isDanger, bool defaultToCancel)
    {
        var dialog = new ConfirmDialog
        {
            Owner = owner,
            Title = title,
            MaxHeight = SystemParameters.WorkArea.Height * .9,
        };
        dialog.TitleText.Text = title;
        dialog.BodyHost.Content = body is string s
            ? new TextBlock
            {
                Text = s,
                TextWrapping = TextWrapping.Wrap,
                FontSize = (double)dialog.FindResource("Font.Size.Body.Large"),
                LineHeight = 23,
                Foreground = (System.Windows.Media.Brush)dialog.FindResource("Brush.Text.Primary"),
            }
            : body;
        dialog.ConfirmButton.Content = confirmText;
        dialog.CancelButton.Content = cancelText;
        if (defaultToCancel && !string.IsNullOrWhiteSpace(cancelText))
        {
            dialog.CancelButton.IsCancel = true;
            dialog.CancelButton.IsDefault = true;
            System.Windows.Input.FocusManager.SetFocusedElement(dialog, dialog.CancelButton);
        }
        if (string.IsNullOrWhiteSpace(cancelText))
        {
            dialog.CancelButton.Visibility = Visibility.Collapsed;
            dialog.ActionsPanel.HorizontalAlignment = HorizontalAlignment.Center;
            dialog.ConfirmButton.Margin = new Thickness(0);
        }
        if (isDanger)
        {
            dialog.ConfirmButton.Style = (Style)dialog.FindResource("Btn.Danger");
        }

        return dialog;
    }

    private Task<bool> ShowDialogAsync()
    {
        var result = _tcs.Task;
        ShowDialog();
        return result;
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        _tcs.TrySetResult(true);
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _tcs.TrySetResult(false);
        Close();
    }
}
