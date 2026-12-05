using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ClassroomKit.Agent.Board;
using ClassroomKit.Agent.Diagnose;
using ClassroomKit.Agent.Lesson;
using ClassroomKit.Agent.Service;
using ClassroomKit.Agent.Shell;
using ClassroomKit.Agent.Tasks;
using ClassroomKit.Agent.Tethering;
using ClassroomKit.Agent.Update;
using ClassroomKit.Core.Board;
using ClassroomKit.Core.Config;
using ClassroomKit.Core.Lesson;
using ClassroomKit.Core.Logging;

namespace ClassroomKit.Agent;

/// <summary>命令行入口（--status / --ensure / --on / --off / --fix-peers / --install-task / --probe）。</summary>
internal static class Commands
{
    public static string Version => AgentRuntime.DisplayVersion();

    public static int PrintVersion()
    {
        Console.WriteLine($"ClassroomKit.Agent {Version}");
        return 0;
    }

    public static int Help()
    {
        Console.WriteLine($"""
ClassroomKit.Agent {Version}

  (无参数)          常驻守护 + 托盘图标 + 桌面窗口
  --ensure          确保守护在跑且热点开着（在跑则秒退，供 ClassIsland 调用）
  --on / --off      打开 / 关闭热点策略
  --status          输出当前状态（JSON）
  --probe           收集本机能力信息（JSON），用于 P0 评估
  --fix-peers       提权写入 WifiMaxPeers 并重启 icssvc（放宽设备数上限）
  --restart-wifi    复位无线网卡再重开热点（修「手机能看到热点却连不上」的假启动，需要管理员）
  --install-task    注册登录自启计划任务
  --uninstall-task  删除登录自启计划任务
  --install-service 注册 SYSTEM 护航任务（hosts 写入 + 静默升级；需要管理员）
  --uninstall-service 删除 SYSTEM 护航任务
  --hosts-status    GitHub 加速 hosts 的当前状态（JSON）
  --hosts-refresh   刷新 hosts 加速记录（默认强制；--check 只在直连不通时才改）
  --hosts-restore   删除 ClassroomKit 写入的 hosts 记录
  --service-tick    （护航任务内部使用）处理一次 hosts / 静默安装请求
  --check-update    检查 GitHub 上有没有新版本（JSON；--pre 连预发布版一起看）
  --update          检查 → 下载 → 静默安装（装了护航任务就不弹 UAC；--dry-run 只检查）
  --uplinks         列出本机网卡并输出上行选择结果（JSON）
  --save-board      保存 ClassInX 板书（三种格式）并按上一节课改名；默认不关闭 ClassInX
                    --close 保存后关闭 ClassInX；--no-name 不改名；--no-launch 不自动启动 ClassInX
  --save-classin-board  同 --save-board，但默认保存后关闭 ClassInX（旧行为）
  --lesson-status   课表联动状态（JSON：当前/下一节/自动保存判定）
  --lesson-reminder-test 打印「现在会不会提醒、还差多久」（JSON；加 --show 直接弹窗）
  --apply-update     （升级内部使用）以管理员运行 msiexec 安装指定包，完成后拉起主界面
  --finish-uninstall （卸载内部使用）等原进程退出后执行 msiexec /x，成功后才删数据
  --diagnose        一键自检（JSON：热点/上行/自启/护航/hosts/课表/升级）
  --rotate-token    换一个本地 API 令牌（ClassIsland 插件要重新填）
  --probe-classin   重新探测 ClassInX 保存界面（更新 ui-recipe.json）
  --conflict-check  检查当前是否存在板书软件全屏冲突（JSON）
  --conflict-preview 预览冲突提示窗（无人值守时可加 --timeout 8）
  --uninstall       卸载本程序（MSI 装走 msiexec /x；绿色版自删目录）。加 --purge-data 连配置日志一起删
  --msi-setup       （MSI 安装包内部使用）安装后配置
  --msi-cleanup     （MSI 安装包内部使用）卸载前清理
  --version         版本号
""");
        return 0;
    }

    /// <summary>CLI：只检查更新，输出 JSON。</summary>
    public static int CheckUpdateCli(string[] args)
    {
        var store = new ConfigStore(Paths.ConfigPath);
        var log = new AppLog(Paths.LogDir);
        var includePre = args.Any(a => a.Equals("--pre", StringComparison.OrdinalIgnoreCase));
        // 只影响本次检查，不写回 config.json（避免一次 --pre 之后一直收预发布版）。
        var originalPre = store.Current.Update.IncludePrerelease;
        if (includePre) store.Current.Update.IncludePrerelease = true;
        try
        {

            var service = new UpdateService(log, () => store.Current, Version, () => { });
            var status = service.CheckAsync(force: true).GetAwaiter().GetResult();
            Console.WriteLine(StatusJson(status));
            return status.Phase == UpdatePhase.Failed ? 2 : 0;
        }
        finally
        {
            store.Current.Update.IncludePrerelease = originalPre;
        }
    }

