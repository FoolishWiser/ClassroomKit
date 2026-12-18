using System.Collections.ObjectModel;
using ClassroomKit.Agent.Optimize;
using ClassroomKit.Core.ContextMenu;
using ClassroomKit.Core.Optimize;

namespace ClassroomKit.Agent.Desktop;

public sealed partial class MainViewModel
{
    private bool _optimizeRefreshing;
    private string _optimizeStatusMeta = "尚未刷新";
    private string _gpuSummaryText = "尚未读取显卡与驱动信息";
    private string _gpuNoteText = "仅只读查询，不会自动下载或安装驱动。";
    private string _wpsInstallText = "尚未读取 WPS 状态";
    private string _wpsHardAccText = "尚未读取 WPS 加速记录";
    private string _wpsNoteText = "只读检测，不修改 WPS 文件或注册表。";
    private string _contextMenuSummaryText = "尚未读取右键菜单";
    private string _contextMenuErrorText = "";
    private bool _contextMenuHasErrors;
    private bool _contextMenuActionBusy;

    public ObservableCollection<ContextMenuRow> ContextMenuRows { get; } = new();
    public bool ContextMenuEmpty => ContextMenuRows.Count == 0;
    public bool OptimizeRefreshing { get => _optimizeRefreshing; private set => Set(ref _optimizeRefreshing, value); }
    public string OptimizeStatusMeta { get => _optimizeStatusMeta; private set => Set(ref _optimizeStatusMeta, value); }
    public string GpuSummaryText { get => _gpuSummaryText; private set => Set(ref _gpuSummaryText, value); }
    public string GpuNoteText { get => _gpuNoteText; private set => Set(ref _gpuNoteText, value); }
    public string WpsInstallText { get => _wpsInstallText; private set => Set(ref _wpsInstallText, value); }
    public string WpsHardAccText { get => _wpsHardAccText; private set => Set(ref _wpsHardAccText, value); }
    public string WpsNoteText { get => _wpsNoteText; private set => Set(ref _wpsNoteText, value); }
    public string ContextMenuSummaryText { get => _contextMenuSummaryText; private set => Set(ref _contextMenuSummaryText, value); }
    public string ContextMenuErrorText { get => _contextMenuErrorText; private set => Set(ref _contextMenuErrorText, value); }
    public bool ContextMenuHasErrors { get => _contextMenuHasErrors; private set => Set(ref _contextMenuHasErrors, value); }
    public string ContextMenuScanNote => "只管理当前用户 HKCU\\Software\\Classes 下 *\\shell、Directory\\shell、Directory\\Background\\shell 的直接动词键；不碰 HKLM/HKCR、shellex、Win11 新菜单或系统「新建/发送到」。隐藏只添加 LegacyDisable=1，原有 LegacyDisable 不接管。";
    public string ExperimentalProxyNote => OptimizeLinks.ExperimentalProxyNote;

    public RelayCommand RefreshOptimizeCommand { get; private set; } = null!;
    public RelayCommand OpenWindowsUpdateCommand { get; private set; } = null!;
    public RelayCommand OpenIntelDriverSupportCommand { get; private set; } = null!;
    public RelayCommand OpenWpsOfficialCommand { get; private set; } = null!;

    private void InitializeOptimize()
    {
        RefreshOptimizeCommand = new RelayCommand(() => { _ = RefreshOptimizeAsync(); });
        OpenWindowsUpdateCommand = new RelayCommand(() => ShellExec.Open(OptimizeLinks.WindowsUpdate));
        OpenIntelDriverSupportCommand = new RelayCommand(() => ShellExec.Open(OptimizeLinks.IntelDriverSupport));
        OpenWpsOfficialCommand = new RelayCommand(() => ShellExec.Open(OptimizeLinks.WpsOfficial));
    }

