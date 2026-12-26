using System.Collections.ObjectModel;
using System.Windows.Threading;
using ClassroomKit.Core.ContextMenu;
using ClassroomKit.Core.Ui;

namespace ClassroomKit.Agent.Desktop;

/// <summary>独立「系统右键菜单」页面：只读盘点 + HKCU 经典直接动词的意图账本隐藏/恢复。所有注册表调用在后台线程，结果回到 UI 线程。</summary>
public sealed partial class MainViewModel
{
    private Dispatcher? _contextMenuDispatcher;
    private ContextMenuScanResult? _contextMenuScan;
    private bool _contextMenuRefreshing;
    private bool _contextMenuActionBusy;
    private string _contextMenuStatusText = "尚未扫描；点击「重新扫描」读取当前用户与系统右键菜单";
    private string _contextMenuDiagnosticsText = "";
    private string _contextMenuLedgerWarningText = "";
    private string _contextMenuSearchText = "";
    private string _contextMenuKindFilter = "all";
    private string _contextMenuHiveFilter = "all";
    private string _contextMenuViewFilter = "all";
    private string _contextMenuStateFilter = "all";
    private string _contextMenuScopeFilter = "all";
    private ContextMenuGroupRow? _selectedContextMenuGroup;
    private readonly ContextMenuActionGate _contextMenuGate = new();
    private bool _contextMenuConfirmVisible;
    private string _contextMenuConfirmText = "";
    private string _contextMenuMatchedText = "";

    public ObservableCollection<ContextMenuScopeRow> ContextMenuScopeRows { get; } = new();
    public ObservableCollection<ContextMenuGroupRow> ContextMenuGroups { get; } = new();
    public ObservableCollection<ContextMenuSourceRow> ContextMenuSourceRows { get; } = new();
    public ObservableCollection<ContextMenuOrphanRow> ContextMenuOrphans { get; } = new();
    public bool ContextMenuHasOrphans => ContextMenuOrphans.Count > 0;

    public IReadOnlyList<UiOption> ContextMenuKindOptions { get; } = new[]
    {
        new UiOption("all", "全部类型"), new UiOption("classic", "经典动词"), new UiOption("shell", "Shell 扩展（只读）")
    };
    public IReadOnlyList<UiOption> ContextMenuHiveOptions { get; } = new[]
    {
        new UiOption("all", "全部 Hive"), new UiOption("hkcu", "HKCU 当前用户"), new UiOption("hklm", "HKLM 所有用户"), new UiOption("multiple", "HKCU + HKLM 多处")
    };
    public IReadOnlyList<UiOption> ContextMenuViewOptions { get; } = new[]
    {
        new UiOption("all", "全部视图"), new UiOption("64", "64 位视图"), new UiOption("32", "32 位视图")
    };
    public IReadOnlyList<UiOption> ContextMenuStateOptions { get; } = new[]
    {
        new UiOption("all", "全部状态"), new UiOption("actionable", "可操作（可隐藏/可恢复）"), new UiOption("managed-hidden", "本工具已隐藏"),
        new UiOption("foreign", "其他标记/不接管"), new UiOption("readonly", "只读"), new UiOption("drifted", "漂移/账本待处理"), new UiOption("incomplete", "读取不完整")
    };

    public RelayCommand RefreshContextMenuCommand { get; private set; } = null!;
    public RelayCommand SelectContextMenuScopeCommand { get; private set; } = null!;
    public RelayCommand ContextMenuConfirmCommand { get; private set; } = null!;
    public RelayCommand ContextMenuCancelConfirmCommand { get; private set; } = null!;

