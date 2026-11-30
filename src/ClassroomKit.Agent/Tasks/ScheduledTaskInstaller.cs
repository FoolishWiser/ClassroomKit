using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ClassroomKit.Agent.Service;

namespace ClassroomKit.Agent.Tasks;

/// <summary>用 schtasks 注册/注销「登录后延迟 8 秒、普通权限、无窗口」的自启任务。</summary>
public static class ScheduledTaskInstaller
{
    public const string TaskName = "ClassroomKit-Agent";

    /// <summary>SYSTEM 护航任务：写 hosts、静默跑 MSI 这类必须提权、但绝不能弹 UAC 的活。</summary>
    public const string ServiceTaskName = "ClassroomKit-Service";

    public static (bool Ok, string Message) Install(string exePath)
    {
        try
        {
            var xml = BuildXml(exePath);
            var temp = Path.Combine(Path.GetTempPath(), "classroomkit-task.xml");
            File.WriteAllText(temp, xml, Encoding.Unicode);
            var (code, output) = Run("schtasks.exe", $"/Create /TN \"{TaskName}\" /XML \"{temp}\" /F");
            return code == 0
                ? (true, "计划任务已注册（登录后 8 秒启动）")
                : (false, $"注册失败（{code}）：{output}");
        }
        catch (Exception ex)
        {
            return (false, $"注册失败：{ex.Message}");
        }
    }

    public static (bool Ok, string Message) Uninstall()
    {
        try
        {
            var (code, output) = Run("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F");
            return code == 0
                ? (true, "计划任务已删除")
                : (false, $"删除失败（{code}）：{output}");
        }
        catch (Exception ex)
        {
            return (false, $"删除失败：{ex.Message}");
        }
    }

    public static bool IsInstalled()
    {
        var (code, _) = Run("schtasks.exe", $"/Query /TN \"{TaskName}\"");
        return code == 0;
    }

    /// <summary>注册 SYSTEM 护航任务（开机 1 分钟后起，每 5 分钟跑一次 --service-tick）。需要管理员。</summary>
    public static (bool Ok, string Message) InstallService(string exePath)
    {
        try
        {
            var temp = Path.Combine(Path.GetTempPath(), "classroomkit-service-task.xml");
            File.WriteAllText(temp, BuildServiceXml(exePath), Encoding.Unicode);
            var (code, output) = Run("schtasks.exe", $"/Create /TN \"{ServiceTaskName}\" /XML \"{temp}\" /F");
            if (code != 0) return (false, $"护航任务注册失败（{code}）：{output}（需要管理员权限）");

            // 只挂开机触发的话，装在开机之后的任务永远不会自己跑；注册完立刻叫醒一次。
            var (woke, wakeMessage) = RunServiceNow();
            // 刚注册完：把 30 秒缓存清掉，别让面板还报「未安装」
            InvalidateServiceCache();
            return (true, "护航任务已注册（SYSTEM，每 5 分钟一次）" + (woke ? "；已立即运行一次" : $"；首次触发失败：{wakeMessage}"));
        }
        catch (Exception ex)
        {
            return (false, $"护航任务注册失败：{ex.Message}");
        }
    }

    public static (bool Ok, string Message) UninstallService()
    {
        try
        {
            var (code, output) = Run("schtasks.exe", $"/Delete /TN \"{ServiceTaskName}\" /F");
            if (code != 0) return (false, $"护航任务删除失败（{code}）：{output}");
            InvalidateServiceCache();   // 刚删完：下一次查询要重新探测
            return (true, "护航任务已删除");
        }
        catch (Exception ex)
        {
            return (false, $"护航任务删除失败：{ex.Message}");
        }
    }

    public static bool IsServiceInstalled()
    {
        if (IsServiceTaskPresent()) return true;

        // 普通（过滤）令牌下 schtasks 查 SYSTEM 任务可能被拒；护航任务每次执行都会写心跳，
        // 心跳新鲜就说明它真的在跑，不必依赖计划任务的 ACL。
        var heartbeat = ServiceChannel.ReadHeartbeat();
        return heartbeat is not null && DateTimeOffset.Now - heartbeat.At < TimeSpan.FromMinutes(20);
    }

