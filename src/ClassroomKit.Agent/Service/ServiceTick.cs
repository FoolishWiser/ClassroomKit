using ClassroomKit.Agent.Hosts;
using ClassroomKit.Agent.Shell;
using ClassroomKit.Agent.Update;
using ClassroomKit.Core.About;
using ClassroomKit.Core.Logging;
using ClassroomKit.Core.Update;

namespace ClassroomKit.Agent.Service;

/// <summary>
/// SYSTEM 护航任务的一次执行：处理 hosts 写入请求、静默安装请求。
/// 由计划任务 ClassroomKit-Service 每 5 分钟叫一次，命令是 --service-tick。
/// </summary>
public static class ServiceTick
{
    public static int Run()
    {
        var log = new AppLog(Paths.LogDir);

        // 先打一次心跳，让守护知道任务已经醒了；这次明确写 ok=false，处理完再改成 true。
        ServiceChannel.WriteHeartbeat(AgentRuntime.DisplayVersion(), false);
        var ok = true;

        try
        {
            HandleHosts(log);
        }
        catch (Exception ex)
        {
            ok = false;
            log.Warn($"护航任务处理 hosts 请求失败：{ex.Message}");
        }

        try
        {
            HandleInstall(log);
        }
        catch (Exception ex)
        {
            ok = false;
            log.Warn($"护航任务处理安装请求失败：{ex.Message}");
        }

        ServiceChannel.WriteHeartbeat(AgentRuntime.DisplayVersion(), ok);
        return ok ? 0 : 1;
    }

    private static void HandleHosts(AppLog log)
    {
        var request = ServiceChannel.Read<HostsRequest>(ServiceChannel.HostsRequestPath);
        if (request is null) return;

        // 太老的请求（护航任务整夜没醒之类）直接丢弃，避免用过期 IP 写 hosts。
        if (DateTimeOffset.Now - request.At > TimeSpan.FromMinutes(30))
        {
            ServiceChannel.Delete(ServiceChannel.HostsRequestPath);
            log.Warn("丢弃过期的 hosts 请求");
            return;
        }

        var (ok, message) = request.Action == "restore"
            ? HostsApplier.Restore()
            : HostsApplier.Apply(request.Entries);

        if (ok) HostsApplier.FlushDnsSafe();
        ServiceChannel.Write(ServiceChannel.HostsStatusPath, new HostsStatus(
            request.Id, request.Action, ok, message, request.Action != "restore", request.Entries.Count, DateTimeOffset.Now));
        ServiceChannel.Delete(ServiceChannel.HostsRequestPath);
        log.Info($"护航任务 hosts {request.Action}：{message}");
    }

    private static void HandleInstall(AppLog log)
    {
        var request = ServiceChannel.Read<InstallRequest>(ServiceChannel.InstallRequestPath);
        if (request is null) return;

        // 太老的安装请求不执行：用户可能早就在别处装过了，别把机器降级回旧包。
        if (DateTimeOffset.Now - request.At > TimeSpan.FromMinutes(30))
        {
            ServiceChannel.Delete(ServiceChannel.InstallRequestPath);
            log.Warn("丢弃过期的静默安装请求");
            return;
        }

        // ProgramData 是普通用户可写的：请求里的路径、版本、摘要必须自洽，
        // 否则等于让任何人往信箱里塞一个包，让 SYSTEM 以管理员身份装。
        string full;
        try { full = Path.GetFullPath(request.MsiPath); }
        catch (Exception ex)
        {
            Reject(log, request, "安装包路径无效：" + ex.Message);
            return;
        }

        var root = Path.GetFullPath(UpdateService.UpdateRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            Reject(log, request, "安装包不在升级目录里，拒绝执行");
            return;
        }

        var requested = (request.Version ?? "").Trim();
        if (!Version.TryParse(requested, out _))
        {
            Reject(log, request, "安装请求没有有效版本号，拒绝执行（旧版本发出的请求请重新升级）");
            return;
        }

        // 30 分钟时效挡不住“旧请求在新版本装好之后才被捡起来”。只装比当前新的版本。
        if (!UpdateVersion.IsNewer(requested, AgentRuntime.DisplayVersion()))
        {
            Reject(log, request, $"请求版本 {requested} 不比当前 {AgentRuntime.DisplayVersion()} 新，丢弃");
            return;
        }

        var expected = (request.Sha256 ?? "").Trim().ToLowerInvariant();
        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
        {
            Reject(log, request, "安装请求没有有效 sha256 摘要，拒绝执行");
            return;
        }

        // 请求文件所在目录普通用户可写，摘要也可能是伪造的：SYSTEM 必须独立向 GitHub 核对
        // 版本、资产名和官方 digest，三者都一致才允许继续。
        // 仓库地址必须用编译进程序的官方地址，不能读配置：配置目录普通用户可写，
        // 只要把 update.repo 改成自己的仓库，就能让自己的包通过“官方摘要”校验。
        var (release, lookupError) = ReleaseLookup.Find(AboutInfo.DefaultRepo, requested);
        if (release is null)
        {
            Reject(log, request, $"无法从 GitHub 确认 {requested} 的官方安装包（{lookupError}）；请手动下载安装");
            return;
        }
        if (!ReleaseVerifier.TryMatch(release, requested, request.AssetName, expected, out var verifyMessage))
        {
            Reject(log, request, verifyMessage + "，拒绝执行");
            return;
        }
        log.Info("官方发布校验通过：" + verifyMessage);

        if (!File.Exists(full))
        {
            Reject(log, request, "安装包已经不存在：" + full);
            return;
        }

        var actual = Sha256Of(full);
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            Reject(log, request, $"安装包 sha256 与请求不一致（期望 {expected[..12]}…，实际 {actual[..12]}…），拒绝执行");
            return;
        }