    private async Task RefreshOptimizeAsync()
    {
        if (_optimizeRefreshing) return;
        _optimizeRefreshing = true;
        OptimizeRefreshing = true;
        OptimizeStatusMeta = "正在只读检测显卡驱动、WPS 状态与右键菜单…";
        try
        {
            OptimizeProbeResult? probe = null;
            var probeError = "";
            try { probe = await Task.Run(SystemStatusProbe.Probe).ConfigureAwait(true); }
            catch (Exception ex)
            {
                probeError = ex.Message;
                _rt.Log.Warn("优化页系统状态探测失败：" + ex.Message);
            }
            if (probe is not null) ApplyProbe(probe);
            else
            {
                GpuSummaryText = "未知：读取显卡与驱动信息失败";
                GpuNoteText = "读取失败：" + probeError + "（未修改任何系统设置）";
                WpsInstallText = "未知：读取 WPS 安装信息失败";
                WpsHardAccText = "未检测到（读取失败：" + probeError + "）";
            }
            await RefreshContextMenuCoreAsync().ConfigureAwait(true);
            OptimizeStatusMeta = $"已刷新 {DateTime.Now:HH:mm:ss} · 只读检测，不会自动下载/安装驱动或修改 WPS";
        }
        catch (Exception ex)
        {
            OptimizeStatusMeta = "刷新失败：" + ex.Message;
            _rt.Log.Warn("刷新优化页失败：" + ex.Message);
        }
        finally
        {
            _optimizeRefreshing = false;
            OptimizeRefreshing = false;
        }
    }

    private void ApplyProbe(OptimizeProbeResult probe)
    {
        var hw = probe.Hardware;
        if (hw.Gpus.Count == 0)
        {
            GpuSummaryText = "未知：未能读取到显卡信息";
            GpuNoteText = string.IsNullOrWhiteSpace(hw.Note) ? "注册表与系统 API 均未返回可用信息；未自动下载或安装驱动。" : hw.Note + "（只读检测失败，不会下载或安装驱动）";
        }
        else
        {
            GpuSummaryText = string.Join("\n\n", hw.Gpus.Select(g => $"{g.Name}\n驱动版本：{g.DriverVersion} · 提供方：{g.Provider} · 驱动日期：{g.DriverDate}"));
            var sources = string.Join("、", hw.Gpus.Select(g => g.Source).Distinct(StringComparer.Ordinal));
            GpuNoteText = $"来源：{sources}；只读查询，不会自动下载或安装驱动。" + (string.IsNullOrWhiteSpace(hw.Note) ? "" : " 备注：" + hw.Note);
        }

        var wps = probe.Wps;
        if (wps.Found)
        {
            var ver = string.IsNullOrWhiteSpace(wps.Version) ? "未知" : wps.Version;
            var path = string.IsNullOrWhiteSpace(wps.InstallPath) ? "未知（注册表未记录安装位置）" : wps.InstallPath;
            WpsInstallText = $"{wps.DisplayName} · 版本 {ver}\n安装位置：{path}\n来源：{wps.Source}" + (string.IsNullOrWhiteSpace(wps.Note) ? "" : "\n备注：" + wps.Note);
        }
        else
        {
            WpsInstallText = "未检测到已安装的 WPS Office（已尽力查询卸载注册表与 Kingsoft 安装根目录；便携版或受限环境可能识别不到）" + (string.IsNullOrWhiteSpace(wps.Note) ? "" : "\n备注：" + wps.Note);
        }

        var explanation = WpsHardAccExplainer.Explain(probe.HardAcc.Mode, probe.HardAcc.Device);
        WpsHardAccText =
            $"上次加速模式：{explanation.ModeText}\n" +
            $"{explanation.DeviceText}\n" +
            $"注册表原始值：LastHardAccMode={(probe.HardAcc.Mode ?? "未检测到")}；LastHardAccDevice={(probe.HardAcc.Device ?? "未检测到")}" +
            (string.IsNullOrWhiteSpace(probe.HardAcc.Note) ? "" : "\n备注：" + probe.HardAcc.Note);
        WpsNoteText = "只读查看 WPS 状态和 HardAcc 记录，不修改 WPS 文件或注册表；更新请走官方入口。" + Environment.NewLine + OptimizeLinks.ExperimentalProxyNote;
    }

