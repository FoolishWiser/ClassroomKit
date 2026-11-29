using System.Drawing;
using System.Drawing.Imaging;

namespace ClassroomKit.Agent.Board;

/// <summary>鼠标/键盘注入与截屏取样。</summary>
public static class Input
{
    private const byte VkShift = 0x10;
    private const uint MouseRightUp = 0x0010;

    /// <summary>
    /// 把窗口强制切到前台。
    /// 实测：单纯 SetForegroundWindow / AttachThreadInput / SwitchToThisWindow / 最小化再恢复 在后台进程里全都无效，
    /// 只有「先按一下 ALT 再 SetForegroundWindow」才成功（Windows 的前台锁放行规则）。
    /// </summary>
    public static bool ForceForeground(long handle)
    {
        var h = new IntPtr(handle);

        // 最小化的窗口 SetForegroundWindow 不会还原它，必须先 SW_RESTORE，
        // 否则老师点了「保存板书」只会看到“没反应”。
        if (Native.IsIconic(h))
        {
            Native.ShowWindow(h, Native.SwRestore);
            Thread.Sleep(220);
        }

        // ALT down / SetForegroundWindow / ALT up 每一轮都包在 try/finally 里：
        // 中途抛异常或被中断时 ALT 会留在按下状态，整机键盘就像坏了一样（每次按键都被当成菜单快捷键）。
        // 最多试 3 轮：前台锁偶尔要两次才放行，但每轮都保证把 ALT 抬起来，不会成倍放大风险。
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Native.keybd_event(Native.VkMenu, 0, 0, UIntPtr.Zero);
                Thread.Sleep(30);
                Native.SetForegroundWindow(h);
                Thread.Sleep(30);
            }
            catch
            {
                // 无交互桌面 / 窗口已销毁时忽略，下面的前后台判断会返回 false
            }
            finally
            {
                RaiseKey(Native.VkMenu);
            }