    /// <summary>CLI：检查 → 下载 → 安装（供管理员远程升级；--dry-run 只检查）。</summary>
    public static int UpdateCli(string[] args)
    {
        var dryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
        var store = new ConfigStore(Paths.ConfigPath);
        var log = new AppLog(Paths.LogDir);
        var service = new UpdateService(log, () => store.Current, Version, () => { });

        var status = service.CheckAsync(force: true).GetAwaiter().GetResult();
        if (status.Phase == UpdatePhase.Failed)
        {
            Console.WriteLine(StatusJson(status));
            return 2;
        }

        if (!status.HasUpdate || dryRun)
        {
            Console.WriteLine(StatusJson(status));
            return 0;
        }

        Console.WriteLine($"发现新版本 v{status.Latest}（当前 v{status.Current}），开始下载…");
        var downloaded = service.DownloadAsync().GetAwaiter().GetResult();
        if (downloaded.Phase != UpdatePhase.Ready)
        {
            Console.WriteLine(StatusJson(downloaded));
            return 1;
        }

        var (ok, message) = service.Install();
        Console.WriteLine(StatusJson(service.Status));
        Console.WriteLine(message);
        return ok ? 0 : 1;
    }

    private static string StatusJson(UpdateStatus status) => JsonSerializer.Serialize(new
    {
        phase = status.Phase.ToString().ToLowerInvariant(),
        phaseText = status.PhaseText,
        current = status.Current,
        latest = status.Latest,
        notes = status.Notes,
        htmlUrl = status.HtmlUrl,
        assetName = status.AssetName,
        assetSize = status.AssetSize,
        progress = Math.Round(status.Progress, 1),
        hasUpdate = status.HasUpdate,
        error = status.Error,
        checkedAt = status.CheckedAt
    }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public static int Status()
    {
        var store = new ConfigStore(Paths.ConfigPath);
        var port = store.Current.Port;
        var token = store.Current.Token;
        var json = TryGetState(port, token);
        if (json is null)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                running = false,
                port,
                configPath = Paths.ConfigPath,
                api = $"http://127.0.0.1:{port}/api/"
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 3;
        }

        Console.WriteLine(json);
        return 0;
    }

    /// <summary>CLI：以管理员身份执行 MSI 升级（由 UpdateService 提权调用）。</summary>
    public static int ApplyUpdateCli(string[] args)
    {
        var allowLocal = args.Any(a => a.Equals("--allow-local-msi", StringComparison.OrdinalIgnoreCase));
        if (args.Length < 2 || !File.Exists(args[1]))
        {
            Console.WriteLine("用法：--apply-update <安装包.msi> [--sha256 <64位摘要>] [--allow-local-msi]");
            return 2;
        }

        // 这条路径会被普通用户以管理员身份拉起：它只能装「升级目录里、摘要对得上」的包。
        if (!ClassroomKit.Agent.Shell.AdminElevation.IsElevated())
        {
            Console.WriteLine("--apply-update 需要管理员权限（请在 UAC 授权后重试）");
            return 3;
        }

        var path = Path.GetFullPath(args[1]);
        var root = Path.GetFullPath(UpdateService.UpdateRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var staging = Path.GetFullPath(Paths.InstallStagingDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var restricted = path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(staging, StringComparison.OrdinalIgnoreCase);
        if (!restricted && !allowLocal)
        {
            Console.WriteLine("拒绝安装：升级包不在 ClassroomKit 的升级目录里（开发调试可加 --allow-local-msi）");
            return 4;
        }

        var shaIndex = Array.FindIndex(args, a => a.Equals("--sha256", StringComparison.OrdinalIgnoreCase));
        var expected = shaIndex >= 0 && args.Length > shaIndex + 1 ? args[shaIndex + 1].Trim().ToLowerInvariant() : "";
        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
        {
            if (!allowLocal)
            {
                Console.WriteLine("拒绝安装：没有有效的 sha256 摘要（开发调试可加 --allow-local-msi）");
                return 4;
            }
        }
        else
        {
            string actual;
            using (var stream = File.OpenRead(path))
                actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"拒绝安装：安装包 sha256 不一致（期望 {expected[..12]}…，实际 {actual[..12]}…）");
                return 4;
            }
        }

        var log = new AppLog(Paths.LogDir);
        var (ok, message) = InstallRunner.Run(path, log);
        Console.WriteLine(message);
        return ok ? 0 : 1;
    }

