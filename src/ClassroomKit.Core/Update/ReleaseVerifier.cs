namespace ClassroomKit.Core.Update;

/// <summary>
/// 用 GitHub Release 的官方摘要核对安装请求。纯函数，不联网，方便单测。
/// 这不是 Authenticode 签名链：没有代码签名证书时，只能靠官方 release 的 sha256 + 受保护的暂存副本 + 版本上限。
/// </summary>
public static class ReleaseVerifier
{
    public static bool TryMatch(GitHubRelease? release, string? version, string? assetName, string? sha256, out string message)
    {
        message = "";
        if (release is null)
        {
            message = "没有拿到 GitHub Release";
            return false;
        }

        var expectedVersion = UpdateVersion.Normalize(version);
        var officialVersion = UpdateVersion.Normalize(release.Version);
        if (expectedVersion.Length == 0 || officialVersion.Length == 0 ||
            !string.Equals(expectedVersion, officialVersion, StringComparison.OrdinalIgnoreCase))
        {
            message = $"Release 版本 {release.Tag} 与请求版本 {version} 不一致";
            return false;
        }

        if (string.IsNullOrWhiteSpace(assetName))
        {
            message = "安装请求没有资产名，无法核对官方发布";
            return false;
        }

        var asset = release.Assets.FirstOrDefault(a =>
            string.Equals(a.Name, assetName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (asset is null)
        {
            message = $"Release {release.Tag} 里没有资产 {assetName}";
            return false;
        }

        var digest = (asset.Digest ?? "").Trim();
        if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            message = $"官方资产 {asset.Name} 没有 sha256 摘要，拒绝安装";
            return false;
        }

        var official = digest[7..].Trim().ToLowerInvariant();
        var expected = (sha256 ?? "").Trim().ToLowerInvariant();
        if (official.Length != 64 || !official.All(Uri.IsHexDigit) ||
            expected.Length != 64 || !expected.All(Uri.IsHexDigit))
        {
            message = "官方摘要或请求摘要不是有效的 sha256";
            return false;
        }

        if (!string.Equals(official, expected, StringComparison.Ordinal))
        {
            message = $"安装包 sha256 与 GitHub Release 不一致（官方 {official[..12]}…，请求 {expected[..12]}…）";
            return false;
        }

        message = $"版本 {officialVersion}、资产 {asset.Name}、sha256 与 GitHub Release 一致";
        return true;
    }
}
