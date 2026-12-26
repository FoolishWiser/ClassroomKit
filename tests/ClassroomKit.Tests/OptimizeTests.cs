using ClassroomKit.Core.Config;
using ClassroomKit.Core.ContextMenu;
using ClassroomKit.Core.Lesson;
using ClassroomKit.Core.Model;
using ClassroomKit.Core.Update;
using static ClassroomKit.Tests.Harness;

namespace ClassroomKit.Tests;

internal static class OptimizeTests
{
    public static async Task RunAsync()
    {
        await SettingsSaveRulesTestsAsync();
        await CountdownOverlayTestsAsync();
        await ContextMenuTests.RunAsync();
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "classroomkit-opt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task SettingsSaveRulesTestsAsync()
    {
        await Run("保存规则：命名模板规范化与校验", () =>
        {
            var blank = SettingsSaveRules.NormalizeNameTemplate("  ");
            True(blank.Ok, "空白模板应回落到默认值而不是失败");
            Eq(BoardFileName.DefaultTemplate, blank.Value, "空白模板");
            var trimmed = SettingsSaveRules.NormalizeNameTemplate("  {科目}_{节次}  ");
            True(trimmed.Ok, "正常模板应通过");
            Eq("{科目}_{节次}", trimmed.Value, "模板去除首尾空白");
            var newline = SettingsSaveRules.NormalizeNameTemplate("a\nb");
            False(newline.Ok, "含换行模板应拒绝");
            Contains(newline.Error, "控制字符", "拒绝原因");
            var tooLong = SettingsSaveRules.NormalizeNameTemplate(new string('a', SettingsSaveRules.MaxNameTemplateLength + 1));
            False(tooLong.Ok, "超长模板应拒绝");
            Contains(tooLong.Error, "不能超过", "超长原因");
            True(SettingsSaveRules.NormalizeNameTemplate(new string('a', SettingsSaveRules.MaxNameTemplateLength)).Ok, "上限内模板接受");
        });

        await Run("保存规则：安装时间窗规范化与非法格式拒绝", () =>
        {
            var empty = SettingsSaveRules.NormalizeInstallWindow("  ");
            True(empty.Ok, "留空有效");
            Eq("", empty.Value, "留空表示不限时间");
            var normal = SettingsSaveRules.NormalizeInstallWindow("22:00-06:00");
            True(normal.Ok, "正常时间窗有效");
            Eq("22:00-06:00", normal.Value, "跨午夜时间窗");
            var compact = SettingsSaveRules.NormalizeInstallWindow(" 9:5 ~ 10:30 ");
            True(compact.Ok, "可解析的时间窗应规范化");
            Eq("09:05-10:30", compact.Value, "两位补零并统一分隔符");
            foreach (var bad in new[] { "abc", "22:00", "25:00-06:00", "22:00-06:99", "22:00-06:00-01:00", "-06:00" })
            {
                var r = SettingsSaveRules.NormalizeInstallWindow(bad);
                False(r.Ok, $"非法时间窗应拒绝：{bad}");
            }
            var invalid = SettingsSaveRules.NormalizeInstallWindow("22:00-06:99");
            False(invalid.Ok, "非法时间窗 Ok=false");
            Contains(invalid.Error, "HH:mm-HH:mm", "错误说明格式示例");
            Eq("", invalid.Value, "失败时不返回可落盘的值");
        });

        await Run("保存反馈：成功说明已保存，失败必须带原因", () =>
        {
            Eq("课表与板书设置已保存", SettingsSaveFeedback.Saved("课表与板书设置"));
            Eq("升级设置已保存", SettingsSaveFeedback.Saved("升级设置"));
            Eq("保存失败：磁盘已满", SettingsSaveFeedback.Failed("磁盘已满"));
            Eq("保存失败：未知原因", SettingsSaveFeedback.Failed("  "));
            Eq("保存失败：未知原因", SettingsSaveFeedback.Failed(null));
            True(SettingsSaveFeedback.Failed("文件被占用").StartsWith("保存失败：", StringComparison.Ordinal), "失败前缀");
        });
    }

    private static BoardAutoSaveState State(string phase, int remaining = 0, string key = "k", string message = "") =>
        new(phase, BoardAutoSavePhases.IsActive(phase), remaining, "物理", null, null, message, DateTimeOffset.Now, key);

    private static async Task CountdownOverlayTestsAsync()
    {
        await Run("倒计时映射：仅在 Countdown/Cooldown 显示，其它阶段立即隐藏", () =>
        {
            False(AutoSaveOverlayModel.From(null).Visible, "null 状态不显示");
            foreach (var phase in new[] { BoardAutoSavePhases.Idle, BoardAutoSavePhases.Waiting, BoardAutoSavePhases.Saving, BoardAutoSavePhases.Saved, BoardAutoSavePhases.Failed, BoardAutoSavePhases.Abandoned, "" })
                False(AutoSaveOverlayModel.From(State(phase, 9)).Visible, $"{phase} 不显示弹窗");
            True(AutoSaveOverlayModel.From(State(BoardAutoSavePhases.Countdown, 15)).Visible, "Countdown 显示");
            True(AutoSaveOverlayModel.From(State(BoardAutoSavePhases.Cooldown, 10)).Visible, "Cooldown 显示");
        });

        await Run("倒计时映射：标题/剩余秒/进度正确并限幅", () =>
        {
            var countdown = AutoSaveOverlayModel.From(State(BoardAutoSavePhases.Countdown, 15));
            Eq("即将自动保存板书", countdown.Title, "正常倒计时标题");
            Eq(BoardAutoSaveTracker.CountdownSeconds, countdown.TotalSeconds, "倒计时总秒数");
            Eq(15, countdown.RemainingSeconds, "剩余秒");
            Eq(1d, countdown.Progress, "进度满格");
            False(countdown.IsPreview, "非预览");
            Contains(countdown.Hint, "顺延", "提示说明");
            var half = AutoSaveOverlayModel.From(State(BoardAutoSavePhases.Countdown, 7));
            True(Math.Abs(half.Progress - 7d / 15d) < 1e-9, "进度按剩余时间/总秒数");
            var cooldown = AutoSaveOverlayModel.From(State(BoardAutoSavePhases.Cooldown, 5));
            Eq("检测到操作，稍后重试", cooldown.Title, "冷却标题");
            Eq(BoardAutoSaveTracker.CooldownSeconds, cooldown.TotalSeconds, "冷却总秒数");
            Eq(0.5d, cooldown.Progress, "冷却进度");
            Contains(cooldown.Hint, "重新倒计时", "冷却提示");
            var clampedLow = AutoSaveOverlayModel.From(State(BoardAutoSavePhases.Countdown, -3));
            Eq(0, clampedLow.RemainingSeconds, "负数剩余秒") ; Eq(0d, clampedLow.Progress, "负数进度");
            var clampedHigh = AutoSaveOverlayModel.From(State(BoardAutoSavePhases.Cooldown, 999));
            Eq(BoardAutoSaveTracker.CooldownSeconds, clampedHigh.RemainingSeconds, "超过总数限幅"); Eq(1d, clampedHigh.Progress, "上限进度");
        });

        await Run("倒计时映射：预览与真实倒计时共用弹窗但明确标识预览", () =>
        {
            var preview = AutoSaveOverlayModel.From(State(BoardAutoSavePhases.Countdown, 15, key: "preview"));
            True(preview.Visible && preview.IsPreview, "预览仍显示同一弹窗");
            Contains(preview.Title, "预览", "预览标题");
            Contains(preview.Hint, "不会真的保存", "预览提示不保存");
            var previewCooldown = AutoSaveOverlayModel.From(State(BoardAutoSavePhases.Cooldown, 10, key: "preview"));
            True(previewCooldown.Visible && previewCooldown.IsPreview, "预览冷却也标识预览");
            Contains(previewCooldown.Hint, "不会保存", "预览冷却不保存");
        });

        await Run("倒计时状态机：预览走 Countdown→Cooldown→结束且 Tick 从不启动保存", () =>
        {
            var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.FromHours(8));
            var tracker = new BoardAutoSaveTracker(() => ConfigStore.CreateDefault(), () => now);
            var started = tracker.Preview(now);
            Eq(BoardAutoSavePhases.Countdown, started.Phase, "预览开始");
            Eq("preview", started.Key, "预览 key");
            True(AutoSaveOverlayModel.From(started).Visible, "开始显示");
            var tick7 = tracker.Tick(now.AddSeconds(7), null, null);
            False(tick7.StartSave, "预览中途不保存");
            Eq(8, tick7.State.RemainingSeconds, "剩余 8 秒");
            True(AutoSaveOverlayModel.From(tick7.State).Visible, "中途仍显示");
            var tick15 = tracker.Tick(now.AddSeconds(15), null, null);
            False(tick15.StartSave, "预览结束绝不启动保存");
            Eq(BoardAutoSavePhases.Idle, tick15.State.Phase, "预览结束回 idle");
            False(AutoSaveOverlayModel.From(tick15.State).Visible, "结束后隐藏");
            // 预览期间有输入：进入预览冷却并显示，但不改保存行为。
            tracker.Preview(now.AddSeconds(30));
            var interrupted = tracker.Tick(now.AddSeconds(31), now.AddSeconds(31), null);
            Eq(BoardAutoSavePhases.Cooldown, interrupted.State.Phase, "预览输入打断进入冷却");
            False(interrupted.StartSave, "预览冷却不保存");
            var c = AutoSaveOverlayModel.From(interrupted.State);
            True(c.Visible && c.IsPreview, "冷却仍显示预览");
            var restarted = tracker.Tick(now.AddSeconds(45), null, null);
            False(restarted.StartSave, "预览冷却结束只重新进入预览倒计时，不保存");
            Eq(BoardAutoSavePhases.Countdown, restarted.State.Phase, "预览重新倒计时");
            True(AutoSaveOverlayModel.From(restarted.State).IsPreview, "重新倒计时仍是预览");
            var end = tracker.Tick(now.AddSeconds(60), null, null);
            False(end.StartSave, "预览真正结束也绝不启动保存");
            Eq(BoardAutoSavePhases.Idle, end.State.Phase, "预览结束回 idle");
            False(AutoSaveOverlayModel.From(end.State).Visible, "预览结束隐藏");
        });
    }
}
