using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace ClassroomKit.Agent.Shell;

/// <summary>
/// 未处理异常落盘：老师那边崩了以后，不用现场复现也能拿到堆栈。
/// 界面分发器异常记录后吃掉并弹一次可关闭提示，让托盘/热点继续工作；
/// 进程级异常（AppDomain/任务）仍只落盘，避免带病继续跑。
/// </summary>
public static class CrashLog
{
    private static int _writing;
    private static readonly object Gate = new();

    private static long _lastNotice;

    public static void Install(System.Windows.Application app)
    {
        // 界面线程的异常记录后必须吃掉：否则一个页面绑定错误就把整个进程带走，托盘和热点也一起消失。
        app.DispatcherUnhandledException += (_, e) =>
        {
            var path = Write("ui", e.Exception);
            e.Handled = true;
            Notify(path, e.Exception);
        };
        System.Windows.Forms.Application.SetUnhandledExceptionMode(
            System.Windows.Forms.UnhandledExceptionMode.CatchException);
        System.Windows.Forms.Application.ThreadException += (_, e) => Write("winforms", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write("appdomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Write("task", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>弹一次可关闭的错误框；10 秒内重复异常不再铺一屏窗口。</summary>
    private static void Notify(string? path, Exception ex)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastNotice);
        if (now - last < 10_000) return;
        Interlocked.Exchange(ref _lastNotice, now);
        try
        {
            var detail = string.IsNullOrWhiteSpace(path) ? "" : "\n\n日志：" + path;
            System.Windows.MessageBox.Show(
                "ClassroomKit 遇到一个界面错误，但主程序还在运行。可以继续用托盘；如果反复出现，请把日志发给维护者。\n\n"
                + ex.GetType().Name + "：" + ex.Message + detail,
                "ClassroomKit", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch
        {
            // 连提示框都弹不出来时只能靠日志
        }
    }

    /// <summary>返回写出的文件路径；写不进去时返回 null（崩溃路径本身不能再抛）。</summary>
    public static string? Write(string kind, Exception? ex)
    {
        if (Interlocked.Exchange(ref _writing, 1) == 1) return null;
        try
        {
            Directory.CreateDirectory(Paths.LogDir);
            var path = Path.Combine(Paths.LogDir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}-{Safe(kind)}.txt");
            var sb = new StringBuilder();
            sb.AppendLine("ClassroomKit 崩溃报告");
            sb.AppendLine("时间：" + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"));
            sb.AppendLine("类型：" + kind);
            sb.AppendLine("版本：" + AgentRuntime.DisplayVersion());
            sb.AppendLine("系统：" + Environment.OSVersion);
            sb.AppendLine("进程：" + Environment.ProcessId);
            sb.AppendLine("管理员：" + AdminElevation.IsElevated());
            sb.AppendLine();
            sb.AppendLine(ex?.ToString() ?? "（没有异常对象）");
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            return path;
        }
        catch
        {
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _writing, 0);
        }
    }

    private static string Safe(string value)
    {
        var chars = value.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray();
        return chars.Length == 0 ? "unknown" : new string(chars);
    }
}