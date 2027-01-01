using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Exam.Contracts.Common;
using Exam.Contracts.Participation;
using Exam.Desktop.Shared.Controls;
using Exam.Student.Core;

namespace Exam.Student.Views;

/// <summary>
/// 选择考试页：显示个人登录状态与报名考试列表；右上角“退出登录”。
/// 进入考试结果：同意→等待页；ENTRY_NOT_ALLOWED→“当前不可进入该考试！”；
/// RESOURCES_NOT_READY→“试题获取失败！”；其余错误显示服务器中文说明。
/// </summary>
public partial class ExamSelectionPage : UserControl
{
    private readonly MainWindow.Navigation _navigation;
    private readonly ObservableCollection<ExamRow> _rows = new();
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _requesting;
    private readonly IStudentApi _overviewApi;
    private readonly CancellationTokenSource _lifetime = new();
    private int _refreshCountdown;
    private const string ListUnavailable = "考试列表获取失败，请检查连接后重试。";

    public ExamSelectionPage(MainWindow.Navigation navigation, IStudentApi? overviewApi = null)
    {
        _navigation = navigation;
        _overviewApi = overviewApi ?? App.Services.Api;
        InitializeComponent();
        DataContext = App.Services.Session;
        ExamList.ItemsSource = _rows;

        var candidate = App.Services.Session.Candidate;
        CandidateText.Text = candidate?.Display ?? "—";
        LoginPill.Text = candidate is null ? "未登录" : "已登录";
        LoginPill.Level = candidate is null ? StatusLevel.Neutral : StatusLevel.Success;

        _clockTimer.Tick += (_, _) =>
        {
            RefreshCurrentTime();
            if (++_refreshCountdown >= 10)
            {
                _refreshCountdown = 0;
                _ = LoadExamsAsync(background: true);
            }
        };
        Loaded += async (_, _) =>
        {
            RefreshCurrentTime();
            _clockTimer.Start();
            _ = RetryConfirmedUploadsAsync();
            await LoadExamsAsync(background: App.Services.Session.HasPendingReceipts);
        };
        Unloaded += (_, _) => { _clockTimer.Stop(); _lifetime.Cancel(); };
    }

    private async Task RetryConfirmedUploadsAsync()
    {
        if (App.Services.Session.LoginResult is not { } session || App.Services.Device is not { } device) return;
        try
        {
            while (await SubmissionSyncService.RetryConfirmedUploadsAsync(App.Services.Api, App.Services.LocalState,
                device, session, _lifetime.Token))
                await Task.Delay(TimeSpan.FromSeconds(20), _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private void RefreshCurrentTime()
    {
        var clock = App.Services.Clock;
        CurrentTimeText.Text = clock.IsSynchronized
            ? $"当前时间（服务器）：{clock.UtcNow.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
            : "正在同步服务器时间…";
    }

    private async Task LoadExamsAsync(bool background = false)
    {
        if (_requesting || _lifetime.IsCancellationRequested)
        {
            return;
        }

        _requesting = true;
        if (!background)
        {
            Busy.Message = "正在获取考试列表…";
            Busy.IsBusy = true;
        }
        try
        {
            if (App.Services.Session.LoginResult is not { } session)
            {
                _navigation.GoToLogin();
                return;
            }

            var overviews = await _overviewApi.GetExamOverviewsAsync(session.SessionId, _lifetime.Token);
            if (_lifetime.IsCancellationRequested || !ReferenceEquals(session, App.Services.Session.LoginResult)) return;
            if (EntryBanner.Message == ListUnavailable) EntryBanner.Hide();
            var enrolled = session.ExamIds;
            _rows.Clear();
            foreach (var exam in overviews)
            {
                if (!enrolled.Contains(exam.ExamId))
                {
                    continue;
                }

                _rows.Add(new ExamRow(exam));
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or TimeoutException)
        {
            if (!background && !_lifetime.IsCancellationRequested)
                EntryBanner.Show(ListUnavailable);
        }
        finally
        {
            if (!background) Busy.IsBusy = false;
            _requesting = false;
        }
    }

    private void OnEnterExam(object sender, RoutedEventArgs e)
    {
        if ((_requesting && Busy.IsBusy) || sender is not Button { Tag: string examId })
        {
            return;
        }

        if (App.Services.Session.LoginResult is not { } session)
        {
            return;
        }

        if (App.Services.Session.AwaitingReceipt(examId))
        {
            EntryBanner.Show("考务端已保存本场最终答卷，正在等待服务器确认，不能重新作答。");
            return;
        }
        if (App.Services.Session.HasSubmitted(examId))
        {
            EntryBanner.Show("当前不可进入该考试！");
            return;
        }

        var overview = _rows.FirstOrDefault(r => r.ExamId == examId)?.Overview;
        if (overview is null)
        {
            EntryBanner.Show("考试信息已变化，请重新获取考试列表。");
            return;
        }

        if (App.Services.Session.ActiveExam is { } runtime && runtime.Manager.ExamId != examId)
        {
            EntryBanner.Show("原考试尚未处理完成，请先恢复原考试。");
            return;
        }

        // 进入等待页后才下载、展示说明及确认参加考试；选择页不重复创建准备请求。
        _navigation.GoToWaitingExam(overview);
    }

    private bool _exitRequested;

    private async void OnLogout(object sender, RoutedEventArgs e)
    {
        if (_exitRequested || Window.GetWindow(this) is not { } window) return;
        _exitRequested = true;
        try { await StudentExitDialog.ShowAsync(window, App.Services.Session, _navigation.GoToLogin); }
        catch (InvalidOperationException error) { EntryBanner.Show(error.Message); }
        finally { _exitRequested = false; }
    }

    /// <summary>考试行展示模型。</summary>
    public sealed class ExamRow
    {
        public ExamRow(ExamOverview exam)
        {
            Overview = exam;
            ExamId = exam.ExamId;
            Name = exam.Name;
            var start = exam.ScheduledStart.ToLocalTime();
            var end = exam.ScheduledEnd.ToLocalTime();
            TimeText = start.Date == end.Date
                ? $"{start:yyyy-MM-dd HH:mm} — {end:HH:mm}"
                : $"{start:yyyy-MM-dd HH:mm} — {end:yyyy-MM-dd HH:mm}";
            SubjectsText = exam.Subjects.Count == 0
                ? string.Empty
                : $"科目：{string.Join("、", exam.Subjects)}";
            (StateText, StateLevel) = exam.Lifecycle switch
            {
                ExamLifecycle.Running => ("进行中", StatusLevel.Success),
                ExamLifecycle.Ended => ("已结束", StatusLevel.Neutral),
                _ => ("未开始", StatusLevel.Info),
            };
        }

        public ExamOverview Overview { get; }

        public string ExamId { get; }

        public string Name { get; }

        public string StateText { get; }

        public StatusLevel StateLevel { get; }

        public string TimeText { get; }

        public string SubjectsText { get; }

    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await LoadExamsAsync();
}
