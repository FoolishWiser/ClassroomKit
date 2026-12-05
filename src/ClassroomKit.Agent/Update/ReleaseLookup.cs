using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using ClassroomKit.Core.Update;

namespace ClassroomKit.Agent.Update;

/// <summary>
/// SYSTEM 护航任务独立向 GitHub 查 Release，不信任请求里自填的版本与摘要。
/// 网络不可用时宁可拒绝安装并提示手动下载，也不做“信任本地文件”的回退。
/// </summary>
/// <remarks>
/// 故意不走 config.Update.Mirrors：镜像只用来加速“下载安装包”，不能用来查 Release。
/// 安装校验的唯一信任锚点是 GitHub 自己给的 digest；换成镜像返回的 JSON，
/// 镜像就能自己定义“官方摘要”，整条校验链等于失效。校园网里查不通就让人手动装。
/// 每次请求最多 6 秒，两个 tag 合计不超过 14 秒：护航任务每 5 分钟醒一次，不能一直挂着。
/// </remarks>
internal static class ReleaseLookup
{
    /// <summary>单次请求上限。护航任务每 5 分钟醒一次，这里卡住会一直占着它。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);

    /// <summary>一次 Find 的总预算：两个 tag 最多 12 秒，再留 2 秒余量。</summary>
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(14);

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public static (GitHubRelease? Release, string Error) Find(string repo, string version)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return (null, "配置里没有更新仓库地址");

        var normalized = UpdateVersion.Normalize(version);
        if (normalized.Length == 0) return (null, "版本号无效");

        // 不缓存：service-tick 是每 5 分钟新起的短命进程，进程内缓存一次也用不上。
        return Fetch(repo, normalized);
    }

    private static (GitHubRelease? Release, string Error) Fetch(string repo, string normalized)
    {
        var urls = UpdateLookupUrls.Candidates(repo, normalized);
        if (urls.Count == 0) return (null, "配置里的更新仓库地址不是 owner/repo 形式");

        var errors = new List<string>();
        var clock = Stopwatch.StartNew();

        foreach (var (url, tag) in urls)
        {
            var left = TotalBudget - clock.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                errors.Add("查询超时");
                break;
            }

            var timeout = left < RequestTimeout ? left : RequestTimeout;
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                request.Headers.UserAgent.ParseAdd("ClassroomKit-Agent/ReleaseVerifier");
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

                using var response = Http.Send(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    errors.Add($"tag {tag} 不存在");
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.Forbidden or (HttpStatusCode)429)
                {
                    errors.Add("GitHub 接口限流");
                    break;
                }
                if (!response.IsSuccessStatusCode)
                {
                    errors.Add($"GitHub 返回 {(int)response.StatusCode}");
                    continue;
                }

                var body = response.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
                var release = ReleaseFeed.ParseOne(body);
                if (release is null)
                {
                    errors.Add("GitHub 返回的内容无法解析");
                    continue;
                }
                return (release, "");
            }
            catch (OperationCanceledException)
            {
                // 超时后不再试第二个 tag：同一台机器上两个请求通常一起超时，再等只会拖长护航任务。
                errors.Add("连接 GitHub 超时");
                break;
            }
            catch (HttpRequestException)
            {
                errors.Add("连不上 api.github.com");
                break;
            }
            catch (Exception)
            {
                // 原始英文异常只适合进日志；这里没有 logger，也不该把 .NET 报错弹给老师。
                errors.Add("查询 GitHub 失败");
                break;
            }
        }

        return (null, errors.Count == 0 ? "没有找到对应的 Release" : string.Join("；", errors.Distinct()));
    }
}
