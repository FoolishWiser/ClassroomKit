namespace ClassroomKit.Core.Lesson;

/// <summary>
/// 课后自动保存倒计时弹窗的纯映射：只在 Countdown / Cooldown 显示，
/// 其它阶段（Waiting / Saving / Saved / Idle / Failed / Abandoned 等）一律隐藏。
/// 弹窗只是状态机的只读显示，不参与保存、取消或输入模拟。
/// </summary>
public sealed record AutoSaveOverlayModel(
    bool Visible,
    string Phase,
    string Title,
    string Hint,
    int RemainingSeconds,
    int TotalSeconds,
    double Progress,
    bool IsPreview)
{
    /// <summary>百分比进度 0–100，方便绘制进度条。</summary>
    public double ProgressPercent => Progress * 100d;

    public static AutoSaveOverlayModel Hidden { get; } =
        new(false, BoardAutoSavePhases.Idle, "", "", 0, 0, 0d, false);

    public static AutoSaveOverlayModel From(BoardAutoSaveState? state)
    {
        if (state is null) return Hidden;
        var phase = state.Phase ?? "";
        if (phase is not (BoardAutoSavePhases.Countdown or BoardAutoSavePhases.Cooldown)) return Hidden;

        var preview = string.Equals(state.Key, "preview", StringComparison.Ordinal);
        var countdown = phase == BoardAutoSavePhases.Countdown;
        var total = countdown ? BoardAutoSaveTracker.CountdownSeconds : BoardAutoSaveTracker.CooldownSeconds;
        var remaining = Math.Clamp(state.RemainingSeconds, 0, total);
        var progress = total <= 0 ? 0d : Math.Clamp(remaining / (double)total, 0d, 1d);

        var title = (preview, countdown) switch
        {
            (true, true) => "自动保存倒计时预览",
            (true, false) => "自动保存预览 · 检测到操作",
            (false, true) => "即将自动保存板书",
            (false, false) => "检测到操作，稍后重试"
        };
        var hint = (preview, countdown) switch
        {
            (true, true) => "预览演示，不会真的保存板书",
            (true, false) => "预览演示：停止操作后继续倒计时，仍不会保存",
            (false, true) => "无键鼠操作时自动保存；有操作会顺延倒计时",
            (false, false) => "已检测到操作，停止操作后重新倒计时"
        };

        return new AutoSaveOverlayModel(true, phase, title, hint, remaining, total, progress, preview);
    }
}
