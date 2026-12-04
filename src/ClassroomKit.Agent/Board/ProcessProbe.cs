using System.Diagnostics;

namespace ClassroomKit.Agent.Board;

/// <summary>
/// 轻量的「板书软件在不在跑」探测：冲突检测与续用提示都是每 2 秒一拍，
/// 先用它挡一下 —— 两个软件都没开时就不必枚举窗口。结果缓存 5 秒，
/// 同一拍里多次询问也只读一次进程表。
///
/// 1.2.0：改成只枚举一次进程表、按「归一化进程名包含关键片段」匹配。
/// 以前用 Process.GetProcessesByName 精确匹配，名单里少了带空格的 "ClassIn X"，
/// 而它恰恰是 ClassIn 的主进程名（见 ClassInLauncher.ProcessNames），导致冲突提示从不触发。
/// 计时也换成单调时钟，系统校时回拨不会让缓存冻住。
/// </summary>
internal static class ProcessProbe
{
    // 归一化（去空格/下划线/连字符、转小写）后按「包含」匹配，覆盖 ClassIn / ClassInX / ClassIn X。
    private static readonly string[] ClassInMarkers = { "classin" };
    private static readonly string[] SeewoMarkers = { "easinote", "seewo", "hitevision", "hhbs" };

    private const long TtlMs = 5000;
    private static readonly object Gate = new();

    private static bool _sampled;
    private static long _sampledAtTick;
    private static bool _classIn;
    private static bool _seewo;

    public static bool ClassInRunning => Sample().ClassIn;

    public static bool SeewoRunning => Sample().Seewo;

    public static bool ClassInOrSeewoRunning
    {
        get
        {
            var sample = Sample();
            return sample.ClassIn || sample.Seewo;
        }
    }

    private static (bool ClassIn, bool Seewo) Sample()
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            if (_sampled && now - _sampledAtTick < TtlMs) return (_classIn, _seewo);

            try
            {
                var (classIn, seewo) = Scan();
                _classIn = classIn;
                _seewo = seewo;
                _sampledAtTick = now;
            }
            catch
            {
                // 进程表偶发读失败时按「都在跑」处理：宁可多扫一次窗口，也别漏判冲突。
                // 但不要冻结缓存：1 秒后重试，避免一次失败后 5 秒都认为软件在跑。
                _classIn = true;
                _seewo = true;
                _sampledAtTick = now - TtlMs + 1000;
            }

            _sampled = true;
            return (_classIn, _seewo);
        }
    }

    private static (bool ClassIn, bool Seewo) Scan()
    {
        var classIn = false;
        var seewo = false;
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var name = Normalize(process.ProcessName);
                if (!classIn && ContainsAny(name, ClassInMarkers)) classIn = true;
                if (!seewo && ContainsAny(name, SeewoMarkers)) seewo = true;
                if (classIn && seewo) break;
            }
            catch
            {
                // 单个进程读不到名字（受保护/已退出）就跳过，不影响另一类判定。
            }
            finally
            {
                process.Dispose();
            }
        }

        return (classIn, seewo);
    }

    private static string Normalize(string name) =>
        name.Replace(" ", "").Replace("_", "").Replace("-", "").ToLowerInvariant();

    private static bool ContainsAny(string name, string[] markers)
    {
        foreach (var marker in markers)
            if (name.Contains(marker, StringComparison.Ordinal)) return true;
        return false;
    }
}
