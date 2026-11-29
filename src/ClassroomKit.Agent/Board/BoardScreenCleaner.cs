using ClassroomKit.Core.Board;
using ClassroomKit.Core.Logging;

namespace ClassroomKit.Agent.Board;

/// <summary>
/// 保存后清屏：确认 ClassInX 在前台，Ctrl+A 全选，再按配置的 Delete 或 Backspace。
/// 用清屏前后的 32x32 亮度指纹判断画面是否真的变了；失败只记日志，不影响板书已保存。
/// </summary>
internal static class BoardScreenCleaner
{
    private const double ChangedThreshold = 0.02;

    public static (bool Ok, string Message) TryClear(WindowInfo board, string? clearKey, AppLog log)
    {
        try
        {
            if (!Input.IsForeground(board.Handle) && !Input.ForceForeground(board.Handle))
                return (false, "清屏失败：无法把 ClassInX 切到前台");
            if (!Input.IsForeground(board.Handle))
                return (false, "清屏失败：ClassInX 不在前台，未发送按键");

            var width = Math.Max(1, board.Width);
            var height = Math.Max(1, board.Height);
            var centerX = board.X + width / 2;
            var centerY = board.Y + height / 2;

            // 点击用的是屏幕坐标，板书窗口被其它窗口挡住时，点下去会点在别人身上
            // （然后 Ctrl+A、Delete 也跟着发给了那个窗口）。先确认最上层就是板书（报告 56）。
            if (!Input.IsExposedAt(centerX, centerY, board.Handle))
            {
                Input.ForceForeground(board.Handle);
                Thread.Sleep(150);
                if (!Input.IsExposedAt(centerX, centerY, board.Handle))
                    return (false, "清屏失败：板书窗口被其它窗口挡住，未清屏");
            }

            // 点一下画布中心，确保键盘焦点在板书上，而不是标题栏或工具栏。
            Input.Click(centerX, centerY);
            Thread.Sleep(80);

            // 优先用窗口自己的内容做指纹：置顶窗、输入法、通知出现时屏幕像素会变，但那不是清屏。
            var useWindow = Input.WindowFingerprint((IntPtr)board.Handle) is not null;
            double[]? Capture() => useWindow
                ? Input.WindowFingerprint((IntPtr)board.Handle)
                : Input.IsForeground(board.Handle) && Input.IsExposedAt(centerX, centerY, board.Handle)
                    ? Input.Fingerprint(board.X, board.Y, width, height)
                    : null;

            var before = Capture();
            if (before is null)
                return (false, useWindow ? "清屏失败：无法读取板书窗口内容" : "清屏失败：无法确认板书窗口前台且未被遮挡");

            var key = NormalizeKey(clearKey);
            var first = SendAndMeasure(board, before, key, useWindow);
            if (first >= ChangedThreshold)
                return (true, $"已按 Ctrl+A + {KeyText(key)} 清屏");

            var alternate = key == "backspace" ? "delete" : "backspace";
            var second = SendAndMeasure(board, before, alternate, useWindow);
            if (second >= ChangedThreshold)
                return (true, $"已按 Ctrl+A + {KeyText(alternate)} 清屏");

            log.Info($"保存后清屏：已发送 Ctrl+A + {KeyText(key)}，但画面没有变化");
            return (false, "已发送清屏按键，但画面没有变化（可能本来就没有板书）");
        }
        catch (Exception ex)
        {
            log.Warn("保存后清屏失败：" + ex.Message);
            return (false, "清屏失败：" + ex.Message);
        }
    }

    private static double SendAndMeasure(WindowInfo board, double[] before, string key, bool useWindow)
    {
        Input.SendCtrlA();
        Thread.Sleep(120);
        if (key == "backspace") Input.SendBackspace();
        else Input.SendDelete();
        Thread.Sleep(350);

        // 屏幕模式要求窗口仍在前台且未被遮挡；确认不了就不算清屏成功。
        var centerX = board.X + Math.Max(1, board.Width) / 2;
        var centerY = board.Y + Math.Max(1, board.Height) / 2;
        var after = useWindow
            ? Input.WindowFingerprint((IntPtr)board.Handle)
            : Input.IsForeground(board.Handle) && Input.IsExposedAt(centerX, centerY, board.Handle)
                ? Input.Fingerprint(board.X, board.Y, Math.Max(1, board.Width), Math.Max(1, board.Height))
                : null;
        return after is null ? 0 : Input.Difference(before, after);
    }

    private static string NormalizeKey(string? value) =>
        string.Equals(value, "backspace", StringComparison.OrdinalIgnoreCase) ? "backspace" : "delete";

    private static string KeyText(string key) => key == "backspace" ? "Backspace" : "Delete";
}