            Thread.Sleep(120);
            if (Native.GetForegroundWindow() == h) return true;
        }

        return Native.GetForegroundWindow() == h;
    }

    /// <summary>
    /// 兜底抬键：ALT / CTRL / SHIFT 与鼠标左右键全部抬起。
    /// 注入动作被异常或中断打断后（窗口提前关掉、线程被中止）用它把整机输入状态恢复干净，
    /// 否则表现为「键盘像坏了一直弹菜单」「鼠标像一直按着」。
    /// </summary>
    public static void ReleaseAllInputs()
    {
        RaiseKey(Native.VkMenu);
        RaiseKey(Native.VkControl);
        RaiseKey(VkShift);
        RaiseMouse(Native.MouseLeftUp);
        RaiseMouse(MouseRightUp);
    }

    /// <summary>抬起一个键。没有交互桌面时忽略失败：抬键失败不能再抛。</summary>
    private static void RaiseKey(byte vk)
    {
        try
        {
            Native.keybd_event(vk, 0, Native.KeyEventKeyUp, UIntPtr.Zero);
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>抬起一个鼠标键，参数是 mouse_event 的 up 标志。</summary>
    private static void RaiseMouse(uint flag)
    {
        try
        {
            Native.mouse_event(flag, 0, 0, 0, UIntPtr.Zero);
        }
        catch
        {
            // 忽略
        }
    }

    public static bool IsForeground(long handle) => Native.GetForegroundWindow() == new IntPtr(handle);

    /// <summary>屏幕上这一点最上层的窗口是不是目标窗口（含它的子窗口）：用来判断点击会不会被挡住。</summary>
    public static bool IsExposedAt(int x, int y, long handle)
    {
        try
        {
            var top = Native.WindowFromPoint(new Native.PointInfo { X = x, Y = y });
            if (top == IntPtr.Zero) return false;
            return Native.GetAncestor(top, Native.GaRoot) == new IntPtr(handle);
        }
        catch
        {
            // 无交互桌面 / 调用失败时宁可认为被挡住，也不要盲点
            return false;
        }
    }

    public static void MoveTo(int x, int y) => Native.SetCursorPos(x, y);

    /// <summary>按住左键从一点拖到另一点（用来把 ClassInX 的对话框往上挪）。</summary>
    public static void DragTo(int fromX, int fromY, int toX, int toY)
    {
        Native.SetCursorPos(fromX, fromY);
        Thread.Sleep(120);
        Native.mouse_event(Native.MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
        try
        {
            Thread.Sleep(120);
            const int steps = 12;
            for (var i = 1; i <= steps; i++)
            {
                Native.SetCursorPos(fromX + (toX - fromX) * i / steps, fromY + (toY - fromY) * i / steps);
                Thread.Sleep(15);
            }
            Thread.Sleep(120);
        }
        finally
        {
            // 拖到一半被打断也必须松左键，否则整机鼠标像一直按着
            RaiseMouse(Native.MouseLeftUp);
            Thread.Sleep(220);
        }
    }

    public static void Click(int x, int y)
    {
        Native.SetCursorPos(x, y);
        Thread.Sleep(40);
        Native.mouse_event(Native.MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
        try
        {
            Thread.Sleep(40);
        }
        finally
        {
            // 按下后万一抛异常，左键也要抬起来
            RaiseMouse(Native.MouseLeftUp);
        }
    }

    public static void SendCtrlS()
    {
        try
        {
            Native.keybd_event(Native.VkControl, 0, 0, UIntPtr.Zero);
            Thread.Sleep(25);
            Native.keybd_event(Native.VkS, 0, 0, UIntPtr.Zero);
            Thread.Sleep(40);
            Native.keybd_event(Native.VkS, 0, Native.KeyEventKeyUp, UIntPtr.Zero);
            Thread.Sleep(25);
        }
        finally
        {
            // CTRL 一定要抬起：留住的 CTRL 会把老师后续的点击全变成多选
            RaiseKey(Native.VkControl);
        }
    }

    public static void SendCtrlA() => SendCtrlKey(Native.VkA);

    public static void SendDelete() => SendKey(Native.VkDelete);

    public static void SendBackspace() => SendKey(Native.VkBack);

    private static void SendKey(byte vk)
    {
        try
        {
            Native.keybd_event(vk, 0, 0, UIntPtr.Zero);
            Thread.Sleep(40);
        }
        finally
        {
            RaiseKey(vk);
        }
    }

    private static void SendCtrlKey(byte vk)
    {
        try
        {
            Native.keybd_event(Native.VkControl, 0, 0, UIntPtr.Zero);
            Thread.Sleep(25);
            Native.keybd_event(vk, 0, 0, UIntPtr.Zero);
            Thread.Sleep(40);
            Native.keybd_event(vk, 0, Native.KeyEventKeyUp, UIntPtr.Zero);
            Thread.Sleep(25);
        }
        finally
        {
            RaiseKey(Native.VkControl);
        }
    }

    public static void SendEscape()
    {
        try
        {
            Native.keybd_event(Native.VkEscape, 0, 0, UIntPtr.Zero);
            Thread.Sleep(40);
        }
        finally
        {
            // ESC 抬起放 finally：中途异常不会把 ESC 留在按下状态
            RaiseKey(Native.VkEscape);
        }
    }

    /// <summary>32x32 亮度指纹，用于确认清屏前后画面确实变了。</summary>
    public static double[]? Fingerprint(int x, int y, int width, int height, int grid = 32)
    {
        if (width <= 0 || height <= 0 || grid <= 0) return null;
        try
        {
            using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x, y, 0, 0, new Size(width, height));
            }
            return Sample(bmp, grid);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 取窗口自身内容的指纹（PrintWindow + PW_RENDERFULLCONTENT），不受其它置顶窗口遮挡影响。
    /// 失败时返回 null，由调用方决定是否退回屏幕截图，不能把遮挡当成“画面已变”。
    /// </summary>
    public static double[]? WindowFingerprint(IntPtr hwnd, int grid = 32)
    {
        if (hwnd == IntPtr.Zero || grid <= 0) return null;
        try
        {
            if (!Native.GetWindowRect(hwnd, out var rect)) return null;
            var width = Math.Max(1, rect.Width);
            var height = Math.Max(1, rect.Height);
            using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            var hdc = g.GetHdc();
            try
            {
                if (!Native.PrintWindow(hwnd, hdc, Native.PwRenderFullContent)) return null;
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
            return Sample(bmp, grid);
        }
        catch
        {
            return null;
        }
    }

    private static double[] Sample(Bitmap bmp, int grid)
    {
        var cells = new double[grid * grid];
        for (var gy = 0; gy < grid; gy++)
        {
            var py = Math.Min(bmp.Height - 1, gy * bmp.Height / grid);
            for (var gx = 0; gx < grid; gx++)
            {
                var px = Math.Min(bmp.Width - 1, gx * bmp.Width / grid);
                var c = bmp.GetPixel(px, py);
                cells[gy * grid + gx] = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
            }
        }
        return cells;
    }

    /// <summary>两枚指纹的平均逐格亮度差（0–1）。</summary>
    public static double Difference(double[] before, double[] after)
    {
        if (before.Length == 0 || before.Length != after.Length) return 0;
        double sum = 0;
        for (var i = 0; i < before.Length; i++) sum += Math.Abs(before[i] - after[i]);
        return sum / before.Length;
    }

    /// <summary>把屏幕上一块区域存成 PNG（排查「保存至本地」面板没弹出来时用）。</summary>
    public static bool CaptureRegion(int x, int y, int width, int height, string path)
    {
        if (width <= 0 || height <= 0) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x, y, 0, 0, new Size(width, height));
            }
            bmp.Save(path, ImageFormat.Png);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>截取屏幕上一块区域，取平均亮度与"绿色像素"数量（勾选框判定用）。</summary>
    public static (double Mean, double Peak, int Green, int Bright) Sample(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return (0, 0, 0, 0);
        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(x, y, 0, 0, new Size(width, height));
        }

        double sum = 0, peak = 0;
        int green = 0, bright = 0;
        for (var py = 0; py < height; py++)
        {
            for (var px = 0; px < width; px++)
            {
                var c = bmp.GetPixel(px, py);
                var lum = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
                sum += lum;
                if (lum > peak) peak = lum;
                if (lum > 200) bright++;
                // ClassIn 的勾选是绿色 (#34A884 附近)
                if (c.G > 110 && c.G - c.R > 40 && c.G - c.B > 25) green++;
            }
        }
        return (sum / (width * height), peak, green, bright);
    }

    /// <summary>
    /// 在给定矩形里找绿色按钮的质心（ClassInX 的「确定 / 保存」都是绿色胶囊按钮）。
    /// 返回 null 表示这块区域没有明显的绿色按钮。
    /// </summary>
    public static (int X, int Y)? FindGreenButton(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(x, y, 0, 0, new Size(width, height));
        }

        long sx = 0, sy = 0;
        var count = 0;
        for (var py = 0; py < height; py += 2)
        {
            for (var px = 0; px < width; px += 2)
            {
                var c = bmp.GetPixel(px, py);
                if (c.G > 110 && c.G - c.R > 40 && c.G - c.B > 25)
                {
                    sx += px;
                    sy += py;
                    count++;
                }
            }
        }

        if (count < 20) return null;
        return (x + (int)(sx / count), y + (int)(sy / count));
    }

    /// <summary>勾选框判定：绿色填充或高亮像素足够多即视为已勾选。</summary>
    public static Bitmap? CaptureBitmap(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        try
        {
            var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(x, y, 0, 0, new Size(width, height));
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsChecked(int x, int y, int size = 11)
    {
        // 旧判定把「亮像素 >= 3」也算勾选，而白底勾选框整块都是亮的，结果恒为 true、PDF 永远不勾。
        // 只认 ClassInX 的绿色勾：未勾选的白框绿色像素接近 0，正常勾选有十几到几十个。
        var (_, _, green, _) = Sample(x, y, size, size);
        return green >= 5;
    }
}
