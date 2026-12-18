using System.Collections.ObjectModel;
using System.Net;
using System.Windows;
using Exam.Admin.Infrastructure;
using Exam.Admin.Services;
using Exam.Contracts.Administration;
using Exam.Contracts.Common;

namespace Exam.Admin.ViewModels;

public sealed class RosterViewModel : BindableBase, IDisposable
{
    private readonly RosterWorkbookService _workbooks;
    private readonly IFileDialogService _dialogs;
    private readonly AdminApiClient? _api;
    private readonly Func<string, Task<bool>> _confirmDelete;
    private string _name = string.Empty, _classText = string.Empty, _admissionNo = string.Empty;
    private string _status = "请选择一场考试，读取服务器名册。";
    private string _examId = string.Empty;
    private long _context;
    private bool _busy, _disposed;
    private CandidateRosterSnapshot? _snapshot;
    private RosterPreview? _pendingPreview;
    private RosterEntryDraft? _selectedEntry;

    // Without an API the component can inspect an Excel file, but never claims that a roster was saved.
    public RosterViewModel(RosterWorkbookService workbooks, IFileDialogService dialogs,
        AdminApiClient? api = null, Func<string, bool>? confirmDelete = null)
    {
        _workbooks = workbooks;
        _dialogs = dialogs;
        _api = api;
        _confirmDelete = confirmDelete is null
            ? message => Exam.Desktop.Shared.Controls.ConfirmDialog.ShowAsync(
                System.Windows.Application.Current.MainWindow, "删除考生", message, "是", "否", isDanger: true, defaultToCancel: true)
            : message => Task.FromResult(confirmDelete(message));
        AddManualCommand = new AsyncRelayCommand(AddManualAsync, () => CanEdit);
        UpdateSelectedCommand = new AsyncRelayCommand(UpdateSelectedAsync, () => CanEdit && SelectedEntry is not null);
        DeleteSelectedCommand = new AsyncRelayCommand(DeleteSelectedAsync, () => CanEdit && SelectedEntry is not null);
        RefreshCommand = new AsyncRelayCommand(() => OpenAsync(_examId),
            () => !_busy && _api?.IsConfigured == true && !string.IsNullOrEmpty(_examId));
        CreateTemplateCommand = new RelayCommand(CreateTemplate);
        ImportPreviewCommand = new RelayCommand(ImportPreview, () => !_busy && (_api is null || CanEdit));
        ConfirmImportCommand = new AsyncRelayCommand(ConfirmImportAsync,
            () => CanEdit && _pendingPreview is { HasErrors: false, NewCount: > 0 });
        Entries.CollectionChanged += (_, _) => InvalidatePreview();
        if (_api is not null) _api.ConfigurationChanged += OnConnectionChanged;
    }

    public ObservableCollection<RosterEntryDraft> Entries { get; } = [];
    public ObservableCollection<RosterPreviewRow> PreviewRows { get; } = [];
    public string ExamId => _examId;
    public long? LoadedVersion => _snapshot?.Version;
    public bool CanEdit => !_disposed && !_busy && _api?.IsConfigured == true &&
        _snapshot is not null && StringComparer.Ordinal.Equals(_snapshot.ExamId, _examId);
    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public string ClassText { get => _classText; set => SetProperty(ref _classText, value); }
    public string AdmissionNo { get => _admissionNo; set => SetProperty(ref _admissionNo, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public RosterEntryDraft? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (!SetProperty(ref _selectedEntry, value)) return;
            if (value is not null) { Name = value.Name; ClassText = value.ClassText; AdmissionNo = value.AdmissionNo; }
            NotifyCommands();
        }
    }
    public AsyncRelayCommand AddManualCommand { get; }
    public AsyncRelayCommand UpdateSelectedCommand { get; }
    public AsyncRelayCommand DeleteSelectedCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand CreateTemplateCommand { get; }
    public RelayCommand ImportPreviewCommand { get; }
    public AsyncRelayCommand ConfirmImportCommand { get; }

    public void Reset(string examId = "")
    {
        _context++;
        _examId = examId;
        _snapshot = null;
        _busy = false;
        Entries.Clear();
        SelectedEntry = null;
        Name = ClassText = AdmissionNo = string.Empty;
        InvalidatePreview();
        Status = string.IsNullOrEmpty(examId) ? "请选择一场考试，读取服务器名册。" : "正在读取本场考试的服务器名册…";
        OnPropertyChanged(nameof(ExamId));
        NotifyCommands();
    }

    public async Task OpenAsync(string examId)
    {
        Reset(examId);
        if (_api?.IsConfigured != true || string.IsNullOrEmpty(examId) || _disposed) return;
        var context = _context;
        _busy = true;
        NotifyCommands();
        try
        {
            var snapshot = await _api.GetRosterAsync(examId);
            if (context != _context) return;
            Apply(snapshot);
            Status = $"已读取服务器名册，共 {Entries.Count} 人。";
        }
        catch when (context != _context) { }
        catch (Exception error) { Status = $"名册读取失败：{FriendlyErrors.Describe(error)} 请重新读取，当前不能写入。"; }
        finally { if (context == _context) { _busy = false; NotifyCommands(); } }
    }

