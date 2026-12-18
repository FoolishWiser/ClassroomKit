using System.Diagnostics;
using System.Drawing;
using ClassroomKit.Agent.Board;
using ClassroomKit.Agent.Shell;
using ClassroomKit.Agent.Update;
using ClassroomKit.Core.Board;
using ClassroomKit.Core.Hotspot;
using ClassroomKit.Core.Lesson;
using ClassroomKit.Core.Model;
using Forms = System.Windows.Forms;

namespace ClassroomKit.Agent.Tray;

/// <summary>托盘图标：状态灯 + 在线数角标 + 右键菜单。</summary>
public sealed class TrayController : IDisposable
{
    private static readonly Color Green = Color.FromArgb(46, 164, 79);
    private static readonly Color Amber = Color.FromArgb(230, 160, 20);
    private static readonly Color Red = Color.FromArgb(200, 60, 60);
    private static readonly Color Grey = Color.FromArgb(140, 140, 140);

    private readonly AgentRuntime _runtime;
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.Timer _timer;
    private readonly Forms.ToolStripMenuItem _statusItem;
    private readonly Forms.ToolStripMenuItem _feedbackItem;
    private readonly Forms.ToolStripMenuItem _pauseMenu;
    private readonly Forms.ToolStripMenuItem _resumeItem;
    private readonly Forms.ToolStripMenuItem _saveKeepOpen;
    private readonly Forms.ToolStripMenuItem _saveWithoutRename;
    private readonly Forms.ToolStripMenuItem _savePreview;
    private readonly SynchronizationContext? _ui;

    private Icon? _current;
    private string _lastTooltip = "";

