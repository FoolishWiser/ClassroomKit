using System.Net;
using System.Net.NetworkInformation;
using ClassroomKit.Core.Hotspot;
using ClassroomKit.Core.Logging;
using ClassroomKit.Core.Model;
using Windows.Networking.Connectivity;

namespace ClassroomKit.Agent.Tethering;

/// <summary>
/// 枚举本机所有候选上行网卡，并按“哪块真有外网”挑一块来开热点。
/// 要点：
/// 1) 学校一体机常有 2–3 块有线网卡（校内网 / 监控 / 预留），只有一块真能上外网；
/// 2) 有时候整个学校都没外网，这时仍要用局域网网卡开热点，让学生能连上访问本机资源；
/// 3) 自己开出来的热点网卡必须排除，否则会自己共享自己；判定只认 ICS 的
///    192.168.137.1 + Wi-Fi Direct 虚拟网卡，不能只看网段前缀 —— 学校有线可能也用这个网段。
/// </summary>
public sealed class UplinkProbe
{
    private readonly AppLog _log;

    public UplinkProbe(AppLog log) => _log = log;

    public UplinkChoice Resolve(UplinkConfig uplink, bool allowWifi) =>
        UplinkSelector.Select(Enumerate(), uplink.Mode, allowWifi, uplink.FallbackToLan);

    /// <summary>本机所有网卡（含 Wi-Fi、含不可用的），按“有线优先 + metric”排序。</summary>
    public IReadOnlyList<UplinkCandidate> Enumerate()
    {
        var profiles = ReadProfiles();
        var routes = DefaultRouteMetrics();
        var list = new List<UplinkCandidate>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (nic.OperationalStatus != OperationalStatus.Up) continue;

                var props = nic.GetIPProperties();
                var ipv4 = props.UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                var ip = ipv4?.Address.ToString();
                if (ip is null) continue;

                var gateway = props.GatewayAddresses
                    .Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                              !g.Address.Equals(IPAddress.Any));

                var type = nic.NetworkInterfaceType;
                var isWired = type is NetworkInterfaceType.Ethernet
                    or NetworkInterfaceType.GigabitEthernet
                    or NetworkInterfaceType.FastEthernetT
                    or NetworkInterfaceType.FastEthernetFx
                    or NetworkInterfaceType.Ethernet3Megabit;
                var isWifi = type == NetworkInterfaceType.Wireless80211;

                var guid = nic.Id.Trim('{', '}');
                profiles.TryGetValue(guid, out var profile);

