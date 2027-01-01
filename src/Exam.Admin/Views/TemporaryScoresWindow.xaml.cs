using System.IO;
using System.Windows;
using Exam.Admin.Services;
using Microsoft.Win32;

namespace Exam.Admin.Views;

public partial class TemporaryScoresWindow : Window
{
    internal Func<string, string[], string, Task<string>>? SaveAsync { get; init; }
    private string[] _copies = [];
    private bool _available = true;

    public TemporaryScoresWindow() => InitializeComponent();

    public void DisableExport()
    {
        _available = false;
        Export.IsEnabled = false;
        Hint.Text = "本场考试的状态已变化，请关闭窗口后查看最新状态。";
    }

    private void SelectRulesClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择本场考试的计分文件", Filter = "计分文件 (*.examscore)|*.examscore" };
        if (dialog.ShowDialog(this) != true) return;
        Rules.Text = dialog.FileName;
        Rules.ToolTip = dialog.FileName;
        Rules.ScrollToEnd();
        Export.IsEnabled = _available;
    }

    private void SelectCopiesClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择其他考务端导出的全场答案表", Multiselect = true,
            InitialDirectory = Environment.GetEnvironmentVariable("EXAM_LOCAL_EXPORT_DIRECTORY") ?? "",
            Filter = "全场答案表 (*.xlsx)|*.xlsx" };
        if (dialog.ShowDialog(this) == true) SetCopies(dialog.FileNames);
    }

    private void ClearClick(object sender, RoutedEventArgs e) => SetCopies([]);

    internal void SetCopies(string[] paths)
    {
        _copies = paths;
        Copies.Text = paths.Length switch { 0 => "", 1 => Path.GetFileName(paths[0]), _ => $"已选择 {paths.Length} 份全场答案表" };
        Copies.ToolTip = paths.Length == 0 ? null : string.Join(Environment.NewLine, paths);
        Clear.Visibility = paths.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (!_available || SaveAsync is null || Rules.Text.Length == 0) return;
        var target = new FileDialogService().SaveExcelFile($"临时成绩-{DateTime.Now:yyyyMMdd-HHmmss}.xlsx");
        if (target is null || !_available) return;
        if (_copies.Contains(target, StringComparer.OrdinalIgnoreCase))
        {
            ShowError("请选择其他文件名，避免覆盖原始答案备份。");
            return;
        }
        Error.Visibility = Visibility.Collapsed;
        Export.IsEnabled = SelectRules.IsEnabled = SelectCopies.IsEnabled = Clear.IsEnabled = Cancel.IsEnabled = false;
        try
        {
            var result = await SaveAsync(Rules.Text, _copies, target);
            if (IsVisible)
            {
                Hint.Text = result;
                Cancel.Content = "关闭";
                Export.Visibility = Visibility.Collapsed;
            }
        }
        catch (InvalidDataException error) { ShowError(error.Message); }
        catch (Exception) { ShowError("导出失败，请检查文件内容、保存位置和文件占用情况。"); }
        finally
        {
            Cancel.IsEnabled = true;
            Export.IsEnabled = SelectRules.IsEnabled = SelectCopies.IsEnabled = Clear.IsEnabled =
                _available && Export.Visibility == Visibility.Visible;
        }
    }

    private void ShowError(string error)
    {
        Error.Text = error;
        Error.Visibility = Visibility.Visible;
    }
}
