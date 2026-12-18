using System.Security;

namespace ClassroomKit.Core.Input;

/// <summary>
/// 单个同名进程的只读快照。可空字段表示查询失败/无权/不可用，而不是猜测其值；
/// 快照只描述事实，是否算作“当前会话可用的 OSK”由 <see cref="OskProcessRules"/> 判定。
/// </summary>
public sealed record OskProcessSnapshot
{
    public int ProcessId { get; init; }

    /// <summary>true 表示确认仍存活；false 表示已退出；null 表示退出状态查询失败或无权。</summary>
    public bool? IsAlive { get; init; }

    /// <summary>进程所在 Windows 会话；null 表示查询失败或无权。</summary>
    public int? SessionId { get; init; }

    /// <summary>可执行映像完整路径；null 表示查询失败或无权。</summary>
    public string? ImagePath { get; init; }

    /// <summary>主窗口句柄数值；0 表示没有可用主窗口或查询失败。</summary>
    public long MainWindowHandle { get; init; }

    /// <summary>主窗口句柄有效且该窗口当前可见（未隐藏）。</summary>
    public bool IsMainWindowVisible { get; init; }
}

/// <summary>
/// 判定哪些进程可以算作“当前会话中已可用、无需再次启动的 OSK”。
/// 仅同会话、来自系统目录 osk.exe、确认存活且存在可见主窗口的进程才算；
/// 任何查询失败/无权/跨会话/路径不符/窗口不可见/已退出都不算，避免把其他会话或同名进程误判为已在运行。
/// 不依赖退出码，也不仅凭进程名判断。
/// </summary>
public static class OskProcessRules
{
    public static bool IsUsableCurrentSessionOsk(OskProcessSnapshot? snapshot, int? currentSessionId, string? systemOskPath)
    {
        if (snapshot is null) return false;
        if (snapshot.IsAlive != true) return false;
        if (currentSessionId is not int session || session < 0) return false;
        if (snapshot.SessionId != session) return false;
        if (snapshot.MainWindowHandle == 0 || !snapshot.IsMainWindowVisible) return false;

        var expected = NormalizePath(systemOskPath);
        var actual = NormalizePath(snapshot.ImagePath);
        if (expected is null || actual is null) return false;
        if (!string.Equals(Path.GetFileName(expected), "osk.exe", StringComparison.OrdinalIgnoreCase)) return false;
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasUsableOsk(IEnumerable<OskProcessSnapshot>? snapshots, int? currentSessionId, string? systemOskPath)
    {
        if (snapshots is null) return false;
        foreach (var snapshot in snapshots)
        {
            if (IsUsableCurrentSessionOsk(snapshot, currentSessionId, systemOskPath)) return true;
        }
        return false;
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path.Trim());
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return null;
        }
    }
}
