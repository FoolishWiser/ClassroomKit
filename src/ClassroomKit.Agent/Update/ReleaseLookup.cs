using System.Net;
using System.Net.Http.Headers;
using ClassroomKit.Core.Update;

namespace ClassroomKit.Agent.Update;

/// <summary>
/// SYSTEM 护航任务独立向 GitHub 查 Release，不信任请求里自填的版本与摘要。
/// 网络不可用时宁可拒绝安装并提示手动下载，也不做“信任本地文件”的回退。
/// </summary>
internal static class ReleaseLookup
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public static (GitHubRelease? Release, string Error) Find(string repo, string version)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return (null, "配置里没有更新仓库地址");

        var normalized = UpdateVersion.Normalize(version);
        if (normalized.Length == 0) return (null, "版本号无效");

        var errors = new List<string>();
        foreach (var tag in new[] { "v" + normalized, normalized })
        {
            var url = $"https://api.github.com/repos/{repo.Trim()}/releases/tags/{Uri.EscapeDataString(tag)}";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                request.Headers.UserAgent.ParseAdd("ClassroomKit-Agent/ReleaseVerifier");
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
                using var response = Http.Send(request, HttpCompletionOption.ResponseHeadersRead);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    errors.Add($"tag {tag} 不存在");
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.Forbidden or (HttpStatusCode)429)
                    return (null, "GitHub 接口限流");
                if (!response.IsSuccessStatusCode)
                {
                    errors.Add($"GitHub 返回 {(int)response.StatusCode}");
                    continue;
                }

                var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                var release = ReleaseFeed.ParseOne(body);
                return release is null
                    ? (null, "GitHub 返回的内容无法解析")
                    : (release, "");
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        return (null, errors.Count == 0 ? "没有找到对应的 Release" : string.Join("；", errors.Distinct()));
    }
}
