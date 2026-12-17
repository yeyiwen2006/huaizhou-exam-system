using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Exam.Contracts.Participation;
using Exam.Student.Core;

namespace Exam.Student.Views;

/// <summary>
/// 登录页合并服务器连接与考生身份输入，填写后直接连接并登录。
/// 名册不符（ROSTER_MISMATCH）时显示服务器返回的中文说明。
/// </summary>
public partial class LoginPage : UserControl
{
    private readonly MainWindow.Navigation _navigation;
    private bool _requesting;

    public LoginPage(MainWindow.Navigation navigation)
    {
        _navigation = navigation;
        InitializeComponent();
        DataContext = App.Services.Session;
        try
        {
            var saved = App.Services.DeviceStore.Load();
            var active = saved?.Topology?.Nodes.SingleOrDefault(node => node.NodeId == saved.ActiveNodeId)?.Address;
            if (active is not null) HostInput.Text = active.AbsoluteUri;
            else if (saved is not null) HostInput.Text = new UriBuilder(Uri.UriSchemeHttps, saved.Host, saved.Port).Uri.AbsoluteUri;
            else if (App.ServerConfig is { } config) HostInput.Text = new UriBuilder(Uri.UriSchemeHttps, config.Host, config.Port).Uri.AbsoluteUri;
            if (App.ServerConfigError is { } configError)
                StudentMessages.ShowWithDetail(ErrorBanner, "本机服务器配置无效，请联系监考人员核对。也可手动填写服务器地址。", configError.Message);
        }
        catch (DeviceStoreException) { ErrorBanner.Show("本机连接记录无法读取，请联系监考人员核对；原记录已保留。"); }
    }

    private async void OnExitSystem(object sender, RoutedEventArgs e)
    {
        await RequestExitAsync();
    }

    internal async Task RequestExitAsync()
    {
        if (_requesting || Window.GetWindow(this) is not { } window) return;
        _requesting = true;
        try { await StudentExitDialog.ShowSystemExitAsync(window, App.Services.Session); }
        catch (InvalidOperationException error) { StudentMessages.ShowWithDetail(ErrorBanner, error.Message, null); }
        finally { _requesting = false; OnInputChanged(null, EventArgs.Empty); }
    }

    private void OnInputChanged(object? sender, EventArgs e)
    {
        if (LoginButton is null || HostInput is null || NameInput is null || ClassInput is null || AdmissionInput is null)
        {
            return;
        }

        LoginButton.IsEnabled = !_requesting && HostInput.Text.Trim().Length > 0
            && NameInput.Text.Trim().Length > 0
            && ClassInput.Text.Trim().Length > 0
            && AdmissionInput.Text.Trim().Length > 0;
    }

    private async void OnLogin(object sender, RoutedEventArgs e)
    {
        if (_requesting)
        {
            return;
        }

        ErrorBanner.ToolTip = null;
        Uri address;
        try { address = StudentLoginWorkflow.ParseServerAddress(HostInput.Text); }
        catch (ArgumentException error) { ErrorBanner.Show(error.Message); return; }

        var name = NameInput.Text.Trim();
        var classText = ClassInput.Text.Trim();
        var admissionNo = AdmissionInput.Text.Trim();

        if (name.Length == 0 || classText.Length == 0 || admissionNo.Length == 0 ||
            !classText.All(char.IsAsciiDigit) || !admissionNo.All(char.IsAsciiDigit))
        {
            ErrorBanner.Show("请填写姓名，班级和准考证号只能包含数字。");
            return;
        }

        ErrorBanner.Hide();
        _requesting = true;
        LoginButton.IsEnabled = false;
        Busy.IsBusy = true;

        try
        {
            var workflow = new StudentLoginWorkflow(App.Services.DeviceStore, App.Services.Api);
            var (_, result) = await workflow.LoginAsync(address.AbsoluteUri, name, classText, admissionNo);
            await EnterExamDesktopAsync(result);
        }
        catch (StudentLoginException error)
        {
            StudentMessages.ShowWithDetail(ErrorBanner, LoginFailure(error.Error), error.Message);
        }
        catch (StudentIdentityException error)
        {
            ErrorBanner.Show(error.Message);
        }
        catch (DeviceStoreException error)
        {
            StudentMessages.ShowWithDetail(ErrorBanner, "操作未完成，请重试；如仍未完成，请联系监考人员。", error.Message);
        }
        catch (HttpStudentApi.UntrustedServerException error)
        {
            StudentMessages.ShowWithDetail(
                ErrorBanner,
                "服务器证书校验未通过，请联系监考人员核对连接地址与部署配置；使用公网入口时需使用对应的公网配置。",
                error.Message);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or TimeoutException)
        {
            ErrorBanner.Show("无法完成登录，请检查服务器连接后重试。");
        }
        finally
        {
            Busy.IsBusy = false;
            Busy.Message = "正在登录…";
            _requesting = false;
            OnInputChanged(null, EventArgs.Empty);
        }
    }

    private async Task EnterExamDesktopAsync(StudentSessionResult session)
    {
        Busy.Message = "正在进入考试桌面…";
        NameInput.Text = ClassInput.Text = AdmissionInput.Text = string.Empty;
        try
        {
            var exitCode = await ExamDesktopSession.RunExamAsync(session);
            if (Window.GetWindow(this) is { } window)
            {
                window.WindowState = WindowState.Normal;
                window.Activate();
            }
            if (exitCode == 0) _navigation.GoToLogin();
            else ErrorBanner.Show("考试界面异常关闭，请重新登录。已保存的作答记录仍保留。");
        }
        catch (Exception error) when (error is Win32Exception or IOException or TimeoutException
            or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            StudentCrashDiagnostics.TryWrite(App.AppDataDirectory, error);
            ErrorBanner.Show("无法打开考试桌面，请重新登录。如仍无法进入，请联系监考人员。");
        }
    }

    // 名册不匹配等明确原因照常提示；其余服务器原因统一为通俗说法。
    private static string LoginFailure(Exam.Contracts.Common.ApiError error) => error.Code switch
    {
        Exam.Contracts.Common.ErrorCodes.RosterMismatch => "姓名、班级或准考证号与考生名单不一致，请核对后重新填写。",
        Exam.Contracts.Common.ErrorCodes.NotActivated => "设备连接未能确认，请重新登录或联系监考人员。",
        _ => "登录未完成，请重试；如仍未完成，请联系监考人员。",
    };
}
