namespace ClassroomKit.Core.Update;

/// <summary>
/// 查 Release 的候选地址：tag 先试带 v 的，再试不带 v 的。
/// 仓库地址只接受 owner/repo 两段且每段只含字母、数字与 . _ -，配置被改坏时宁可报错，
/// 也不要把请求发到别的主机（顺带挡住 .. 和带 / 的路径拼接）。
/// </summary>
public static class UpdateLookupUrls
{
    public const string ApiRoot = "https://api.github.com";

    public static IReadOnlyList<(string Url, string Tag)> Candidates(string? repo, string? version)
    {
        var normalized = UpdateVersion.Normalize(version);
        if (normalized.Length == 0) return Array.Empty<(string, string)>();

        var parts = (repo ?? "").Trim().Trim('/').Split('/');
        if (parts.Length != 2 || !IsSegment(parts[0]) || !IsSegment(parts[1]))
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

    private static bool IsSegment(string value)
    {
        if (value.Length == 0 || value == "." || value == "..") return false;
        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '.' and not '_' and not '-') return false;
        }
        return true;
    }
}