                // 以前只要 192.168.137.x 就判成自家热点，学校把有线也划在这个网段时，
                // 真正能上网的网线会被压到最后（报告 53）。现在要求同时是 ICS 地址
                // 或 Wi-Fi Direct 虚拟网卡的特征，才当成热点自己。
                var wifiDirect = nic.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase);
                var virtualName = nic.Name.Contains("本地连接*", StringComparison.Ordinal);
                var isTethering = (ip == "192.168.137.1" && (wifiDirect || virtualName)) ||
                                  (wifiDirect && virtualName);

                // 受限网络（学校认证页）也算能用；只有本地访问但配了网关时
                // 仍按可用上行处理并留一条日志，避免把“需要登录的校园网”直接判死（报告 54）。
                var score = profile?.Score ?? 0;
                var hasInternet = score >= 2 || (score == 1 && gateway);
                if (score == 1 && gateway)
                    _log.Info($"网卡 {nic.Name} 只有本地访问（可能需要网页认证），但网关可用，先按可用上行处理");

                list.Add(new UplinkCandidate
                {
                    Id = nic.Id,
                    Name = nic.Name,
                    Description = nic.Description,
                    IsWired = isWired,
                    IsWifi = isWifi,
                    HasGateway = gateway,
                    HasInternet = hasInternet,
                    IsTethering = isTethering,
                    Ipv4 = ip,
                    Metric = routes.TryGetValue(ip, out var m) ? m : int.MaxValue / 2,
                    SpeedMbps = nic.Speed > 0 ? nic.Speed / 1_000_000 : 0
                });
            }
            catch (Exception ex)
            {
                _log.Debug($"跳过网卡 {SafeName(nic)}：{ex.Message}");
            }
        }

        return list
            .OrderBy(c => c.IsWired ? 0 : 1)
            .ThenBy(c => c.Metric)
            .ThenByDescending(c => c.SpeedMbps)
            .ToList();
    }

    /// <summary>把选中的网卡映射回 WinRT 连接配置（开热点要用它）。</summary>
    public static ConnectionProfile? ProfileFor(UplinkCandidate candidate)
    {
        var id = candidate.Id.Trim('{', '}');
        ConnectionProfile? fallback = null;
        var bestScore = -1;
        foreach (var profile in SafeProfiles())
        {
            try
            {
                var adapterId = profile.NetworkAdapter?.NetworkAdapterId.ToString("D") ?? "";
                if (!string.Equals(adapterId, id, StringComparison.OrdinalIgnoreCase)) continue;

                // 同一块网卡可能同时有多个连接配置（旧的、受限的、当前连着的）。
                // 以前直接取第一条，可能拿到没有外网的旧配置，热点开起来却上不了网。
                var level = profile.GetNetworkConnectivityLevel();
                var score = level switch
                {
                    NetworkConnectivityLevel.InternetAccess => 3,
                    NetworkConnectivityLevel.ConstrainedInternetAccess => 2,
                    NetworkConnectivityLevel.LocalAccess => 1,
                    _ => 0
                };
                if (fallback is null) fallback = profile;
                if (score > bestScore)
                {
                    bestScore = score;
                    fallback = profile;
                }
                if (score == 3) return profile;
            }
            catch
            {
                // 某些配置文件读不到 adapter，跳过
            }
        }
        return fallback;
    }

    private sealed record ProfileInfo(int Score);

    private static Dictionary<string, ProfileInfo> ReadProfiles()
    {
        var map = new Dictionary<string, ProfileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in SafeProfiles())
        {
            try
            {
                var id = profile.NetworkAdapter?.NetworkAdapterId.ToString("D");
                if (string.IsNullOrEmpty(id)) continue;
                var level = profile.GetNetworkConnectivityLevel();
                var score = level switch
                {
                    NetworkConnectivityLevel.InternetAccess => 3,
                    NetworkConnectivityLevel.ConstrainedInternetAccess => 2,
                    NetworkConnectivityLevel.LocalAccess => 1,
                    _ => 0
                };
                // 同一块网卡可能有多份配置，保留最好的一份。
                if (!map.TryGetValue(id, out var old) || score > old.Score)
                    map[id] = new ProfileInfo(score);
            }
            catch
            {
                // 忽略读不到连接级别的配置
            }
        }
        return map;
    }

    private static IReadOnlyList<ConnectionProfile> SafeProfiles()
    {
        try
        {
            return NetworkInformation.GetConnectionProfiles()?.ToList() ?? new List<ConnectionProfile>();
        }
        catch
        {
            return Array.Empty<ConnectionProfile>();
        }
    }

    // 路由表结果缓存：巡检每轮都枚举网卡，以前每轮起一个 route.exe；10 秒内直接吃缓存。
    private static readonly object RouteCacheLock = new();
    private static readonly TimeSpan RouteCacheTtl = TimeSpan.FromSeconds(10);
    private static DateTimeOffset _routeCheckedAt = DateTimeOffset.MinValue;
    private static Dictionary<string, int>? _routeCache;

    /// <summary>读路由表里 0.0.0.0 默认路由的 metric：真正的“哪块网卡优先上网”。结果缓存 10 秒。</summary>
    private static Dictionary<string, int> DefaultRouteMetrics()
    {
        lock (RouteCacheLock)
        {
            var now = DateTimeOffset.Now;
            if (_routeCache is not null && now - _routeCheckedAt < RouteCacheTtl) return _routeCache;

            var map = ReadDefaultRoutes();
            _routeCache = map;
            _routeCheckedAt = now;
            return map;
        }
    }

    /// <summary>真正去跑 route.exe 的实现（缓存由 <see cref="DefaultRouteMetrics"/> 负责）。</summary>
    private static Dictionary<string, int> ReadDefaultRoutes()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("route.exe", "print -4")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return map;

            // 异步读 + 限时等退出：以前同步 ReadToEnd 没有超时，route.exe 卡住会把巡检线程一起拖住。
            var textTask = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync();   // 顺手排空，免得管道写满卡住子进程
            string text;
            if (proc.WaitForExit(3000))
            {
                text = textTask.GetAwaiter().GetResult();
            }
            else
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* 可能已经自己退了 */ }
                proc.WaitForExit(1000);
                text = textTask.Wait(1000) && textTask.IsCompletedSuccessfully ? textTask.Result : "";
            }

            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("0.0.0.0", StringComparison.Ordinal)) continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5) continue;
                if (!System.Net.IPAddress.TryParse(parts[3], out _)) continue;
                if (!int.TryParse(parts[^1], out var metric)) continue;
                // 同一块网卡有多条默认路由时取最小 metric
                map[parts[3]] = map.TryGetValue(parts[3], out var old) ? Math.Min(old, metric) : metric;
            }
        }
        catch
        {
            // 没有 route.exe 或权限问题：退回按名称排序
        }
        return map;
    }

    private static string SafeName(NetworkInterface nic)
    {
        try { return nic.Name; } catch { return "?"; }
    }
}
