using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Exam.Admin.ViewModels;
using Exam.Admin.Views;
using Exam.Admin.ServiceManagement;

namespace Exam.Admin;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private AdminLoginPage? _loginPage;
    private readonly AdminWorkspaceRouter _router = new();
    public ServiceManagementViewModel Management { get; }
    public AdminWorkspaceRoute WorkspaceRoute => _router.Route;
    private ServiceManagementView? _managementPage;
    private int _businessPage;
    private bool _confirmingLogout;

    public MainWindow() : this(new MainViewModel(), ServiceManagementViewModel.CreateDefault())
    {
        EnableAnswerBackup();
    }

    public MainWindow(MainViewModel viewModel) : this(viewModel, ServiceManagementViewModel.CreateDefault()) { }

    public MainWindow(MainViewModel viewModel, ServiceManagementViewModel management)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        Management = management ?? throw new ArgumentNullException(nameof(management));
        if (System.Windows.Application.Current is null) Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri("pack://application:,,,/Exam.Desktop.Shared;component/Themes/Theme.xaml") });
        InitializeComponent();
        _viewModel.Monitoring.CollectionCompleted += OnCollectionCompleted;
        _viewModel.Monitoring.ResendCompleted += OnResendCompleted;
        _viewModel.OperationFailed += OnOperationFailed;
        Management.OperationFailed += OnOperationFailed;
        _viewModel.Exam.ConfirmReloadAsync = () =>
            Exam.Desktop.Shared.Controls.ConfirmDialog.ShowAsync(this, "确认重新读取考试设置",
                "从服务器读取成功后，将覆盖本页未保存的修改。是否重新读取？",
                confirmText: "重新读取", cancelText: "取消", isDanger: true, defaultToCancel: true);
        _viewModel.ConfirmImportPublicationAsync = message =>
            Exam.Desktop.Shared.Controls.ConfirmDialog.ShowAsync(this, "确认正式发布试卷", message,
                confirmText: "确认发布", cancelText: "取消", isDanger: true);
        _viewModel.Home.ChooseAddExamAsync = () => ExamArchiveDialogs.ShowAddAsync(this);
        _viewModel.Home.ChooseArchiveConflictAsync = preview => ExamArchiveDialogs.ShowConflictAsync(this, preview);
        DataContext = _viewModel;

        _viewModel.Connection.PropertyChanged += OnConnectionPropertyChanged;
        _viewModel.BusinessSessionChanged += OnBusinessSessionChanged;
        Management.ActiveNodeVerified += OnActiveNodeVerified;
        ConfigureUnifiedLogin();
        ShowLoginPage();
    }

    private void ShowLoginPage()
    {
        DetachLogin();
        _loginPage = new AdminLoginPage(_viewModel.Connection);
        PageRegion.Content = _loginPage;
        MainTabArea.Visibility = Visibility.Collapsed;
    }

    private void ShowRegistrationSuccessPage()
    {
        DetachLogin();
        PageRegion.Content = new RegistrationSuccessPage(_viewModel.Connection);
        MainTabArea.Visibility = Visibility.Collapsed;
    }

    private void ShowMainArea()
    {
        DetachLogin();
        PageRegion.Content = null;
        MainTabArea.Visibility = Visibility.Visible;
    }

    private void OnConnectionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionViewModel.IsConnected))
        {
            OnBusinessSessionChanged();
            _router.BusinessConnectionChanged(_viewModel.Connection.IsConnected);
            if (!_viewModel.Connection.IsConnected && Management.IsSignedIn) { OpenManagement(); return; }
            if (!_viewModel.Connection.IsConnected && _router.Route != AdminWorkspaceRoute.LocalManagement)
            { Management.Deactivate(); ShowLoginPage(); }
            else if (_router.Route != AdminWorkspaceRoute.LocalManagement) ShowMainArea();
            return;
        }
        if (_router.Route == AdminWorkspaceRoute.LocalManagement) return;
        if (e.PropertyName == nameof(ConnectionViewModel.ShowRegistrationSuccess))
        {
            if (_viewModel.Connection.ShowRegistrationSuccess)
                ShowRegistrationSuccessPage();
            else
                ShowLoginPage();
            return;
        }
    }

    private void OnBusinessSessionChanged()
    {
        var session = _viewModel.CaptureBusinessSession();
        // Management has its own authenticated sessions and must remain usable while
        // the business endpoint goes away during takeover or a service restart.
        if (session is null && _router.Route == AdminWorkspaceRoute.LocalManagement) return;
        Management.SetBusinessSession(session);
    }

    private async void OnActiveNodeVerified(string serverId, string nodeId, long epoch)
    {
        _businessRecoveryTarget = (serverId, nodeId, epoch);
        await ResumeBusinessFromManagementAsync();
    }

    private void OnManagementRequested(object sender, RoutedEventArgs e) => OpenManagement();

    private void OnEmergencyCollection(object sender, RoutedEventArgs e)
    {
        if (_viewModel.CurrentExam is not { } exam) return;
        var dialog = new EmergencyCollectionWindow() { Owner = this };
        OpenCollection(dialog, exam.ExamId);
        dialog.ShowDialog();
    }


    private async void OnLogoutRequested(object sender, RoutedEventArgs e)
    {
        if (_confirmingLogout || !_viewModel.Connection.IsAuthenticated) return;
        _confirmingLogout = true;
        try
        {
            if (await Exam.Desktop.Shared.Controls.ConfirmDialog.ShowAsync(this, "确认退出登录",
                "确定退出当前考务账号并返回登录页面吗？", confirmText: "确定", cancelText: "取消") &&
                _viewModel.Connection.LogoutCommand.CanExecute(null))
            {
                await Management.LogoutAsync();
                Management.SetBusinessSession(null);
                _pendingBusinessSession = null; _enteredThroughRecovery = false;
                await _viewModel.Connection.LogoutAsync();
                _router.ReturnToBusiness(); ShowLoginPage();
            }
        }
        finally { _confirmingLogout = false; }
    }

    private void OnExamHidingMenuOpened(object sender, RoutedEventArgs e)
    {
        // The scope selector is inside the clickable exam card; opening it must not open the exam.
        e.Handled = true;
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnExamArchiveClicked(object sender, RoutedEventArgs e)
    {
        // The export action belongs to the card but must not invoke its OpenCommand.
        e.Handled = true;
    }

    private static bool IsAddingRow(object? row) =>
        row is SubjectDraftViewModel { IsAdding: true } or GroupDraftViewModel { IsAdding: true };

    private void OnSettingsBeginningEdit(object sender, DataGridBeginningEditEventArgs e)
    {
        // 新行的控件已经可以直接输入，不让表格再打开第二个单元格编辑器。
        if (IsAddingRow(e.Row.Item)) e.Cancel = true;
    }

    private void OnDraftFieldFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is DataGrid grid && e.NewFocus is FrameworkElement field && IsAddingRow(field.DataContext))
            grid.SelectedItem = field.DataContext;
    }

    private void OnAddSettingsRow(object sender, RoutedEventArgs e)
    {
        var grid = ((Button)sender).Command == _viewModel.Exam.AddSubjectCommand ? SubjectGrid : GroupGrid;
        // Click 先于绑定的新增命令触发，等新行选中、布局完成再定位。
        Dispatcher.InvokeAsync(() =>
        {
            var item = grid.SelectedItem;
            if (!grid.IsVisible || !grid.IsEnabled || !IsAddingRow(item)) return;
            var column = grid.Columns.First(c => c.Visibility == Visibility.Visible);
            grid.ScrollIntoView(item, column);
            grid.UpdateLayout();
            if (grid.ItemContainerGenerator.ContainerFromItem(item) is not DataGridRow row) return;
            var input = FindDraftName(row);
            input?.BringIntoView();
            input?.Focus();
        }, DispatcherPriority.Loaded);
    }

    private static TextBox? FindDraftName(DependencyObject parent)
    {
        if (parent is TextBox { Name: "DraftNameEditor" } name) return name;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindDraftName(VisualTreeHelper.GetChild(parent, i)) is { } editor) return editor;
        return null;
    }

    private void OnSettingsMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!SubjectGrid.IsVisible || !_viewModel.Exam.IsSettingsEditable) return;
        object? activeRow = null;
        for (var part = e.OriginalSource as DependencyObject; part is not null && part != this;
             part = part is Visual ? VisualTreeHelper.GetParent(part) : LogicalTreeHelper.GetParent(part))
        {
            // 下拉列表属于独立弹出层，其可视父级不一定能追溯到题型框。
            if (part is ScrollBar or ComboBoxItem) return;
            if (part is TextBox or ComboBox or CheckBox or Button)
            {
                var row = ((FrameworkElement)part).DataContext;
                if (IsAddingRow(row)) activeRow = row;
            }
        }
        _viewModel.Exam.FinishCompletedRows(activeRow);
    }

    private void OnScoreFieldFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Panel fields && e.NewFocus is TextBox input)
            fields.Tag = input;
    }

    private void OnScoreFieldsDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Changing the selected group must not reuse an input selection from the previous group.
        if (sender is Panel fields) fields.Tag = null;
    }

    private void OnScoreTokenClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Panel { Tag: Panel { Tag: TextBox input } fields } ||
            e.OriginalSource is not Button { Tag: string token } || !input.IsEnabled || input.IsReadOnly ||
            !fields.IsAncestorOf(input) || !ReferenceEquals(input.DataContext, fields.DataContext)) return;

        var start = input.SelectionStart;
        var selected = input.SelectedText;
        input.BeginChange();
        try
        {
            input.SelectedText = token == "()" ? "(" + selected + ")" : token;
            if (token == "()") input.Select(start + 1, selected.Length);
            else input.Select(start + token.Length, 0);
        }
        finally { input.EndChange(); }
        input.Focus();
        e.Handled = true;
    }
    public void OpenManagement()
    {
        if (_router.Route == AdminWorkspaceRoute.LocalManagement && MainTabArea.SelectedIndex == MainViewModel.ManagementPage &&
            ManagementPageRegion.Content is not null) return;
        Management.SetBusinessSession(_viewModel.CaptureBusinessSession());
        if (_router.Route != AdminWorkspaceRoute.LocalManagement && _viewModel.SelectedPage != MainViewModel.ManagementPage)
            _businessPage = _viewModel.SelectedPage;
        _router.OpenManagement();
        DetachLogin();
        _viewModel.Activation.StopPolling();
        _viewModel.Monitoring.IsPageActive = false;
        _viewModel.Reports.IsPageActive = false;
        PageRegion.Content = null;
        MainTabArea.Visibility = Visibility.Visible;
        if (_managementPage is null)
        {
            _managementPage = new ServiceManagementView(Management);
            _managementPage.BackRequested += ReturnToBusiness;
        }
        ManagementPageRegion.Content = _managementPage;
        _viewModel.SelectedPage = MainViewModel.ManagementPage;
        Management.Activate();
    }
    public void ReturnToBusiness()
    {
        if (!_viewModel.Connection.IsConnected && Management.IsSignedIn) return;
        Management.Deactivate();
        _router.BusinessConnectionChanged(_viewModel.Connection.IsConnected);
        _router.ReturnToBusiness();
        if (_router.Route == AdminWorkspaceRoute.BusinessWorkspace)
        {
            ShowMainArea();
            _viewModel.SelectedPage = _businessPage;
            if (_viewModel.SelectedPage == MainViewModel.ActivationPage) _viewModel.Activation.StartPolling();
            _viewModel.Monitoring.IsPageActive = _viewModel.SelectedPage == MainViewModel.MonitoringPage;
            _viewModel.Reports.IsPageActive = _viewModel.SelectedPage == MainViewModel.ReportsPage;
        }
        else if (_viewModel.Connection.ShowRegistrationSuccess) ShowRegistrationSuccessPage();
        else ShowLoginPage();
    }
    private void DetachLogin()
    {
        if (_loginPage is null) return;
        _loginPage.Detach(); _loginPage = null;
    }

    private void OnAddRoom(object sender, RoutedEventArgs e)
    {
        var draft = _viewModel.Activation.BeginAddRoom();
        if (draft is null) return;
        var column = RoomGrid.Columns[0];
        RoomGrid.ScrollIntoView(draft, column);
        RoomGrid.UpdateLayout();
        if (column.GetCellContent(draft) is ContentPresenter presenter &&
            presenter.ContentTemplate?.FindName("RoomNameEditor", presenter) is TextBox input)
            BeginRoomNameEdit(input);
    }

    private void OnRoomNameDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not TextBox { IsReadOnly: true, DataContext: RoomGroupDraft room } input) return;
        e.Handled = true;
        _viewModel.Activation.SelectedGroup = room;
        BeginRoomNameEdit(input);
    }

    private static void BeginRoomNameEdit(TextBox input)
    {
        input.BringIntoView();
        input.Focusable = true;
        input.IsReadOnly = false;
        if (input.Focus()) input.SelectAll();
        else { input.IsReadOnly = true; input.Focusable = false; }
    }

    private void OnRoomNameKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: RoomGroupDraft room } || e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Escape) _viewModel.Activation.CancelRoomEdit(room);
        // 回车和鼠标移出单元格共用失焦保存，避免同一次编辑提交两次。
        RoomGrid.Focus();
    }

    private async void OnRoomNameBlurred(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox { IsReadOnly: false, DataContext: RoomGroupDraft room } input) return;
        input.IsReadOnly = true;
        input.Focusable = false;
        await _viewModel.Activation.SaveRoomNameAsync(room);
    }

    private void OnDeviceRowPressed(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGridRow { Item: ActivationDeviceRow device } row) return;
        // 复选框由自身的双向绑定处理。保留表格原有的当前行，用于查询设备历史。
        for (var part = e.OriginalSource as DependencyObject; part is not null && part != row;
             part = part is Visual ? VisualTreeHelper.GetParent(part) : LogicalTreeHelper.GetParent(part))
            if (part is CheckBox) return;
        device.IsSelected = !device.IsSelected;
    }

    private void OnSelectedPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MainTabArea) || MainTabArea.SelectedIndex < 0) return;
        if (MainTabArea.SelectedIndex == MainViewModel.ManagementPage) { OpenManagement(); return; }
        if (_router.Route == AdminWorkspaceRoute.LocalManagement)
        {
            Management.Deactivate();
            _router.BusinessConnectionChanged(_viewModel.Connection.IsConnected);
            _router.ReturnToBusiness();
            if (!_viewModel.Connection.IsConnected) { ShowLoginPage(); return; }
            ShowMainArea();
        }
        _businessPage = MainTabArea.SelectedIndex;
        if (_viewModel.SelectedPage == MainViewModel.ActivationPage)
            _viewModel.Activation.StartPolling();
        else
            _viewModel.Activation.StopPolling();
    }

    private readonly Queue<Exam.Contracts.Submissions.CollectionCompletedNotification> _collectionNotifications = new();
    private bool _showingCollectionNotification;

    private async void OnCollectionCompleted(Exam.Contracts.Submissions.CollectionCompletedNotification item)
    {
        _collectionNotifications.Enqueue(item);
        if (_showingCollectionNotification) return;
        _showingCollectionNotification = true;
        try
        {
            while (_collectionNotifications.TryDequeue(out var notification))
            {
                // 收齐弹窗显示考试名称；查不到名称时用中性说法，不把内部标识显示给考务。
                var examName = _viewModel.DescribeExam(notification.ExamId);
                var subject = examName is null ? "本场考试" : $"“{examName}”";
                await Exam.Desktop.Shared.Controls.ConfirmDialog.ShowAsync(this, "本场考试全部答卷已成功回收",
                    $"{subject}共 {notification.ParticipantCount} 人参加考试，答卷已全部保存（{notification.CompletedAt.ToOffset(TimeSpan.FromHours(8)):yyyy-MM-dd HH:mm:ss}）。\n如果之后又有考生进入考试，系统会重新统计。成绩在考试结束后生成。",
                    confirmText: "知道了", cancelText: null);
            }
        }
        finally { _showingCollectionNotification = false; }
    }

    private void OnResendCompleted(string title, string message)
    {
        if (_viewModel.SelectedPage == MainViewModel.MonitoringPage)
            Exam.Desktop.Shared.Controls.ConfirmDialog.ShowNotice(this, title, message);
    }

    private void OnOperationFailed(string title, string message) =>
        Exam.Desktop.Shared.Controls.ConfirmDialog.ShowNotice(this, title, message,
            centerTitle: title == MonitoringViewModel.DeviceDecisionFailure);

    private void MainWindow_OnClosed(object? sender, EventArgs e)
    {
        _collection?.Dispose();
        _backupTimer?.Stop();
        ShutdownUnifiedLogin();
        _viewModel.Connection.PropertyChanged -= OnConnectionPropertyChanged;
        _viewModel.BusinessSessionChanged -= OnBusinessSessionChanged;
        Management.ActiveNodeVerified -= OnActiveNodeVerified;
        _viewModel.Monitoring.CollectionCompleted -= OnCollectionCompleted;
        _viewModel.Monitoring.ResendCompleted -= OnResendCompleted;
        _viewModel.OperationFailed -= OnOperationFailed;
        Management.OperationFailed -= OnOperationFailed;
        DetachLogin();
        if (_managementPage is not null) { _managementPage.BackRequested -= ReturnToBusiness; _managementPage.Detach(); }
        Management.Dispose();
        _viewModel.Dispose();
    }
}
