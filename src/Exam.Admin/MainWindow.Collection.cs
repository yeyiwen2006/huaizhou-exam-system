using System.Windows.Threading;
using Exam.Admin.Services;
using Exam.Admin.Views;
using Exam.Admin.ViewModels;
using Exam.Contracts.Common;

namespace Exam.Admin;

public partial class MainWindow
{
    private AnswerCollection? _collection;
    private DispatcherTimer? _backupTimer;

    private void EnableAnswerBackup()
    {
        _backupTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _backupTimer.Tick += (_,_) =>
        {
            _viewModel.Connection.BusinessInterrupted = _collection?.Interrupted == true;
            if (_viewModel.CurrentExam is { } exam)
                _viewModel.Monitoring.UpdateBackup(_collection?.Read(exam.ExamId));
        };
        _viewModel.Connection.PropertyChanged += (_,e) =>
        {
            if (e.PropertyName != nameof(ConnectionViewModel.IsConnected)) return;
            _collection?.Dispose();
            _collection = null;
            _backupTimer.Stop();
            _viewModel.Connection.BusinessInterrupted = false;
            _viewModel.Monitoring.UpdateBackup(null);
            _viewModel.Monitoring.BeforeDeviceChange = null;
            if (!_viewModel.Connection.IsConnected || _viewModel.BusinessApi.ServerId is null) return;
            _collection = new AnswerCollection(_viewModel.BusinessApi);
            _viewModel.Monitoring.BeforeDeviceChange = _collection.BeforeDeviceChangeAsync;
            _backupTimer.Start();
        };
    }

    private void OpenCollection(EmergencyCollectionWindow dialog, string examId)
    {
        var service = _collection;
        if (service is null) { dialog.Present("当前没有已登录的备份会话。","暂无记录",[]); return; }
        var refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Present()
        {
            if (!ReferenceEquals(service,_collection)) { if (dialog.IsVisible) dialog.Close(); return; }
            var data = service.Read(examId);
            if (data is null)
            {
                dialog.Present(service.Status,"本机暂无本场考试的备份",[],service.Warning);
                return;
            }
            var students = data.Students;
            var saved = students.Count(s => s.HasAnswers);
            var counts = $"实际参加考试 {students.Length} 人　已备份 {saved} 人　未备份 {students.Length - saved} 人" +
                $"　正式交卷 {students.Count(s => s.Server.ReceiptId is not null)} 人　待补交 {students.Count(s => s.WaitingFinal)} 人";
            var rows = students.OrderBy(s => s.Server.Admission).Select(s => new BackupLine(
                s.Server.Name,s.Server.Admission,s.Server.DeviceNumber,
                s.HasAnswers ? s.Answers!.Count(item => item.Value.Kind != AnswerKind.Empty).ToString() : "—",
                s.Source,s.Saved?.ToOffset(TimeSpan.FromHours(8)).ToString("HH:mm:ss") ?? "—",s.State)).ToArray();
            dialog.Present(service.Status,counts,rows,service.Warning,
                service.CanScore(data.Exam.Info),service.Comparison(data.Exam.Info));
        }
        dialog.SaveScoresAsync = (rules,copies,path) => service.ExportScoresAsync(examId,rules,copies,path);
        dialog.SaveAsync = path =>
        {
            var data = service.Read(examId) ?? throw new InvalidOperationException();
            return Task.Run(() => AnswerWorkbook.Save(path,data));
        };
        Present();
        refresh.Tick += (_,_) => Present();
        dialog.Closed += (_,_) => refresh.Stop();
        refresh.Start();
    }
}