    /// <summary>CLI：保存 ClassInX 板书。</summary>
    public static int SaveClassInBoardCli(string[] args)
    {
        var oldStyle = args.Any(a => a.Equals("--save-classin-board", StringComparison.OrdinalIgnoreCase));
        var close = oldStyle
            ? !args.Any(a => a.Equals("--no-close", StringComparison.OrdinalIgnoreCase))
            : args.Any(a => a.Equals("--close", StringComparison.OrdinalIgnoreCase));
        var launch = !args.Any(a => a.Equals("--no-launch", StringComparison.OrdinalIgnoreCase));
        var nameWithLesson = !args.Any(a => a.Equals("--no-name", StringComparison.OrdinalIgnoreCase));
        var store = new ConfigStore(Paths.ConfigPath);
        var log = new AppLog(Paths.LogDir);
        var cfg = store.Current.BoardSave;
        var recipe = UiRecipe.Load(Paths.RecipePath);
        var saver = new ClassInBoardSaver(log, recipe, () => store.Current.BoardSave);
        var result = saver.Save(close, launch, null, cfg.ClearKey);

        var files = result.Files.ToList();
        var message = result.Message;
        var renameFailed = 0;
        var moveFailed = 0;

        if (result.Saved && nameWithLesson && files.Count > 0)
        {
            var lesson = new LessonRuntime(log, () => store.Current.Lesson, Paths.LessonStatePath);
            var now = DateTimeOffset.Now;
            var snapshot = lesson.State().Snapshot;
            var baseName = BoardFileName.Render(cfg.NameTemplate, lesson.NameHint(now), now,
                snapshot?.LessonIndex ?? 0, cfg.IncludeLessonInName, snapshot?.OrdinalReliable ?? false);
            if (cfg.IncludeLessonInName && !BoardFileName.HasPeriodPlaceholder(cfg.NameTemplate))
                log.Warn("文件名模板里没有 {节次}，开启「文件名里带上第几节」也不会出现节次；请在模板里显式写 {节次}");
            var rename = BoardFileName.ApplyTo(files, baseName);
            files = rename.Files.ToList();
            renameFailed = rename.Failed;
            message += "｜" + rename.Message;
        }

        if (result.Saved && cfg.SubjectFolders && files.Count > 0)
        {
            var lesson = new LessonRuntime(log, () => store.Current.Lesson, Paths.LessonStatePath);
            var subject = lesson.NameHint(DateTimeOffset.Now);
            var move = BoardFileName.MoveToSubjectFolder(files, ClassInBoardSaver.SaveFolder, subject, true);
            files = move.Files.ToList();
            moveFailed = move.Failed;
            message += "｜" + move.Message;
        }

        // 滚动失败的文件可能已经不在原路径：不存在的路径不能写进索引。
        var missing = files.Where(p => !File.Exists(p)).ToList();
        if (missing.Count > 0)
        {
            files = files.Where(File.Exists).ToList();
            message += "｜有 " + missing.Count + " 个文件已经不在原位置，未写入索引";
        }

        var archiveOk = missing.Count == 0;
        if (result.Saved && files.Count > 0)
        {
            try
            {
                var now = DateTimeOffset.Now;
                var snapshot = new LessonRuntime(log, () => store.Current.Lesson, Paths.LessonStatePath).State().Snapshot;
                var subject = snapshot?.PreviousSubject ?? snapshot?.CurrentSubject ?? "";
                new BoardArchive(Paths.BoardIndexPath).Add(new BoardRecord(
                    now.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..6],
                    subject,
                    snapshot?.LessonIndex ?? 0,
                    now,
                    Path.GetDirectoryName(files[0]) ?? ClassInBoardSaver.SaveFolder,
                    files));
            }
            catch (Exception ex)
            {
                archiveOk = false;
                message += "｜板书已保存，但索引写入失败（续用历史可能不完整）：" + ex.Message;
                log.Warn("CLI 写板书索引失败：" + ex.Message);
            }
        }

