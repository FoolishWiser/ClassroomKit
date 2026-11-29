using System.Diagnostics;
using System.Text;
using ClassroomKit.Agent.Board;
using Microsoft.Win32;

namespace ClassroomKit.Agent.Shell;

/// <summary>
/// 自我卸载：不依赖用户在“设置 → 应用”里找，面板点一下 / 命令行一句就卸载。
/// 两种安装态分开处理：
/// - MSI 装的：让 msiexec /x 走标准卸载（会自动停进程、删计划任务、还原 WifiMaxPeers）；
/// - 绿色版（install.ps1 装的）：用临时 cmd 脚本在进程退出后自删目录、任务和注册表值。
/// 之所以要用临时脚本：Windows 不允许删除正在运行的 exe，只能“先退出、后删除”。
/// </summary>
public static class SelfUninstaller
{
    public sealed record Plan(bool ViaMsi, string? ProductCode, string ExeDir, string DataDir, bool KeepData)
    {
        public string Mode => ViaMsi ? "MSI" : "绿色版";
        public string Describe() => ViaMsi
            ? $"通过 Windows 安装包卸载（产品码 {ProductCode}），配置与日志保留在 {DataDir}"
            : $"删除程序目录 {ExeDir}、登录自启任务、注册表放宽项" + (KeepData ? "，配置与日志保留" : "，并删除配置与日志");
    }

    /// <summary>探测当前安装态，决定用哪条路卸载。</summary>
    public static Plan BuildPlan(bool keepData)
    {
        var exeDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        var code = FindMsiProductCode();
        return new Plan(code is not null, code, exeDir, Paths.DataDir, keepData);
    }

