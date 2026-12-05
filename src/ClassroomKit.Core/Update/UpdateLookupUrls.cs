namespace ClassroomKit.Core.Update;

/// <summary>
/// 查 Release 的候选地址：tag 先试带 v 的，再试不带 v 的。
/// 仓库地址只接受 owner/repo 两段，配置被改坏时宁可报错，也不要把请求发到别的主机。
/// </summary>
public static class UpdateLookupUrls
{
    public const string ApiRoot = "https://api.github.com";

    public static IReadOnlyList<(string Url, string Tag)> Candidates(string? repo, string? version)
    {
        var normalized = UpdateVersion.Normalize(version);
        if (normalized.Length == 0) return Array.Empty<(string, string)>();

        var parts = (repo ?? "").Trim().Trim('/').Split('/');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
            return Array.Empty<(string, string)>();

        var tags = new[] { "v" + normalized, normalized };
        var urls = new List<(string Url, string Tag)>(tags.Length);
        foreach (var tag in tags)
        {
            urls.Add(($"{ApiRoot}/repos/{Uri.EscapeDataString(parts[0])}/{Uri.EscapeDataString(parts[1])}" +
                      $"/releases/tags/{Uri.EscapeDataString(tag)}", tag));
        }
        return urls;
    }
}