    public bool ContextMenuRefreshing { get => _contextMenuRefreshing; private set { if (Set(ref _contextMenuRefreshing, value)) { Raise(nameof(ContextMenuCanRefresh)); Raise(nameof(ContextMenuEmpty)); } } }
    public bool ContextMenuCanRefresh => !_contextMenuRefreshing && !_contextMenuActionBusy && !_contextMenuGate.IsBusyOrPending;
    public string ContextMenuStatusText { get => _contextMenuStatusText; private set => Set(ref _contextMenuStatusText, value); }
    public string ContextMenuMatchedText { get => _contextMenuMatchedText; private set => Set(ref _contextMenuMatchedText, value); }
    public string ContextMenuDiagnosticsText { get => _contextMenuDiagnosticsText; private set { if (Set(ref _contextMenuDiagnosticsText, value)) Raise(nameof(ContextMenuHasDiagnostics)); } }
    public bool ContextMenuHasDiagnostics => _contextMenuDiagnosticsText.Length > 0;
    public string ContextMenuLedgerWarningText { get => _contextMenuLedgerWarningText; private set { if (Set(ref _contextMenuLedgerWarningText, value)) Raise(nameof(ContextMenuHasLedgerWarning)); } }
    public bool ContextMenuHasLedgerWarning => _contextMenuLedgerWarningText.Length > 0;
    public bool ContextMenuEmpty => !_contextMenuRefreshing && _contextMenuScan is not null && ContextMenuGroups.Count == 0;
    public string ContextMenuSearchText { get => _contextMenuSearchText; set { if (Set(ref _contextMenuSearchText, value ?? "")) RebuildContextMenuView(); } }
    public string ContextMenuKindFilter { get => _contextMenuKindFilter; set { if (Set(ref _contextMenuKindFilter, value ?? "all")) RebuildContextMenuView(); } }
    public string ContextMenuHiveFilter { get => _contextMenuHiveFilter; set { if (Set(ref _contextMenuHiveFilter, value ?? "all")) RebuildContextMenuView(); } }
    public string ContextMenuViewFilter { get => _contextMenuViewFilter; set { if (Set(ref _contextMenuViewFilter, value ?? "all")) RebuildContextMenuView(); } }
    public string ContextMenuStateFilter { get => _contextMenuStateFilter; set { if (Set(ref _contextMenuStateFilter, value ?? "all")) RebuildContextMenuView(); } }
    public string ContextMenuScopeFilter { get => _contextMenuScopeFilter; private set => Set(ref _contextMenuScopeFilter, value ?? "all"); }
    public ContextMenuGroupRow? SelectedContextMenuGroup
    {
        get => _selectedContextMenuGroup;
        set
        {
            if (ReferenceEquals(_selectedContextMenuGroup, value)) return;
            _selectedContextMenuGroup = value;
            Raise();
            Raise(nameof(HasSelectedContextMenuGroup));
            Raise(nameof(HasNoSelectedContextMenuGroup));
            RebuildContextMenuSources();
        }
    }
    public bool HasSelectedContextMenuGroup => _selectedContextMenuGroup is not null;
    /// <summary>详情空态的严格反向布尔值：与详情 ScrollViewer 互斥，不能依赖只能 true→Visible 的转换器。</summary>
    public bool HasNoSelectedContextMenuGroup => _selectedContextMenuGroup is null;
    public bool ContextMenuConfirmVisible { get => _contextMenuConfirmVisible; private set => Set(ref _contextMenuConfirmVisible, value); }
    public string ContextMenuConfirmText { get => _contextMenuConfirmText; private set => Set(ref _contextMenuConfirmText, value); }
    /// <summary>确认按钮文案随动作与 Core 二次确认阶段变化；不再是泛化的“确定”。</summary>
    public string ContextMenuConfirmButtonText => _contextMenuGate.Pending?.ConfirmButtonText ?? "确认执行";

    private void InitializeContextMenu()
    {
        _contextMenuDispatcher = Dispatcher.CurrentDispatcher;
        RefreshContextMenuCommand = new RelayCommand(() => _ = RefreshContextMenuAsync(), () => ContextMenuCanRefresh);
        SelectContextMenuScopeCommand = new RelayCommand(p =>
        {
            if (p is string scope) SelectContextMenuScope(scope);
        });
        ContextMenuConfirmCommand = new RelayCommand(ConfirmPendingContextMenuAction);
        ContextMenuCancelConfirmCommand = new RelayCommand(CancelPendingContextMenuAction);
        ContextMenuScopeRows.Add(new ContextMenuScopeRow("all", "全部场景"));
        foreach (var scope in ContextMenuScopes.All) ContextMenuScopeRows.Add(new ContextMenuScopeRow(scope.Id, scope.Title));
        ContextMenuScopeRows[0].IsSelected = true;
    }