    /// <summary>启动卸载，然后调用方应尽快退出进程。返回给面板/命令行的说明文字。</summary>
    public static (bool Ok, string Message) Start(bool keepData, Action<string>? log = null)
    {
        // 卸载由 --finish-uninstall/--finish-uninstall-green 收尾；脚本只等父进程退出并停其它会话实例，不再 taskkill。正在保存板书时必须先等完，否则会留下写了一半的文件和按住的按键。
        var until = DateTime.UtcNow.AddSeconds(60);
        while (ClassroomKit.Agent.Board.ClassInBoardSaver.IsSaving && DateTime.UtcNow < until)
        {
            log?.Invoke("板书正在保存，等它完成后再卸载…");
            Thread.Sleep(250);
        }
        try { ClassroomKit.Agent.Board.Input.ReleaseAllInputs(); } catch { }

        var plan = BuildPlan(keepData);
        var pid = Environment.ProcessId;

        // 不再往 %TEMP% 写可执行脚本：普通用户能改那个文件，管理员一执行就是提权。
        // 改成提权后的自己等父进程退出，再把收尾脚本写进只有管理员能写的 install-staging。
        var arguments = plan.ViaMsi && plan.ProductCode is { } productCode
            ? $"--finish-uninstall {pid} {productCode} {(keepData ? 1 : 0)}"
            : $"--finish-uninstall-green {pid} {(keepData ? 1 : 0)}";

        try
        {
            var psi = new ProcessStartInfo(Paths.ExePath, arguments)
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory
            };
            if (!AdminElevation.IsElevated()) psi.Verb = "runas";
            var process = Process.Start(psi);
            if (process is null) return (false, "卸载进程没有启动");

            log?.Invoke(plan.ViaMsi
                ? $"开始卸载（{plan.Mode}）：msiexec /x {plan.ProductCode}"
                : $"开始卸载（{plan.Mode}）：{plan.Describe()}");
            return (true, plan.ViaMsi
                ? "正在卸载（Windows 安装包模式）：程序会退出，几秒后从「应用和功能」里消失"
                : "正在卸载（绿色版模式）：程序会退出，目录与自启项随后被清理");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "已取消管理员授权，未卸载");
        }
        catch (Exception ex)
        {
            return (false, "卸载进程启动失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 提权后的收尾进程：等原进程退出 → 停掉其它会话里的实例 → 把脚本写进只有管理员能写的目录并执行。
    /// 脚本放在 install-staging 而不是 %TEMP%，普通用户无法在校验后替换它。
    /// </summary>
    public static int FinishCli(string[] args)
    {
        var green = args.Length > 0 && args[0].Equals("--finish-uninstall-green", StringComparison.OrdinalIgnoreCase);
        if (args.Length < 2 || !int.TryParse(args[1], out var pid))
        {
            Console.WriteLine("用法：--finish-uninstall <pid> <产品码> <保留数据 0/1>");
            return 2;
        }

        WaitForParent(pid);
        StopOtherInstances();

        var keepData = args.Length > 2 && args[^1] == "1";
        var exeDir = Path.GetDirectoryName(Paths.ExePath) ?? AppContext.BaseDirectory;
        var script = green
            ? BuildGreenScript(exeDir, keepData)
            : BuildMsiScript(args.Length > 2 ? args[2] : "", keepData);

        try
        {
            Directory.CreateDirectory(Paths.InstallStagingDir);
            var path = Path.Combine(Paths.InstallStagingDir, $"finish-uninstall-{Guid.NewGuid():N}.cmd");
            File.WriteAllText(path, script, Encoding.Default);

            var psi = new ProcessStartInfo("cmd.exe", $"/c \"{path}\"")
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Paths.InstallStagingDir
            };
            Process.Start(psi)?.Dispose();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("卸载收尾失败：" + ex.Message);
            return 1;
        }
    }

    private static string BuildMsiScript(string productCode, bool keepData)
    {
        if (string.IsNullOrWhiteSpace(productCode) || !productCode.StartsWith('{'))
        {
            return "@echo off\r\necho 卸载失败：没有有效的产品码 >> \"" + Path.Combine(Paths.LogDir, "uninstall.log") + "\"\r\n";
        }

        var log = Path.Combine(Paths.LogDir, "uninstall-msi.log");
        var tail = Path.Combine(Paths.LogDir, "uninstall.log");
        var deleteData = keepData ? "" : $"rmdir /s /q \"{Paths.DataDir}\" >nul 2>&1\r\n";
        return "@echo off\r\n" +
               "timeout /t 2 /nobreak >nul\r\n" +
               $"msiexec /x {productCode} /qn /norestart /l*v \"{log}\"\r\n" +
               "set RC=%ERRORLEVEL%\r\n" +
               $"echo %date% %time% msiexec exit %RC% >> \"{tail}\"\r\n" +
               "if \"%RC%\"==\"0\" goto ok\r\n" +
               "if \"%RC%\"==\"3010\" goto ok\r\n" +
               "if \"%RC%\"==\"1605\" goto ok\r\n" +
               $"echo 卸载失败，数据保留在 {Paths.DataDir} >> \"{tail}\"\r\n" +
               "goto end\r\n" +
               ":ok\r\n" + deleteData +
               ":end\r\n" +
               "del \"%~f0\" >nul 2>&1\r\n";
    }

    private static string BuildGreenScript(string exeDir, bool keepData)
    {
        var log = Path.Combine(Paths.LogDir, "uninstall.log");
        // 只认精确的 ClassroomKit 目录，或用户手动放了 .classroomkit-portable 标记：
        // D:\Tools 这种共用目录绝不能 rmdir /s。
        var exact = string.Equals(Path.GetFileName(exeDir.TrimEnd('\\', '/')), "ClassroomKit", StringComparison.OrdinalIgnoreCase);
        var marked = File.Exists(Path.Combine(exeDir, ".classroomkit-portable"));
        var removeExe = exact || marked
            ? $"rmdir /s /q \"{exeDir}\" >nul 2>&1\r\n"
            : $"echo 程序目录 {exeDir} 不是 ClassroomKit 专属目录，已保留，请手动删除 >> \"{log}\"\r\n";
        var data = keepData ? "" : $"rmdir /s /q \"{Paths.DataDir}\" >nul 2>&1\r\n";
        return "@echo off\r\n" +
               "timeout /t 3 /nobreak >nul\r\n" +
               "schtasks /delete /tn \"ClassroomKit-Agent\" /f >nul 2>&1\r\n" +
               "schtasks /delete /tn \"ClassroomKit-Service\" /f >nul 2>&1\r\n" +
               "reg delete \"HKLM\\SYSTEM\\CurrentControlSet\\Services\\icssvc\\Settings\" /v WifiMaxPeers /f >nul 2>&1\r\n" +
               "sc stop icssvc >nul 2>&1\r\n" +
               "sc start icssvc >nul 2>&1\r\n" +
               removeExe + data +
               $"echo %date% %time% 绿色版卸载完成 >> \"{log}\"\r\n" +
               "del \"%~f0\" >nul 2>&1\r\n";
    }

    private static void WaitForParent(int pid)
    {
        try
        {
            using var parent = Process.GetProcessById(pid);
            parent.WaitForExit(120000);
        }
        catch
        {
            // 已经退出 / 权限不足都继续，下面还有 taskkill。
        }
    }

    /// <summary>只杀交互会话里的实例；Session 0 的 SYSTEM 护航进程必须留着给 MSI 卸载自己收尾。</summary>
    private static void StopOtherInstances()
    {
        var self = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName("ClassroomKit.Agent"))
        {
            try
            {
                if (p.Id == self || p.SessionId == 0) continue;
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
            }
            catch
            {
                // 权限不足 / 已经退出：交给 msiexec 的 Restart Manager 处理。
            }
            finally
            {
                p.Dispose();
            }
        }
    }

    /// <summary>找出本机是否由 MSI 安装（ARP 里有 ClassroomKit 且 WindowsInstaller=1）。</summary>
    public static string? FindMsiProductCode()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;

                foreach (var name in uninstall.GetSubKeyNames())
                {
                    if (!name.StartsWith('{')) continue;
                    using var entry = uninstall.OpenSubKey(name);
                    var display = entry?.GetValue("DisplayName") as string;
                    var installer = entry?.GetValue("WindowsInstaller");
                    if (display is not null && display.StartsWith("ClassroomKit", StringComparison.OrdinalIgnoreCase)
                        && installer is int i && i == 1)
                    {
                        return name;
                    }
                }
            }
            catch
            {
                // 读不到就换一个视图；都没有就当绿色版
            }
        }
        return null;
    }

}