    public TrayController(AgentRuntime runtime, Action onExit)
    {
        _runtime = runtime;
        _ui = SynchronizationContext.Current;
        OnExit = onExit;

        _statusItem = new Forms.ToolStripMenuItem("正在启动…") { Enabled = false };
        _feedbackItem = new Forms.ToolStripMenuItem { Enabled = false, Visible = false };
        _resumeItem = new Forms.ToolStripMenuItem("恢复守护", null, (_, _) => ResumeGuard());
        _pauseMenu = new Forms.ToolStripMenuItem("暂停守护…");
        _pauseMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("暂停 30 分钟", null, (_, _) => PauseGuard(TimeSpan.FromMinutes(30))));
        _pauseMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("暂停 1 小时", null, (_, _) => PauseGuard(TimeSpan.FromHours(1))));
        _pauseMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("暂停到今天结束", null, (_, _) =>
        {
            var midnight = DateTime.Today.AddDays(1);
            PauseGuard(midnight - DateTime.Now);
        }));

        var menu = new Forms.ContextMenuStrip();
        _menu = menu;
        // 1) 状态行 + 托盘自有反馈（气球被系统禁用时也能在菜单里看到最近结果）
        menu.Items.Add(_statusItem);
        menu.Items.Add(_feedbackItem);
        menu.Items.Add(new Forms.ToolStripSeparator());

        // 2) 核心操作
        menu.Items.Add(new Forms.ToolStripMenuItem("打开主界面", null, (_, _) => OpenMainWindow()));
        menu.Items.Add(_pauseMenu);
        menu.Items.Add(_resumeItem);

        // 3) 保存板书（沿用原配置控制可见性，「保存并关闭」始终保留）
        var saveMenu = new Forms.ToolStripMenuItem("保存板书");
        saveMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("保存并关闭 ClassInX", null, (_, _) => SaveClassInBoard(true, closeAfter: true)));
        _saveKeepOpen = new Forms.ToolStripMenuItem("保存，保留 ClassInX", null, (_, _) => SaveClassInBoard(true, closeAfter: false));
        _saveWithoutRename = new Forms.ToolStripMenuItem("保存（不按课表改名）", null, (_, _) => SaveClassInBoard(false, closeAfter: false));
        _savePreview = new Forms.ToolStripMenuItem("预览自动保存倒计时", null, (_, _) => PreviewAutoSave());
        saveMenu.DropDownItems.Add(_saveKeepOpen);
        saveMenu.DropDownItems.Add(_saveWithoutRename);
        saveMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
        saveMenu.DropDownItems.Add(_savePreview);
        menu.Items.Add(saveMenu);
        menu.Items.Add(new Forms.ToolStripSeparator());

        // 4) 维护区：自检只打开主界面触发只读扫描，不会从托盘静默提权或改热点/系统
        menu.Items.Add(new Forms.ToolStripMenuItem("自检并修复…", null, (_, _) => OpenDiagnoseAndScan()));
        var moreMenu = new Forms.ToolStripMenuItem("更多");
        moreMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("检查板书软件冲突", null, (_, _) => CheckConflict()));
        moreMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("复制热点密码", null, (_, _) => CopyPassword()));
        menu.Items.Add(new Forms.ToolStripMenuItem("检查更新…", null, (_, _) => CheckForUpdates()));
        menu.Items.Add(new Forms.ToolStripMenuItem("查看日志", null, (_, _) => OpenFolder(Paths.LogDir)));
        menu.Items.Add(moreMenu);
        menu.Items.Add(new Forms.ToolStripSeparator());

        // 5) 危险项与退出
        menu.Items.Add(new Forms.ToolStripMenuItem("强力卸载 ClassInX（BCU）…", null, (_, _) => LaunchBcu()));
        menu.Items.Add(new Forms.ToolStripMenuItem("退出 ClassroomKit", null, (_, _) => RequestExit()));
        // 打开菜单前按当前配置/暂停状态收起不适用动作（「保存并关闭」始终保留）
        menu.Opening += (_, _) => { ApplySaveMenuVisibility(); Update(); };
        ApplySaveMenuVisibility();

        _icon = new Forms.NotifyIcon
        {
            Visible = true,
            ContextMenuStrip = menu,
            Text = "ClassroomKit 正在启动…",
            Icon = TrayIcons.Build(Grey, null)
        };
        // 左右键都弹菜单；双击不再弹出窗口（菜单里点「打开主界面」）
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                try { _menu.Show(Forms.Cursor.Position); } catch { /* 忽略 */ }
            }
        };

        _timer = new Forms.Timer { Interval = 2000 };
        _timer.Tick += (_, _) => Update();
        _timer.Start();
        Update();
    }

    /// <summary>上一次写进菜单标题的文字：没变化就不重复赋值，省掉每 2 秒一次的重绘。</summary>
    private string _lastStatusText = "";
    private string _lastPauseText = "";
    private string _lastResumeText = "";
    private bool _updateWarned;

    public Action OnExit { get; }

    /// <summary>托盘菜单只显示用户启用的保存动作，「保存并关闭」永远在。</summary>
    private void ApplySaveMenuVisibility()
    {
        try
        {
            var tray = _runtime.Config.Current.Tray;
            _saveKeepOpen.Visible = tray.SaveKeepOpen;
            _saveWithoutRename.Visible = tray.SaveWithoutRename;
            _savePreview.Visible = tray.ShowPreviewReminder;
        }
        catch
        {
            // 配置读失败时保持默认菜单，不影响托盘可用
        }
    }

    private void Update()
    {
        try
        {
            var cfg = _runtime.Config.Current.Hotspot;
            var guard = _runtime.Guard;
            var snap = guard.LastSnapshot ?? TetheringSnapshot.Empty;
            // 客户端列表读失败时 ClientsKnown 为 false：此时显示「未知」，不能冒充 0 台。
            var clientsKnown = guard.ClientsKnown;
            var clients = clientsKnown ? snap.ClientCount : -1;
            var clientsText = clientsKnown ? clients.ToString() : "未知";

            var (color, stateText) = ResolveColor(guard, snap, cfg);

            var tooltip = $"{cfg.Ssid}｜在线 {clientsText}/{cfg.TargetClients} 台｜{stateText}";
            if (guard.HealthWarning is { Length: > 0 }) tooltip += $"｜注意：{guard.HealthWarning}";
            if (snap.UplinkName is { Length: > 0 }) tooltip += $"｜上行：{snap.UplinkName}";

            var badge = clients > 0 ? clients.ToString() : null;
            if (tooltip != _lastTooltip || _current is null)
            {
                var next = TrayIcons.Build(color, badge);
                _icon.Icon = next;
                _current?.Dispose();
                _current = next;
                // .NET 8 的 NotifyIcon.Text 上限是 127 个字符（原来按 63 截，健康告警最先被切掉）。
                _icon.Text = tooltip.Length > 127 ? tooltip[..127] : tooltip;
                _lastTooltip = tooltip;
            }

            var statusText = $"{stateText}｜{clientsText}/{cfg.TargetClients} 台｜{(cfg.Enabled ? "策略：开" : "策略：关")}";
            if (!string.Equals(statusText, _lastStatusText, StringComparison.Ordinal))
            {
                _statusItem.Text = statusText;
                _lastStatusText = statusText;
            }

            var paused = _runtime.IsPaused;
            if (_resumeItem.Visible != paused) _resumeItem.Visible = paused;
            if (_pauseMenu.Visible == paused) _pauseMenu.Visible = !paused;
            if (_resumeItem.Enabled != paused) _resumeItem.Enabled = paused;
            if (_pauseMenu.Enabled == paused) _pauseMenu.Enabled = !paused;

            var remainingMin = Math.Max(1, (int)Math.Ceiling(_runtime.PauseRemaining?.TotalMinutes ?? 0));
            var pauseText = paused ? "暂停守护（暂停中）" : "暂停守护…";
            if (!string.Equals(pauseText, _lastPauseText, StringComparison.Ordinal))
            {
                _pauseMenu.Text = pauseText;
                _lastPauseText = pauseText;
            }
            var resumeText = paused ? $"恢复守护（已暂停，还剩 {remainingMin} 分钟）" : "恢复守护";
            if (!string.Equals(resumeText, _lastResumeText, StringComparison.Ordinal))
            {
                _resumeItem.Text = resumeText;
                _lastResumeText = resumeText;
            }
        }
        catch (Exception ex)
        {
            // 托盘刷新失败不影响守护，但现场至少要留一条线索（只记第一次，避免每 2 秒刷屏）。
            if (_updateWarned) return;
            _updateWarned = true;
            try { _runtime.Log.Warn($"托盘状态刷新失败：{ex.Message}"); } catch { }
        }
    }

    private static (Color Color, string Text) ResolveColor(HotspotGuard guard, TetheringSnapshot snap, HotspotConfig cfg)
    {
        if (!cfg.Enabled) return (Grey, "已暂停");
        if (snap.Capability == Capability.Disabled) return (Red, "硬件不支持热点");
        if (guard.HealthWarning is { Length: > 0 } warning) return (Amber, warning);
        if (guard.State == GuardState.Failed && guard.LastError is { Length: > 0 } error) return (Red, "异常：" + error);

        return guard.State switch
        {
            GuardState.On => (Green, snap.ClientCount > 0 ? "热点运行中" : "热点已开（无设备）"),
            GuardState.Starting => (Amber, "正在开启"),
            GuardState.WaitUplink => (Amber, "等待网线/上行"),
            GuardState.BlockedWifiUplink => (Red, "上行是 Wi-Fi（不启动）"),
            GuardState.Backoff => (Amber, "开启失败，重试中"),
            GuardState.Disabled => (Grey, "已暂停"),
            GuardState.Failed => (Red, "异常"),
            _ => (Grey, "启动中")
        };
    }

    private void OpenMainWindow()
    {
        try { Desktop.UiHost.Show(); }
        catch (Exception ex)
        {
            _runtime.Log.Warn($"打开主界面失败：{ex.Message}");
        }
    }

    private void CopyPassword()
    {
        try
        {
            var pass = _runtime.Config.Current.Hotspot.Passphrase;
            Forms.Clipboard.SetText(pass);
            ShowBalloon("已复制热点密码", "热点密码已复制到剪贴板", true);
        }
        catch (Exception ex)
        {
            _runtime.Log.Warn("复制热点密码失败：" + ex.Message);
            ShowBalloon("复制热点密码失败", "剪贴板被别的程序占用或当前桌面不可用", false);
        }
    }

    private void PauseGuard(TimeSpan duration)
    {
        _runtime.PauseFor(duration);
        SetFeedback("已暂停守护", "暂停期间不会自动修复热点；到点自动恢复，也可点「恢复守护」", true);
        Update();
    }

    private void ResumeGuard()
    {
        _runtime.ClearPause();
        SetFeedback("已恢复守护", "守护已恢复，按原策略继续巡检", true);
        Update();
    }

    /// <summary>托盘「自检并修复…」：只打开主界面的自检页并启动现有只读自检；不静默提权或改系统。</summary>
    private void OpenDiagnoseAndScan()
    {
        void Run()
        {
            try
            {
                Desktop.UiHost.ShowDiagnose();
                ApplyFeedback("自检并修复", "已打开「自检与日志」并开始只读自检；需要修复的项目由页面提示，按需再点确认", true);
            }
            catch (Exception ex)
            {
                _runtime.Log.Warn("无法打开自检页：" + ex.Message);
                ApplyFeedback("自检未启动", ex.Message, false);
                try { _icon.ShowBalloonTip(3000, "无法打开自检", ex.Message, Forms.ToolTipIcon.Warning); } catch { }
            }
        }
        if (_ui is not null) _ui.Post(_ => Run(), null);
        else Run();
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>托盘菜单：保存 ClassInX 板书（后台线程跑，避免卡住托盘）。</summary>
    private void SaveClassInBoard(bool nameWithLesson, bool closeAfter)
    {
        _runtime.Log.Info($"托盘触发：保存 ClassInX 板书（按课表改名={nameWithLesson}，保存后关闭={closeAfter}）");

        // 注意：保存过程中不能再弹托盘气泡。气泡固定在屏幕右下角，正好压在
        // ClassInX「保存至本地」面板的勾选框和「保存」按钮上（学校一体机 150% 缩放时
        // 面板更低更靠下），会被系统当成最顶层窗口，点击全落在气泡上。
        // 所以只在结束时给一次结果提示；如果超过 8 秒还没完（ClassInX 冷启动要拉起），
        // 再补一条“仍在保存”，那时面板通常已经点完了。
        var finished = 0;
        _ = Task.Run(async () =>
        {
            await Task.Delay(8000).ConfigureAwait(false);
            if (Volatile.Read(ref finished) == 0)
                ShowBalloon("仍在保存板书", "ClassInX 启动或保存较慢，请再等一会儿…", true);
        });

        _ = Task.Run(() =>
        {
            BoardSaveResult result;
            try
            {
                var saved = _runtime.SaveBoardNamed(closeAfter, nameWithLesson);
                result = new BoardSaveResult(saved.Ok, saved.Message, 0, Array.Empty<string>(), Array.Empty<BoardSaveStep>());
            }
            catch (Exception ex)
            {
                _runtime.Log.Error($"保存板书异常：{ex.Message}");
                result = new BoardSaveResult(false, "保存板书异常：" + ex.Message, 0, Array.Empty<string>(), Array.Empty<BoardSaveStep>());
            }

            Interlocked.Exchange(ref finished, 1);
            _runtime.Log.Info(result.Ok ? $"板书保存成功：{result.Message}" : $"板书保存失败：{result.Message}");
            ShowBalloon(result.Ok ? "板书已保存" : "保存板书失败", result.Message, result.Ok);
        });
    }

    /// <summary>托盘菜单：只预览自动保存倒计时，不执行任何保存动作。</summary>
    public void PreviewAutoSave()
    {
        var (ok, message) = _runtime.AutoSaveAction("preview");
        _runtime.Log.Info("预览自动保存倒计时：" + message);
        ShowBalloon("预览自动保存倒计时", message, ok);
    }

    /// <summary>托盘菜单：手动检查一次板书冲突（忽略冷却）。</summary>
    private void CheckConflict()
    {
        var (_, message) = _runtime.ConflictWatcher.CheckNow(force: true);
        _runtime.Log.Info($"手动检查板书冲突：{message}");
        if (message != "已触发") ShowBalloon("板书冲突检查", message, false);
    }

    /// <summary>面板上的「预览提示窗」：只显示，不执行任何关闭动作。</summary>
    public void ShowConflictPreview()
    {
        void Run()
        {
            try
            {
                var result = ConflictDialog.Ask("ClassIn悬浮窗 + 希沃悬浮窗 + WPS放映（预览，不会关闭任何软件）", 30);
                var snooze = result.SnoozeToday ? "，勾了今天不再提醒" : "";
                _runtime.Log.Info($"冲突提示窗预览结束，选择：{ConflictDialogModel.Label(result.Choice)}{snooze}（预览不执行动作）");
            }
            catch (Exception ex)
            {
                // 完整堆栈入日志（预览失败时界面本来就没反应，只有日志能定位）；
                // 同时弹气泡，避免用户点了「预览」却什么都看不到。
                _runtime.Log.Warn($"预览冲突窗失败：{ex.ToString()}");
                ShowBalloon("预览冲突窗失败", ex.Message, false);
            }
        }

        if (_ui is not null) _ui.Post(_ => Run(), null);
        else Run();
    }

    /// <summary>由冲突监控回调：切到 UI 线程弹窗，并把选择结果落成动作。</summary>
    public void ShowConflictDialog(BoardSituation situation)
    {
        void Run()
        {
            ConflictDialogResult result;
            try
            {
                // 弹窗必须在 UI 线程：这里是 Form.ShowDialog，不能挪走
                result = ConflictDialog.Ask(situation.Describe());
            }
            catch (Exception ex)
            {
                _runtime.Log.Warn($"板书冲突弹窗失败：{ex.ToString()}");
                return;
            }

            if (result.SnoozeToday) _runtime.ConflictWatcher.SetSnoozeToday(true);

            // ApplyChoice 会同步发 WM_CLOSE 再等最多 5 秒、然后 Kill 进程；
            // 放在 UI 线程上做会把整个界面（含托盘、主窗口）冻住 5 秒以上，
            // 所以结果在 UI 线程拿到，关闭动作丢到线程池。
            _ = Task.Run(() =>
            {
                try
                {
                    _runtime.ConflictWatcher.ApplyChoice(result.Choice);
                }
                catch (Exception ex)
                {
                    _runtime.Log.Warn($"执行板书冲突选择失败：{ex.ToString()}");
                }
            });
        }

        if (_ui is not null) _ui.Post(_ => Run(), null);
        else Run();
    }

    private void ApplyFeedback(string title, string text, bool ok)
    {
        try
        {
            var clean = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (clean.Length > 64) clean = clean[..64] + "…";
            _feedbackItem.Text = $"{(ok ? "提示" : "注意")}：{title}｜{clean}";
            _feedbackItem.Visible = true;
        }
        catch { }
    }

    /// <summary>托盘自有反馈：写进菜单顶部提示行；同时在系统允许时尝试一次气球。</summary>
    private void SetFeedback(string title, string text, bool ok)
    {
        if (_ui is not null && SynchronizationContext.Current != _ui)
        {
            _ui.Post(_ => ApplyFeedback(title, text, ok), null);
            return;
        }
        ApplyFeedback(title, text, ok);
    }

    private void ShowBalloon(string title, string text, bool ok)
    {
        void Show()
        {
            ApplyFeedback(title, text, ok);
            try
            {
                _icon.ShowBalloonTip(3000, title, text, ok ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
            }
            catch
            {
                // 气泡被系统策略禁用时忽略；菜单顶部提示行仍保留结果
            }
        }

        if (_ui is not null) _ui.Post(_ => Show(), null);
        else Show();
    }

    /// <summary>托盘「检查更新」：检查 → 询问 → 下载 → 提权安装。全程用气泡反馈，避免“点了没反应”。</summary>
    private void CheckForUpdates()
    {
        ShowBalloon("检查更新", "正在向 GitHub 查询新版本…", true);

        _ = Task.Run(async () =>
        {
            try
            {
                var status = await _runtime.Update.CheckAsync(force: true).ConfigureAwait(false);

                if (status.Phase == UpdatePhase.Failed)
                {
                    ShowBalloon("检查更新失败", status.Error ?? "未知原因", false);
                    return;
                }

                if (!status.HasUpdate)
                {
                    ShowBalloon("已是最新版本", $"当前 v{status.Current}，不用升级", true);
                    return;
                }

                var notes = (status.Notes ?? "").Trim();
                if (notes.Length > 600) notes = notes[..600] + "…";
                var text = $"发现新版本 v{status.Latest}（当前 v{status.Current}）。\n\n{notes}\n\n" +
                           "现在下载并升级吗？升级时会弹一次管理员授权，程序会短暂退出再自动启动。";
                if (AskYesNo("ClassroomKit 升级", text) != true) return;

                ShowBalloon("正在下载", $"v{status.Latest} 安装包下载中，请稍候…", true);
                var after = await _runtime.Update.DownloadAsync().ConfigureAwait(false);
                if (after.Phase != UpdatePhase.Ready)
                {
                    ShowBalloon("升级失败", after.Error ?? after.PhaseText, false);
                    return;
                }

                var (ok, message) = _runtime.Update.Install();
                ShowBalloon(ok ? "开始安装" : "升级未开始", message, ok);
            }
            catch (Exception ex)
            {
                _runtime.Log.Error($"托盘检查更新异常：{ex.Message}");
                ShowBalloon("检查更新失败", ex.Message, false);
            }
        });
    }

    /// <summary>
    /// 在 UI 线程弹一个 Yes/No 确认框并等结果。
    /// 原来用 _ui.Send 同步等：UI 线程当时要是正忙（比如正在关进程），调用方会被无限期卡住。
    /// 这里改成 Post + 最多等 5 秒，等不到就按「不升级」处理。
    /// </summary>
    private bool? AskYesNo(string title, string text)
    {
        if (_ui is null) return AskOnCurrentThread(title, text);

        var answer = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Post(_ => answer.TrySetResult(AskOnCurrentThread(title, text)), null);

        // 最多等 5 秒：UI 线程被别的同步操作占住时，不能把后台更新流程一起拖死
        return answer.Task.Wait(TimeSpan.FromSeconds(5)) ? answer.Task.Result : null;
    }

    /// <summary>实际弹框；没有交互桌面时返回 null（当作“不升级”）。</summary>
    private static bool? AskOnCurrentThread(string title, string text)
    {
        try
        {
            return Forms.MessageBox.Show(text, title, Forms.MessageBoxButtons.YesNo,
                Forms.MessageBoxIcon.Question) == Forms.DialogResult.Yes;
        }
        catch
        {
            // 没有交互桌面时当作“不升级”
            return null;
        }
    }

    private void LaunchBcu()
    {
        var (ok, message) = Bcu.BcuLauncher.Launch(_runtime.Config.Current.Bcu);
        _runtime.Log.Info($"托盘拉起 BCU：{message}");
        if (!ok)
        {
            Forms.MessageBox.Show(message, "强力卸载", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Warning);
        }
    }

    public void RequestExit()
    {
        if (_ui is not null) _ui.Post(_ => OnExit(), null);
        else OnExit();
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        _current?.Dispose();
    }
}