    // 查询结果缓存：状态栏每秒读一次，以前每秒都要起一个 schtasks.exe，一体机上很容易把进程表堆满、拖到整机发卡。
    private static readonly object ServiceCacheLock = new();
    private static readonly TimeSpan ServiceCacheTtl = TimeSpan.FromSeconds(30);
    private static DateTimeOffset _serviceTaskCheckedAt = DateTimeOffset.MinValue;
    private static bool _serviceTaskPresent;

    /// <summary>只看计划任务本身是否注册（需要能读该任务的权限）。结果缓存 30 秒。</summary>
    public static bool IsServiceTaskPresent()
    {
        lock (ServiceCacheLock)
        {
            if (DateTimeOffset.Now - _serviceTaskCheckedAt < ServiceCacheTtl) return _serviceTaskPresent;

            var present = false;
            try
            {
                var (code, _) = Run("schtasks.exe", $"/Query /TN \"{ServiceTaskName}\"");
                present = code == 0;
            }
            catch
            {
                // 查询失败不能当成「没装」再缓存 30 秒：Install() 会据此从静默排队退化成弹 UAC，
                // 而无人值守时弹 UAC 就是把调用线程永远挂在安全桌面上。失败只影响这一次调用。
                _serviceTaskPresent = false;
                _serviceTaskCheckedAt = DateTimeOffset.MinValue;
                return false;
            }

            _serviceTaskPresent = present;
            _serviceTaskCheckedAt = DateTimeOffset.Now;
            return present;
        }
    }

    /// <summary>安装/卸载后清缓存，让下一次查询立刻重新探测（否则刚装完 30 秒内还会报「未安装」）。</summary>
    public static void InvalidateServiceCache()
    {
        lock (ServiceCacheLock) _serviceTaskCheckedAt = DateTimeOffset.MinValue;
    }

    /// <summary>让护航任务马上跑一次（比如刚投递了升级请求，不想等 5 分钟）。</summary>
    public static (bool Ok, string Message) RunServiceNow()
    {
        var (code, output) = Run("schtasks.exe", $"/Run /TN \"{ServiceTaskName}\"");
        return code == 0 ? (true, "已触发护航任务") : (false, $"触发失败（{code}）：{output}");
    }

    /// <summary>
    /// 在“已登录的桌面会话”里立即启动一次。
    /// 为什么不用 <see cref="RunNow"/>：安装程序（MSI 的 deferred 动作）跑在 Session 0，
    /// /Run 会把进程拉进 Session 0 —— 没有托盘、也没有交互桌面。改成临时用交互令牌任务拉起，进程就落在用户会话里。
    /// </summary>
    /// <param name="trayOnly">为 true 时带 --tray：装完/升级完只进托盘，不把主界面弹到老师面前。</param>
    public static (bool Ok, string Message) StartInUserSession(string exePath, bool trayOnly = true, bool showMain = false)
    {
        var account = ConsoleUser();
        if (string.IsNullOrWhiteSpace(account))
            return (false, "当前没有已登录的桌面用户，跳过立即启动（下次登录会自动启动）");

        // 任务计划程序用纯用户名 + InteractiveToken 在某些机器上找不到交互令牌（域账户尤其明显），
        // 写成 SID 就不依赖名称解析。解析失败再退回「域\用户」。
        var user = ResolveUserSid(account);
        var before = UserInstanceIds();
        const string temp = "ClassroomKit-Agent-Start";
        var xmlPath = Path.Combine(Path.GetTempPath(), $"classroomkit-start-{Guid.NewGuid():N}.xml");
        try
        {
            var argument = showMain ? "--show" : trayOnly ? "--tray" : "";
            var xml = ClassroomKit.Core.Startup.StartupTaskXml.Transient(exePath, argument, user);
            File.WriteAllText(xmlPath, xml, Encoding.Unicode);

            // /TR 在路径含空格时会被拆成「命令 + 参数」，这里必须用 /XML 把 Command 与 Arguments 分开。
            var create = Run("schtasks.exe", $"/Create /TN \"{temp}\" /XML \"{xmlPath}\" /F");
            if (create.Code != 0) return (false, $"临时任务创建失败（{create.Code}）：{create.Output}");

            var run = Run("schtasks.exe", $"/Run /TN \"{temp}\"");
            if (run.Code != 0)
            {
                Run("schtasks.exe", $"/Delete /TN \"{temp}\" /F");
                return (false, $"启动失败（{run.Code}）：{run.Output}");
            }

            // 已经有用户会话实例时，任务里的新进程会撞上单实例互斥体后立即退出；
            // 这不是失败，旧代码却会等 25 秒再报“没有出现新进程”，把安装拖长并误报。
            if (before.Count > 0)
            {
                Run("schtasks.exe", $"/Delete /TN \"{temp}\" /F");
                return (true, $"{account} 的桌面会话里已有实例在运行，没有重复拉起");
            }

            // /Run 只表示「已排进队列」。必须真的等到用户会话里出现新进程，否则升级后就是没人拉起。
            // 任务配置是 IgnoreNew，第一次实例启动慢时再 /Run 只会报“已在运行”，所以改为一次等足 30 秒。
            var started = WaitForNewUserInstance(before, TimeSpan.FromSeconds(30));
            if (!started)
            {
                Run("schtasks.exe", $"/Delete /TN \"{temp}\" /F");
                return (false, $"任务已提交（{run.Code}）但 30 秒内用户会话里没有出现新进程；下次登录会自动启动");
            }

            Run("schtasks.exe", $"/Delete /TN \"{temp}\" /F");
            return (true, $"已在 {account} 的桌面会话启动（{(showMain ? "主界面" : trayOnly ? "托盘" : "主界面")}）");
        }
        catch (Exception ex)
        {
            return (false, $"启动失败：{ex.Message}");
        }
        finally
        {
            try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch { }
        }
    }

