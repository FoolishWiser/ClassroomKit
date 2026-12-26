using ClassroomKit.Agent.Optimize;
using ClassroomKit.Core.Optimize;

namespace ClassroomKit.Agent.Desktop;

/// <summary>优化页：只读检测显卡驱动与 WPS 状态；系统右键菜单已迁移到独立页面，写入走 intent 账本。</summary>
public sealed partial class MainViewModel
{
    private bool _optimizeRefreshing;
    private string _optimizeStatusMeta = "尚未刷新";
    private string _gpuSummaryText = "尚未读取显卡与驱动信息";
    private string _gpuNoteText = "仅只读查询，不会自动下载或安装驱动。";
    private string _wpsInstallText = "尚未读取 WPS 状态";
    private string _wpsHardAccText = "尚未读取 WPS 加速记录";
    private string _wpsNoteText = "只读检测，不修改 WPS 文件或注册表。";

    public bool OptimizeRefreshing { get => _optimizeRefreshing; private set => Set(ref _optimizeRefreshing, value); }
    public string OptimizeStatusMeta { get => _optimizeStatusMeta; private set => Set(ref _optimizeStatusMeta, value); }
    public string GpuSummaryText { get => _gpuSummaryText; private set => Set(ref _gpuSummaryText, value); }
    public string GpuNoteText { get => _gpuNoteText; private set => Set(ref _gpuNoteText, value); }
    public string WpsInstallText { get => _wpsInstallText; private set => Set(ref _wpsInstallText, value); }
    public string WpsHardAccText { get => _wpsHardAccText; private set => Set(ref _wpsHardAccText, value); }
    public string WpsNoteText { get => _wpsNoteText; private set => Set(ref _wpsNoteText, value); }
    public string ExperimentalProxyNote => OptimizeLinks.ExperimentalProxyNote;

    public RelayCommand RefreshOptimizeCommand { get; private set; } = null!;
    public RelayCommand OpenWindowsUpdateCommand { get; private set; } = null!;
    public RelayCommand OpenIntelDriverSupportCommand { get; private set; } = null!;
    public RelayCommand OpenWpsOfficialCommand { get; private set; } = null!;
    public RelayCommand OpenContextMenuPageCommand { get; private set; } = null!;

    private void InitializeOptimize()
    {
        RefreshOptimizeCommand = new RelayCommand(() => _ = RefreshOptimizeAsync());
        OpenWindowsUpdateCommand = new RelayCommand(() => ShellExec.Open(OptimizeLinks.WindowsUpdate));
        OpenIntelDriverSupportCommand = new RelayCommand(() => ShellExec.Open(OptimizeLinks.IntelDriverSupport));
        OpenWpsOfficialCommand = new RelayCommand(() => ShellExec.Open(OptimizeLinks.WpsOfficial));
        OpenContextMenuPageCommand = new RelayCommand(() => PageKey = PageContextMenu);
    }

    private async Task RefreshOptimizeAsync()
    {
        if (_optimizeRefreshing) return;
        _optimizeRefreshing = true;
        OptimizeRefreshing = true;
        OptimizeStatusMeta = "正在只读检测显卡驱动与 WPS 状态…";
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
}
