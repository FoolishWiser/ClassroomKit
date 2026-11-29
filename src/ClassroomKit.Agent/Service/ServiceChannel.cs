using System.Text.Json;
using ClassroomKit.Agent.Shell;
using ClassroomKit.Core.Hosts;

namespace ClassroomKit.Agent.Service;

public sealed record HostsRequest(string Id, string Action, IReadOnlyList<HostEntry> Entries, DateTimeOffset At);

public sealed record HostsStatus(string Id, string Action, bool Ok, string Message, bool Applied, int Count, DateTimeOffset At);

/// <summary>
/// 升级请求。不能只带路径：ProgramData\ClassroomKit 是普通用户可写的，
/// SYSTEM 拿到的路径必须能对上「哪个版本、哪份摘要」，否则等于让普通用户指定一个包给管理员装。
/// </summary>
public sealed record InstallRequest(string Id, string MsiPath, string Version, string Sha256, string AssetName, DateTimeOffset At);

public sealed record InstallStatus(string Id, bool Ok, string Message, DateTimeOffset At);

/// <summary>护航任务的心跳：每次 --service-tick 都写一次，守护据此判断它是否真的在跑（不依赖 schtasks 的 ACL）。</summary>
public sealed record ServiceHeartbeat(DateTimeOffset At, string Version, bool Ok);

/// <summary>
/// 普通权限的守护 ↔ SYSTEM 护航任务之间的文件信箱。
/// 为什么不用 socket/管道：护航任务每 5 分钟才醒一次，信箱天然容忍「对方不在」，
/// 也不需要为了提权在用户会话里常驻一个高权限进程。
/// </summary>
public static class ServiceChannel
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Dir => Path.Combine(Paths.DataDir, "service");
    public static string HostsRequestPath => Path.Combine(InboxDir, "hosts.request.json");
    public static string HostsStatusPath => Path.Combine(Dir, "hosts.status.json");
    // 请求是普通用户写的，必须落在 Users 可写的 inbox；状态与心跳是 SYSTEM 写的，留在 service 根（Users 只读）。
    public static string InstallRequestPath => Path.Combine(InboxDir, "install.request.json");
    public static string InstallStatusPath => Path.Combine(Dir, "install.status.json");
    public static string HeartbeatPath => Path.Combine(Dir, "heartbeat.json");

    private static string InboxDir => Paths.ServiceInboxDir;

    public static void WriteHeartbeat(string version, bool ok) =>
        Write(HeartbeatPath, new ServiceHeartbeat(DateTimeOffset.Now, version, ok));

    public static ServiceHeartbeat? ReadHeartbeat() => Read<ServiceHeartbeat>(HeartbeatPath);

    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    public static void Write<T>(string path, T payload)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(payload, Json));
        File.Move(temp, path, overwrite: true);
    }

    public static T? Read<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
        catch
        {
            return null;
        }
    }

    public static void Delete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 忽略 */ }
    }

    /// <summary>等护航任务把同 id 的结果写回来；超时返回 null。</summary>
    public static async Task<T?> WaitAsync<T>(string path, Func<T, bool> match, TimeSpan timeout, CancellationToken ct) where T : class
    {
        var deadline = DateTimeOffset.Now + timeout;
        while (DateTimeOffset.Now < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var value = Read<T>(path);
            if (value is not null && match(value)) return value;
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
        return null;
    }
}