    /// <summary>当前 console（交互桌面）会话的账户，形如 DOMAIN\user；没人登录就返回 null。</summary>
    public static string? ConsoleUser()
    {
        try
        {
            var sessionId = WTSGetActiveConsoleSessionId();
            if (sessionId == uint.MaxValue || sessionId == 0) return null;

            var name = SessionString(sessionId, WtsUserName);
            if (string.IsNullOrWhiteSpace(name)) return null;
            var domain = SessionString(sessionId, WtsDomainName);
            return string.IsNullOrWhiteSpace(domain) ? name : domain + "\\" + name;
        }
        catch
        {
            return null;
        }
    }

    private static string? SessionString(uint sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, (int)sessionId, infoClass, out var buffer, out var bytes))
            return null;
        try
        {
            if (bytes <= 2 || buffer == IntPtr.Zero) return null;
            return Marshal.PtrToStringUni(buffer)?.Trim();
        }
        finally
        {
            if (buffer != IntPtr.Zero) WTSFreeMemory(buffer);
        }
    }

    /// <summary>账户名转 SID；AzureAD/名称解析失败时直接取当前会话令牌里的 SID，再不行才退回账户名。</summary>
    private static string ResolveUserSid(string account)
    {
        try
        {
            var sid = new System.Security.Principal.NTAccount(account)
                .Translate(typeof(System.Security.Principal.SecurityIdentifier));
            return sid.Value;
        }
        catch
        {
            return TrySessionSid() ?? account;
        }
    }

    /// <summary>从交互桌面会话的用户令牌读 SID：AzureAD 账户的 DOMAIN\user@x 无法用 NTAccount 翻译，但令牌里一定有 SID。</summary>
    private static string? TrySessionSid()
    {
        var sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == uint.MaxValue || sessionId == 0) return null;
        if (!WTSQueryUserToken(sessionId, out var token)) return null;
        try
        {
            using var identity = new System.Security.Principal.WindowsIdentity(token);
            return identity.User?.Value;
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    /// <summary>用户会话（SessionId != 0）里正在跑的 ClassroomKit.Agent 进程 Id。</summary>
    private static HashSet<int> UserInstanceIds()
    {
        var ids = new HashSet<int>();
        try
        {
            foreach (var process in Process.GetProcessesByName("ClassroomKit.Agent"))
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId != 0) ids.Add(process.Id);
                    }
                    catch
                    {
                        // 进程可能在枚举后退出；忽略
                    }
                }
            }
        }
        catch
        {
            // 枚举失败按「没有进程」处理，后面等待会失败并如实报错
        }

        return ids;
    }

    private static bool WaitForNewUserInstance(HashSet<int> before, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            foreach (var id in UserInstanceIds())
                if (!before.Contains(id)) return true;
            Thread.Sleep(250);
        }

        return false;
    }

    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;

    // 失败时返回 0xFFFFFFFF
    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr buffer);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>立即启动一次（还原卡擦掉任务后由 ClassIsland 触发 --ensure 也能兜住）。</summary>
    public static (bool Ok, string Message) RunNow()
    {
        var (code, output) = Run("schtasks.exe", $"/Run /TN \"{TaskName}\"");
        return code == 0 ? (true, "已触发") : (false, $"触发失败（{code}）：{output}");
    }

    private static string BuildXml(string exePath)
    {
        var escaped = System.Security.SecurityElement.Escape(exePath) ?? exePath;
        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>ClassroomKit 教室一体机热点守护（登录后自动打开热点）</Description>
    <URI>\{TaskName}</URI>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <Delay>PT8S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <GroupId>S-1-5-32-545</GroupId>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
    <RestartOnFailure>
      <Interval>PT1M</Interval>
      <Count>3</Count>
    </RestartOnFailure>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{escaped}</Command>
      <!-- 开机自启只到托盘：不带这个参数会把主界面顶到老师面前 -->
      <Arguments>--tray</Arguments>
    </Exec>
  </Actions>
</Task>
""";
    }

    private static string BuildServiceXml(string exePath)
    {
        var escaped = System.Security.SecurityElement.Escape(exePath) ?? exePath;
        var startBoundary = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>ClassroomKit 护航任务（SYSTEM）：hosts 加速写入、静默升级</Description>
    <URI>\{ServiceTaskName}</URI>
  </RegistrationInfo>
  <Triggers>
    <TimeTrigger>
      <StartBoundary>{startBoundary}</StartBoundary>
      <Enabled>true</Enabled>
      <Repetition>
        <Interval>PT5M</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </TimeTrigger>
    <BootTrigger>
      <Enabled>true</Enabled>
      <Delay>PT1M</Delay>
      <Repetition>
        <Interval>PT5M</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </BootTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>S-1-5-18</UserId>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>false</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>true</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <!-- 护航任务要跑 msiexec（InstallRunner 最多等 30 分钟），任务自己的超时不能比它短，否则装到一半就被杀；
         也不要允许硬终止：块安装（1618）重试期间被强杀会留下待回滚的事务。 -->
    <ExecutionTimeLimit>PT2H</ExecutionTimeLimit>
    <Priority>5</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{escaped}</Command>
      <Arguments>--service-tick</Arguments>
    </Exec>
  </Actions>
</Task>
""";
    }

    private static (int Code, string Output) Run(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc is null) return (-1, "无法启动 schtasks");

        // 两个流并行读：以前顺序 ReadToEnd，先读的那个流要等 EOF，而子进程可能正卡在写另一个流上，互相死等。
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();

        // 限时等退出：schtasks 卡住时绝不能再无限挂住调用线程（以前是读完才等 20 秒）。
        // 负载高的机器上 schtasks 创建/运行任务可能超过 5 秒；给 15 秒，避免把成功当成失败。
        if (!proc.WaitForExit(15000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* 可能已经自己退了 */ }
            proc.WaitForExit(2000);
            // Kill 之后再收流，正常会立刻拿到 EOF；收流本身也限时，绝不变成死等。
            return (-1, (ReadPending(stdout, stderr) + "（schtasks 超时 15 秒，已终止）").Trim());
        }

        // 只有确认已退出才能读 ExitCode：超时后读会抛 InvalidOperationException。
        var output = Task.WhenAll(stdout, stderr).GetAwaiter().GetResult();
        return (proc.ExitCode, (output[0] + output[1]).Trim());
    }

    /// <summary>Kill 之后收流：最多等 1 秒，取不到就只拼已读完的部分。</summary>
    private static string ReadPending(Task<string> stdout, Task<string> stderr)
    {
        var all = Task.WhenAll(stdout, stderr);
        try
        {
            if (all.Wait(1000)) return all.Result[0] + all.Result[1];
        }
        catch
        {
            // 管道被 Kill 打断：忽略读取异常，退化成拼已拿到的内容
        }
        return (stdout.IsCompletedSuccessfully ? stdout.Result : "") + (stderr.IsCompletedSuccessfully ? stderr.Result : "");
    }
}
