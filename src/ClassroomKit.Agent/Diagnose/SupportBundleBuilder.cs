using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ClassroomKit.Agent.Shell;
using ClassroomKit.Core.Model;
using ClassroomKit.Core.Support;

namespace ClassroomKit.Agent.Diagnose;

/// <summary>
/// 一键诊断包：自检报告 + 环境 + 脱敏配置摘要 + 在线设备 + 最近 5 个日志。
/// 老师只需要把生成的 zip 发给维护者，不用自己翻 ProgramData。
/// </summary>
public static class SupportBundleBuilder
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private const int MaxLogBytes = 512 * 1024;

    public static string Build(AgentRuntime rt, DiagReport report)
    {
        var config = rt.Config.Current;
        var folder = OutputFolder();
        var path = Path.Combine(folder, $"ClassroomKit-诊断-{DateTime.Now:yyyyMMdd-HHmmss}.zip");

        var entries = new List<KeyValuePair<string, string>>
        {
            new("说明.txt", Explain()),
            new("自检报告.txt", FormatChecks(report)),
            new("自检报告.json", JsonSerializer.Serialize(report, Json)),
            new("环境.txt", EnvironmentText(rt, config)),
            new("配置摘要.json", JsonSerializer.Serialize(ConfigSummary(config), Json)),
            new("在线设备.txt", ClientsText(rt)),
        };

        foreach (var log in RecentLogs())
            entries.Add(new KeyValuePair<string, string>(log.Name, log.Text));

        // 机器名、用户名、热点名、网卡名、客户端名也当作密钥替换：日志里经常带着它们，不能只遮 token。
        string? dnsName = null;
        try { dnsName = Dns.GetHostName(); }
        catch { /* 解析主机名失败不是诊断包生成失败的理由 */ }
        var secrets = new List<string?>
        {
            config.Token,
            config.Hotspot.Passphrase,
            Environment.MachineName,
            Environment.UserName,
            Environment.UserDomainName,
            dnsName,
            Environment.GetEnvironmentVariable("COMPUTERNAME"),
            Environment.GetEnvironmentVariable("USERNAME"),
            Environment.GetEnvironmentVariable("USERDOMAIN"),
            Environment.GetEnvironmentVariable("USERDNSDOMAIN"),
            config.Hotspot.Ssid,
            rt.Guard.LastSnapshot?.CurrentSsid,
            string.Equals(config.Uplink.Mode, "auto", StringComparison.OrdinalIgnoreCase) ? null : config.Uplink.Mode,
        };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                secrets.Add(nic.Name);
                secrets.Add(nic.Description);
            }
        }
        catch { /* 读网卡名失败不影响生成诊断包 */ }
        foreach (var client in rt.Guard.Clients)
            secrets.Add(client.HostName);
        return SupportBundle.Create(path, entries,
            secrets.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!));
    }

    private static string OutputFolder()
    {
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop))
                return Path.Combine(desktop, "ClassroomKit-诊断");
        }
        catch { /* 没有桌面目录时落到 ProgramData */ }

        return Path.Combine(Paths.DataDir, "diagnostics");
    }

    private static string Explain() => string.Join(Environment.NewLine, new[]
    {
        "ClassroomKit 诊断包",
        "包含：自检结果、运行环境、配置摘要（不含令牌与热点密码）、在线设备、最近 5 个日志或崩溃报告。",
        "已尽量脱敏：令牌/密码、计算机名/用户名（含常见环境变量别名）、热点名、网卡名、设备名、IPv4/IPv6/MAC 与本地绝对路径都会变成掩码或占位符。",
        "少于 3 个字符的短值不单独替换（否则会把正文里同名的字全遮掉）；名单外的新写法仍可能漏掉。",
        "自动脱敏不能保证覆盖所有写法，发送前仍建议打开 zip 人工检查一遍。",
        "生成时间：" + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
    });

    private static string FormatChecks(DiagReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"ClassroomKit v{report.version}｜{report.generatedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"结论：{report.summary}");
        sb.AppendLine();
        foreach (var check in report.checks)
        {
            sb.AppendLine($"[{check.status.ToUpperInvariant()}] {check.title}：{check.detail}");
            if (!string.IsNullOrWhiteSpace(check.next)) sb.AppendLine("    下一步：" + check.next);
        }

        return sb.ToString();
    }

    private static string EnvironmentText(AgentRuntime rt, AppConfig config) => string.Join(Environment.NewLine, new[]
    {
        "ClassroomKit：" + AgentRuntime.DisplayVersion(),
        "配置 schema：" + config.SchemaVersion,
        "操作系统：" + RuntimeInformation.OSDescription,
        "运行时：" + RuntimeInformation.FrameworkDescription,
        "架构：" + RuntimeInformation.ProcessArchitecture,
        "管理员：" + (AdminElevation.IsElevated() ? "是" : "否"),
        "计算机：" + SupportBundle.MaskName(Environment.MachineName),
        "用户：" + SupportBundle.MaskName(Environment.UserName, 1),
        "程序目录：<程序目录>",
        "数据目录：<数据目录>",
        "端口：" + config.Port,
    });

    private static object ConfigSummary(AppConfig config) => new
    {
        config.SchemaVersion,
        config.Port,
        hotspot = new
        {
            config.Hotspot.Enabled,
            ssid = SupportBundle.MaskName(config.Hotspot.Ssid),
            config.Hotspot.Band,
            config.Hotspot.TargetClients,
            config.Hotspot.RegistryPeers,
            config.Hotspot.AllowWifiUplink,
            config.Hotspot.GuardIntervalSec,
            config.Hotspot.GuardIntervalMaxSec,
            config.Hotspot.SelfHealEnabled,
            config.Hotspot.RestartAdapterOnIdleNoRx,
        },
        uplink = new
        {
            mode = string.Equals(config.Uplink.Mode, "auto", StringComparison.OrdinalIgnoreCase) ? "auto" : "fixed",
            config.Uplink.FallbackToLan,
        },
        boardSave = new
        {
            config.BoardSave.Enabled,
            config.BoardSave.CloseAfterSave,
            config.BoardSave.NameWithLesson,
            config.BoardSave.NameTemplate,
        },
        lesson = new
        {
            config.Lesson.Enabled,
            config.Lesson.OnlyWhenClassInBoard,
            config.Lesson.StaleMinutes,
            config.Lesson.Subjects,
            config.Lesson.SkipBreakNames,
        },
        ui = new { config.Ui.Theme, config.Ui.OnboardingDone, config.Ui.OnboardingStep, config.Ui.OnboardingPaused },
        update = new { config.Update.AutoInstall, config.Update.CheckOnBoot, config.Update.UpdatePlugin },
        conflict = new { config.Conflict.Enabled, config.Conflict.IgnoreProcesses },
        habits = new { config.Habits.Enabled, count = config.Habits.Rules.Count },
    };

    private static string ClientsText(AgentRuntime rt)
    {
        var clients = rt.Guard.Clients;
        if (clients.Count == 0) return "当前没有设备连上热点。";
        var sb = new StringBuilder();
        foreach (var c in clients)
        {
            var duration = c.ConnectedAt is { } since
                ? (DateTimeOffset.Now - since).ToString(@"hh\:mm\:ss")
                : "-";
            var host = string.IsNullOrWhiteSpace(c.HostName) ? "未命名" : SupportBundle.MaskName(c.HostName);
            sb.AppendLine($"{host}｜{SupportBundle.MaskIp(c.Ip)}｜{SupportBundle.MaskMac(c.Mac)}｜已连接 {duration}");
        }

        return sb.ToString();
    }

    private static IReadOnlyList<(string Name, string Text)> RecentLogs()
    {
        try
        {
            if (!Directory.Exists(Paths.LogDir)) return Array.Empty<(string, string)>();
            return Directory.EnumerateFiles(Paths.LogDir)
                .Where(path => path.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                .Where(path => Path.GetFileName(path).StartsWith("agent-", StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(path).StartsWith("crash-", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(5)
                .Select(path => (Path.GetFileName(path), ReadTail(path, MaxLogBytes)))
                .ToArray();
        }
        catch
        {
            return Array.Empty<(string, string)>();
        }
    }

    private static string ReadTail(string path, int maxBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = (int)Math.Min(stream.Length, maxBytes);
            stream.Seek(-length, SeekOrigin.End);
            var buffer = new byte[length];
            var read = stream.Read(buffer, 0, length);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception ex)
        {
            return "读取日志失败：" + ex.Message;
        }
    }
}