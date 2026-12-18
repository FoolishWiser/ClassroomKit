using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ClassroomKit.Agent.Optimize;

public sealed record GpuDriverInfo(string Name, string DriverVersion, string Provider, string DriverDate, string Source);
public sealed record HardwareProbeResult(IReadOnlyList<GpuDriverInfo> Gpus, string Note);
public sealed record WpsInstallInfo(bool Found, string DisplayName, string Version, string InstallPath, string Source, string Note);
public sealed record WpsHardAccRaw(string? Mode, string? Device, string Note);
public sealed record OptimizeProbeResult(HardwareProbeResult Hardware, WpsInstallInfo Wps, WpsHardAccRaw HardAcc);

/// <summary>优化页只读探测：显卡/驱动信息、WPS 安装信息与 HardAcc 原始值。失败降级为说明，不抛到界面。</summary>
public static class SystemStatusProbe
{
    private const string DisplayClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string HardAccKey = @"Software\Kingsoft\Office\6.0\wpp\HardAcc";

    public static OptimizeProbeResult Probe() => new(ProbeHardware(), ProbeWpsInstall(), ProbeHardAcc());

    public static HardwareProbeResult ProbeHardware()
    {
        var list = new List<GpuDriverInfo>();
        var notes = new List<string>();
        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(DisplayClassKey, false);
            if (baseKey is null) notes.Add("未找到显示适配器类注册表项");
            else
            {
                foreach (var subName in baseKey.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit)).OrderBy(n => n, StringComparer.Ordinal))
                {
                    try
                    {
                        using var sub = baseKey.OpenSubKey(subName, false);
                        if (sub is null) continue;
                        var name = ReadString(sub, "DriverDesc");
                        var version = ReadString(sub, "DriverVersion");
                        var provider = ReadString(sub, "ProviderName");
                        var date = ReadDriverDate(sub);
                        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(version)) continue;
                        list.Add(new GpuDriverInfo(OrUnknown(name, "未知显卡"), OrUnknown(version, "未知"), OrUnknown(provider, "未知"), OrUnknown(date, "未知"), "注册表显示适配器类"));
                    }
                    catch (Exception ex) { notes.Add($"子键 {subName} 读取失败：{ex.Message}"); }
                }
            }
        }
        catch (Exception ex) { notes.Add("读取显卡注册表失败：" + ex.Message); }

        if (list.Count == 0)
        {
            try
            {
                foreach (var name in EnumDisplayAdapterNames())
                    list.Add(new GpuDriverInfo(name, "未知", "未知", "未知", "EnumDisplayDevices 系统 API"));
            }
            catch (Exception ex) { notes.Add("调用显示设备 API 失败：" + ex.Message); }
        }
        if (list.Count == 0 && notes.Count == 0) notes.Add("未能读取到显卡信息");
        return new HardwareProbeResult(list, string.Join("；", notes));
    }

    public static WpsInstallInfo ProbeWpsInstall()
    {
        var notes = new List<string>();
        var candidates = new List<WpsInstallInfo>();
        ScanUninstall(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall", "HKCU 卸载信息", candidates, notes);
        ScanUninstall(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall", "HKLM 卸载信息", candidates, notes);
        ScanUninstall(Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", "HKLM 32 位卸载信息", candidates, notes);
        var best = candidates.OrderByDescending(c => (c.Version.Length > 0 ? 2 : 0) + (c.InstallPath.Length > 0 ? 1 : 0)).FirstOrDefault();
        if (best is null)
        {
            var roots = new (RegistryKey Hive, string Path, string Label)[]
            {
                (Registry.CurrentUser, @"Software\Kingsoft\Office\6.0\common", "HKCU Kingsoft common"),
                (Registry.CurrentUser, @"Software\Kingsoft\Office\6.0\common\InstallRoot", "HKCU Kingsoft InstallRoot"),
                (Registry.LocalMachine, @"Software\WOW6432Node\Kingsoft\Office\6.0\common", "HKLM 32 位 Kingsoft common"),
                (Registry.LocalMachine, @"Software\Kingsoft\Office\6.0\common", "HKLM Kingsoft common")
            };
            foreach (var (hive, path, label) in roots)
            {
                try
                {
                    using var key = hive.OpenSubKey(path, false);
                    if (key is null) continue;
                    var root = (key.GetValue("InstallRoot") as string ?? key.GetValue("") as string ?? "").Trim().Trim('"');
                    if (root.Length == 0) continue;
                    var exe = Path.Combine(root, "wps.exe");
                    if (!File.Exists(exe)) exe = Path.Combine(root, "office6", "wps.exe");
                    if (!File.Exists(exe)) continue;
                    var version = "";
                    try { version = (FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? "").Trim(); } catch { }
                    if (version.StartsWith("v", StringComparison.OrdinalIgnoreCase)) version = version[1..];
                    best = new WpsInstallInfo(true, "WPS Office", version, exe, "安装根目录（" + label + "）", string.Join("；", notes));
                    break;
                }
                catch (Exception ex) { notes.Add($"读取 {label} 失败：{ex.Message}"); }
            }
        }
        if (best is null) return new WpsInstallInfo(false, "WPS Office", "", "", "未找到安装记录", string.Join("；", notes));
        if (notes.Count > 0) best = best with { Note = string.Join("；", notes) };
        return best;
    }

    public static WpsHardAccRaw ProbeHardAcc()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(HardAccKey, false);
            if (key is null) return new WpsHardAccRaw(null, null, "未找到 WPS HardAcc 记录（WPS 可能未运行过）");
            return new WpsHardAccRaw(RawToString(key.GetValue("LastHardAccMode")), RawToString(key.GetValue("LastHardAccDevice")), "");
        }
        catch (Exception ex)
        {
            return new WpsHardAccRaw(null, null, "读取 HardAcc 注册表失败：" + ex.Message);
        }
    }

    private static void ScanUninstall(RegistryKey hive, string path, string label, List<WpsInstallInfo> candidates, List<string> notes)
    {
        try
        {
            using var baseKey = hive.OpenSubKey(path, false);
            if (baseKey is null) return;
            foreach (var subName in baseKey.GetSubKeyNames())
            {
                try
                {
                    using var sub = baseKey.OpenSubKey(subName, false);
                    if (sub is null) continue;
                    var name = (sub.GetValue("DisplayName") as string ?? "").Trim();
                    var publisher = (sub.GetValue("Publisher") as string ?? "").Trim();
                    var isWps = name.Contains("WPS", StringComparison.OrdinalIgnoreCase)
                        || ((publisher.Contains("Kingsoft", StringComparison.OrdinalIgnoreCase) || publisher.Contains("金山", StringComparison.Ordinal))
                            && (name.Contains("Office", StringComparison.OrdinalIgnoreCase) || name.Contains("WPS", StringComparison.OrdinalIgnoreCase)));
                    if (!isWps) continue;
                    var version = (sub.GetValue("DisplayVersion") as string ?? "").Trim();
                    var location = (sub.GetValue("InstallLocation") as string ?? "").Trim().Trim('"');
                    candidates.Add(new WpsInstallInfo(true, name, version, location, "卸载注册表（" + label + "）", ""));
                }
                catch (Exception ex) { if (notes.Count < 3) notes.Add($"{label} 子项读取失败：{ex.Message}"); }
            }
        }
        catch (Exception ex) { if (notes.Count < 3) notes.Add($"读取 {label} 失败：{ex.Message}"); }
    }

    private static string? ReadString(RegistryKey key, string name)
    {
        try { return (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string)?.Trim(); }
        catch { return null; }
    }

    private static string? ReadDriverDate(RegistryKey key)
    {
        try
        {
            var raw = key.GetValue("DriverDate", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw is string text) return text.Trim().Length == 0 ? null : text.Trim();
            if (raw is byte[] { Length: 8 } bytes)
                try { return DateTime.FromFileTime(BitConverter.ToInt64(bytes, 0)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); } catch { }
            return raw is null ? null : Convert.ToString(raw, CultureInfo.InvariantCulture);
        }
        catch { return null; }
    }

    private static string? RawToString(object? value)
    {
        if (value is null) return null;
        if (value is string text) return text.Trim().Length == 0 ? null : text.Trim();
        try { return Convert.ToString(value, CultureInfo.InvariantCulture); } catch { return null; }
    }

    private static string OrUnknown(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static IEnumerable<string> EnumDisplayAdapterNames()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (uint i = 0; i < 32; i++)
        {
            var device = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(null, i, ref device, 0)) break;
            if ((device.StateFlags & 0x1) == 0) continue;
            var name = (device.DeviceString ?? "").Trim();
            if (name.Length > 0 && seen.Add(name)) yield return name;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DisplayDevice lpDisplayDevice, uint dwFlags);
}
