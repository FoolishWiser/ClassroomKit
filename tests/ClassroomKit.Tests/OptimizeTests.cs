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
        await ContextMenuTestsAsync();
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

    private sealed class FakeRegistry : IContextMenuRegistry
    {
        private readonly Dictionary<string, Dictionary<string, ContextMenuRegistryValue>> _keys = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ReadDenied { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> WriteDenied { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> DeleteDenied { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void AddKey(string path, params (string Name, string Value)[] values)
        {
            var dict = new Dictionary<string, ContextMenuRegistryValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in values) dict[name] = new("String", value);
            _keys[path] = dict;
        }

        public void Put(string path, string name, ContextMenuRegistryValue value) => _keys[path][name] = value;
        public void RemoveValue(string path, string name) { if (_keys.TryGetValue(path, out var d)) d.Remove(name); }
        public void RemoveKey(string path) => _keys.Remove(path);
        public bool HasKey(string path) => _keys.ContainsKey(path);
        public bool HasValue(string path, string name) => _keys.TryGetValue(path, out var d) && d.ContainsKey(name);
        public ContextMenuRegistryValue? Peek(string path, string name) => _keys.TryGetValue(path, out var d) && d.TryGetValue(name, out var v) ? v : null;
        public int KeyCount => _keys.Count;
        public string SnapshotAll() => string.Join("\n", _keys.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
            .Select(k => k.Key + "|" + string.Join(",", k.Value.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase).Select(v => v.Key + "=" + v.Value.Kind + ":" + v.Value.Text))));

        public IReadOnlyList<string> GetSubKeyNames(string subKeyPath)
        {
            if (ReadDenied.Contains(subKeyPath)) throw new ContextMenuAccessException("拒绝读取（测试假实现）");
            var prefix = subKeyPath + "\\";
            return _keys.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && k.IndexOf('\\', prefix.Length) < 0)
                .Select(k => k[prefix.Length..]).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public bool KeyExists(string subKeyPath) => _keys.ContainsKey(subKeyPath);

        public ContextMenuRegistryValue? GetValue(string subKeyPath, string valueName)
        {
            if (ReadDenied.Contains(subKeyPath)) throw new ContextMenuAccessException("拒绝读取（测试假实现）");
            return _keys.TryGetValue(subKeyPath, out var d) && d.TryGetValue(valueName, out var v) ? v : null;
        }

        public bool SetStringValue(string subKeyPath, string valueName, string value)
        {
            if (WriteDenied.Contains(subKeyPath)) throw new ContextMenuAccessException("拒绝写入（测试假实现）");
            if (!_keys.TryGetValue(subKeyPath, out var d)) return false;
            d[valueName] = new("String", value);
            return true;
        }

        public bool DeleteValue(string subKeyPath, string valueName)
        {
            if (DeleteDenied.Contains(subKeyPath)) throw new ContextMenuAccessException("拒绝删除（测试假实现）");
            if (!_keys.TryGetValue(subKeyPath, out var d) || !d.Remove(valueName)) return false;
            return true;
        }
    }

    private const string FilesRoot = @"Software\Classes\*\shell";
    private const string DirRoot = @"Software\Classes\Directory\shell";
    private const string BgRoot = @"Software\Classes\Directory\Background\shell";

    private static (FakeRegistry Fake, ContextMenuManager Manager) NewMenu()
    {
        var fake = new FakeRegistry();
        fake.AddKey(FilesRoot); fake.AddKey(DirRoot); fake.AddKey(BgRoot);
        var manager = new ContextMenuManager(fake, Path.Combine(TempDir(), "context-menu-ledger.json"));
        return (fake, manager);
    }

    private static async Task ContextMenuTestsAsync()
    {
        await Run("右键菜单范围：只列 HKCU 三个经典动词根，不包含 HKLM/HKCR/shellex/新菜单", () =>
        {
            Eq(3, ContextMenuScopes.All.Count, "范围数量");
            Eq(@"*\shell", ContextMenuScopes.All[0].RegistrySubKey);
            Eq(@"Directory\shell", ContextMenuScopes.All[1].RegistrySubKey);
            Eq(@"Directory\Background\shell", ContextMenuScopes.All[2].RegistrySubKey);
            True(ContextMenuScopes.All.All(s => s.DisplayRoot.StartsWith(@"HKCU\Software\Classes\", StringComparison.Ordinal)), "仅 HKCU\\Software\\Classes");
            True(ContextMenuScopes.All.All(s => !s.RegistrySubKey.Contains("shellex", StringComparison.OrdinalIgnoreCase) && !s.RegistrySubKey.Contains("HKLM", StringComparison.OrdinalIgnoreCase)), "不含 shellex/HKLM");
            var (_, manager) = NewMenu();
            var empty = manager.List();
            Eq(0, empty.Entries.Count, "空根返回空列表");
            Eq(0, empty.Errors.Count, "空根无错误");
        });

        await Run("右键菜单枚举：名称/位置/命令文本只读展示（含默认名与缺失命令）", () =>
        {
            var (fake, manager) = NewMenu();
            var verbA = FilesRoot + @"\OpenWithA";
            fake.AddKey(verbA, ("", "用工具A打开"));
            fake.AddKey(verbA + @"\command", ("", "\"C:\\Tools\\a.exe\" \"%1\""));
            fake.AddKey(FilesRoot + @"\NoDefault");
            var verbC = DirRoot + @"\FolderTool";
            fake.AddKey(verbC, ("", "文件夹工具"));
            fake.AddKey(verbC + @"\command", ("", "foldertool.exe /never-run %1"));
            fake.AddKey(BgRoot + @"\BgTool", ("", "空白处工具"));
            fake.AddKey(BgRoot + @"\BgTool\command", ("", "bgtool.exe"));
            var before = fake.SnapshotAll();
            var result = manager.List();
            Eq(0, result.Errors.Count, "无错误");
            Eq(4, result.Entries.Count, "枚举到 4 项");
            var a = result.Entries.First(e => e.KeyName == "OpenWithA");
            Eq("用工具A打开", a.DisplayName, "默认值作为显示名");
            Eq(@"HKCU\Software\Classes\*\shell\OpenWithA", a.RegistryPath, "位置");
            Eq("所有文件", a.ScopeTitle, "范围标题");
            Contains(a.CommandText, "a.exe", "命令文本只展示");
            True(a.CanHide && !a.CanRestore && !a.IsManagedHidden, "普通条目可隐藏");
            var noDefault = result.Entries.First(e => e.KeyName == "NoDefault");
            Eq("NoDefault", noDefault.DisplayName, "缺失默认值回落键名");
            Contains(noDefault.CommandText, "未找到", "缺失命令有提示");
            Eq(before, fake.SnapshotAll(), "枚举不修改注册表（也不会执行命令）");
        });

        await Run("右键菜单隐藏：只添加 LegacyDisable=1 并先记账，重复隐藏被拒绝", () =>
        {
            var (fake, manager) = NewMenu();
            var verb = FilesRoot + @"\OpenWithA";
            fake.AddKey(verb, ("", "用工具A打开"), ("Icon", "a.exe"));
            fake.AddKey(verb + @"\command", ("", "a.exe %1"));
            var before = fake.SnapshotAll();
            var hidden = manager.Hide("files", "OpenWithA");
            True(hidden.Ok, "隐藏成功：" + hidden.Message);
            Contains(hidden.Message, "LegacyDisable=1", "说明只写该值");
            var v = fake.Peek(verb, "LegacyDisable");
            Eq("String", v?.Kind, "LegacyDisable 为字符串");
            Eq("1", v?.Text, "LegacyDisable=1");
            Eq("a.exe", fake.Peek(verb, "Icon")?.Text, "其它值不动");
            Eq("a.exe %1", fake.Peek(verb + @"\command", "")?.Text, "命令子键不动");
            Eq(before.Split('\n').Length, fake.SnapshotAll().Split('\n').Length, "只多一个值、不新增键");
            Contains(fake.SnapshotAll(), "LegacyDisable=String:1", "新增的只是 LegacyDisable=1");
            var listed = manager.List();
            var entry = listed.Entries.Single();
            True(entry.IsManagedHidden && entry.CanRestore && !entry.CanHide, "列表标为已由本工具隐藏");
            var snapshot = fake.SnapshotAll();
            var again = manager.Hide("files", "OpenWithA");
            False(again.Ok, "同一项重复隐藏应拒绝");
            Eq(snapshot, fake.SnapshotAll(), "重复隐藏不改注册表");
        });

        await Run("右键菜单隐藏：原有 LegacyDisable 视为非本工具管理，不接管也不改写", () =>
        {
            var (fake, manager) = NewMenu();
            var verb = DirRoot + @"\PreHidden";
            fake.AddKey(verb, ("", "其它工具隐藏的项"));
            fake.AddKey(verb + @"\command", ("", "other.exe"));
            fake.Put(verb, "LegacyDisable", new ContextMenuRegistryValue("String", "0"));
            var before = fake.SnapshotAll();
            var list = manager.List();
            var row = list.Entries.Single();
            True(row.IsForeignDisabled && !row.CanHide && !row.CanRestore && !row.IsManagedHidden, "原有值不接管");
            var hide = manager.Hide("directory", "PreHidden");
            False(hide.Ok, "隐藏应拒绝");
            Contains(hide.Message, "不接管", "错误说明");
            Eq(before, fake.SnapshotAll(), "原有 LegacyDisable 值不变");
            var restore = manager.Restore("directory", "PreHidden");
            False(restore.Ok, "无账本记录不能恢复");
            Eq(before, fake.SnapshotAll(), "恢复不删除外部值");
            // DWord 类型同样视为已有外部值
            var verb2 = BgRoot + @"\DwordLegacy";
            fake.AddKey(verb2, ("", "DWord 项"));
            fake.Put(verb2, "LegacyDisable", new ContextMenuRegistryValue("DWord", null));
            False(manager.Hide("background", "DwordLegacy").Ok, "非字符串 LegacyDisable 也不接管");
            Eq("DWord", fake.Peek(verb2, "LegacyDisable")?.Kind, "类型不变");
        });

        await Run("右键菜单隐藏：缺少条目/非法位置或名称报错且不动物册表", () =>
        {
            var (fake, manager) = NewMenu();
            var before = fake.SnapshotAll();
            var missing = manager.Hide("files", "DoesNotExist");
            False(missing.Ok, "不存在应失败");
            Contains(missing.Message, "不存在", "错误说明");
            False(manager.Hide("hklm", "X").Ok, "未知范围应失败");
            False(manager.Hide("files", "a\\b").Ok, "含反斜杠名称应失败");
            False(manager.Hide("files", "..").Ok, "父目录名称应失败");
            Eq(before, fake.SnapshotAll(), "失败不改注册表");
            Eq(0, manager.List().Entries.Count, "未凭空创建任何键");
        });

        await Run("右键菜单恢复：只删除本工具写入的 LegacyDisable，其它值/键保留", () =>
        {
            var (fake, manager) = NewMenu();
            var verb = FilesRoot + @"\OpenWithA";
            fake.AddKey(verb, ("", "用工具A打开"), ("Icon", "a.exe"));
            fake.AddKey(verb + @"\command", ("", "a.exe %1"));
            True(manager.Hide("files", "OpenWithA").Ok, "先隐藏");
            var restored = manager.Restore("files", "OpenWithA");
            True(restored.Ok, "恢复成功：" + restored.Message);
            False(fake.HasValue(verb, "LegacyDisable"), "只删除 LegacyDisable");
            True(fake.HasKey(verb), "不删键");
            Eq("a.exe", fake.Peek(verb, "Icon")?.Text, "其它值保留");
            Eq("a.exe %1", fake.Peek(verb + @"\command", "")?.Text, "命令保留");
            var again = manager.Restore("files", "OpenWithA");
            False(again.Ok, "重复恢复无账本记录应失败");
            var after = manager.List().Entries.Single();
            True(after.CanHide && !after.CanRestore && !after.IsManagedHidden, "恢复后回到正常状态");
        });

        await Run("右键菜单恢复：账本有记录但注册表值被改/被删/变类型时拒绝并报不一致", () =>
        {
            foreach (var mutation in new[] { "change", "delete", "dword" })
            {
                var (fake, manager) = NewMenu();
                var verb = FilesRoot + @"\Verb";
                fake.AddKey(verb, ("", "测试项"));
                True(manager.Hide("files", "Verb").Ok, "隐藏");
                if (mutation == "change") fake.Put(verb, "LegacyDisable", new ContextMenuRegistryValue("String", "0"));
                else if (mutation == "delete") fake.RemoveValue(verb, "LegacyDisable");
                else fake.Put(verb, "LegacyDisable", new ContextMenuRegistryValue("DWord", null));
                var before = fake.SnapshotAll();
                var r = manager.Restore("files", "Verb");
                False(r.Ok, $"状态不一致应拒绝（{mutation}）");
                Contains(r.Message, "不一致", $"错误提示（{mutation}）");
                Eq(before, fake.SnapshotAll(), $"未修改注册表（{mutation}）");
                var list = manager.List();
                True(list.Errors.Count > 0, "刷新时提示账本不一致");
                var row = list.Entries.Single();
                True(row.HasLedgerMismatch && !row.CanRestore && !row.CanHide, "不一致行不可操作");
            }
        });

        await Run("右键菜单恢复：条目已被删除属于账本不一致，不会重建键", () =>
        {
            var (fake, manager) = NewMenu();
            var verb = FilesRoot + @"\Gone";
            fake.AddKey(verb, ("", "会消失的项"));
            True(manager.Hide("files", "Gone").Ok, "隐藏");
            fake.RemoveKey(verb);
            var keysBefore = fake.KeyCount;
            var r = manager.Restore("files", "Gone");
            False(r.Ok, "条目不存在不能恢复");
            Eq(keysBefore, fake.KeyCount, "不重建键");
            var list = manager.List();
            Eq(0, list.Entries.Count, "不列出已删除条目");
            True(list.Errors.Any(e => e.Contains("已不存在", StringComparison.Ordinal)), "账本孤儿给出错误提示");
        });

        await Run("右键菜单权限失败：读取无权限只报错，写入失败回滚账本，删除失败保留账本", () =>
        {
            var (fake, manager) = NewMenu();
            fake.AddKey(FilesRoot + @"\Readable", ("", "可读项"));
            fake.AddKey(DirRoot + @"\Other", ("", "其它根"));
            fake.ReadDenied.Add(FilesRoot);
            var list = manager.List();
            True(list.Errors.Any(e => e.Contains("无法读取", StringComparison.Ordinal)), "读取失败提示");
            Eq(1, list.Entries.Count, "其它根仍能列出");
            Eq("Other", list.Entries[0].KeyName, "列出其它根条目");
            fake.ReadDenied.Clear();
            var victim = DirRoot + @"\WriteNo";
            fake.AddKey(victim, ("", "不可写项"));
            var beforeWrite = fake.SnapshotAll();
            fake.WriteDenied.Add(victim);
            var denyWrite = manager.Hide("directory", "WriteNo");
            False(denyWrite.Ok, "无权限写入失败");
            Contains(denyWrite.Message, "已回滚账本", "写入失败应回滚账本");
            Eq(beforeWrite, fake.SnapshotAll(), "无权限时注册表不变");
            fake.WriteDenied.Clear();
            True(manager.List().Entries.Single(e => e.KeyName == "WriteNo").CanHide, "回滚后无脏账本");
            True(manager.Hide("directory", "WriteNo").Ok, "权限恢复后可隐藏");
            fake.DeleteDenied.Add(victim);
            var denyDelete = manager.Restore("directory", "WriteNo");
            False(denyDelete.Ok, "无权限删除失败");
            Contains(denyDelete.Message, "账本保留", "说明账本保留");
            Eq("1", fake.Peek(victim, "LegacyDisable")?.Text, "LegacyDisable 仍在");
            True(manager.List().Entries.Single(e => e.KeyName == "WriteNo").CanRestore, "账本记录仍在，可重试恢复");
            fake.DeleteDenied.Clear();
            True(manager.Restore("directory", "WriteNo").Ok, "权限恢复后恢复成功");
        });

        await Run("右键菜单账本损坏：报错并只读，不覆盖账本也不接管注册表", () =>
        {
            var fake = new FakeRegistry();
            fake.AddKey(FilesRoot, ("", ""));
            fake.AddKey(FilesRoot + @"\Foreign", ("", "外部项"));
            fake.Put(FilesRoot + @"\Foreign", "LegacyDisable", new ContextMenuRegistryValue("String", "1"));
            var ledgerPath = Path.Combine(TempDir(), "ledger.json");
            File.WriteAllText(ledgerPath, "{ not-json");
            var manager = new ContextMenuManager(fake, ledgerPath);
            var before = fake.SnapshotAll();
            var list = manager.List();
            True(list.Errors.Count > 0, "损坏账本应报错");
            True(list.Entries.All(e => !e.CanHide && !e.CanRestore), "账本不可用时只读");
            True(list.Entries.Single().IsForeignDisabled, "全部 LegacyDisable 继续视为外部");
            var hide = manager.Hide("files", "Foreign");
            False(hide.Ok, "损坏账本时不能隐藏");
            var restore = manager.Restore("files", "Foreign");
            False(restore.Ok, "损坏账本时不能恢复");
            Eq(before, fake.SnapshotAll(), "注册表不变");
            Eq("{ not-json", File.ReadAllText(ledgerPath), "不擅自覆盖损坏账本");
        });

        await Run("右键菜单账本持久化：重新构造管理器仍可识别并恢复", () =>
        {
            var fake = new FakeRegistry();
            fake.AddKey(FilesRoot, ("", ""));
            var verb = FilesRoot + @"\Persisted";
            fake.AddKey(verb, ("", "持久化项"));
            fake.AddKey(verb + @"\command", ("", "persisted.exe"));
            var ledgerPath = Path.Combine(TempDir(), "ledger.json");
            var first = new ContextMenuManager(fake, ledgerPath);
            True(first.Hide("files", "Persisted").Ok, "第一次隐藏");
            True(File.Exists(ledgerPath), "账本落盘");
            var second = new ContextMenuManager(fake, ledgerPath);
            var list = second.List();
            True(list.Entries.Single().IsManagedHidden, "新实例识别本工具隐藏");
            True(second.Restore("files", "Persisted").Ok, "新实例可恢复");
            False(fake.HasValue(verb, "LegacyDisable"), "LegacyDisable 已删除");
            False(second.List().Entries.Single().IsManagedHidden, "恢复后不再隐藏");
        });
    }
}
