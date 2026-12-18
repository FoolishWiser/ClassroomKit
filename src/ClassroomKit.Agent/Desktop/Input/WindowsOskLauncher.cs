using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using ClassroomKit.Core.Input;

namespace ClassroomKit.Agent.Desktop.Input;

/// <summary>
/// 启动 Windows 自带经典屏幕键盘（System32\osk.exe）的最小实现。
/// 不模拟按键、不写配置/注册表、不关闭或结束已有或新启动的 OSK，也不请求提权。
/// 已有 OSK 只认当前会话、系统目录路径且存在可见主窗口的进程；查询失败/无权/跨会话/路径不符一律不作为已在运行。
/// 注意：系统是否显示触摸键盘、是否允许经典 OSK 仍由 Windows 设置/策略决定，本类不绕过系统禁用。
/// </summary>
public sealed class WindowsOskLauncher : ISystemKeyboardLauncher
{
    private const string OskProcessName = "osk";
    private const string OskFileName = "osk.exe";
    private const int VerificationTimeoutMs = 2000;
    private const int VerificationPollIntervalMs = 100;

    public Task<SystemKeyboardLaunchResult> LaunchAsync()
    {
        // 进程枚举、外壳启动和有界核实全部在线程池执行；UI 线程只异步等待，不冻结界面。
        return Task.Run(LaunchCoreAsync);
    }

    private static async Task<SystemKeyboardLaunchResult> LaunchCoreAsync()
    {
        try
        {
            var systemDirectory = Environment.SystemDirectory;
            if (string.IsNullOrWhiteSpace(systemDirectory))
                return SystemKeyboardLaunchResult.Failed("无法确定 Windows 系统目录");

            var oskPath = Path.Combine(systemDirectory, OskFileName);
            if (!File.Exists(oskPath))
                return SystemKeyboardLaunchResult.Failed("找不到 Windows 自带的屏幕键盘（osk.exe）");

            var currentSessionId = TryGetCurrentSessionId();
            if (OskProcessRules.HasUsableOsk(InspectOskProcesses(), currentSessionId, oskPath))
                return SystemKeyboardLaunchResult.AlreadyRunning();

            // UseShellExecute=true 让 Windows 自行按当前用户环境启动系统程序；不传 runas/管理员参数。
            var startInfo = new ProcessStartInfo(oskPath)
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Normal,
            };
            using var process = Process.Start(startInfo);
            if (process is null)
                return SystemKeyboardLaunchResult.Failed("Windows 没有返回 osk.exe 进程");

            if (!currentSessionId.HasValue)
                return SystemKeyboardLaunchResult.StartRequested();

            // 有界核实：只承认当前会话中来自系统目录 osk.exe 且出现可见主窗口的进程。
            // 超时不代表启动失败，也不重复启动/提权；如实返回“已请求启动，未确认显示”。
            var deadline = Environment.TickCount64 + VerificationTimeoutMs;
            while (true)
            {
                if (OskProcessRules.HasUsableOsk(InspectOskProcesses(), currentSessionId, oskPath))
                    return SystemKeyboardLaunchResult.Started();
                if (Environment.TickCount64 >= deadline)
                    return SystemKeyboardLaunchResult.StartRequested();
                await Task.Delay(VerificationPollIntervalMs).ConfigureAwait(false);
            }
        }
        catch (Win32Exception ex)
        {
            return SystemKeyboardLaunchResult.Failed(
                $"Windows 拒绝启动 osk.exe（错误码 {ex.NativeErrorCode}：{ex.Message}）");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return SystemKeyboardLaunchResult.Failed(ex.Message);
        }
    }

    private static int? TryGetCurrentSessionId()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            return current.SessionId;
        }
        catch (Exception ex) when (IsInspectionFailure(ex))
        {
            return null;
        }
    }

    private static IReadOnlyList<OskProcessSnapshot> InspectOskProcesses()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(OskProcessName);
        }
        catch (Exception ex) when (IsInspectionFailure(ex))
        {
            // 枚举失败只表示无法确认已有 OSK；启动仍交给 Windows 尝试，不把它当成“已在运行”。
            return Array.Empty<OskProcessSnapshot>();
        }

        var snapshots = new List<OskProcessSnapshot>(processes.Length);
        try
        {
            foreach (var process in processes)
            {
                if (process is null) continue;
                snapshots.Add(CaptureSnapshot(process));
            }
        }
        finally
        {
            foreach (var process in processes) process?.Dispose();
        }
        return snapshots;
    }

    private static OskProcessSnapshot CaptureSnapshot(Process process)
    {
        int processId = 0;
        bool? isAlive = null;
        int? sessionId = null;
        string? imagePath = null;
        long windowHandle = 0;
        bool windowVisible = false;

        try { processId = process.Id; } catch (Exception ex) when (IsInspectionFailure(ex)) { }

        try { isAlive = !process.HasExited; } catch (Exception ex) when (IsInspectionFailure(ex)) { }

        try { sessionId = process.SessionId; } catch (Exception ex) when (IsInspectionFailure(ex)) { }

        try { imagePath = process.MainModule?.FileName; } catch (Exception ex) when (IsInspectionFailure(ex)) { }

        try
        {
            var handle = process.MainWindowHandle;
            windowHandle = handle.ToInt64();
            if (handle != IntPtr.Zero)
                windowVisible = IsWindow(handle) && IsWindowVisible(handle);
        }
        catch (Exception ex) when (IsInspectionFailure(ex))
        {
            windowHandle = 0;
            windowVisible = false;
        }

        // 查询失败/无权的字段保持 null/0/false；由 OskProcessRules 判定并跳过，不猜测为可用。
        return new OskProcessSnapshot
        {
            ProcessId = processId,
            IsAlive = isAlive,
            SessionId = sessionId,
            ImagePath = imagePath,
            MainWindowHandle = windowHandle,
            IsMainWindowVisible = windowVisible,
        };
    }

    private static bool IsInspectionFailure(Exception ex) =>
        ex is Win32Exception or InvalidOperationException or NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);
}