    public async Task AddManualAsync()
    {
        if (!CanEdit) return;
        var row = InputRow();
        if (row is null) return;
        await ImportAsync([row]);
    }

    public async Task ConfirmImportAsync()
    {
        if (!CanEdit || _pendingPreview is not { HasErrors: false, NewCount: > 0 } preview) return;
        await ImportAsync(preview.Rows.Select(x => new RosterImportRow(x.RowNumber, x.Name, x.ClassText, x.AdmissionNo)).ToArray(),
            fromWorkbook: true);
    }

    private async Task ImportAsync(IReadOnlyList<RosterImportRow> rows, bool fromWorkbook = false)
    {
        var context = _context;
        var snapshot = _snapshot!;
        _busy = true;
        NotifyCommands();
        try
        {
            var result = await _api!.ImportRosterAsync(snapshot.ExamId, snapshot.Version, rows);
            if (context != _context) return;
            if (!result.Applied)
            {
                _pendingPreview = null;
                var byRow = result.Issues.ToLookup(issue => issue.RowNumber, issue => issue.Message);
                for (var i = 0; i < PreviewRows.Count; ++i)
                {
                    var row = PreviewRows[i];
                    if (byRow.Contains(row.RowNumber))
                        PreviewRows[i] = row with { State = RosterPreviewState.Error, Message = string.Join(' ', byRow[row.RowNumber]) };
                }
                Status = "整批未写入。" + (result.Issues.Count > 0 ? result.Issues[0].Message : "请核对名册。");
                if (fromWorkbook) ShowImportIssues(result.Issues.Select(x => (x.RowNumber, x.Message)));
                else ReportFailure("无法加入名单", Status);
                return;
            }
            Apply(result.Snapshot);
            Status = $"服务器已保存：新增 {result.Added} 人，跳过完全重复 {result.Duplicates} 人；本场名册共 {Entries.Count} 人。";
        }
        catch when (context != _context) { }
        catch (Exception error) { HandleWriteError(error, fromWorkbook ? "名单导入失败" : "无法加入名单"); }
        finally { if (context == _context) { _busy = false; NotifyCommands(); } }
    }

    public async Task UpdateSelectedAsync()
    {
        if (!CanEdit || SelectedEntry is null) return;
        var person = _snapshot!.Entries.SingleOrDefault(x => x.AdmissionNo == SelectedEntry.AdmissionNo);
        var input = InputRow();
        if (person is null || input is null) return;
        var snapshot = _snapshot;
        await MutateAsync(() => _api!.UpdateRosterEntryAsync(snapshot.ExamId, person.CandidateId, snapshot.Version, input),
            "考生信息已保存到服务器。已经准备入场或参加考试的身份由服务器禁止更改。", "无法修改考生信息");
    }

    public async Task DeleteSelectedAsync()
    {
        if (!CanEdit || SelectedEntry is null) return;
        var context = _context;
        var person = _snapshot!.Entries.SingleOrDefault(x => x.AdmissionNo == SelectedEntry.AdmissionNo);
        if (person is null || !await _confirmDelete($"从本场考试名册删除 {person.Name}（准考证号 {person.AdmissionNo}）？")) return;
        if (context != _context || !CanEdit) return;
        var snapshot = _snapshot!;
        await MutateAsync(() => _api!.DeleteRosterEntryAsync(snapshot.ExamId, person.CandidateId, snapshot.Version),
            "服务器已删除该考生的未使用名册记录。", "无法删除考生");
    }

    private async Task MutateAsync(Func<Task<CandidateRosterSnapshot>> action, string success, string rejectionTitle)
    {
        var context = _context;
        _busy = true;
        NotifyCommands();
        try
        {
            var result = await action();
            if (context != _context) return;
            Apply(result);
            Status = success;
        }
        catch when (context != _context) { }
        catch (Exception error) { HandleWriteError(error, rejectionTitle); }
        finally { if (context == _context) { _busy = false; NotifyCommands(); } }
    }

    private void HandleWriteError(Exception error, string rejectionTitle)
    {
        if (error is AdminApiException { StatusCode: HttpStatusCode.Conflict })
        {
            _snapshot = null;
            InvalidatePreview();
        }
        if (error is AdminApiException { MutationRejected: true } rejection)
        {
            Status = rejection.StatusCode == HttpStatusCode.Conflict && rejection.Code != ErrorCodes.VersionConflict
                ? "服务器名册版本或身份已变化，未覆盖他人的修改。请重新读取并确认。 " + FriendlyErrors.Describe(error)
                : FriendlyErrors.DescribeRosterRejection(rejection);
            ReportFailure(rejectionTitle, Status);
        }
        else
        {
            Status = "尚未确认写入结果。" + FriendlyErrors.Describe(error) + " 请先重新读取名册，核对服务器是否已保存。";
            ReportFailure("名册写入结果待确认", Status);
        }
    }

