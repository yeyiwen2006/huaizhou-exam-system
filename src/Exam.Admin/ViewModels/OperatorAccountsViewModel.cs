using System.Collections.ObjectModel;
using Exam.Admin.Infrastructure;
using Exam.Admin.Services;
using Exam.Contracts.Operators;
using Exam.Desktop.Shared.Controls;

namespace Exam.Admin.ViewModels;

/// <summary>考务账号管理（仅管理员）：查看全部账号，批准新注册的账号，停用或重新启用账号。</summary>
public sealed class OperatorAccountsViewModel : BindableBase, IDisposable
{
    private readonly AdminApiClient _api;
    private string _status = string.Empty;
    private long _generation;
    private CancellationTokenSource? _session;
    private readonly HashSet<string> _marked = new(StringComparer.OrdinalIgnoreCase);
    private bool _isPageActive;
    private int _unreadCount;

    public OperatorAccountsViewModel(AdminApiClient api)
    {
        _api = api;
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => _api.IsAdministrator, SetError);
        _api.ConfigurationChanged += OnConfigurationChanged;
    }

    public ObservableCollection<OperatorAccountRowViewModel> Accounts { get; } = [];
    public AsyncRelayCommand RefreshCommand { get; }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }

    public int UnreadCount
    {
        get => _unreadCount;
        private set { if (SetProperty(ref _unreadCount, value)) OnPropertyChanged(nameof(HasUnread)); }
    }
    public bool HasUnread => UnreadCount > 0;
    public bool IsPageActive
    {
        get => _isPageActive;
        set
        {
            if (!SetProperty(ref _isPageActive, value)) return;
            if (value) UnreadCount = 0;
            if (_session is not null && value) _ = UpdateAsync(_session.Token);
        }
    }

    private void OnConfigurationChanged(object? sender, EventArgs e) => NotifyLoginChanged(false);

    public void NotifyLoginChanged(bool connected)
    {
        _generation++;
        _session?.Cancel();
        _session = null;
        UnreadCount = 0;
        _marked.Clear();
        Accounts.Clear();
        Status = string.Empty;
        RefreshCommand.RaiseCanExecuteChanged();
        if (!connected || !_api.IsAdministrator) return;
        _session = new CancellationTokenSource();
        _ = PollAsync(_session);
    }

    private async Task PollAsync(CancellationTokenSource session)
    {
        using (session)
        {
            try
            {
                while (!session.IsCancellationRequested)
                {
                    await UpdateAsync(session.Token);
                    await Task.Delay(TimeSpan.FromSeconds(5), session.Token);
                }
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        }
    }

    private async Task UpdateAsync(CancellationToken ct)
    {
        try
        {
            if (IsPageActive) await LoadAccountsAsync(ct);
            else
            {
                var generation = _generation;
                var count = await _api.CountUnreadApprovalsAsync(ct);
                if (!ct.IsCancellationRequested && !IsPageActive && generation == _generation)
                    UnreadCount = count.Unread;
            }
        }
        catch (Exception error)
        {
            // 后台刷新失败保留上次数字和账号列表，不弹窗。
            if (!ct.IsCancellationRequested && IsPageActive) SetError(error);
        }
    }

    public async Task RefreshAsync()
    {
        await LoadAccountsAsync(_session?.Token ?? CancellationToken.None);
    }

    private async Task LoadAccountsAsync(CancellationToken ct)
    {
        var generation = ++_generation;
        var accounts = await _api.ListOperatorsAsync(ct);
        if (ct.IsCancellationRequested || generation != _generation) return;
        if (!Accounts.Select(row => row.Account).SequenceEqual(accounts))
        {
            Accounts.Clear();
            foreach (var account in accounts)
                Accounts.Add(new OperatorAccountRowViewModel(account, _api.OperatorId, status => SetStatusAsync(account.Username, status), SetError));
        }
        Status = string.Empty;
        if (!IsPageActive) return;
        var visible = accounts.Where(a => a.Status == OperatorStatus.Pending && !_marked.Contains(a.Username))
            .Select(a => a.Username).ToArray();
        if (visible.Length == 0) return;
        await _api.ReadApprovalsAsync(visible, ct);
        if (!ct.IsCancellationRequested) _marked.UnionWith(visible);
    }

    public void Dispose()
    {
        _api.ConfigurationChanged -= OnConfigurationChanged;
        _session?.Cancel();
        _session = null;
        _generation++;
    }

    private async Task SetStatusAsync(string username, OperatorStatus status)
    {
        var generation = _api.Generation;
        try { await _api.SetOperatorStatusAsync(username, status); }
        catch (Exception error)
        {
            if (generation != _api.Generation) return;
            SetError(error);
            ReportFailure("考务账号状态修改未完成", Status);
            return;
        }
        if (generation == _api.Generation) await RefreshAsync();
    }

    private void SetError(Exception exception) => Status = $"操作未完成：{FriendlyErrors.Describe(exception)}";
}

public sealed class OperatorAccountRowViewModel
{
    public OperatorAccountRowViewModel(OperatorAccount account, string currentUsername, Func<OperatorStatus, Task> setStatus,
        Action<Exception> onError)
    {
        Account = account;
        var isSelf = string.Equals(OperatorRules.Key(account.Username), OperatorRules.Key(currentUsername), StringComparison.Ordinal);
        ApproveCommand = new AsyncRelayCommand(() => setStatus(OperatorStatus.Active),
            () => account.Status != OperatorStatus.Active, onError);
        DisableCommand = new AsyncRelayCommand(() => setStatus(OperatorStatus.Disabled),
            () => account.Status != OperatorStatus.Disabled && !isSelf, onError);
    }

    public OperatorAccount Account { get; }
    public string Username => Account.Username;
    public string DisplayName => Account.DisplayName;
    public string RoleText => Account.IsAdministrator ? "管理员" : "考务人员";
    public string StatusText => Account.Status switch
    {
        OperatorStatus.Active => "已启用",
        OperatorStatus.Pending => "等待批准",
        _ => "已停用",
    };
    public StatusLevel StatusLevel => Account.Status switch
    {
        OperatorStatus.Active => StatusLevel.Success,
        OperatorStatus.Pending => StatusLevel.Warning,
        _ => StatusLevel.Neutral,
    };
    public string CreatedText => Account.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string ApproveText => Account.Status == OperatorStatus.Pending ? "批准" : "启用";
    public AsyncRelayCommand ApproveCommand { get; }
    public AsyncRelayCommand DisableCommand { get; }
}