    private async Task RefreshContextMenuCoreAsync()
    {
        ContextMenuListResult? result = null;
        try { result = await Task.Run(() => _rt.ContextMenu.List()).ConfigureAwait(true); }
        catch (Exception ex)
        {
            _rt.Log.Warn("读取右键菜单状态失败：" + ex.Message);
            ContextMenuRows.Clear();
            Raise(nameof(ContextMenuEmpty));
            ContextMenuSummaryText = "读取右键菜单失败";
            ContextMenuErrorText = ex.Message;
            ContextMenuHasErrors = true;
            return;
        }
        ContextMenuRows.Clear();
        foreach (var entry in result.Entries)
            ContextMenuRows.Add(new ContextMenuRow(entry, OnContextMenuHideRequested, OnContextMenuRestoreRequested));
        Raise(nameof(ContextMenuEmpty));
        var total = result.Entries.Count;
        var hidden = result.Entries.Count(e => e.IsManagedHidden);
        var foreign = result.Entries.Count(e => e.IsForeignDisabled);
        var mismatch = result.Entries.Count(e => e.HasLedgerMismatch);
        ContextMenuSummaryText = total == 0
            ? "没有找到可由本工具管理的经典右键菜单项"
            : $"共 {total} 项：显示中 {total - hidden - foreign - mismatch} · 本工具已隐藏 {hidden} · 已有其他 LegacyDisable {foreign} · 账本不一致 {mismatch}";
        ContextMenuErrorText = string.Join("\n", result.Errors);
        ContextMenuHasErrors = result.Errors.Count > 0;
    }

    private void OnContextMenuHideRequested(ContextMenuRow row) => _ = RunContextMenuActionAsync(row, hide: true);
    private void OnContextMenuRestoreRequested(ContextMenuRow row) => _ = RunContextMenuActionAsync(row, hide: false);

    private async Task RunContextMenuActionAsync(ContextMenuRow row, bool hide)
    {
        if (_contextMenuActionBusy)
        {
            Toast("右键菜单操作正在进行，请稍等");
            return;
        }
        _contextMenuActionBusy = true;
        row.SetBusy(true);
        try
        {
            var entry = row.Entry;
            var result = await Task.Run(() => hide
                ? _rt.ContextMenu.Hide(entry.ScopeKey, entry.KeyName)
                : _rt.ContextMenu.Restore(entry.ScopeKey, entry.KeyName)).ConfigureAwait(true);
            if (result.Ok)
            {
                _rt.Log.Info("右键菜单管理：" + result.Message);
                Toast(result.Message);
            }
            else
            {
                _rt.Log.Warn("右键菜单管理失败：" + result.Message);
                Toast(result.Message, error: true);
            }
        }
        catch (Exception ex)
        {
            _rt.Log.Error("右键菜单管理异常：" + ex);
            Toast("右键菜单操作失败：" + ex.Message, true);
        }
        finally
        {
            _contextMenuActionBusy = false;
            row.SetBusy(false);
        }
        await RefreshContextMenuCoreAsync().ConfigureAwait(true);
    }
}

/// <summary>右键菜单列表行：只展示与触发可逆隐藏/恢复，绝不执行命令文本。</summary>
public sealed class ContextMenuRow : ObservableObject
{
    private bool _isBusy;

    public ContextMenuEntry Entry { get; }
    public string DisplayName => Entry.DisplayName;
    public string ScopeTitle => Entry.ScopeTitle;
    public string RegistryPath => Entry.RegistryPath;
    public string CommandText => Entry.CommandText;
    public string StatusText => Entry.Status;
    public bool IsProblem => Entry.HasLedgerMismatch;
    public bool ShowHideButton => Entry.CanHide;
    public bool ShowRestoreButton => Entry.CanRestore;
    public string HideButtonText => "隐藏（仅添加 LegacyDisable=1）";
    public string RestoreButtonText => "恢复（仅删除本工具写入的值）";
    public bool IsBusy => _isBusy;
    public bool CanHide => Entry.CanHide && !_isBusy;
    public bool CanRestore => Entry.CanRestore && !_isBusy;
    public RelayCommand HideCommand { get; }
    public RelayCommand RestoreCommand { get; }

    public ContextMenuRow(ContextMenuEntry entry, Action<ContextMenuRow> onHide, Action<ContextMenuRow> onRestore)
    {
        Entry = entry;
        HideCommand = new RelayCommand(() => onHide(this), () => CanHide);
        RestoreCommand = new RelayCommand(() => onRestore(this), () => CanRestore);
    }

    public void SetBusy(bool busy)
    {
        if (_isBusy == busy) return;
        _isBusy = busy;
        Raise(nameof(IsBusy));
        Raise(nameof(CanHide));
        Raise(nameof(CanRestore));
        HideCommand.RaiseCanExecuteChanged();
        RestoreCommand.RaiseCanExecuteChanged();
    }
}