    private void ShowImportIssues(IEnumerable<(int RowNumber, string Message)> issues)
    {
        var sample = issues.Take(4).ToList();
        var lines = sample.Take(3).Select(x => x.RowNumber > 0 ? $"第 {x.RowNumber} 行：{x.Message}" : x.Message);
        ReportFailure("名单导入失败", "本批名单未写入。请根据导入预览修正 Excel 后重新选择文件。\n\n" +
            string.Join("\n", lines) + (sample.Count > 3 ? "\n其余问题请查看导入预览。" : string.Empty));
    }

    private RosterImportRow? InputRow()
    {
        var row = new RosterImportRow(1, Name.Trim(), ClassText.Trim(), AdmissionNo.Trim());
        var errors = RosterWorkbookService.ValidateEntry(row.Name, row.ClassText, row.AdmissionNo);
        if (errors.Count == 0) return row with { ClassText = ClassNumberText.Normalize(row.ClassText) };
        Status = string.Join(' ', errors);
        return null;
    }

    private void Apply(CandidateRosterSnapshot snapshot)
    {
        if (!StringComparer.Ordinal.Equals(snapshot.ExamId, _examId)) throw new InvalidOperationException("不能把其他考试名册应用到当前页面。");
        _snapshot = snapshot;
        Entries.Clear();
        foreach (var row in snapshot.Entries)
            Entries.Add(new(row.Name, ClassNumberText.Normalize(row.ClassText), row.AdmissionNo));
        SelectedEntry = null;
        Name = ClassText = AdmissionNo = string.Empty;
        InvalidatePreview();
        NotifyCommands();
    }

    private void ImportPreview()
    {
        try
        {
            var path = _dialogs.OpenExcelFile();
            if (path is null) return;
            _pendingPreview = _workbooks.ReadPreview(path, Entries);
            PreviewRows.Clear();
            foreach (var row in _pendingPreview.Rows) PreviewRows.Add(row);
            if (_pendingPreview.HasErrors)
            {
                Status = "预览含错误或冲突，修正后重新选择文件；整批不会部分导入。";
                ShowImportIssues(_pendingPreview.Rows.Where(row => row.State is RosterPreviewState.Error or RosterPreviewState.Conflict)
                    .Select(row => (row.RowNumber, row.Message)));
            }
            else if (_pendingPreview.Rows.Count == 0)
            {
                Status = "名册中没有考生记录，请填写后重新选择文件。";
                ReportFailure("名单导入失败", Status);
            }
            else if (_pendingPreview.NewCount == 0)
                Status = $"预览通过：完全重复 {_pendingPreview.DuplicateCount} 条，无需再次导入。";
            else if (_api is null)
                Status = "文件预览通过；尚未连接服务器和读取考试名册，不能确认导入。";
            else
                Status = $"预览通过：新增 {_pendingPreview.NewCount} 条，完全重复 {_pendingPreview.DuplicateCount} 条；确认后由服务器再次整体校验并保存。";
        }
        catch (Exception error)
        {
            InvalidatePreview();
            Status = "读取失败：" + FriendlyErrors.Describe(error);
            ReportFailure("无法读取 Excel 名册", Status);
        }
        NotifyCommands();
    }

    private void CreateTemplate()
    {
        try
        {
            var path = _dialogs.SaveExcelFile("考生名单模板.xlsx");
            if (path is null) return;
            _workbooks.CreateTemplate(path);
            Status = $"模板已保存：{path}";
        }
        catch (Exception error)
        {
            Status = "模板保存失败：" + FriendlyErrors.Describe(error);
            ReportFailure("无法保存 Excel 模板", Status);
        }
    }
    private void InvalidatePreview()
    {
        _pendingPreview = null;
        PreviewRows.Clear();
        ConfirmImportCommand.RaiseCanExecuteChanged();
    }
    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(LoadedVersion));
        AddManualCommand?.RaiseCanExecuteChanged();
        UpdateSelectedCommand?.RaiseCanExecuteChanged();
        DeleteSelectedCommand?.RaiseCanExecuteChanged();
        RefreshCommand?.RaiseCanExecuteChanged();
        ImportPreviewCommand?.RaiseCanExecuteChanged();
        ConfirmImportCommand?.RaiseCanExecuteChanged();
    }
    private void OnConnectionChanged(object? sender, EventArgs args) => Reset();
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_api is not null) _api.ConfigurationChanged -= OnConnectionChanged;
        Reset();
    }
}
