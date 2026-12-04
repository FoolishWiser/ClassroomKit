using ClassroomKit.Core.Board;
using ClassroomKit.Core.Logging;
using ClassroomKit.Core.Model;

namespace ClassroomKit.Agent.Board;

/// <summary>
/// 每 2 秒扫一次窗口，按「两个悬浮窗共存 + 进入任一全屏」判断是否弹冲突窗。
/// 冷却/去重交给 <see cref="ConflictGuard"/>，UI 交给托盘线程。
/// </summary>
public sealed class ConflictWatcher : IDisposable
{
    private readonly AppLog _log;
    private readonly Func<ConflictConfig> _config;
    private readonly Func<HabitsConfig> _habits;
    private readonly Func<IReadOnlyList<string>> _extraFullscreen;
    private readonly Func<string?> _subject;
    private readonly ConflictGuard _guard = new();
    private readonly Action<bool>? _setSnoozeToday;

    private System.Threading.Timer? _timer;
    private BoardSituation _last = new();
    private int _busy;
    private bool _sampled;
    private string _lastHabitNote = "";

    public ConflictWatcher(AppLog log, Func<ConflictConfig> config, Func<HabitsConfig> habits,
        Func<IReadOnlyList<string>> extraFullscreen, Func<string?> subject,
        Action<bool>? setSnoozeToday = null)
    {
        _log = log;
        _config = config;
        _habits = habits;
        _extraFullscreen = extraFullscreen;
        _subject = subject;
        _setSnoozeToday = setSnoozeToday;
    }

    /// <summary>需要弹窗时在后台线程触发，托盘层负责 Post 到 UI 线程。</summary>
    public Action<BoardSituation>? PromptRequested { get; set; }

    public BoardSituation LastSituation => _last;

    public ConflictGuard Guard => _guard;

    /// <summary>最近一次习惯判定（桌面「高级」页展示用）。</summary>
    public HabitDecision? LastDecision { get; private set; }

    /// <summary>本拍实际执行的习惯动作描述，例如「静默关闭希沃白板」。</summary>
    public string LastHabitAction { get; private set; } = "";

    private const int ActiveIntervalMs = 2000;

    // 软件没开时最多 10 秒一拍：再慢就可能整段漏掉「刚打开就进入全屏」的冲突，
    // 与 README / 部署手册承诺的「2 秒级提示」也对不上。
    private const int IdleIntervalMs = 10000;

    private int _intervalMs = ActiveIntervalMs;

    public void Start(int intervalMs = 2000)
    {
        var interval = Math.Max(500, intervalMs);
        _intervalMs = interval;
        _timer ??= new System.Threading.Timer(_ => Tick(), null, 1500, interval);
    }

