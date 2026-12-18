using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ClassroomKit.Core.Api;
using ClassroomKit.Core.Board;
using ClassroomKit.Core.Client;
using ClassroomKit.Core.Config;
using ClassroomKit.Core.Hotspot;
using ClassroomKit.Core.Http;
using ClassroomKit.Core.Logging;
using ClassroomKit.Core.Model;
using static ClassroomKit.Tests.Harness;

namespace ClassroomKit.Tests;

internal static class Program
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("ClassroomKit 测试（纯逻辑，不需要 Windows）");

        Console.WriteLine();
        Console.WriteLine("[ConfigStore]");
        await ConfigTestsAsync();

        Console.WriteLine();
        Console.WriteLine("[上行网卡选择]");
        await UplinkTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[板书冲突与配方]");
        await BoardTests.RunAsync();
        await RecipeTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[科目习惯策略]");
        await HabitTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[GitHub 升级]");
        await UpdateTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[HotspotGuard 状态机]");
        await GuardTestsAsync();

        Console.WriteLine();
        Console.WriteLine("[hosts 加速]");
        await HostsTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[教程引导]");
        await OnboardingTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[配置读取]");
        await AgentConfigTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[升级时间窗]");
        await InstallWindowTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[板书冲突提示窗]");
        await ConflictDialogTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[ClassIsland 档案科目]");
        await ProfileSubjectsTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[课表与课后保存]");
        await LessonTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[板书归档与续用]");
        await BoardV104Tests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[板书中心与诊断包]");
        await SupportTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[界面几何与日志增量]");
        await UiTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[关于页与板书完整性]");
        await ReleaseTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[插件包与配置版本]");
        await PluginTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[优化页、右键菜单账本与保存规则]");
        await OptimizeTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[触屏焦点补助与系统屏幕键盘入口]");
        await TouchKeyboardTests.RunAsync();

        Console.WriteLine();
        Console.WriteLine("[HTTP API]");
        await ApiTestsAsync();

        return Report();
    }

    private sealed class Clock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 17, 8, 0, 0, TimeSpan.FromHours(8));
        public void Advance(int seconds) => Now = Now.AddSeconds(seconds);
    }

    private sealed record Fixture(HotspotGuard Guard, FakeTethering Fake, AppConfig Config, Clock Clock);

    private static Fixture NewGuard(TimeSpan? startTimeout = null, TimeSpan? resetDelay = null)
    {
        var fake = new FakeTethering();
        var cfg = ConfigStore.CreateDefault();
        var clock = new Clock();
        var guard = new HotspotGuard(fake, () => cfg, new AppLog(null), () => clock.Now, startTimeout, resetDelay);
        return new Fixture(guard, fake, cfg, clock);
    }

    // ---------------------------------------------------------------- 配置

    private static async Task ConfigTestsAsync()
    {
        await Run("新建配置会落盘并带默认值", () =>
        {
            var path = TempFile("config.json");
            var store = new ConfigStore(path);
            True(File.Exists(path), "config.json 应被创建");
            var cfg = store.Current;
            Eq(32, cfg.Token.Length, "令牌长度");
            True(cfg.Token.All(c => "0123456789abcdef".Contains(c)), "令牌应为小写十六进制");
            Eq(36037, cfg.Port, "默认端口");
            Eq(10, cfg.Hotspot.TargetClients, "默认目标设备数");
            Eq(16, cfg.Hotspot.RegistryPeers, "默认注册表放宽值");
            True(cfg.Hotspot.Enabled, "默认启用热点");
        });

        await Run("令牌在重启后保持不变", () =>
        {
            var path = TempFile("config.json");
            var token = new ConfigStore(path).Current.Token;
            Eq(token, new ConfigStore(path).Current.Token, "重新加载后的令牌");
            Eq(token, ConfigStore.Load(path)!.Token, "静态 Load 的令牌");
        });

        await Run("越界值会被规范化", () =>
        {
            var path = TempFile("config.json");
            File.WriteAllText(path, """
            {
              "port": 80,
              "token": "",
              "hotspot": { "guardIntervalSec": 1, "targetClients": 0 }
            }
            """);
            var cfg = ConfigStore.Load(path)!;
            Eq(36037, cfg.Port, "端口越界应回落 36037");
            Eq(3, cfg.Hotspot.GuardIntervalSec, "巡检间隔下限 3 秒");
            Eq(10, cfg.Hotspot.TargetClients, "目标设备数下限 10");
            Eq(32, cfg.Token.Length, "空令牌应重新生成");
        });

        await Run("巡检上限被钳在基础间隔与 300 秒之间", () =>
        {
            var path = TempFile("config.json");
            File.WriteAllText(path, """
            { "hotspot": { "guardIntervalSec": 15, "guardIntervalMaxSec": 5000 } }
            """);
            var hi = ConfigStore.Load(path)!;
            Eq(300, hi.Hotspot.GuardIntervalMaxSec, "上限 300 秒");

            File.WriteAllText(path, """
            { "hotspot": { "guardIntervalSec": 15, "guardIntervalMaxSec": 5 } }
            """);
            var lo = ConfigStore.Load(path)!;
            Eq(60, lo.Hotspot.GuardIntervalMaxSec, "低于基础间隔时抬到 60");
        });

        await Run("板书保存默认会自动拉起 ClassInX", () =>
        {
            var cfg = ConfigStore.CreateDefault();
            True(cfg.BoardSave.Enabled, "默认启用板书保存");
            True(cfg.BoardSave.CloseAfterSave, "默认保存后关闭 ClassInX");
            True(cfg.BoardSave.LaunchIfNeeded, "默认没开就自动拉起");
            Eq(60, cfg.BoardSave.LaunchTimeoutSec, "默认等板书窗口 60 秒");
            Eq<string?>(null, cfg.BoardSave.ClassInPath, "默认自动查找路径");
        });

        await Run("板书等待超时被钳到 5..600 秒", () =>
        {
            var path = TempFile("config.json");

            File.WriteAllText(path, "{ \"boardSave\": { \"launchTimeoutSec\": 1 } }");
            Eq(60, ConfigStore.Load(path)!.BoardSave.LaunchTimeoutSec, "过小回落到 60 秒");

            File.WriteAllText(path, "{ \"boardSave\": { \"launchTimeoutSec\": 9999 } }");
            Eq(60, ConfigStore.Load(path)!.BoardSave.LaunchTimeoutSec, "过大回落到 60 秒");

            File.WriteAllText(path, "{ \"boardSave\": { \"launchTimeoutSec\": 180, \"classInPath\": \"D:\\\\\\\\Apps\\\\\\\\ClassIn X\\\\\\\\ClassIn X.exe\" } }");
            var cfg = ConfigStore.Load(path)!;
            Eq(180, cfg.BoardSave.LaunchTimeoutSec, "合法值保留");
            Contains(cfg.BoardSave.ClassInPath ?? "", "ClassIn X.exe", "手工路径保留");
        });

        await Run("坏 JSON 不覆盖原文件，先备份再用默认配置", () =>
        {
            var path = TempFile("config.json");
            const string broken = "{ 这不是 JSON";
            File.WriteAllText(path, broken);
            Eq<AppConfig?>(null, ConfigStore.Load(path), "坏 JSON 应返回 null");
            var store = new ConfigStore(path);
            Eq(36037, store.Current.Port, "坏 JSON 应回退默认配置");
            False(store.CreatedNew, "坏配置不是首次运行");
            NotNull(store.LoadError, "应记录读取失败原因");
            NotNull(store.CorruptBackupPath, "应生成 .bad 备份");
            Eq(broken, File.ReadAllText(path), "原文件必须原样保留，等用户决定");
            Eq(broken, File.ReadAllText(store.CorruptBackupPath!), "备份内容应是原始坏文件");
        });

        await Run("Update 修改并写回磁盘", () =>
        {
            var path = TempFile("config.json");
            var store = new ConfigStore(path);
            store.Update(c =>
            {
                c.Hotspot.Ssid = "LAB-9";
                c.Hotspot.TargetClients = 12;
                return 0;
            });
            Eq("LAB-9", ConfigStore.Load(path)!.Hotspot.Ssid, "磁盘上的 SSID");
            Eq(12, ConfigStore.Load(path)!.Hotspot.TargetClients, "磁盘上的目标设备数");
            Contains(File.ReadAllText(path), "\"ssid\"", "写盘使用 camelCase");
        });

        await Run("新装机器用计算机名当热点名、随机 8 位密码", () =>
        {
            var cfg = ConfigStore.CreateDefault();
            Eq(ConfigStore.CurrentSchemaVersion, cfg.SchemaVersion, "新配置直接是新结构");
            True(cfg.Hotspot.Ssid.Length > 0, "热点名不应为空");
            Eq(MachineDefaults.DefaultSsid(), cfg.Hotspot.Ssid, "热点名默认取计算机名");
            Eq(8, cfg.Hotspot.Passphrase.Length, "密码 8 位");
            True(cfg.Hotspot.Passphrase.All(c => "abcdefghijkmnpqrstuvwxyz23456789".Contains(c)), "密码只用易辨认字符");
        });

        await Run("长中文计算机名按 UTF-8 32 字节截断，不切坏汉字", () =>
        {
            var cut = MachineDefaults.TruncateUtf8(new string('教', 20), MachineDefaults.MaxSsidBytes);
            True(System.Text.Encoding.UTF8.GetByteCount(cut) <= 32, "字节数不超 32");
            Eq(10, cut.Length, "32 字节正好放 10 个汉字");
            Eq("", MachineDefaults.TruncateUtf8("教室", 0), "预算为 0 时返回空");
            Eq("教室", MachineDefaults.TruncateUtf8("教室", 6), "刚好放下时不截断");
        });

        await Run("旧默认值只在成对出现时才判定", () =>
        {
            True(MachineDefaults.IsLegacy("CLASSROOM-302", "80258025"), "识别旧默认值");
            False(MachineDefaults.IsLegacy("CLASSROOM-302", "other-pass"), "只认成对出现");
            False(MachineDefaults.IsLegacy("ROOM-1", "80258025"), "自己改过名字就不算旧默认");
        });

        await Run("旧配置迁移：只盖章，不改热点名/密码", () =>
        {
            var path = TempFile("legacy.json");
            File.WriteAllText(path, "{ \"token\": \"abc\", \"hotspot\": { \"ssid\": \"CLASSROOM-302\", \"passphrase\": \"80258025\" } }");
            var store = new ConfigStore(path);
            Eq(ConfigStore.CurrentSchemaVersion, store.Current.SchemaVersion, "迁移后结构版本");
            Eq(0, store.MigratedFrom, "记录迁移来源");
            Eq("CLASSROOM-302", store.Current.Hotspot.Ssid, "旧 SSID 原样保留");
            Eq("80258025", store.Current.Hotspot.Passphrase, "旧密码原样保留");
            Eq("abc", store.Current.Token, "其它字段不动");
            Eq(ConfigStore.CurrentSchemaVersion, ConfigStore.Load(path)!.SchemaVersion, "迁移结果已落盘");
        });

        await Run("v3 → v4：旧的默认安装窗口改成不限，用户自填的窗口保留", () =>
        {
            var legacy = TempFile("v3-legacy.json");
            File.WriteAllText(legacy, "{ \"schemaVersion\": 3, \"update\": { \"installWindow\": \"02:00-05:00\" } }");
            var store = new ConfigStore(legacy);
            Eq(ConfigStore.CurrentSchemaVersion, store.Current.SchemaVersion, "升到最新结构");
            Eq("", store.Current.Update.InstallWindow, "0.3.x 的默认窗口改成不限，开机就能装");
            Eq(true, store.Current.Ui.CloseToTray, "新增的 ui 段补默认值");

            var custom = TempFile("v3-custom.json");
            File.WriteAllText(custom, "{ \"schemaVersion\": 3, \"update\": { \"installWindow\": \"23:00-06:00\" } }");
            Eq("23:00-06:00", new ConfigStore(custom).Current.Update.InstallWindow, "用户自己填的窗口不动");
        });

        await Run("v9 → v10：只补 saveContinuous=false，不动用户已有设置", () =>
        {
            var path = TempFile("v9.json");
            File.WriteAllText(path, "{ \"schemaVersion\": 9, \"lesson\": { \"enabled\": false, \"staleMinutes\": 15 }, \"boardSave\": { \"clearAfterSave\": true } }");
            var store = new ConfigStore(path);
            Eq(10, store.Current.SchemaVersion, "升到结构 10");
            False(store.Current.Lesson.SaveContinuous, "连堂课间默认仍不保存");
            False(store.Current.Lesson.Enabled, "用户关掉的自动保存保持关闭");
            Eq(15, store.Current.Lesson.StaleMinutes, "用户改过的超时保留");
            True(store.Current.BoardSave.ClearAfterSave, "清屏开关保持用户值");
        });

        await Run("v7 → v10：不再强制把四个旧开关改成 false", () =>
        {
            var path = TempFile("v7.json");
            File.WriteAllText(path, "{ \"schemaVersion\": 7, \"boardSave\": { \"clearAfterSave\": true, \"reusePrompt\": true, \"includeLessonInName\": true, \"subjectFolders\": true } }");
            var cfg = new ConfigStore(path).Current;
            True(cfg.BoardSave.ClearAfterSave, "用户开着的清屏不能被迁移关掉");
            True(cfg.BoardSave.ReusePrompt, "续用提示保持");
            True(cfg.BoardSave.IncludeLessonInName, "节次保持");
            True(cfg.BoardSave.SubjectFolders, "科目文件夹保持");
        });

        await Run("已是新结构的配置不会被再次迁移", () =>
        {
            var path = TempFile("config.json");
            var store = new ConfigStore(path);
            store.Update(c => { c.Hotspot.Ssid = "ROOM-1"; return 0; });
            var again = new ConfigStore(path);
            Eq(0, again.MigratedFrom, "无需迁移");
            Eq("ROOM-1", again.Current.Hotspot.Ssid, "SSID 保持用户值");
        });
    }

    // ---------------------------------------------------------------- 状态机

    private static async Task GuardTestsAsync()
    {
        await Run("没有上行时等待，不去开热点", async () =>
        {
            var f = NewGuard();
            f.Fake.UplinkAvailable = false;
            await f.Guard.TickOnceAsync(Ct);
            Eq(GuardState.WaitUplink, f.Guard.State, "状态");
            Eq(0, f.Fake.StartCalls, "启动次数");
        });

        await Run("上行是 Wi-Fi 时拒绝开热点", async () =>
        {
            var f = NewGuard();
            f.Fake.UplinkIsWifi = true;
            await f.Guard.TickOnceAsync(Ct);
            Eq(GuardState.BlockedWifiUplink, f.Guard.State, "状态");
            Eq(0, f.Fake.StartCalls, "启动次数");
        });

        await Run("允许 Wi-Fi 上行后正常开启", async () =>
        {
            var f = NewGuard();
            f.Fake.UplinkIsWifi = true;
            f.Config.Hotspot.AllowWifiUplink = true;
            await f.Guard.TickOnceAsync(Ct);
            Eq(GuardState.On, f.Guard.State, "状态");
            Eq(1, f.Fake.StartCalls, "启动次数");
        });

        await Run("策略关时把已开的热点关掉", async () =>
        {
            var f = NewGuard();
            f.Fake.State = OperationalState.On;
            f.Config.Hotspot.Enabled = false;
            await f.Guard.TickOnceAsync(Ct);
            Eq(GuardState.Disabled, f.Guard.State, "状态");
            Eq(1, f.Fake.StopCalls, "关闭次数");
            Eq(0, f.Fake.StartCalls, "关闭后不应再启动");
            Eq(OperationalState.Off, f.Guard.LastSnapshot!.OperationalState, "关热点后立刻重读的快照");
        });

        await Run("热点已开时重复巡检不重复启动", async () =>
        {
            var f = NewGuard();
            await f.Guard.TickOnceAsync(Ct);
            await f.Guard.TickOnceAsync(Ct);
            await f.Guard.TickOnceAsync(Ct);
            Eq(1, f.Fake.StartCalls, "启动次数");
            Eq(GuardState.On, f.Guard.State, "状态");
            Eq(1, f.Guard.RestartCount, "重启计数");
            NotNull(f.Guard.LastSuccess, "上次成功时间");
        });

        await Run("启动失败后按 60/300 秒退避", async () =>
        {
            var f = NewGuard();
            f.Config.Hotspot.SelfHealEnabled = false;
            f.Fake.StartSucceeds = false;
            await f.Guard.TickOnceAsync(Ct);
            Eq(GuardState.Backoff, f.Guard.State, "首次失败状态");
            Eq(1, f.Fake.StartCalls, "启动次数");
            Contains(f.Guard.LastError ?? "", "开启热点失败", "失败原因");

            f.Clock.Advance(30);
            await f.Guard.TickOnceAsync(Ct);
            Eq(1, f.Fake.StartCalls, "退避期内不应再试");

            f.Clock.Advance(31);
            await f.Guard.TickOnceAsync(Ct);
            Eq(2, f.Fake.StartCalls, "60 秒后应重试");

            f.Clock.Advance(100);
            await f.Guard.TickOnceAsync(Ct);
            Eq(2, f.Fake.StartCalls, "第二次退避 300 秒内不应再试");
        });

        await Run("容量不足时告警，恢复后清除", async () =>
        {
            var f = NewGuard();
            f.Config.Hotspot.TargetClients = 10;
            f.Fake.MaxClients = 8;
            await f.Guard.TickOnceAsync(Ct);
            Contains(f.Guard.CapabilityWarning ?? "", "系统上限 8 台", "告警内容");
            Contains(f.Guard.CapabilityWarning ?? "", "目标 10 台", "告警内容");

            f.Fake.MaxClients = 16;
            await f.Guard.TickOnceAsync(Ct);
            Eq<string?>(null, f.Guard.CapabilityWarning, "上限够了应清除告警");
        });

        await Run("发现无设备自动关已开启时立刻关掉", async () =>
        {
            var f = NewGuard();
            f.Fake.NoConnectionsTimeout = true;
            await f.Guard.TickOnceAsync(Ct);
            Eq(1, f.Fake.TimeoutFixCalls, "修复次数");
            await f.Guard.TickOnceAsync(Ct);
            Eq(1, f.Fake.TimeoutFixCalls, "已修复后不应重复调用");
        });

        await Run("SSID 被改掉会自动改回", async () =>
        {
            var f = NewGuard();
            f.Fake.State = OperationalState.On;
            f.Fake.Ssid = "别人改的名字";
            await f.Guard.TickOnceAsync(Ct);
            Eq(1, f.Fake.ConfigureCalls, "覆盖配置次数");
            Eq(f.Config.Hotspot.Ssid, f.Fake.LastSsid, "改回的 SSID");
            Eq(GuardState.On, f.Guard.State, "状态");
        });

        await Run("读取状态抛异常时进入 Failed", async () =>
        {
            var f = NewGuard();
            f.Fake.ThrowOnSnapshot = true;
            await f.Guard.TickOnceAsync(Ct);
            Eq(GuardState.Failed, f.Guard.State, "状态");
            Contains(f.Guard.LastError ?? "", "网卡被占用", "错误信息");
            Eq(0, f.Fake.StartCalls, "不该尝试启动");
        });

        await Run("启动后要等系统真的 On，不能自己先报开好", async () =>
        {
            var f = NewGuard(TimeSpan.FromMilliseconds(300));
            f.Fake.StartLeavesTransition = true;
            await f.Guard.TickOnceAsync(Ct);
            Eq(1, f.Fake.StartCalls, "启动次数");
            Eq(GuardState.Starting, f.Guard.State, "系统还在切状态，不能报 On");
        });

        await Run("热点开着但长期零收包时告警（疑似假启动）", async () =>
        {
            var f = NewGuard();
            f.Fake.State = OperationalState.On;
            f.Fake.ApReceivedBytes = 0;
            await f.Guard.TickOnceAsync(Ct);
            f.Clock.Advance(120);
            await f.Guard.TickOnceAsync(Ct);
            Eq<string?>(null, f.Guard.HealthWarning, "不到 5 分钟不该告警");
            f.Clock.Advance(200);
            await f.Guard.TickOnceAsync(Ct);
            Contains(f.Guard.HealthWarning ?? "", "假启动", "应收包不动应告警");
            Eq(0, f.Fake.RestartAdapterCalls, "没开自动复位时不许动网卡");
        });

        await Run("收包在涨就不算假启动", async () =>
        {
            var f = NewGuard();
            f.Fake.State = OperationalState.On;
            f.Fake.ApReceivedBytes = 0;
            await f.Guard.TickOnceAsync(Ct);
            f.Fake.ApReceivedBytes = 4096;
            f.Clock.Advance(120);
            await f.Guard.TickOnceAsync(Ct);
            f.Clock.Advance(400);
            f.Fake.ApReceivedBytes = 8192;
            await f.Guard.TickOnceAsync(Ct);
            Eq<string?>(null, f.Guard.HealthWarning, "有收包说明真的在工作");
            Eq(0, f.Fake.RestartAdapterCalls, "不该复位网卡");
        });

        await Run("开了自动复位后假启动会被复位并重开", async () =>
        {
            var f = NewGuard();
            f.Config.Hotspot.RestartAdapterOnIdleNoRx = true;
            f.Fake.State = OperationalState.On;
            f.Fake.ApReceivedBytes = 0;
            await f.Guard.TickOnceAsync(Ct);
            f.Clock.Advance(120);
            await f.Guard.TickOnceAsync(Ct);
            f.Clock.Advance(200);
            await f.Guard.TickOnceAsync(Ct);
            Eq(1, f.Fake.RestartAdapterCalls, "应复位一次网卡");
            Eq(1, f.Fake.StartCalls, "复位后应重开热点");
        });

        await Run("连续启动失败会自动复位网卡并重开", async () =>
        {
            var f = NewGuard(resetDelay: TimeSpan.Zero);
            f.Fake.StartFailuresRemaining = 2;
            await f.Guard.TickOnceAsync(Ct);
            Eq(GuardState.Backoff, f.Guard.State, "第一次失败先退避");
            Eq(1, f.Fake.StartCalls, "第一次启动");
            Eq(0, f.Fake.RestartAdapterCalls, "一次失败不动网卡");

            f.Clock.Advance(61);
            await f.Guard.TickOnceAsync(Ct);
            Eq(1, f.Fake.RestartAdapterCalls, "连续失败应复位网卡");
            Eq(3, f.Fake.StartCalls, "复位后要再重开一次");
            Eq(GuardState.On, f.Guard.State, "修好后应回到 On");
            Eq(1, f.Guard.RepairCount, "修复计数");
            True(f.Guard.LastRepairOk, "最近一次修复成功");
            Contains(f.Guard.LastRepairMessage ?? "", "连续启动失败", "修复原因");
        });

        await Run("最近有设备连过时，假启动会自动复位", async () =>
        {
            var f = NewGuard(resetDelay: TimeSpan.Zero);
            f.Fake.State = OperationalState.On;
            f.Fake.Clients = 1;
            f.Fake.ApReceivedBytes = 100;
            await f.Guard.TickOnceAsync(Ct);
            Eq(0, f.Fake.RestartAdapterCalls, "有客户端时不动网卡");

            f.Fake.Clients = 0;
            f.Clock.Advance(120);
            await f.Guard.TickOnceAsync(Ct);
            f.Clock.Advance(400);
            await f.Guard.TickOnceAsync(Ct);
            Eq(1, f.Fake.RestartAdapterCalls, "最近有设备连过，零收包应自动复位");
            Eq(1, f.Fake.StartCalls, "复位后重开热点");
            Eq<string?>(null, f.Guard.HealthWarning, "修好后清掉假启动告警");
            Contains(f.Guard.LastRepairMessage ?? "", "假启动", "修复原因");
        });

        await Run("关闭自动修复后，假启动只告警不动网卡", async () =>
        {
            var f = NewGuard(resetDelay: TimeSpan.Zero);
            f.Config.Hotspot.SelfHealEnabled = false;
            f.Fake.State = OperationalState.On;
            f.Fake.Clients = 1;
            f.Fake.ApReceivedBytes = 100;
            await f.Guard.TickOnceAsync(Ct);
            f.Fake.Clients = 0;
            f.Clock.Advance(120);
            await f.Guard.TickOnceAsync(Ct);
            f.Clock.Advance(400);
            await f.Guard.TickOnceAsync(Ct);
            Contains(f.Guard.HealthWarning ?? "", "假启动", "仍要提示");
            Eq(0, f.Fake.RestartAdapterCalls, "关闭后不许自动复位");
        });

        await Run("手动检查并修复：网络正常时不动网卡", async () =>
        {
            var f = NewGuard(resetDelay: TimeSpan.Zero);
            f.Fake.State = OperationalState.On;
            var (ok, message) = await f.Guard.RepairNowAsync(Ct);
            True(ok, "网络正常应返回成功");
            Contains(message, "网络看起来正常", "说明不需要修复");
            Eq(0, f.Fake.RestartAdapterCalls, "正常时不动网卡");
        });

        await Run("有设备但上行没有外网：等 2 分钟再自动复位", async () =>
        {
            var f = NewGuard(resetDelay: TimeSpan.Zero);
            f.Fake.State = OperationalState.On;
            f.Fake.Clients = 1;
            f.Fake.UplinkHasInternet = false;
            f.Fake.UplinkIsWifi = true;
            f.Config.Hotspot.AllowWifiUplink = true;
            await f.Guard.TickOnceAsync(Ct);
            Eq(0, f.Fake.RestartAdapterCalls, "刚发现没外网先观察");

            f.Clock.Advance(60);
            await f.Guard.TickOnceAsync(Ct);
            Eq(0, f.Fake.RestartAdapterCalls, "不足 2 分钟不动");

            f.Clock.Advance(61);
            await f.Guard.TickOnceAsync(Ct);
            Eq(0, f.Fake.RestartAdapterCalls, "上行是 Wi-Fi 时绝不能复位网卡（会断整机网络）");
            Eq(1, f.Fake.StartCalls, "只重开热点");
            Eq(1, f.Guard.RepairCount, "修复计数");
            Contains(f.Guard.LastRepairMessage ?? "", "上行没有外网", "修复原因");
            Contains(f.Guard.LastRepairMessage ?? "", "未复位网卡", "说明为什么没复位");
        });

        await Run("有线上行没有外网：只告警，不复位无线网卡", async () =>
        {
            var f = NewGuard(resetDelay: TimeSpan.Zero);
            f.Fake.State = OperationalState.On;
            f.Fake.Clients = 1;
            f.Fake.UplinkHasInternet = false;
            f.Fake.UplinkIsWifi = false;
            await f.Guard.TickOnceAsync(Ct);
            f.Clock.Advance(180);
            await f.Guard.TickOnceAsync(Ct);
            Eq(0, f.Fake.RestartAdapterCalls, "有线问题复位无线网卡没用");
            Eq(0, f.Guard.RepairCount, "不应记为修复");
        });

        await Run("设备断开后重新连上，宽限从零开始算", async () =>
        {
            var f = NewGuard(resetDelay: TimeSpan.Zero);
            f.Fake.State = OperationalState.On;
            f.Fake.Clients = 1;
            f.Fake.UplinkHasInternet = false;
            f.Fake.UplinkIsWifi = true;
            f.Config.Hotspot.AllowWifiUplink = true;
            await f.Guard.TickOnceAsync(Ct);

            f.Fake.Clients = 0;
            f.Clock.Advance(300);
            await f.Guard.TickOnceAsync(Ct);

            f.Fake.Clients = 1;
            await f.Guard.TickOnceAsync(Ct);
            Eq(0, f.Fake.RestartAdapterCalls, "刚重连不能立刻复位");

            f.Clock.Advance(121);
            await f.Guard.TickOnceAsync(Ct);
            Eq(0, f.Fake.RestartAdapterCalls, "上行是 Wi-Fi 时只重开热点，不复位网卡");
            Eq(1, f.Fake.StartCalls, "重新计时满 2 分钟再重开热点");
        });
    }

    // ---------------------------------------------------------------- HTTP

    private static async Task ApiTestsAsync()
    {
        await Run("HTTP 端到端（MiniHttp + ApiServer）", async () =>
        {
            var dir = TempDir();
            var store = new ConfigStore(Path.Combine(dir, "config.json"));
            var log = new AppLog(null);
            log.Info("测试日志一");
            log.Info("测试日志二");
            var token = store.Current.Token;

            var api = new ApiServer(store, log, "0.1.0-test");
            string? policy = null;
            ApiServer.UserSettings? settings = null;
            api.ApplyPolicy = enabled => policy = enabled ? "on" : "off";
            api.ApplySettings = s => settings = s;

            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            await using var server = new MiniHttpServer(port, api.HandleAsync, log);
            server.Start();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            http.DefaultRequestHeaders.Add("X-Token", token);

            var health = await http.GetAsync("/api/health");
            Eq(200, (int)health.StatusCode, "健康检查状态码");
            Contains(await health.Content.ReadAsStringAsync(), "0.1.0-test", "健康检查版本号");

            Eq(404, (int)(await http.GetAsync("/")).StatusCode, "网页面板已移除：根路径应 404");
            Eq(404, (int)(await http.GetAsync("/index.html")).StatusCode, "静态首页应 404");

            using (var bare = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") })
                Eq(401, (int)(await bare.GetAsync("/api/state")).StatusCode, "无令牌应 401");
            using (var wrongClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") })
            {
                wrongClient.DefaultRequestHeaders.Add("X-Token", "wrong");
                Eq(401, (int)(await wrongClient.GetAsync("/api/state")).StatusCode, "错令牌应 401");
                // 1.1.1 起只认请求头：URL 里的令牌不再放行（会进日志和浏览器历史）
                Eq(401, (int)(await wrongClient.GetAsync($"/api/state?t={token}")).StatusCode, "URL 里的令牌应被忽略");
            }

            var state = await http.GetAsync("/api/state");
            var stateJson = await state.Content.ReadAsStringAsync();
            Eq(200, (int)state.StatusCode, "状态码");
            using (var doc = JsonDocument.Parse(stateJson))
            {
                Eq(MachineDefaults.DefaultSsid(), doc.RootElement.GetProperty("hotspot").GetProperty("ssid").GetString(), "SSID 默认取计算机名");
                Eq("Unknown", doc.RootElement.GetProperty("guardState").GetString(), "守护状态");
                var selfHeal = doc.RootElement.GetProperty("selfHeal");
                True(selfHeal.GetProperty("enabled").GetBoolean(), "默认开启自我修复");
                Eq(0, selfHeal.GetProperty("repairCount").GetInt32(), "还没修过");
            }

            var logs = await http.GetAsync("/api/logs?take=5");
            Contains(await logs.Content.ReadAsStringAsync(), "测试日志二", "日志内容");

            using (var stopReq = new HttpRequestMessage(HttpMethod.Post, "/api/action"))
            {
                stopReq.Content = new StringContent("action=stop", Encoding.UTF8, "application/x-www-form-urlencoded");
                var stop = await http.SendAsync(stopReq);
                Eq(200, (int)stop.StatusCode, "表单动作状态码");
                Contains(await stop.Content.ReadAsStringAsync(), "已关闭", "表单动作返回");
                Eq("off", policy, "表单动作应传到守护");
            }

            using (var startReq = new HttpRequestMessage(HttpMethod.Post, "/api/action"))
            {
                 startReq.Content = new StringContent("{\"action\":\"start\"}", Encoding.UTF8, "application/json");
                var start = await http.SendAsync(startReq);
                Eq(200, (int)start.StatusCode, "JSON 动作状态码");
                Eq("on", policy, "JSON 动作应传到守护");
            }

            using (var noService = new HttpRequestMessage(HttpMethod.Post, "/api/action"))
            {
                noService.Content = new StringContent("{\"action\":\"install-service\"}", Encoding.UTF8, "application/json");
                Eq(409, (int)(await http.SendAsync(noService)).StatusCode, "没接线时安装护航返回 409");
            }

            using (var repair = new HttpRequestMessage(HttpMethod.Post, "/api/action"))
            {
                repair.Content = new StringContent("{\"action\":\"repair-network\"}", Encoding.UTF8, "application/json");
                Eq(409, (int)(await http.SendAsync(repair)).StatusCode, "没接线时检查并修复返回 409");
            }

            api.RepairNetwork = _ => Task.FromResult((true, "已复位网卡并重开热点"));
            using (var repair = new HttpRequestMessage(HttpMethod.Post, "/api/action"))
            {
                repair.Content = new StringContent("{\"action\":\"repair-network\"}", Encoding.UTF8, "application/json");
                var reply = await http.SendAsync(repair);
                Eq(200, (int)reply.StatusCode, "检查并修复状态码");
                Contains(await reply.Content.ReadAsStringAsync(), "重开热点", "修复返回文案");
            }

            api.InstallService = () => (true, "护航任务已安装并运行");
            using (var installReq = new HttpRequestMessage(HttpMethod.Post, "/api/action"))
            {
                installReq.Content = new StringContent("{\"action\":\"install-service\"}", Encoding.UTF8, "application/json");
                var install = await http.SendAsync(installReq);
                Eq(200, (int)install.StatusCode, "安装护航动作状态码");
                Contains(await install.Content.ReadAsStringAsync(), "已安装", "安装护航返回文案");
            }

            using (var client = new ClassroomKitClient($"http://127.0.0.1:{port}", token))
            {
                var dto = await client.GetStateAsync();
                Eq("0.1.0-test", dto.Version, "客户端读到版本");
                Eq(MachineDefaults.DefaultSsid(), dto.Hotspot.Ssid, "客户端读到 SSID");
                Eq(ConfigStore.CurrentSchemaVersion, dto.ConfigSchema, "客户端读到结构版本");
                False(dto.LegacyDefaults, "新配置不算旧默认值");

                var reply = await client.PostActionAsync("stop");
                True(reply.Ok, "动作返回 ok");
                Eq("off", policy, "客户端动作传到守护");

                True(await client.PingAsync(), "Ping 通过");

                var rename = await client.PostActionAsync("rename-ssid");
                True(rename.Ok, "改名动作返回 ok");
                Eq(MachineDefaults.DefaultSsid(), rename.Ssid, "默认改成计算机名");
                Eq(MachineDefaults.DefaultSsid(), store.Current.Hotspot.Ssid, "改名落到配置");

                using var bad = new ClassroomKitClient($"http://127.0.0.1:{port}", "wrong");
                var (badState, error) = await bad.TryGetStateAsync();
                Eq<AgentState?>(null, badState, "错令牌拿不到状态");
                Contains(error ?? "", "401", "错令牌错误文案");
                False(await bad.PingAsync(), "错令牌 Ping 失败");
            }

            using (var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/action"))
            {
                badReq.Content = new StringContent("action=no-such-thing", Encoding.UTF8, "application/x-www-form-urlencoded");
                var bad = await http.SendAsync(badReq);
                Eq(400, (int)bad.StatusCode, "未知动作状态码");
                Contains(await bad.Content.ReadAsStringAsync(), "unknown action", "未知动作提示");
            }

            using (var snoozeMissing = new HttpRequestMessage(HttpMethod.Post, "/api/action"))
            {
                snoozeMissing.Content = new StringContent("action=conflict-snooze", Encoding.UTF8, "application/x-www-form-urlencoded");
                var reply = await http.SendAsync(snoozeMissing);
                Eq(400, (int)reply.StatusCode, "conflict-snooze 不传 snooze/clear 应 400");
            }

            using (var snoozeOff = new HttpRequestMessage(HttpMethod.Post, "/api/action"))
            {
                snoozeOff.Content = new StringContent("action=conflict-snooze&snooze=0", Encoding.UTF8, "application/x-www-form-urlencoded");
                var reply = await http.SendAsync(snoozeOff);
                Eq(400, (int)reply.StatusCode, "conflict-snooze 只传 snooze=0 应 400，不明确就别动");
            }

            using (var snoozeReq = new HttpRequestMessage(HttpMethod.Post, "/api/action"))
            {
                snoozeReq.Content = new StringContent("action=conflict-snooze&snooze=1", Encoding.UTF8, "application/x-www-form-urlencoded");
                var reply = await http.SendAsync(snoozeReq);
                Eq(200, (int)reply.StatusCode, "显式 snooze=1 应成功");
                True(ConflictSnooze.IsActive(store.Current.Conflict.SnoozeDate, DateTimeOffset.Now), "显式请求才静默当天");
            }

            using (var clearReq = new HttpRequestMessage(HttpMethod.Post, "/api/action"))
            {
                clearReq.Content = new StringContent("action=conflict-snooze&clear=1", Encoding.UTF8, "application/x-www-form-urlencoded");
                var reply = await http.SendAsync(clearReq);
                Eq(200, (int)reply.StatusCode, "显式 clear=1 应成功");
                Eq("", store.Current.Conflict.SnoozeDate, "clear 应恢复提醒");
            }

            using (var setReq = new HttpRequestMessage(HttpMethod.Post, "/api/settings"))
            {
                setReq.Content = new StringContent(
                    "{\"ssid\":\"LAB-2\",\"passphrase\":\"12345678\",\"targetClients\":12,\"allowWifiUplink\":true}",
                    Encoding.UTF8, "application/json");
                var set = await http.SendAsync(setReq);
                Eq(200, (int)set.StatusCode, "保存设置状态码");
                NotNull(settings, "设置应传到守护");
                Eq("LAB-2", settings!.Ssid, "SSID");
                Eq(12, settings.TargetClients, "目标设备数");
            }

            using (var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/settings"))
            {
                badReq.Content = new StringContent(
                    "{\"ssid\":\"x\",\"passphrase\":\"123\"}", Encoding.UTF8, "application/json");
                var bad = await http.SendAsync(badReq);
                Eq(400, (int)bad.StatusCode, "非法 SSID/密码应被拒");
            }

            var index = await http.GetAsync("/");
            Eq(404, (int)index.StatusCode, "网页面板已移除：首页应 404");
            Contains(await index.Content.ReadAsStringAsync(), "not found", "首页只返回纯文本 404");

            var missing = await http.GetAsync("/no-such-file");
            Eq(404, (int)missing.StatusCode, "缺失静态文件应 404");
        });
    }

    // ---------------------------------------------------------------- 工具

    private static string _tempRoot = "";

    private static string TempRoot =>
        _tempRoot.Length > 0
            ? _tempRoot
            : _tempRoot = CreateTempRoot();

    private static string CreateTempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "classroomkit-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string TempDir()
    {
        var dir = Path.Combine(TempRoot, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string TempFile(string name) => Path.Combine(TempDir(), name);
}