        // 先复制到只有 SYSTEM/Administrators 能写的 staging，再让 msiexec 装这份副本：
        // 校验完到 msiexec 启动之间，普通用户不能再把包换掉。
        var staged = Path.Combine(Paths.InstallStagingDir, request.Id + ".msi");
        try
        {
            Directory.CreateDirectory(Paths.InstallStagingDir);
            File.Copy(full, staged, overwrite: true);
            var stagedHash = Sha256Of(staged);
            if (!string.Equals(stagedHash, expected, StringComparison.OrdinalIgnoreCase))
            {
                Reject(log, request, "复制到安装暂存目录后摘要不一致，拒绝执行");
                return;
            }
        }
        catch (Exception ex)
        {
            Reject(log, request, "准备安装副本失败：" + ex.Message);
            return;
        }

        log.Info($"护航任务开始静默安装：{request.AssetName ?? Path.GetFileName(full)}（{requested}，sha256 校验通过）");
        bool ok;
        string message;
        try
        {
            (ok, message) = InstallRunner.Run(staged, log);
        }
        catch (Exception ex)
        {
            ok = false;
            message = "静默安装异常：" + ex.Message;
        }

        // 状态文件可能因为权限/磁盘写不进去；但请求必须消费掉，否则下个 tick 会把同一个包装第二遍。
        try
        {
            ServiceChannel.Write(ServiceChannel.InstallStatusPath, new InstallStatus(request.Id, ok, message, DateTimeOffset.Now));
        }
        catch (Exception ex)
        {
            log.Warn($"写回安装结果失败（请求仍然消费）：{ex.Message}");
        }
        finally
        {
            // 装完就删暂存副本；MSI 已经结束，留着只会占几十 MB。
            try { if (File.Exists(staged)) File.Delete(staged); } catch (Exception ex) { log.Warn("删除安装暂存副本失败：" + ex.Message); }

            // 安装很慢时用户可能又点了升级，投递了新请求。只删自己这一条，
            // 否则新请求会被顺手删掉，面板一直等一个永远不会被消费的安装。
            try
            {
                var latest = ServiceChannel.Read<InstallRequest>(ServiceChannel.InstallRequestPath);
                if (latest is null || latest.Id == request.Id)
                {
                    ServiceChannel.Delete(ServiceChannel.InstallRequestPath);
                }
                else
                {
                    log.Warn($"安装请求已被新请求替换（{request.Id} → {latest.Id}），保留新请求");
                }
            }
            catch (Exception ex)
            {
                log.Warn("检查安装请求是否被替换失败，保留请求文件：" + ex.Message);
            }
        }
        log.Info($"护航任务静默安装：{message}");
    }

    /// <summary>拒绝一个不安全的安装请求：写回原因，并只删自己这一条（新请求必须留着）。</summary>
    private static void Reject(AppLog log, InstallRequest request, string message)
    {
        log.Warn("拒绝静默安装请求：" + message);
        try
        {
            ServiceChannel.Write(ServiceChannel.InstallStatusPath, new InstallStatus(request.Id, false, message, DateTimeOffset.Now));
        }
        catch (Exception ex)
        {
            log.Warn("写回拒绝原因失败：" + ex.Message);
        }

        try
        {
            var latest = ServiceChannel.Read<InstallRequest>(ServiceChannel.InstallRequestPath);
            if (latest is null || latest.Id == request.Id) ServiceChannel.Delete(ServiceChannel.InstallRequestPath);
        }
        catch (Exception ex)
        {
            log.Warn("删除被拒绝的安装请求失败：" + ex.Message);
        }
    }

    private static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
    }
}
