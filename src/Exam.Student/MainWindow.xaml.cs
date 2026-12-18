using System.Windows;
using System.Windows.Controls;
using Exam.Student.Core;
using Exam.Student.Views;
using Exam.Contracts.Submissions;

namespace Exam.Student;

/// <summary>
/// 原桌面上的登录窗口始终使用系统输入法。只有考试桌面上的窗口启用霸屏。
/// </summary>
public partial class MainWindow : Window
{
    private readonly bool _examDesktop;
    private KioskGuard? _kiosk;
    private bool _applicationExitRequested;

    public MainWindow()
    {
        InitializeComponent();
        PresenceStatus.DataContext = App.Services.Session;
        var navigation = new Navigation(PageRegion);
        _examDesktop = App.Services.Session.LoginResult is not null;
        if (!_examDesktop)
        {
            Height = Math.Min(Height, SystemParameters.WorkArea.Height);
            navigation.GoToLogin();
            return;
        }

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
        Topmost = true;
        Application.Current.Activated += OnApplicationActivated;
        Application.Current.Deactivated += OnApplicationDeactivated;
        navigation.GoToExamSelection();
    }

    private void OnApplicationActivated(object? sender, EventArgs e) => App.Services.SetPresenceFocus(true);
    private void OnApplicationDeactivated(object? sender, EventArgs e) => App.Services.SetPresenceFocus(false);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (!_examDesktop) return;
        _kiosk = KioskGuard.Enable(this);
        if (!_kiosk.IsInstalled)
            Dispatcher.InvokeAsync(() => Exam.Desktop.Shared.Controls.ConfirmDialog.ShowAsync(this, "考试防护未开启",
                $"本机考试防护未能开启，请联系监考人员。（错误代码 {_kiosk.InstallationError}）",
                cancelText: null),
                System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    /// <summary>登录窗口的关闭按钮和“退出系统”共用确认框。考试中禁止直接关窗。</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_applicationExitRequested)
        {
            e.Cancel = true;
            if (!_examDesktop && PageRegion.Content is LoginPage login)
            {
                // 等本次关窗事件结束后再弹窗，避免确认退出时重入 OnClosing。
                Dispatcher.InvokeAsync(login.RequestExitAsync);
            }
            else
            {
                WindowState = WindowState.Maximized;
                Activate();
            }
        }
        base.OnClosing(e);
    }

    /// <summary>退出登录、退出系统或守护进程终止时释放窗口限制。</summary>
    public void PrepareForApplicationExit()
    {
        _applicationExitRequested = true;
        _kiosk?.Disable();
        _kiosk = null;
        Topmost = false;
    }

    protected override void OnClosed(EventArgs e)
    {
        Application.Current.Activated -= OnApplicationActivated;
        Application.Current.Deactivated -= OnApplicationDeactivated;
        _kiosk?.Disable();
        _kiosk = null;
        base.OnClosed(e);
    }

    /// <summary>页面导航。所有页面切换经由本类，保证统一行为。</summary>
    public sealed class Navigation(ContentControl region)
    {
        private void Set(UserControl page) => region.Content = page;

        public void GoToLogin()
        {
            if (Window.GetWindow(region) is MainWindow { _examDesktop: true } window)
            {
                // 关闭考试进程。原桌面上的登录窗口会重新载入空白表单。
                window.PrepareForApplicationExit();
                window.Close();
                return;
            }
            App.Services.SetPresencePage("登录");
            Set(new LoginPage(this));
        }

        public void GoToExamSelection()
        {
            App.Services.SetPresencePage("选择考试");
            Set(new ExamSelectionPage(this));
        }

        public void GoToWaitingExam(ExamOverview exam)
        {
            App.Services.SetPresencePage("等待考试", exam.ExamId);
            Set(new WaitingExamPage(this, exam));
        }

        public void GoToExamInProgress(ExamOverview exam, StudentExamRuntime runtime)
        {
            App.Services.SetPresencePage("正在答题", exam.ExamId);
            Set(new ExamInProgressPage(this, exam, runtime));
        }

        public void GoToSubmitted(SubmissionReceipt receipt)
        {
            App.Services.SetPresencePage("交卷反馈", receipt.ExamId);
            Set(new SubmittedPage(this, receipt));
        }
    }
}
