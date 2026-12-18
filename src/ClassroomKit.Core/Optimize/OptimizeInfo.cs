namespace ClassroomKit.Core.Optimize;

public static class OptimizeLinks
{
    public const string WindowsUpdate = "ms-settings:windowsupdate";
    public const string IntelDriverSupport = "https://www.intel.cn/content/www/cn/zh/support/detect.html";
    public const string WpsOfficial = "https://www.wps.cn/";
    public const string ExperimentalProxyNote = "实验性 WPS SDL2 呈现代理尚未启用：本版本未替换任何 DLL、未安装驱动，也不修改 WPS 文件或注册表；该实验能力需独立验证后再考虑。";
}

public sealed record WpsHardAccExplanation(
    string ModeText, string DeviceText, bool SoftwareRendering, bool HardwareRendering, bool ModeDetected);

public static class WpsHardAccExplainer
{
    public static WpsHardAccExplanation Explain(string? mode, string? device)
    {
        var rawMode = (mode ?? "").Trim();
        var rawDevice = (device ?? "").Trim();
        var detected = rawMode.Length > 0;
        var software = false;
        var hardware = false;
        string modeText;
        if (!detected) modeText = "未检测到（WPS 尚未写入该值，可能还没运行过或未产生加速记录）";
        else
        {
            var norm = rawMode.ToLowerInvariant();
            if (norm == "direct2d_warp" || norm.Contains("warp"))
            {
                modeText = $"软件渲染（{rawMode}）：WARP 是 Direct2D 的软件光栅化回退，没有使用显卡硬件加速"; software = true;
            }
            else if (norm.Contains("direct2d")) { modeText = $"Direct2D 硬件加速（{rawMode}）"; hardware = true; }
            else if (norm.Contains("d3d") || norm.Contains("direct3d") || norm is "dx11" or "dx12") { modeText = $"Direct3D 硬件加速（{rawMode}）"; hardware = true; }
            else if (norm.Contains("software") || norm.Contains("gdi") || norm.Contains("cpu")) { modeText = $"软件渲染（{rawMode}）"; software = true; }
            else modeText = $"其他模式（{rawMode}）：无法仅凭该值判断是否使用硬件加速";
        }
        var deviceText = rawDevice.Length == 0
            ? "未检测到（没有记录到上次使用的显卡设备）"
            : $"上次使用的显卡设备：{rawDevice}" + (software ? "（仅为历史记录；当前模式是软件渲染）" : "");
        return new WpsHardAccExplanation(modeText, deviceText, software, hardware, detected);
    }
}
