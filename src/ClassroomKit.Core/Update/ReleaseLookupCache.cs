namespace ClassroomKit.Core.Update;

/// <summary>
/// 查 Release 结果的短时缓存。护航任务每 5 分钟醒一次，GitHub 匿名接口只有 60 次/小时，
/// 同一个版本在窗口里反复重试时不该重复打网络。成功缓存 10 分钟；失败只留 2 分钟，
/// 因为失败常常是 DNS 抖动或瞬时限流，缓存太久会把一次故障拖成半小时升不了级。
/// </summary>
public sealed class ReleaseLookupCache
{
    public static readonly TimeSpan SuccessTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(2);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _now;

    public ReleaseLookupCache(Func<DateTimeOffset>? now = null) => _now = now ?? (() => DateTimeOffset.UtcNow);

    public bool TryGet(string repo, string version, out GitHubRelease? release, out string error)
    {
        release = null;
        error = "";

        var key = Key(repo, version);
        Entry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out entry)) return false;
            var ttl = entry.Release is null ? FailureTtl : SuccessTtl;
            if (_now() - entry.At > ttl)
            {
                _entries.Remove(key);
                return false;
            }
        }

        release = entry.Release;
        error = entry.Error;
        return true;
    }

    public void Store(string repo, string version, GitHubRelease? release, string error)
    {
        var key = Key(repo, version);
        lock (_gate) _entries[key] = new Entry(_now(), release, error ?? "");
    }

    private static string Key(string repo, string version) =>
        (repo ?? "").Trim().Trim('/').ToLowerInvariant() + "|" + UpdateVersion.Normalize(version);

    private readonly record struct Entry(DateTimeOffset At, GitHubRelease? Release, string Error);
}