    /// <summary>按当前情境调整下一拍的时间：软件在跑 2 秒一拍，没开就退到 10 秒。</summary>
    private void Replan(int intervalMs)
    {
        if (intervalMs == _intervalMs) return;
        _intervalMs = intervalMs;
        try { _timer?.Change(intervalMs, intervalMs); } catch (ObjectDisposedException) { }
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            var cfg = _config();
            _guard.Enabled = cfg.Enabled;

            // 冷却/顺延每次都同步：手动「检查板书软件冲突」走的是 CheckNow，不能拿过期值判断。
            _guard.Cooldown = TimeSpan.FromMinutes(Math.Clamp(cfg.CooldownMinutes, 1, 24 * 60));
            _guard.SnoozeUntil = ConflictSnooze.Parse(cfg.SnoozeDate);

            // 1.2.0：先花几毫秒看进程在不在，再决定要不要枚举窗口。
            // 两个板书软件都没运行时不可能有冲突，这一拍直接跳过 WindowScanner.Scan()；
            // 但仍要把「当前无冲突」写回 _last，否则 /api/board 会一直显示最后一次冲突。
            if (!cfg.Enabled)
            {
                MarkNoConflict();
                Replan(IdleIntervalMs);
                return;
            }

            if (!ProcessProbe.ClassInOrSeewoRunning)
            {
                MarkNoConflict();
                Replan(IdleIntervalMs);
                return;
            }

            Replan(ActiveIntervalMs);

            var previous = _last;
            var firstSample = !_sampled;
            var situation = Evaluate();
            var now = DateTimeOffset.Now;
            var wasActive = previous.ShouldPrompt;
            _last = situation;
            _sampled = true;

            if (situation.ShouldPrompt && !wasActive)
            {
                _log.Info($"检测到板书软件冲突：{situation.Describe()}");
            }

            var decision = SubjectHabitPolicy.Decide(
                _habits?.Invoke(), _subject?.Invoke(), situation, previous, firstSample);
            LastDecision = decision;
            NoteHabit(decision);

            if (decision.Action == HabitAction.CloseCompetitors)
            {
                ApplyHabitClose(decision);
                return;
            }

            if (decision.Action == HabitAction.SuppressPrompt)
            {
                return;
            }

            if (_guard.ShouldPrompt(situation, now))
            {
                _guard.MarkPrompted(now);
                _log.Warn($"弹出板书冲突提示：{situation.Describe()}");
                PromptRequested?.Invoke(situation);
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"冲突检测异常：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary>确认「当前无冲突」（软件没开或策略关闭），供 /api/board 与插件读取。</summary>
    private void MarkNoConflict()
    {
        _last = new BoardSituation();
        _sampled = true;
        LastHabitAction = "";
        _lastHabitNote = "";
    }

    /// <summary>习惯判定只在原因变化时记一条日志，避免每 2 秒刷屏。</summary>
    private void NoteHabit(HabitDecision decision)
    {
        if (decision.Action == HabitAction.Prompt)
        {
            _lastHabitNote = "";
            return;
        }

        var note = decision.Action + "：" + decision.Reason;
        if (string.Equals(note, _lastHabitNote, StringComparison.Ordinal)) return;
        _lastHabitNote = note;
        if (decision.Action == HabitAction.CloseCompetitors)
            _log.Warn(decision.Reason);
        else
            _log.Info(decision.Reason);
    }

    private void ApplyHabitClose(HabitDecision decision)
    {
        var closed = new List<string>();
        foreach (var app in decision.Close)
        {
            switch (app)
            {
                case HabitApp.Seewo:
                {
                    var (ok, msg) = AppCloser.CloseSeewo();
                    closed.Add(msg);
                    if (!ok) _log.Warn(msg);
                    break;
                }
                case HabitApp.ClassIn:
                {
                    var (ok, msg) = AppCloser.CloseClassIn();
                    closed.Add(msg);
                    if (!ok) _log.Warn(msg);
                    break;
                }
                case HabitApp.Wps:
                    // WPS 里有老师没保存的演示文稿，不替老师关。
                    _log.Info("习惯判定想关闭 WPS，但为避免丢未保存内容已跳过");
                    break;
            }
        }

        LastHabitAction = closed.Count > 0 ? string.Join("；", closed) : decision.Reason;
        if (LastHabitAction.Length == 0) LastHabitAction = "静默让路";
    }

    public BoardSituation Evaluate()
    {
        var (screenW, screenH) = WindowScanner.ScreenSize();
        var windows = WindowScanner.Scan();
        return WindowClassifier.Situate(windows, screenW, screenH, _extraFullscreen(), _config().IgnoreProcesses);
    }

    /// <summary>ClassIsland / 面板手动触发：忽略冷却，直接弹（若当前情境成立）。</summary>
    public (bool Ok, string Message) CheckNow(bool force)
    {
        var situation = Evaluate();
        _last = situation;
        if (!situation.ShouldPrompt)
        {
            return (false, $"当前不满足触发条件：{situation.Describe()}");
        }

        if (!force && !_guard.ShouldPrompt(situation, DateTimeOffset.Now))
        {
            return (false, _guard.LastReason);
        }

        if (force)
        {
            _guard.MarkForced(DateTimeOffset.Now);
            _log.Info($"手动触发板书冲突提示：{situation.Describe()}");
            PromptRequested?.Invoke(situation);
            return (true, "已触发");
        }

        _guard.MarkPrompted(DateTimeOffset.Now);
        PromptRequested?.Invoke(situation);
        return (true, "已触发");
    }

    /// <summary>用户在弹窗里勾了「今天不再提醒」（或取消）。由托盘层在关窗后调用。</summary>
    public void SetSnoozeToday(bool snooze)
    {
        _setSnoozeToday?.Invoke(snooze);
        _guard.SnoozeUntil = snooze ? DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime) : null;
        _log.Info(snooze ? "板书冲突提示：今天不再提醒" : "板书冲突提示：恢复提醒");
    }

    public void ApplyChoice(ConflictChoice choice)
    {
        var cfg = _config();
        _log.Info($"板书冲突选择：{choice}");

        switch (choice)
        {
            case ConflictChoice.KeepClassIn:
            {
                var (ok, msg) = AppCloser.CloseSeewo();
                _log.Info($"保留 ClassInX → {msg}");
                if (!ok) _log.Warn(msg);
                break;
            }
            case ConflictChoice.KeepSeewo:
            {
                var (ok, msg) = AppCloser.CloseClassIn();
                _log.Info($"保留希沃白板 → {msg}");
                if (!ok) _log.Warn(msg);
                break;
            }
            case ConflictChoice.KeepNone:
            {
                var (ok1, msg1) = AppCloser.CloseClassIn();
                var (ok2, msg2) = AppCloser.CloseSeewo();
                _log.Info($"都不保留 → {msg1}；{msg2}");
                if (!ok1 || !ok2) _log.Warn($"{msg1}；{msg2}");
                break;
            }
            default:
                _log.Info("都保留，不做处理");
                break;
        }

        _ = cfg; // 配置在 Tick 里已读取，这里只是保持签名一致
    }

    public void Dispose() => _timer?.Dispose();
}