    private void SelectContextMenuScope(string scopeId)
    {
        if (!ContextMenuScopeRows.Any(r => r.Id == scopeId)) return;
        ContextMenuScopeFilter = scopeId;
        foreach (var row in ContextMenuScopeRows) row.IsSelected = row.Id == scopeId;
        RebuildContextMenuView();
    }

    private Task RunOnContextMenuUiAsync(Action action)
    {
        var dispatcher = _contextMenuDispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) { action(); return Task.CompletedTask; }
        return dispatcher.InvokeAsync(action).Task;
    }

    /// <summary>后台只读扫描，永不抛到 UI；任何异常都转为可读状态。</summary>
    private async Task RefreshContextMenuAsync()
    {
        if (_contextMenuRefreshing || _contextMenuActionBusy || _contextMenuGate.IsBusyOrPending) return;
        ClearContextMenuConfirm();
        ContextMenuRefreshing = true;
        _contextMenuActionBusy = false;
        foreach (var row in ContextMenuSourceRows) row.SetBusy(true);
        foreach (var row in ContextMenuOrphans) row.SetBusy(true);
        Raise(nameof(ContextMenuCanRefresh));
        RefreshContextMenuCommand.RaiseCanExecuteChanged();
        ContextMenuStatusText = "正在只读扫描当前用户与系统右键菜单…（不会执行菜单命令或写入注册表）";
        ContextMenuScanResult? scan = null;
        string error = "";
        try { scan = await Task.Run(() => _rt.ContextMenu.Scan()).ConfigureAwait(false); }
        catch (Exception ex)
        {
            error = ex.Message;
            _rt.Log.Warn("扫描右键菜单失败：" + ex.Message);
        }
        await RunOnContextMenuUiAsync(() =>
        {
            try
            {
                if (scan is null)
                {
                    ContextMenuStatusText = "扫描失败：" + (string.IsNullOrEmpty(error) ? "未知错误" : error) + "（未修改任何内容）";
                    ContextMenuDiagnosticsText = "扫描异常：" + error;
                    return;
                }
                _contextMenuScan = scan;
                var local = scan.ScannedAt.ToLocalTime().ToString("HH:mm:ss");
                ContextMenuStatusText = $"已扫描 {local} · {scan.LogicalCount} 组 / {scan.PhysicalSourceCount} 个物理来源 · 可隐藏 {scan.HideableSourceCount} · 已隐藏待恢复 {scan.ManagedHiddenCount} · 其他标记 {scan.ForeignMarkedCount} · 漂移/待处理 {scan.DriftedCount} · 读取不完整 {scan.IncompleteCount} · 孤立账本 {scan.Orphans.Count}";
                ContextMenuLedgerWarningText = string.IsNullOrWhiteSpace(scan.LedgerError) ? "" : "账本不可用，本次只读且禁止写入：" + scan.LedgerError;
                ContextMenuDiagnosticsText = scan.Diagnostics.Count == 0 ? "" : string.Join("\n", scan.Diagnostics.Select(d => $"· [{d.Kind}] {d.Message}"));
                var selectedKey = _selectedContextMenuGroup?.GroupKey;
                RebuildContextMenuOrphans();
                RebuildContextMenuView(selectedKey);
            }
            catch (Exception ex)
            {
                _rt.Log.Warn("应用右键菜单扫描结果失败：" + ex.Message);
                ContextMenuStatusText = "显示扫描结果失败：" + ex.Message;
                ContextMenuDiagnosticsText = "显示异常：" + ex.Message;
            }
            finally
            {
                ContextMenuRefreshing = false;
                foreach (var row in ContextMenuSourceRows) row.SetBusy(_contextMenuActionBusy || _contextMenuGate.IsBusyOrPending);
                foreach (var row in ContextMenuOrphans) row.SetBusy(_contextMenuActionBusy || _contextMenuGate.IsBusyOrPending);
                Raise(nameof(ContextMenuCanRefresh));
                RefreshContextMenuCommand.RaiseCanExecuteChanged();
            }
        });
    }

    private ContextMenuQuery BuildContextMenuQuery(string? scopeId = null) => new(
        ScopeId: scopeId ?? ContextMenuScopeFilter,
        SearchText: ContextMenuSearchText,
        Kind: ContextMenuKindFilter switch { "classic" => global::ClassroomKit.Core.ContextMenu.ContextMenuKindFilter.ClassicVerb, "shell" => global::ClassroomKit.Core.ContextMenu.ContextMenuKindFilter.ShellExtension, _ => global::ClassroomKit.Core.ContextMenu.ContextMenuKindFilter.All },
        Hive: ContextMenuHiveFilter switch { "hkcu" => global::ClassroomKit.Core.ContextMenu.ContextMenuHiveFilter.Hkcu, "hklm" => global::ClassroomKit.Core.ContextMenu.ContextMenuHiveFilter.Hklm, "multiple" => global::ClassroomKit.Core.ContextMenu.ContextMenuHiveFilter.Multiple, _ => global::ClassroomKit.Core.ContextMenu.ContextMenuHiveFilter.All },
        View: ContextMenuViewFilter switch { "64" => global::ClassroomKit.Core.ContextMenu.ContextMenuViewFilter.Registry64, "32" => global::ClassroomKit.Core.ContextMenu.ContextMenuViewFilter.Registry32, _ => global::ClassroomKit.Core.ContextMenu.ContextMenuViewFilter.All },
        State: ContextMenuStateFilter switch
        {
            "actionable" => global::ClassroomKit.Core.ContextMenu.ContextMenuStateFilter.Actionable,
            "managed-hidden" => global::ClassroomKit.Core.ContextMenu.ContextMenuStateFilter.ManagedHidden,
            "foreign" => global::ClassroomKit.Core.ContextMenu.ContextMenuStateFilter.ForeignMarked,
            "readonly" => global::ClassroomKit.Core.ContextMenu.ContextMenuStateFilter.ReadOnly,
            "drifted" => global::ClassroomKit.Core.ContextMenu.ContextMenuStateFilter.Drifted,
            "incomplete" => global::ClassroomKit.Core.ContextMenu.ContextMenuStateFilter.Incomplete,
            _ => global::ClassroomKit.Core.ContextMenu.ContextMenuStateFilter.All
        });

    private void RebuildContextMenuView(string? preferredKey = null)
    {
        var scan = _contextMenuScan;
        if (scan is null) { ContextMenuGroups.Clear(); ContextMenuSourceRows.Clear(); ContextMenuOrphans.Clear(); Raise(nameof(ContextMenuHasOrphans)); SelectedContextMenuGroup = null; Raise(nameof(ContextMenuEmpty)); return; }
        preferredKey ??= _selectedContextMenuGroup?.GroupKey;
        var unfilteredByScope = ContextMenuInventory.Query(scan.Groups, BuildContextMenuQuery("all"));
        foreach (var scopeRow in ContextMenuScopeRows)
        {
            scopeRow.Count = scopeRow.Id == "all" ? unfilteredByScope.Groups.Count : unfilteredByScope.Groups.Count(g => string.Equals(g.Scope.Id, scopeRow.Id, StringComparison.OrdinalIgnoreCase));
            scopeRow.IsSelected = scopeRow.Id == ContextMenuScopeFilter;
        }
        var result = ContextMenuInventory.Query(scan.Groups, BuildContextMenuQuery());
        ContextMenuGroups.Clear();
        ContextMenuGroupRow? toSelect = null;
        foreach (var group in result.Groups)
        {
            var row = new ContextMenuGroupRow(group);
            ContextMenuGroups.Add(row);
            if (preferredKey is not null && string.Equals(group.GroupKey, preferredKey, StringComparison.OrdinalIgnoreCase)) toSelect = row;
        }
        toSelect ??= ContextMenuGroups.FirstOrDefault();
        ContextMenuMatchedText = $"显示 {ContextMenuGroups.Count} 组 · 匹配 {result.MatchedSourceCount} / {result.TotalSourceCount} 个物理来源（点击一组查看来源与操作）";
        SelectedContextMenuGroup = null;
        SelectedContextMenuGroup = toSelect;
        Raise(nameof(ContextMenuEmpty));
    }

    /// <summary>孤立账本记录仅作只读诊断；即使搜索/过滤无组仍保留显示，唯一操作是经确认后仅归档账本。</summary>
    private void RebuildContextMenuOrphans()
    {
        ContextMenuOrphans.Clear();
        var scan = _contextMenuScan;
        var busy = _contextMenuActionBusy || _contextMenuRefreshing || _contextMenuGate.IsBusyOrPending;
        if (scan is not null)
        {
            foreach (var orphan in scan.Orphans)
                ContextMenuOrphans.Add(new ContextMenuOrphanRow(orphan, OnContextMenuOrphanArchiveRequested, busy));
        }
        Raise(nameof(ContextMenuHasOrphans));
    }

    private void RebuildContextMenuSources()
    {
        ContextMenuSourceRows.Clear();
        var row = _selectedContextMenuGroup;
        if (row is not null)
        {
            foreach (var source in row.Group.Sources)
                ContextMenuSourceRows.Add(new ContextMenuSourceRow(source, OnContextMenuHideRequested, OnContextMenuRestoreRequested, OnContextMenuArchiveRequested, _contextMenuActionBusy || _contextMenuRefreshing || _contextMenuGate.IsBusyOrPending));
        }
        Raise(nameof(HasSelectedContextMenuGroup));
        Raise(nameof(HasNoSelectedContextMenuGroup));
    }

    private void OnContextMenuHideRequested(ContextMenuSourceRow row) => RequestContextMenuAction(ContextMenuWriteAction.Hide, row.Status.Source.Target, row.Status.StatusText);
    private void OnContextMenuRestoreRequested(ContextMenuSourceRow row) => RequestContextMenuAction(ContextMenuWriteAction.Restore, row.Status.Source.Target, row.Status.StatusText);
    private void OnContextMenuArchiveRequested(ContextMenuSourceRow row) => RequestContextMenuAction(ContextMenuWriteAction.ArchiveLedger, row.Status.Source.Target, row.Status.StatusText);
    private void OnContextMenuOrphanArchiveRequested(ContextMenuOrphanRow row) => RequestContextMenuAction(ContextMenuWriteAction.ArchiveLedger, row.Orphan.Record.Target, row.StateText);

    /// <summary>所有写动作的唯一入口：只生成待确认文案，绝不在此调用服务或写入器。</summary>
    private void RequestContextMenuAction(ContextMenuWriteAction action, ContextMenuTarget target, string? sourceStatus)
    {
        if (_contextMenuActionBusy || _contextMenuRefreshing)
        {
            Toast("右键菜单正在只读扫描或执行已确认操作，请稍候");
            return;
        }
        if (!_contextMenuGate.TryRequest(action, target, sourceStatus, out var request))
        {
            Toast("已有待确认的右键菜单操作，请先确认或取消");
            return;
        }
        ShowContextMenuConfirmation(request);
        ContextMenuStatusText = "等待确认：尚未调用写入器或修改任何注册表、账本内容。";
        _rt.Log.Info("右键菜单写操作等待用户确认：" + ContextMenuActionConfirmation.ActionLabel(action));
    }

    /// <summary>把待确认（首次或 Core 二次确认）或空状态同步到界面；空状态会丢弃尚未确认的请求。</summary>
    private void ShowContextMenuConfirmation(ContextMenuPendingAction? pending)
    {
        if (pending is null) _contextMenuGate.Cancel();
        ContextMenuConfirmVisible = pending is not null;
        ContextMenuConfirmText = pending?.Prompt ?? "";
        Raise(nameof(ContextMenuConfirmButtonText));
        Raise(nameof(ContextMenuCanRefresh));
        RefreshContextMenuCommand?.RaiseCanExecuteChanged();
    }

    private void ConfirmPendingContextMenuAction()
    {
        if (_contextMenuActionBusy || _contextMenuRefreshing) return;
        if (!_contextMenuGate.TryConfirm(out var request))
        {
            Toast("没有待确认的右键菜单操作");
            return;
        }
        ShowContextMenuConfirmation(null);
        _ = ExecuteContextMenuActionAsync(request);
    }

    /// <summary>仅执行用户已在应用内确认的请求；Hide 首次确认即可执行，Core 要求风险二次确认时仍经同一闸门。</summary>
    private async Task ExecuteContextMenuActionAsync(ContextMenuPendingAction request)
    {
        if (_contextMenuActionBusy || _contextMenuRefreshing)
        {
            ShowContextMenuConfirmation(_contextMenuGate.Complete(null));
            return;
        }
        _contextMenuActionBusy = true;
        foreach (var row in ContextMenuSourceRows) row.SetBusy(true);
        foreach (var row in ContextMenuOrphans) row.SetBusy(true);
        Raise(nameof(ContextMenuCanRefresh));
        RefreshContextMenuCommand?.RaiseCanExecuteChanged();
        ContextMenuActionResult? result = null;
        string error = "";
        try
        {
            var target = request.Target;
            result = await Task.Run(() => request.Action switch
            {
                ContextMenuWriteAction.Hide => _rt.ContextMenu.HideCurrentUser(target.ScopeId, target.View, target.KeyName),
                ContextMenuWriteAction.Restore => _rt.ContextMenu.RestoreCurrentUser(target.ScopeId, target.View, target.KeyName, confirmLegacyV1: request.ConfirmLegacyV1, confirmDrift: request.ConfirmDrift),
                ContextMenuWriteAction.ArchiveLedger => _rt.ContextMenu.ArchiveRecord(target.ScopeId, target.View, target.KeyName, confirm: true),
                _ => ContextMenuActionResult.Fail("未知操作（未修改任何内容）")
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _rt.Log.Warn("右键菜单管理异常：" + ex.Message);
        }
        await RunOnContextMenuUiAsync(() =>
        {
            var next = _contextMenuGate.Complete(result);
            _contextMenuActionBusy = false;
            foreach (var row in ContextMenuSourceRows) row.SetBusy(false);
            foreach (var row in ContextMenuOrphans) row.SetBusy(false);
            Raise(nameof(ContextMenuCanRefresh));
            RefreshContextMenuCommand?.RaiseCanExecuteChanged();
            if (next is not null)
            {
                ShowContextMenuConfirmation(next);
                ContextMenuStatusText = "等待再次确认：尚未完成此写操作。";
                _rt.Log.Info("右键菜单写操作需要再次确认：" + next.Action + " @ " + next.Target.KeyName);
                return;
            }
            ShowContextMenuConfirmation(null);
            if (result is null)
            {
                var msg = "右键菜单操作异常结束，请重新扫描确认当前状态：" + (string.IsNullOrEmpty(error) ? "未知错误" : error);
                ContextMenuStatusText = msg;
                Toast(msg, true);
                _ = RefreshContextMenuAsync();
                return;
            }
            if (result.Ok)
            {
                _rt.Log.Info("右键菜单管理（已确认）：" + result.Message);
                ContextMenuStatusText = result.Message;
                Toast(result.Message);
            }
            else
            {
                _rt.Log.Warn("右键菜单确认操作失败：" + result.Message);
                ContextMenuStatusText = "未完成：" + result.Message;
                Toast("未完成：" + result.Message, true);
            }
            _ = RefreshContextMenuAsync();
        });
    }

    /// <summary>取消只丢弃尚未确认的请求，不调用任何服务或写入器；已确认并执行中的请求不能被取消。</summary>
    private void CancelPendingContextMenuAction()
    {
        if (_contextMenuGate.IsBusy)
        {
            Toast("正在执行已确认的操作，不能取消");
            return;
        }
        if (!_contextMenuGate.IsBusyOrPending)
        {
            ClearContextMenuConfirm();
            return;
        }
        ClearContextMenuConfirm();
        _rt.Log.Info("用户取消右键菜单写操作：未调用写入器、未修改注册表或账本。");
        Toast("已取消，未修改注册表或账本");
    }

    private void ClearContextMenuConfirm()
    {
        ShowContextMenuConfirmation(null);
    }
}

public sealed class ContextMenuScopeRow : ObservableObject
{
    private int _count;
    private bool _isSelected;
    public string Id { get; }
    public string Title { get; }
    public int Count { get => _count; set { if (Set(ref _count, value)) { Raise(nameof(CountText)); } } }
    public string CountText => _count.ToString();
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public ContextMenuScopeRow(string id, string title) { Id = id; Title = title; }
}

public sealed class ContextMenuGroupRow : ObservableObject
{
    public ContextMenuGroup Group { get; }
    public string GroupKey => Group.GroupKey;
    public string DisplayName => Group.DisplayName;
    public string KindLabel => Group.KindLabel;
    public string ScopeTitle => Group.ScopeTitle;
    public string KeyName => Group.KeyName;
    public string SourceCountText => Group.SourceCountText;
    public string SourceBadgeText => Group.SourceBadgeText;
    public string SummaryText => Group.SummaryText;
    public string SourceSummaryLine => Group.SourceSummaryLine;
    public bool IsWritable => Group.HasWritable;
    public bool IsProblem => Group.HasDrift || Group.HasIncomplete;
    public ContextMenuGroupRow(ContextMenuGroup group) { Group = group; }
}

public sealed class ContextMenuSourceRow : ObservableObject
{
    private bool _isBusy;
    public ContextMenuSourceStatus Status { get; }
    public string DisplayName => Status.DisplayName;
    public string SourceBadge => Status.Source.SourceBadge + (Status.Source.Target.Hive == ContextMenuHive.HKCU ? " · 当前用户" : " · 系统只读");
    public string RegistryPath => Status.Source.RegistryPath;
    public string CommandDisplay => Status.Source.CommandDisplay;
    public string DetailText => Status.Source.DetailText;
    public string StatusText => Status.StatusText;
    public string ControlText => Status.ControlText;
    public string StateKey => Status.StateKey;
    public bool IsProblem => Status.State is ContextMenuSourceState.Drifted or ContextMenuSourceState.Incomplete or ContextMenuSourceState.ForeignMarked;
    public bool IsManaged => Status.State == ContextMenuSourceState.ManagedHidden;
    public bool ShowHideButton => Status.CanHide;
    public bool ShowRestoreButton => Status.CanRestore;
    public bool ShowArchiveButton => Status.State == ContextMenuSourceState.Drifted && !Status.CanRestore && !Status.CanHide;
    public bool CanHide => Status.CanHide && !_isBusy;
    public bool CanRestore => Status.CanRestore && !_isBusy;
    public bool CanArchive => ShowArchiveButton && !_isBusy;
    public RelayCommand HideCommand { get; }
    public RelayCommand RestoreCommand { get; }
    public RelayCommand ArchiveCommand { get; }

    public ContextMenuSourceRow(ContextMenuSourceStatus status, Action<ContextMenuSourceRow> onHide, Action<ContextMenuSourceRow> onRestore, Action<ContextMenuSourceRow> onArchive, bool busy)
    {
        Status = status;
        _isBusy = busy;
        HideCommand = new RelayCommand(() => onHide(this), () => CanHide);
        RestoreCommand = new RelayCommand(() => onRestore(this), () => CanRestore);
        ArchiveCommand = new RelayCommand(() => onArchive(this), () => CanArchive);
    }

    public void SetBusy(bool busy)
    {
        if (_isBusy == busy) return;
        _isBusy = busy;
        Raise(nameof(CanHide)); Raise(nameof(CanRestore)); Raise(nameof(CanArchive));
        HideCommand.RaiseCanExecuteChanged(); RestoreCommand.RaiseCanExecuteChanged(); ArchiveCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>孤立账本记录行：显示需人工诊断的信息，唯一命令为仅归档账本（仍需确认），绝不操作注册表。</summary>
public sealed class ContextMenuOrphanRow : ObservableObject
{
    private bool _isBusy;
    public ContextMenuOrphanRecord Orphan { get; }
    public string DisplayName => Orphan.DisplayName;
    public string ScopeTitle => Orphan.ScopeTitle;
    public string RegistryPath => Orphan.RegistryPath;
    public string StateText => Orphan.StateText;
    public string DetailText => Orphan.DetailText;
    public string ActionHint => Orphan.ActionHint;
    public string ArchiveButtonText => Orphan.ArchiveButtonText;
    public string RecordId => Orphan.RecordId;
    public string OriginText => Orphan.OriginText;
    public string FingerprintText => Orphan.FingerprintText;
    public bool CanArchive => !_isBusy;
    public RelayCommand ArchiveCommand { get; }

    public ContextMenuOrphanRow(ContextMenuOrphanRecord orphan, Action<ContextMenuOrphanRow> onArchive, bool busy)
    {
        Orphan = orphan;
        _isBusy = busy;
        ArchiveCommand = new RelayCommand(() => onArchive(this), () => CanArchive);
    }

    public void SetBusy(bool busy)
    {
        if (_isBusy == busy) return;
        _isBusy = busy;
        Raise(nameof(CanArchive));
        ArchiveCommand.RaiseCanExecuteChanged();
    }
}
