using System.Diagnostics;
using System.Security.Principal;
using ClassroomKit.Agent.Tasks;
using ClassroomKit.Agent.Tethering;
using ClassroomKit.Core.Logging;
using ClassroomKit.Core.Model;
using ClassroomKit.Core.Support;
using ClassroomKit.Core.Config;

namespace ClassroomKit.Agent.Shell;

/// <summary>
/// MSI 安装包在「文件落地之后 / 文件删除之前」调用的机器级配置步骤。
/// 这些事 MSI 自己做不了或者不方便做：建 ProgramData 并授权、生成配置、放宽 WifiMaxPeers、注册计划任务。
/// 由 Windows Installer 以 SYSTEM 身份（deferred, no impersonate）调用，因此这里不用弹任何 UI。
/// </summary>
internal static class MsiSetup
{
    private static string LogPath
    {
        get
        {
            try
            {
                Directory.CreateDirectory(Paths.LogDir);
                return Path.Combine(Paths.LogDir, "msi-setup.log");
            }
            catch
            {
                return Path.Combine(Path.GetTempPath(), "ck-msi-setup.log");
            }
        }
    }

    private static void Log(string text)
    {
        Console.WriteLine(text);
        try { File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}"); } catch { }
    }

    /// <summary>安装后：建数据目录 → 生成配置（已有则保留）→ 放宽设备数上限 → 注册任务 → 尽量立刻启动。</summary>
    /// <param name="args">Program 传入的完整命令行；args[1] 是 WiX 的 CustomActionData（UILEVEL/INSTALLFOLDER/REINSTALL）。</param>
    public static int Install(string[] args)
    {
        var payload = args.Length > 1 ? string.Join(" ", args.Skip(1)) : "";
        var data = ParseData(payload);
        var uiLevel = int.TryParse(Get(data, "UILEVEL"), out var level) ? level : 5;
        var reinstall = Get(data, "REINSTALL");
        var installDir = Get(data, "INSTALLFOLDER");
        var exePath = string.IsNullOrWhiteSpace(installDir) ? Paths.ExePath : Paths.ResolveExeIn(installDir);
        var allowNoService = args.Any(a => string.Equals(a, "--allow-no-service", StringComparison.OrdinalIgnoreCase));

        Log("== ClassroomKit MSI 安装后配置 ==");
        Log($"程序：{exePath}（UILevel={uiLevel}，REINSTALL={reinstall}）");
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            Directory.CreateDirectory(Paths.LogDir);
            Directory.CreateDirectory(Paths.ServiceDir);
            Directory.CreateDirectory(Paths.ServiceInboxDir);
            Directory.CreateDirectory(Paths.InstallStagingDir);

            // 先给数据目录常规权限，再单独收紧 service：/T 会继承下去，顺序反了会被重新放开。
            GrantUsersModify(Paths.DataDir);
            HardenServiceDirs();
            Log($"数据目录：{Paths.DataDir}");

            var store = new ConfigStore(Paths.ConfigPath);
            Log($"配置：{Paths.ConfigPath}（热点 {SupportBundle.MaskName(store.Current.Hotspot.Ssid)}，目标 {store.Current.Hotspot.TargetClients} 台）");

            var peers = Math.Clamp(store.Current.Hotspot.RegistryPeers, 9, 64);
            if (PeerLimit.Write(peers, out var msg))
            {
                Log(msg);
                PeerLimit.RestartIcs();
                Log("icssvc 已重启，新上限生效");
            }
            else
            {
                Log("警告：" + msg);
            }

            // 这里必须用安装目录里的 exe：deferred 动作的 ProcessPath 是 %WINDIR%\Installer\MSI*.tmp，
            // 任务一旦指向临时副本，升级后重启就不自启、护航也不跑（临时文件会被 Windows 清掉）。
            var (taskOk, taskMsg) = ScheduledTaskInstaller.Install(exePath);
            Log(taskMsg);
            if (!taskOk)
            {
                Log("错误：登录自启任务注册失败，安装回滚（" + taskMsg + "）");
                return 1603;
            }

            var (svcOk, svcMsg) = ScheduledTaskInstaller.InstallService(exePath);
            Log(svcMsg + (svcOk ? "" : "（hosts 加速与静默升级需要它，请以管理员运行一次 ClassroomKit.Agent.exe --install-service）"));
            if (!svcOk && !allowNoService)
            {
                Log("错误：护航任务注册失败，安装回滚（" + svcMsg + "；确认不需要护航可加 --allow-no-service）");
                return 1603;
            }

            // 完整 UI 安装才把主界面弹出来；/qn、/qb、修复安装都不打扰老师。
            // 计划任务挂在「Users 组 + 登录触发」，只会在用户登录后、以用户身份启动（托盘图标才看得见）。
            var showMain = uiLevel >= 4 && string.IsNullOrEmpty(reinstall);
            var (runOk, runMsg) = ScheduledTaskInstaller.StartInUserSession(exePath, trayOnly: !showMain, showMain: showMain);
            Log(runOk ? "已请求立即启动：" + runMsg : "暂未启动（下次登录会自动启动）：" + runMsg);

            Log("安装后配置完成");
            return 0;
        }
        catch (Exception ex)
        {
            Log("安装后配置失败：" + ex);
            return 1603;
        }
    }

    private static Dictionary<string, string> ParseData(string payload)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (payload ?? "").Split('|'))
        {
            var index = part.IndexOf('=');
            if (index <= 0) continue;
            map[part[..index].Trim()] = part[(index + 1)..].Trim().Trim('"');
        }
        return map;
    }

    private static string Get(Dictionary<string, string> data, string key)
        => data.TryGetValue(key, out var value) ? value : "";

    /// <summary>service 目录是 SYSTEM 的私有区：普通用户只能往 inbox 里丢请求，不能改心跳/安装脚本。</summary>
    private static void HardenServiceDirs()
    {
        // Users 对 service 根只读：心跳与安装结果要读得到，但不能改（否则可以伪造「护航任务在跑」）。
        RunIcacls($"\"{Paths.ServiceDir}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F *S-1-5-32-545:(OI)(CI)R", "service 目录");
        RunIcacls($"\"{Paths.InstallStagingDir}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F", "安装暂存目录");
        RunIcacls($"\"{Paths.ServiceInboxDir}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F *S-1-5-32-545:(OI)(CI)M", "请求入口");
    }

    /// <summary>卸载前：关热点 → 停掉其它实例（不含自己）→ 删计划任务 → 恢复 WifiMaxPeers → 清 BCU 目录。</summary>
    public static int Cleanup()
    {
        Log("== ClassroomKit MSI 卸载前清理 ==");

        AppConfig? config = null;
        try
        {
            config = new ConfigStore(Paths.ConfigPath).Current;
        }
        catch (Exception ex)
        {
            Log("读取配置失败（继续）：" + ex.Message);
        }

        // 以前这里是空语句，卸载后热点会一直开着，手机还能连上一个没有程序的网络。
        // 卸载动作跑在 SYSTEM/Session 0，WinRT 可能失败，所以只尽力而为、失败不挡卸载。
        if (config?.Hotspot.Enabled == true)
        {
            try
            {
                var tethering = new TetheringService(new UplinkProbe(new AppLog(Paths.LogDir)), () => config);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                if (tethering.StopAsync(cts.Token).GetAwaiter().GetResult())
                    Log("热点已关闭");
                else
                    Log("关闭热点失败（继续卸载）：" + (tethering.LastError ?? "未知原因"));
            }
            catch (Exception ex)
            {
                Log("关闭热点异常（继续卸载）：" + ex.Message);
            }
        }

        StopOtherInstances();

        var (taskOk, taskMsg) = ScheduledTaskInstaller.Uninstall();
        Log(taskMsg + (taskOk ? "" : "（可能本来就没注册）"));

        var (svcOk, svcMsg) = ScheduledTaskInstaller.UninstallService();
        Log(svcMsg + (svcOk ? "" : "（可能本来就没注册）"));

        if (PeerLimit.Read() is not null)
        {
            if (PeerLimit.Delete(out var msg))
            {
                Log(msg);
                PeerLimit.RestartIcs();
                Log("icssvc 已重启，恢复系统默认上限");
            }
        }
        else
        {
            Log("没有自定义的 WifiMaxPeers，跳过");
        }

        // BCU 是运行时才装进去的便携版（不由 MSI 登记），必须先停掉它自己占着的文件再删，
        // 否则卸载会留下半个目录（实测：BCUninstaller.exe 正开着 → "Access to the path 'Accessibility.dll' is denied"）。
        var bcuDir = Path.Combine(Paths.ExeDir, "BCU");
        if (Directory.Exists(bcuDir))
        {
            StopBcuProcesses();
            if (DeleteWithRetry(bcuDir, attempts: 8, delayMs: 400))
            {
                Log("已删除强力卸载工具目录：" + bcuDir);
            }
            else
            {
                Log("删除 BCU 目录失败（目录仍占用，可手动删除）：" + bcuDir);
            }
        }

        // 配置与日志（C:\ProgramData\ClassroomKit）故意保留：重装后密码/面板令牌不变，
        // 需要彻底清除请手动删除该目录，或用 uninstall.ps1 -RemoveData。
        Log("保留数据目录（配置与日志）：" + Paths.DataDir);

        Log("卸载前清理完成");
        return 0;
    }

    /// <summary>BCU 便携版自己会常驻（主窗口 + 可能的更新器），删目录前先结束它们。</summary>
    private static void StopBcuProcesses()
    {
        var killed = 0;
        foreach (var name in new[] { "BCUninstaller", "BCUninstallerUpdater", "BCUninstaller64" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(5000);
                    killed++;
                }
                catch (Exception ex)
                {
                    Log($"停止 {name}（{p.Id}）失败：{ex.Message}");
                }
            }
        }
        if (killed > 0) Log($"已结束 {killed} 个强力卸载工具进程");
    }

    /// <summary>删目录带重试：被杀掉的进程释放文件句柄需要一点时间；顺带清掉只读属性。</summary>
    private static bool DeleteWithRetry(string dir, int attempts, int delayMs)
    {
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
                return true;
            }
            catch (Exception ex)
            {
                if (i == attempts - 1) Log("最后一次删除尝试失败：" + ex.Message);
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                    }
                }
                catch { }
                Thread.Sleep(delayMs);
            }
        }
        return false;
    }

    private static void StopOtherInstances()
    {
        var self = Environment.ProcessId;
        var killed = 0;
        foreach (var p in Process.GetProcessesByName("ClassroomKit.Agent"))
        {
            if (p.Id == self) continue;
            try
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
                killed++;
            }
            catch (Exception ex)
            {
                Log($"停止进程 {p.Id} 失败：{ex.Message}");
            }
        }
        Log(killed == 0 ? "没有其它实例在运行" : $"已停止 {killed} 个实例");
    }

    private static void GrantUsersModify(string dir)
        => RunIcacls($"\"{dir}\" /grant *S-1-5-32-545:(OI)(CI)M /T", "数据目录");

    private static bool RunIcacls(string arguments, string label)
    {
        try
        {
            var psi = new ProcessStartInfo("icacls.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p is null)
            {
                Log($"icacls 启动失败（{label}）");
                return false;
            }
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(20000);
            if (p.ExitCode == 0)
            {
                Log($"已设置权限：{label}");
                return true;
            }
            Log($"设置权限失败（{label}，{p.ExitCode}）：{(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim()}");
            return false;
        }
        catch (Exception ex)
        {
            Log($"icacls 失败（{label}）：{ex.Message}");
            return false;
        }
    }

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
