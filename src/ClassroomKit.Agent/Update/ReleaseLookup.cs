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
/// </remarks>
internal static class ReleaseLookup
{
    /// <summary>单次请求上限。护航任务每 5 分钟醒一次，这里卡住会一直占着它。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);

    /// <summary>一次 Find 的总预算：两个 tag 最多 12 秒，再留 2 秒余量。</summary>
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(14);

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly ReleaseLookupCache Cache = new();

    public static (GitHubRelease? Release, string Error) Find(string repo, string version)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return (null, "配置里没有更新仓库地址");

        var normalized = UpdateVersion.Normalize(version);
        if (normalized.Length == 0) return (null, "版本号无效");

        if (Cache.TryGet(repo, normalized, out var cached, out var cachedError))
            return (cached, cachedError);

        var (release, error) = Fetch(repo, normalized);
        Cache.Store(repo, normalized, release, error);
        return (release, error);
    }

    private static (GitHubRelease? Release, string Error) Fetch(string repo, string normalized)
    {
        var urls = UpdateLookupUrls.Candidates(repo, normalized);
        if (urls.Count == 0) return (null, "配置里的更新仓库地址不是 owner/repo 形式");

        var errors = new List<string>();
        var clock = Stopwatch.StartNew();

        foreach (var (url, tag) in urls)
        {
            if (clock.Elapsed > TotalBudget)
            {
                errors.Add("查询超时");
                break;
            }

            using var cts = new CancellationTokenSource(RequestTimeout);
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
                errors.Add($"查询超时（{RequestTimeout.TotalSeconds:F0} 秒）");
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        return (null, errors.Count == 0 ? "没有找到对应的 Release" : string.Join("；", errors.Distinct()));
    }
}