        var ok = result.Saved && renameFailed == 0 && moveFailed == 0 && archiveOk;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok,
            saved = result.Saved,
            cleared = result.Cleared,
            clearMessage = result.ClearMessage,
            archiveOk,
            launched = result.Launched,
            message,
            elapsedMs = result.ElapsedMs,
            files,
            renamed = nameWithLesson ? files.Count : 0,
            renameFailed,
            moveFailed,
            steps = result.Steps.Select(x => new { step = x.Name, atMs = x.ElapsedMs })
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        return ok ? 0 : 1;
    }

    /// <summary>CLI：课表联动状态（读守护落盘的 lesson-state.json）。</summary>
    public static int LessonStatusCli()
    {
        var store = new ConfigStore(Paths.ConfigPath);
        var log = new AppLog(Paths.LogDir);
        var lesson = new LessonRuntime(log, () => store.Current.Lesson, Paths.LessonStatePath);
        Console.WriteLine(JsonSerializer.Serialize(lesson.Status(), new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
        return 0;
    }

    /// <summary>CLI：现在会不会提醒？加 --show 直接弹窗（不保存，只演示）。</summary>
    public static int LessonReminderTestCli(string[] args)
    {
        var store = new ConfigStore(Paths.ConfigPath);
        var log = new AppLog(Paths.LogDir);
        var lesson = new LessonRuntime(log, () => store.Current.Lesson, Paths.LessonStatePath);
        var decision = lesson.Evaluate(DateTimeOffset.Now);
        var cfg = store.Current.Lesson;

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            show = decision.Show,
            reason = decision.Reason,
            key = decision.Key,
            remindAt = decision.RemindAt,
            subject = decision.Subject,
            secondsToStart = decision.SecondsToStart,
            nameHint = lesson.NameHint(DateTimeOffset.Now),
            config = new
            {
                enabled = cfg.Enabled,
                onlyWhenClassInBoard = cfg.OnlyWhenClassInBoard,
                staleMinutes = cfg.StaleMinutes
            }
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        if (args.Any(a => a.Equals("--show", StringComparison.OrdinalIgnoreCase)))
            Console.WriteLine("1.0 起不再弹课后提醒窗；请用 POST /api/board-autosave action=preview 预览自动保存倒计时。");
        return 0;
    }

    /// <summary>CLI：一键自检。</summary>
    public static int DiagnoseCli()
    {
        using var runtime = new AgentRuntime();
        Console.WriteLine(JsonSerializer.Serialize(Diagnostics.Build(runtime), new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
        return 0;
    }

    /// <summary>CLI：换一个面板令牌。</summary>
    public static int RotateTokenCli()
    {
        var store = new ConfigStore(Paths.ConfigPath);

        // 守护在跑时必须让它自己换令牌：只改磁盘文件的话，旧令牌在进程里继续有效，插件会一直 401。
        if (IsRunning(store, out _))
        {
            if (!PostJsonCapture(store, "/api/action", JsonSerializer.Serialize(new { action = "rotate-token" }), out var body, out var error))
            {
                Console.WriteLine("重置令牌失败：" + error);
                return 1;
            }

            string? token = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("token", out var value)) token = value.GetString();
            }
            catch
            {
                // 解析失败时仍把原始响应打出来，方便排查
            }

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                ok = token is not null,
                token,
                api = $"http://127.0.0.1:{store.Current.Port}/api/",
                message = "守护进程已换令牌，旧令牌立即失效；ClassIsland 插件需在设置页重新读取令牌"
            }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return token is null ? 1 : 0;
        }

        var newToken = ConfigStore.NewToken();
        store.Update(c =>
        {
            c.Token = newToken;
            return 0;
        });

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            token = newToken,
            api = $"http://127.0.0.1:{store.Current.Port}/api/",
            message = "已写入 config.json（守护未运行，下次启动生效）；ClassIsland 插件需在设置页重新读取令牌"
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return 0;
    }

    /// <summary>CLI：重新探测 ClassInX 保存界面。当前若正好开着对话框，会把尺寸写进配方。</summary>
    public static int ProbeClassInCli()
    {
        var recipe = UiRecipe.Load(Paths.RecipePath);
        var (screenW, screenH) = WindowScanner.ScreenSize();
        var windows = WindowScanner.Scan();

        var classInWindows = windows
            .Where(w => w.Visible && w.ProcessName.Equals("ClassIn X", StringComparison.OrdinalIgnoreCase))
            .Select(w => new { handle = w.Handle, title = w.Title, className = w.ClassName, width = w.Width, height = w.Height, x = w.X, y = w.Y })
            .ToArray();

        var share = windows.FirstOrDefault(w => w.Visible && w.ProcessName.Equals("ClassIn X", StringComparison.OrdinalIgnoreCase) &&
                                                (w.Title == "Form" || recipe.MatchesShare(w.Width, w.Height)));
        var panel = windows.FirstOrDefault(w => w.Visible && w.ProcessName.Equals("ClassIn X", StringComparison.OrdinalIgnoreCase) &&
                                                 recipe.MatchesPanel(w.Width, w.Height));

        if (share is not null)
        {
            recipe.SaveLocal.ShareWidth = share.Width;
            recipe.SaveLocal.ShareHeight = share.Height;
        }
        if (panel is not null)
        {
            recipe.SaveLocal.PanelWidth = panel.Width;
            recipe.SaveLocal.PanelHeight = panel.Height;
        }
        recipe.ProbedAt = DateTimeOffset.Now;
        recipe.Source = "probe";
        recipe.Save(Paths.RecipePath);

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            screen = new { width = screenW, height = screenH },
            classInRunning = ClassInBoardSaver.IsClassInRunning(),
            saveFolder = ClassInBoardSaver.SaveFolder,
            recipePath = Paths.RecipePath,
            recipe = new
            {
                share = new { recipe.SaveLocal.ShareWidth, recipe.SaveLocal.ShareHeight },
                panel = new { recipe.SaveLocal.PanelWidth, recipe.SaveLocal.PanelHeight },
                probedAt = recipe.ProbedAt
            },
            classInWindows,
            matchedShareDialog = share is not null,
            matchedSavePanel = panel is not null
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        return 0;
    }

    /// <summary>CLI：只读地报告当前板书冲突情境（不弹窗，弹窗由托盘/接口负责）。</summary>
    public static int ConflictCheckCli(string[] args)
    {
        var store = new ConfigStore(Paths.ConfigPath);
        var log = new AppLog(Paths.LogDir);
        var watcher = new ConflictWatcher(log, () => store.Current.Conflict, () => store.Current.Habits,
            () => store.Current.Conflict.ExtraFullscreenProcesses, () => null);
        var situation = watcher.Evaluate();

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            situation = situation.Describe(),
            shouldPrompt = situation.ShouldPrompt,
            classInFloating = situation.ClassInFloating,
            seewoFloating = situation.SeewoFloating,
            classInFullscreen = situation.ClassInFullscreen,
            seewoFullscreen = situation.SeewoFullscreen,
            wpsShow = situation.WpsShow,
            otherFullscreen = situation.OtherFullscreen,
            cooldownMinutes = store.Current.Conflict.CooldownMinutes,
            enabled = store.Current.Conflict.Enabled
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        _ = args;
        return situation.ShouldPrompt ? 0 : 8;
    }

    /// <summary>CLI：只弹一次冲突提示窗，用于现场预览/自检。</summary>
    public static int ConflictPreviewCli(string[] args)
    {
        var timeout = 60;
        var idx = Array.FindIndex(args, a => a.Equals("--timeout", StringComparison.OrdinalIgnoreCase));
        if (idx >= 0 && idx + 1 < args.Length && int.TryParse(args[idx + 1], out var t)) timeout = Math.Clamp(t, 3, 300);

        var result = ConflictDialog.Ask("ClassIn悬浮窗 + 希沃悬浮窗 + WPS放映（预览）", timeout);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            choice = result.Choice.ToString(),
            label = ConflictDialogModel.Label(result.Choice),
            snoozeToday = result.SnoozeToday,
            timeout
        }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    public static int Ensure()
    {
        var store = new ConfigStore(Paths.ConfigPath);
        if (IsRunning(store, out _))
        {
            if (PostAction(store, "ensure", out var message))
            {
                Console.WriteLine($"已在运行：{message}");
                return 0;
            }
        }

        // 主实例在但 /api/state 没响应：60 秒内只允许派生一次，避免 --ensure 自我派生出一串新进程
        if (EnsureCooldownHit())
        {
            Console.WriteLine("60 秒内已尝试启动过守护，跳过本次派生");
            return 0;
        }

        MarkEnsureAttempt();
        StartDaemon();
        if (WaitForState(store, TimeSpan.FromSeconds(20), out _))
        {
            Console.WriteLine("已启动 ClassroomKit.Agent");
            return 0;
        }

        Console.WriteLine("已尝试启动 ClassroomKit.Agent，但 20 秒内接口仍没有响应；请查看日志后重启主程序");
        return 1;
    }

    /// <summary>派生尝试的时间戳文件（60 秒冷却）。</summary>
    private static string EnsureStampPath => Path.Combine(Paths.DataDir, "ensure.last");

    private static readonly TimeSpan EnsureCooldown = TimeSpan.FromSeconds(60);

    /// <summary>本进程刚写过时间戳（Program 先写再调 Ensure），本次调用不该被自己写的记录拦下。</summary>
    private static bool _attemptMarkedHere;

    /// <summary>60 秒冷却是否命中：上次派生尝试还在冷却期内。</summary>
    internal static bool EnsureCooldownHit()
    {
        if (_attemptMarkedHere) return false;

        try
        {
            if (!File.Exists(EnsureStampPath)) return false;
            if (!long.TryParse(File.ReadAllText(EnsureStampPath).Trim(), out var ticks)) return false;

            var age = DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc);
            // 时钟往回跳（age 为负）就当没命中，否则会一直卡在冷却里
            return age >= TimeSpan.Zero && age < EnsureCooldown;
        }
        catch
        {
            return false;   // 读不到冷却文件就当没命中：宁可多试一次，也不能永远不启动
        }
    }

    /// <summary>原子写一次派生尝试时间戳（临时文件 + Move 覆盖），失败忽略。</summary>
    internal static void MarkEnsureAttempt()
    {
        _attemptMarkedHere = true;
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            var tmp = EnsureStampPath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(tmp, DateTime.UtcNow.Ticks.ToString());
            File.Move(tmp, EnsureStampPath, true);
        }
        catch
        {
            // 冷却文件写不进（权限/磁盘）不阻塞启动，最多是冷却失效
        }
    }

    public static int SetPolicy(bool enabled)
    {
        var store = new ConfigStore(Paths.ConfigPath);
        if (IsRunning(store, out _))
        {
            var ok = PostJson(store, "/api/policy", JsonSerializer.Serialize(new { enabled }), out var message);
            Console.WriteLine(ok ? (enabled ? "热点策略：开" : "热点策略：关") : $"失败：{message}");
            return ok ? 0 : 1;
        }

        store.Update(c =>
        {
            c.Hotspot.Enabled = enabled;
            return true;
        });
        Console.WriteLine(enabled ? "热点策略已写为开启（守护未运行，下次启动生效）" : "热点策略已写为关闭");
        return 0;
    }

    public static int InstallTask()
    {
        var (ok, message) = ScheduledTaskInstaller.Install(Paths.ExePath);
        Console.WriteLine(message);
        return ok ? 0 : 1;
    }

    public static int UninstallTask()
    {
        var (ok, message) = ScheduledTaskInstaller.Uninstall();
        Console.WriteLine(message);
        return ok ? 0 : 1;
    }

    /// <summary>
    /// 应急入口：复位的物理无线网卡后再开热点。8821CU 这类老驱动在 soft-AP 下会「假启动」——
    /// 状态机说 On、适配器 Up、IP 也有，但空口不发信标，手机连不上，只有复位网卡能救回来。
    /// </summary>
    public static int RestartWifiCli()
    {
        var store = new ConfigStore(Paths.ConfigPath);
        var log = new AppLog(null);

        // 守护在跑时交给它协商：直接复位会和它的巡检/自我修复互相打架。
        if (IsRunning(store, out _))
        {
            Console.WriteLine("守护正在运行，交给守护协商修复…");
            if (!PostJsonCapture(store, "/api/action", JsonSerializer.Serialize(new { action = "repair-network" }), out var body, out var error))
            {
                Console.WriteLine("修复失败：" + error);
                return 1;
            }
            Console.WriteLine(DescribeRepair(body));
            return 0;
        }

        var choice = new UplinkProbe(log).Resolve(store.Current.Uplink, store.Current.Hotspot.AllowWifiUplink);
        if (choice.Chosen?.IsWifi == true)
        {
            Console.WriteLine("当前上行是 Wi-Fi：复位无线网卡会先断开整机网络，而且这台机器没有第二条上行可以连回来。");
            Console.WriteLine("请改接网线，或在「网络与上行」里把上行改成有线后再试。");
            return 1;
        }

        Console.WriteLine("正在复位无线网卡（约 10–30 秒）…");
        var ok = WlanAdapter.RestartAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (!ok)
        {
            Console.WriteLine("复位失败：需要以管理员身份运行，或这块网卡的驱动不支持 Restart-NetAdapter");
            return 1;
        }

        var tethering = new TetheringService(new UplinkProbe(log), () => store.Current);
        var started = tethering.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine(started
            ? "网卡已复位，热点已重新开启（等 10–30 秒再让手机连）"
            : "网卡已复位，但重开热点失败：" + (tethering.LastError ?? "未知原因"));
        return started ? 0 : 1;
    }

    public static int FixPeersCli(string[] args)
    {
        var force = args.Any(a => a.Equals("--force", StringComparison.OrdinalIgnoreCase));
        var connected = 0;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--connected", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out var parsed)) connected = parsed;
        }
        var (ok, message) = FixPeersCore(null, force: force, connectedClients: connected);
        Console.WriteLine(message);
        return ok ? 0 : 1;
    }

    private const int PeersRequestCooldownMs = 30 * 1000;
    private static long _lastPeersRequestTicks;

    /// <summary>
    /// HTTP 与桌面面板共用的入口：已提权就直接执行；没提权就请求一次 UAC 后立即返回，绝不等待。
    /// ok 只表示「已请求授权」或「已经改好」，不代表 UAC 一定被确认；
    /// throttled 表示被 30 秒冷却挡下，HTTP 层应回 429 而不是 500。
    /// </summary>
    public static (bool Ok, string Message, bool Throttled) RequestFixPeers(AppLog? log, bool force, int connectedClients)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastPeersRequestTicks);
        if (last != 0 && now - last < PeersRequestCooldownMs)
            return (false, CooldownMessage(), true);

        // 先占位再动作：RunElevatedDetached 会一直挂到用户点完 UAC，
        // 这期间如果只是「读 last、判断、再写」，并发请求会同时通过，照样弹出两个框。
        var claimed = now == 0 ? 1 : now;
        Interlocked.Exchange(ref _lastPeersRequestTicks, claimed);

        if (AdminElevation.IsElevated())
        {
            var (ok, message) = FixPeersCore(log, allowPrompt: false, force: force, connectedClients: connectedClients);
            if (!ok) Interlocked.CompareExchange(ref _lastPeersRequestTicks, last, claimed);
            return (ok, message, false);
        }

        var arguments = "--fix-peers" + (force ? " --force" : "") + $" --connected {connectedClients}";
        var (started, startMessage) = AdminElevation.RunElevatedDetached(arguments);
        if (!started)
        {
            // 授权窗口根本没起来，等于没请求过，允许立刻重试。
            Interlocked.CompareExchange(ref _lastPeersRequestTicks, last, claimed);
            log?.Warn("请求设备数上限授权失败：" + startMessage);
            return (false, startMessage, false);
        }

        log?.Info("已请求管理员授权以修改设备数上限，等待桌面确认");
        // ok 只代表“UAC 已经弹出”，把这句话写进返回体，免得面板读成“已经改好”
        return (true, "已请求管理员授权：请到这台电脑的桌面上点「是」；确认后设备上限才会生效", false);
    }

    private static string CooldownMessage() =>
        $"刚刚已经请求过一次管理员授权，请等 {PeersRequestCooldownMs / 1000} 秒后再试";

    /// <summary>
    /// 写 WifiMaxPeers 并重启 icssvc；没提权就拉起自己一次（会弹 UAC）。
    /// allowPrompt=false 用于 HTTP API 这类「用户可能不在电脑前」的入口：
    /// UAC 的同意界面会接管整台机器的键鼠，没人点就会一直挂着，绝不能在后台线程上等。
    /// connectedClients 是当前在线设备数：重启 icssvc 会把它们全部断开，
    /// 所以有设备（或数量未知，传 -1）时必须由调用方先确认并传 force=true。
    /// </summary>
    public static (bool Ok, string Message) FixPeersCore(AppLog? log, bool allowPrompt = true, bool force = false, int connectedClients = 0)
    {
        var store = new ConfigStore(Paths.ConfigPath);
        var peers = Math.Clamp(store.Current.Hotspot.RegistryPeers, 9, 64);

        if (!AdminElevation.IsElevated())
        {
            try
            {
                File.Delete(ResultPath);
            }
            catch
            {
                // 忽略
            }

            if (!allowPrompt)
            {
                return (false, "需要管理员权限：请到这台电脑上点一次「突破设备数限制」并确认授权");
            }

            var code = AdminElevation.RunElevatedAndWait("--fix-peers");
            var reported = ReadResult();
            if (reported is not null) return (code == 0, reported);
            return (code == 0, code == 0 ? "已提权执行" : $"提权执行失败（退出码 {code}）");
        }

        var ok = PeerLimit.Write(peers, out var message);
        if (ok)
        {
            if (connectedClients != 0 && !force)
            {
                var count = connectedClients > 0 ? $"{connectedClients} 台设备" : "在线设备数未知";
                message += $"；当前有{count}，为避免把全班踢下线，没有重启热点服务；新上限会在下次热点重开时生效";
            }
            else
            {
                PeerLimit.RestartIcs(log);
                message += "；已重启 icssvc，重新开热点后生效";
            }
        }

        WriteResult(message);
        log?.Info($"修复设备上限：{message}");
        return (ok, message);
    }

    /// <summary>CLI：SYSTEM 护航任务的一次执行（--service-tick），处理 hosts 写入与静默安装请求。</summary>
    public static int ServiceTickCli() => Service.ServiceTick.Run();

    public static int HostsStatusCli()
    {
        var store = new ConfigStore(Paths.ConfigPath);
        var log = new AppLog(Paths.LogDir);
        var hosts = new Hosts.HostsService(log, () => store.Current);
        Console.WriteLine(JsonSerializer.Serialize(hosts.StatusDto(), new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    /// <summary>CLI：刷新 hosts 加速记录（默认强制刷新；--check 只在直连 GitHub 不通时才动）。</summary>
    public static int HostsRefreshCli(string[] args)
    {
        var force = !args.Any(a => a.Equals("--check", StringComparison.OrdinalIgnoreCase));
        var (ok, message) = RunHosts((h, ct) => h.RefreshAsync(force, ct));
        Console.WriteLine(message);
        return ok ? 0 : 1;
    }

    public static int HostsRestoreCli()
    {
        var store = new ConfigStore(Paths.ConfigPath);
        var log = new AppLog(Paths.LogDir);
        var hosts = new Hosts.HostsService(log, () => store.Current);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var (ok, message, pending) = hosts.RestoreAsync(cts.Token).GetAwaiter().GetResult();
        Console.WriteLine(pending ? message + "（还原请求已排队，尚未完成）" : message);
        return ok ? 0 : 1;
    }

    private static (bool Ok, string Message) RunHosts(
        Func<Hosts.HostsService, CancellationToken, Task<(bool Ok, string Message)>> action)
    {
        var store = new ConfigStore(Paths.ConfigPath);
        var log = new AppLog(Paths.LogDir);
        var hosts = new Hosts.HostsService(log, () => store.Current);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        return action(hosts, cts.Token).GetAwaiter().GetResult();
    }

    /// <summary>CLI：注册 SYSTEM 护航计划任务（每 5 分钟醒一次；hosts 写入与静默升级都由它执行）。</summary>
    public static int InstallServiceTask()
    {
        var (ok, message) = ScheduledTaskInstaller.InstallService(Paths.ExePath);
        Console.WriteLine(message);
        return ok ? 0 : 1;
    }

    public static int UninstallServiceTask()
    {
        var (ok, message) = ScheduledTaskInstaller.UninstallService();
        Console.WriteLine(message);
        return ok ? 0 : 1;
    }

    public static int Panel()
    {
        Console.WriteLine("网页面板已在 0.8.2 移除；ClassroomKit 现在只有桌面端，以及给 ClassIsland 插件用的本地 /api。");
        return 2;
    }

    /// <summary>诊断用：列出所有网卡与最终选中的上行（JSON）。</summary>
    public static int UplinksCli()
    {
        var store = new ConfigStore(Paths.ConfigPath);
        var log = new AppLog(Paths.LogDir);
        var probe = new UplinkProbe(log);
        var choice = probe.Resolve(store.Current.Uplink, store.Current.Hotspot.AllowWifiUplink);

        var json = JsonSerializer.Serialize(new
        {
            mode = string.Equals(store.Current.Uplink.Mode, "auto", StringComparison.OrdinalIgnoreCase) ? "auto" : "fixed",
            allowWifiUplink = store.Current.Hotspot.AllowWifiUplink,
            fallbackToLan = store.Current.Uplink.FallbackToLan,
            source = choice.Source.ToString(),
            reason = choice.Reason,
            describe = choice.Chosen is null ? "未选中" : "已选中（网卡名已脱敏）",
            chosen = choice.Chosen is null ? null : new
            {
                Id = ClassroomKit.Core.Support.SupportBundle.MaskName(choice.Chosen.Id, 4),
                Name = ClassroomKit.Core.Support.SupportBundle.MaskName(choice.Chosen.Name),
                Description = ClassroomKit.Core.Support.SupportBundle.MaskName(choice.Chosen.Description),
                Ipv4 = ClassroomKit.Core.Support.SupportBundle.MaskIp(choice.Chosen.Ipv4),
                choice.Chosen.HasInternet,
                choice.Chosen.HasGateway,
                choice.Chosen.IsWifi
            },
            candidates = choice.Candidates.Select(c => new
            {
                Id = ClassroomKit.Core.Support.SupportBundle.MaskName(c.Id, 4),
                Name = ClassroomKit.Core.Support.SupportBundle.MaskName(c.Name),
                Description = ClassroomKit.Core.Support.SupportBundle.MaskName(c.Description),
                Ipv4 = ClassroomKit.Core.Support.SupportBundle.MaskIp(c.Ipv4),
                c.IsWired,
                c.IsWifi,
                c.HasGateway,
                c.HasInternet,
                c.IsTethering,
                c.Metric,
                c.SpeedMbps,
                c.Usable
            })
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        Console.WriteLine(json);
        return choice.Chosen is null ? 3 : 0;
    }

    /// <summary>命令行卸载：默认保留配置日志，加 --purge-data 一起删。</summary>
    public static int Uninstall(string[] args)
    {
        var keepData = !args.Any(a => a.Equals("--purge-data", StringComparison.OrdinalIgnoreCase));
        var plan = SelfUninstaller.BuildPlan(keepData);
        Console.WriteLine($"安装方式：{plan.Mode}");
        Console.WriteLine(plan.Describe());

        var (ok, message) = SelfUninstaller.Start(keepData);
        Console.WriteLine(message);
        if (ok) Console.WriteLine("本进程即将退出，卸载在后台继续（会弹一次管理员授权）。");
        return ok ? 0 : 1;
    }

    public static int ProbeCli()
    {
        var json = Probe.Probe.Collect();
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            File.WriteAllText(Path.Combine(Paths.DataDir, "probe.json"), json);
        }
        catch
        {
            // 写不进 ProgramData 也不影响输出
        }

        Console.WriteLine(json);
        return 0;
    }

    private static string ResultPath => Path.Combine(Paths.DataDir, "last-fix.txt");

    private static void WriteResult(string message)
    {
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            File.WriteAllText(ResultPath, message);
        }
        catch
        {
            // 忽略
        }
    }

    private static string? ReadResult()
    {
        try
        {
            return File.Exists(ResultPath) ? File.ReadAllText(ResultPath).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static void StartDaemon()
    {
        try
        {
            var psi = new ProcessStartInfo(Paths.ExePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Paths.ExeDir
            };
            Process.Start(psi)?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 740)
        {
            // 0.8.2 清单改成 highestAvailable：标准账户直接 CreateProcess 会被 740 拒绝，改走 ShellExecute。
            Process.Start(new ProcessStartInfo(Paths.ExePath)
            {
                UseShellExecute = true,
                WorkingDirectory = Paths.ExeDir
            })?.Dispose();
        }
    }

    private static bool IsRunning(ConfigStore store, out string? stateJson)
    {
        stateJson = TryGetState(store.Current.Port, store.Current.Token);
        return stateJson is not null;
    }

    private static string? TryGetState(int port, string token)
    {
        try
        {
            // 4 秒：/api/state 在机器卡顿时可能 2 秒才回，超时太短会被当成没启动而反复派生
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state");
            request.Headers.Add("X-Token", token);
            using var response = client.Send(request);
            if (!response.IsSuccessStatusCode) return null;
            using var reader = new StreamReader(response.Content.ReadAsStream());
            return reader.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>等主实例的 /api/state 真正可读；超时返回 false。</summary>
    private static bool WaitForState(ConfigStore store, TimeSpan timeout, out string? stateJson)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            stateJson = TryGetState(store.Current.Port, store.Current.Token);
            if (stateJson is not null) return true;
            Thread.Sleep(500);
        }

        stateJson = null;
        return false;
    }

    /// <summary>POST 并保留响应正文（换令牌/修复这类接口要把结果原样打给用户）。</summary>
    private static bool PostJsonCapture(ConfigStore store, string path, string json, out string body, out string message)
    {
        body = "";
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{store.Current.Port}{path}");
            request.Headers.Add("X-Token", store.Current.Token);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = client.Send(request);
            using var reader = new StreamReader(response.Content.ReadAsStream());
            body = reader.ReadToEnd();
            message = response.IsSuccessStatusCode ? "ok" : $"HTTP {(int)response.StatusCode} {body}";
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return false;
        }
    }

    /// <summary>从 /api/action repair-network 的响应里取出可读结论。</summary>
    private static string DescribeRepair(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var message) && message.GetString() is { } text)
                return text;
        }
        catch
        {
            // 不是 JSON 就原样返回
        }

        return string.IsNullOrWhiteSpace(body) ? "修复请求已发送" : body;
    }

    private static bool PostJson(ConfigStore store, string path, string json, out string message)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{store.Current.Port}{path}");
            request.Headers.Add("X-Token", store.Current.Token);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = client.Send(request);
            message = response.IsSuccessStatusCode ? "ok" : $"HTTP {(int)response.StatusCode}";
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return false;
        }
    }

    private static bool PostAction(ConfigStore store, string action, out string message) =>
        PostJson(store, "/api/action", JsonSerializer.Serialize(new { action }), out message);
}
