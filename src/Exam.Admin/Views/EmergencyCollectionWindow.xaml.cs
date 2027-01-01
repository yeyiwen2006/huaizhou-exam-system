using System.Windows;
using Exam.Admin.Services;

namespace Exam.Admin.Views;

internal sealed record BackupLine(string Name, string Admission, string Device, string Count, string Source,
    string Saved, string State);

public partial class EmergencyCollectionWindow : Window
{
    internal Func<string,Task>? SaveAsync { get; set; }
    internal Func<string, string[], string, Task<string>>? SaveScoresAsync { get; set; }
    private TemporaryScoresWindow? _scores;
    private bool _exporting;
    public EmergencyCollectionWindow()
    {
        InitializeComponent();
        Present("正在读取本机备份…", "", []);
    }

    internal void Present(string status, string counts, IReadOnlyList<BackupLine> lines, string warning = "",
        bool showTemporary = false, string? comparison = null)
    {
        Counts.Text = counts.Length == 0 ? status : $"{counts}　{status}";
        Warning.Text = warning;
        Warning.Visibility = warning.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Temporary.Visibility = showTemporary ? Visibility.Visible : Visibility.Collapsed;
        if (!showTemporary) _scores?.DisableExport();
        Comparison.Text = comparison ?? "";
        Comparison.Visibility = string.IsNullOrEmpty(comparison) ? Visibility.Collapsed : Visibility.Visible;
        if (Candidates.ItemsSource is not IReadOnlyList<BackupLine> old || !old.SequenceEqual(lines))
            Candidates.ItemsSource = lines;
        Export.IsEnabled = !_exporting && lines.Count > 0;
    }

    private void TemporaryClick(object sender, RoutedEventArgs e)
    {
        if (SaveScoresAsync is null || !Temporary.IsVisible || _scores is not null) return;
        _scores = new TemporaryScoresWindow { Owner = this, SaveAsync = SaveScoresAsync };
        try { _scores.ShowDialog(); }
        finally { _scores = null; }
    }

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (SaveAsync is null || _exporting) return;
        var path = new FileDialogService().SaveExcelFile($"考生答案-{DateTime.Now:yyyyMMdd-HHmmss}.xlsx");
        if (path is null) return;
        _exporting = true;
        Export.IsEnabled = false;
        try { await SaveAsync(path); Note.Text = $"答案已保存到 {path}"; }
        catch (Exception) { Note.Text = "导出失败，请检查保存目录和文件占用情况。本机备份仍保留。"; }
        finally { _exporting = false; Export.IsEnabled = true; }
    }
}
