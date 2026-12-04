using ClassroomKit.Core.Config;
using ClassroomKit.Core.Lesson;

namespace ClassroomKit.Core.Model;

public sealed class AppConfig
{
    /// <summary>配置结构版本。旧文件没有这个字段时反序列化为 0，由 ConfigStore 迁移（只盖章，不改已有值）。</summary>
    public int SchemaVersion { get; set; }

    public int Port { get; set; } = 36037;
    public string Token { get; set; } = "";
    public HotspotConfig Hotspot { get; set; } = new();
    public UplinkConfig Uplink { get; set; } = new();
    public BcuConfig Bcu { get; set; } = new();
    public TrayConfig Tray { get; set; } = new();
    public BoardSaveConfig BoardSave { get; set; } = new();
    public ConflictConfig Conflict { get; set; } = new();
    public HabitsConfig Habits { get; set; } = new();
    public UpdateConfig Update { get; set; } = new();
    public HostsConfig Hosts { get; set; } = new();
    public LessonConfig Lesson { get; set; } = new();
    public UiConfig Ui { get; set; } = new();
    public WeiciConfig Weici { get; set; } = new();
    public string? InstalledVersion { get; set; }
}

public sealed class HotspotConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>默认取计算机名：换教室不用改配置，笔记本漫游也不会跟隔壁班热点撞名。</summary>
    public string Ssid { get; set; } = MachineDefaults.DefaultSsid();
    /// <summary>每台机器随机生成（安装后在面板上能看到）；从旧版升级的机器保留原密码。</summary>
    public string Passphrase { get; set; } = MachineDefaults.DefaultPassphrase();
    /// <summary>auto | 2.4GHz | 5GHz</summary>
    public string Band { get; set; } = "auto";
    /// <summary>设计容量：UI 上显示的“在线 x/目标”。</summary>
    public int TargetClients { get; set; } = 10;
    /// <summary>注册表 WifiMaxPeers 期望值，安装时写入。</summary>
    public int RegistryPeers { get; set; } = 16;
    public bool AllowWifiUplink { get; set; }
    public int GuardIntervalSec { get; set; } = 15;
    /// <summary>
    /// 热点稳定、零客户端、没有告警时，巡检间隔最多放宽到这个值（秒）；一旦出现异常立刻回到
    /// <see cref="GuardIntervalSec"/>。默认 60，上限 300（超过会被夹到 300）
    /// </summary>
    public int GuardIntervalMaxSec { get; set; } = 60;
    public bool AutoStartOnLaunch { get; set; } = true;
    /// <summary>
    /// 发现网络异常时自动修复（0.8.3 起，默认开）：连续启动失败、有设备连着但上行没有外网、
    /// 或最近有设备连过却疑似「假启动」时，复位无线网卡并重开热点。
    /// 零客户端且最近 2 小时没有设备连过时仍不自动复位，避免空教室整夜反复打断希沃传屏。
    /// </summary>
    public bool SelfHealEnabled { get; set; } = true;

    /// <summary>
    /// 零客户端、Wi-Fi Direct 适配器长时间收不到任何字节时也自动复位无线网卡（默认关）。
    /// 这是比 <see cref="SelfHealEnabled"/> 更激进的选项：不看最近有没有设备连过，
    /// 空教室整夜无人连接时也会复位，可能平白打断希沃传屏等 Wi-Fi Direct 应用。
    /// </summary>
    public bool RestartAdapterOnIdleNoRx { get; set; }
}

public sealed class UplinkConfig
{
    /// <summary>auto（按外网自动挑）或指定网卡的 Id / 名称 / 描述片段。</summary>
    public string Mode { get; set; } = "auto";
    /// <summary>所有网卡都没有外网时，仍然用局域网网卡开热点（学生能访问本机，只是不能上网）。</summary>
    public bool FallbackToLan { get; set; } = true;
}

public sealed class BcuConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>BCUninstaller 主程序路径；为空表示自动探测。</summary>
    public string Path { get; set; } = "";
}

public sealed class TrayConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>托盘菜单里显示「保存，保留 ClassInX」（默认收起；「保存并关闭」始终保留）。</summary>
    public bool SaveKeepOpen { get; set; }

    /// <summary>托盘菜单里显示「保存（不按课表改名）」。</summary>
    public bool SaveWithoutRename { get; set; }

    /// <summary>托盘菜单里显示「预览自动保存倒计时」。</summary>
    public bool ShowPreviewReminder { get; set; } = true;

    public void Normalize()
    {
        // 「保存并关闭」是主路径，始终保留；其余动作默认收起，由设置页显式打开。
    }
}

/// <summary>托盘「保存 ClassInX 板书并关闭 ClassInX」。</summary>
public sealed class BoardSaveConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>保存成功后是否顺带关掉 ClassInX。</summary>
    public bool CloseAfterSave { get; set; } = true;
    /// <summary>ClassInX 没在运行时，自动把它拉起来再保存（学校一体机上经常没开）。</summary>
    public bool LaunchIfNeeded { get; set; } = true;
    /// <summary>拉起 ClassInX 之后，等板书窗口出现的最长秒数。</summary>
    public int LaunchTimeoutSec { get; set; } = 60;
    /// <summary>手工指定 ClassIn X.exe 的完整路径；留空则自动查找。</summary>
    public string? ClassInPath { get; set; }

    /// <summary>保存时按课表科目给文件改名（数学_2026-11-14_10-05）。</summary>
    public bool NameWithLesson { get; set; } = true;

    /// <summary>改名模板，占位符见 <see cref="BoardFileName"/>。</summary>
    public string NameTemplate { get; set; } = BoardFileName.DefaultTemplate;

    /// <summary>1.0.4：模板里没写 {节次} 时也自动补「_第N节」。</summary>
    public bool IncludeLessonInName { get; set; } = true;

    /// <summary>1.0.4：保存后把文件移进「板书目录\科目\」。</summary>
    public bool SubjectFolders { get; set; } = true;

    /// <summary>1.0.4：保存成功后清屏。关闭 ClassInX 视为已清屏，不再点击。</summary>
    public bool ClearAfterSave { get; set; } = true;

    /// <summary>1.1.0：清屏按键（delete 或 backspace）。保存后先 Ctrl+A 全选，再按这个键。</summary>
    public string ClearKey { get; set; } = "delete";

    /// <summary>1.0.4：下一节同科目时，打开 ClassInX 提示续用上一节板书。</summary>
    public bool ReusePrompt { get; set; } = true;

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(NameTemplate)) NameTemplate = BoardFileName.DefaultTemplate;
        NameTemplate = NameTemplate.Trim();
        ClearKey = string.Equals(ClearKey, "backspace", StringComparison.OrdinalIgnoreCase) ? "backspace" : "delete";
        if (LaunchTimeoutSec is < 5 or > 600) LaunchTimeoutSec = 60;
    }
}

/// <summary>ClassIsland 课表联动：下课后静默倒计时自动保存板书。</summary>
public sealed class LessonConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>ClassInX 没在运行时也尝试自动保存（默认不尝试：没板书可存）。</summary>
    public bool OnlyWhenClassInBoard { get; set; } = true;

    /// <summary>课表快照多久没更新就算过期（分钟）。过期不弹窗，面板提示「数据已过期」。</summary>
    public int StaleMinutes { get; set; } = 120;


    /// <summary>
    /// 只在哪些科目上生效（课表里的科目名，如 ["物理"]）。空列表 = 所有科目都生效，也是旧配置没有这个字段时的默认行为。
    /// 匹配规则见 <see cref="LessonSubjects"/>：去空白、忽略大小写，允许「物理」匹配「物理实验」这类包含关系。
    /// 只约束课后保存（自动保存板书由这个提醒触发，所以也就等于「只听物理课的」）；板书文件名的科目照旧按课表取，不受这里影响。
    /// </summary>
    public List<string> Subjects { get; set; } = new();

    /// <summary>
    /// 这些课间不保存板书（ClassIsland 时间点上的自定义课间名，如「高一礼让」；忽略大小写）。
    /// 连堂课间本来就不会存，这里还能再排除跑操、升旗之类的短课间。
    /// </summary>
    public List<string> SkipBreakNames { get; set; } = new();

    /// <summary>
    /// 连堂课间是否也自动保存（默认 false：等这门课最后一段下课再存）。
    /// 打开后连堂课间会保存上一段板书，但不会清屏——下一节还要接着用。
    /// </summary>
    public bool SaveContinuous { get; set; }

    public void Normalize()
    {
        SkipBreakNames = (SkipBreakNames ?? new List<string>())
            .Select(x => (x ?? "").Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToList();
        StaleMinutes = Math.Clamp(StaleMinutes, 1, 1440);
        Subjects = LessonSubjects.Normalize(Subjects);
    }
}

/// <summary>多板书软件全屏冲突提示。</summary>
public sealed class ConflictConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>两次提示之间的冷却（分钟）。</summary>
    public int CooldownMinutes { get; set; } = 40;
    /// <summary>额外当作"全屏应用"的进程名（留空即可，学校可自行补充）。</summary>
    public List<string> ExtraFullscreenProcesses { get; set; } = new();
    /// <summary>「今天不再提醒」的截止日（yyyy-MM-dd）；空 = 不暂停。当天有效，第二天自动恢复。</summary>
    public string SnoozeDate { get; set; } = "";

    /// <summary>按进程名或窗口标题的子串忽略（未知的希沃助手进程可手工兜底）。</summary>
    public List<string> IgnoreProcesses { get; set; } = new();
}

/// <summary>GitHub 访问加速（类似 Watt Toolkit 的 hosts 修改）。</summary>
public sealed class HostsConfig
{
    /// <summary>总开关。开了也只在「直连 GitHub 不通」时才真的改 hosts，通了就不动。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>多久重新取一次加速记录（小时）。</summary>
    public int RefreshHours { get; set; } = 24;
    /// <summary>hosts 源，按顺序尝试。</summary>
    public List<string> Sources { get; set; } = new(ClassroomKit.Core.Hosts.HostsAccelerator.DefaultSources);
}

/// <summary>从 GitHub Releases 检查/下载新版本。</summary>
public sealed class UpdateConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>GitHub 仓库（owner/name）。</summary>
    public string Repo { get; set; } = "FoolishWiser/ClassroomKit";
    /// <summary>是否把预发布版也当成可升级版本。</summary>
    public bool IncludePrerelease { get; set; }

    /// <summary>GitHub 下载被墙/504 时依次尝试的镜像前缀（拼在原始下载地址前面）。</summary>
    public string[] Mirrors { get; set; } = { "https://ghproxy.net/" };

    /// <summary>开机后自动检查一次新版本（开机自检）。</summary>
    public bool CheckOnBoot { get; set; } = true;

    /// <summary>自动检查的间隔（小时）。0 表示只在开机时查一次。</summary>
    public int CheckIntervalHours { get; set; } = 6;

    /// <summary>发现新版本后自动静默安装。默认关：上课中重启热点会断学生网络。</summary>
    public bool AutoInstall { get; set; }

    /// <summary>允许自动安装的时间窗（HH:mm-HH:mm，可跨午夜）。空 = 不限。</summary>
    public string InstallWindow { get; set; } = ClassroomKit.Core.Update.InstallWindow.Default;

    /// <summary>有设备连着热点时也允许自动安装（默认要等没人连着）。</summary>
    public bool InstallWithClients { get; set; }

    /// <summary>升级 ClassroomKit 时顺带更新 ClassIsland 插件（cipx）。</summary>
    public bool UpdatePlugin { get; set; } = true;
}


/// <summary>
/// 1.0.4 实验功能：维词自动领读。只保存界面参数，不保存账号密码；
/// 账号仍由维词页面自己记住。
/// </summary>
public sealed class WeiciConfig
{
    public string AppPath { get; set; } = @"C:\Program Files\weici-teaching\weici-teaching.exe";

    public int DebugPort { get; set; } = 9222;

    public string FirstWord { get; set; } = "abandon";

    public string LastWord { get; set; } = "";

    /// <summary>英美混音 | 美音 | 英音</summary>
    public string Pron { get; set; } = "英美混音";

    /// <summary>1次 | 2次 | 3次</summary>
    public string Loop { get; set; } = "1次";

    /// <summary>默认只试运行，不真正点开始。</summary>
    public bool DryRun { get; set; } = true;

    /// <summary>
    /// 跨分类扫描（默认开）。维词页把 Unit 1-10、Unit 11-20……分成若干「分类」，
    /// 每个分类只列 10 个单元；首词和尾词常落在两个分类里，不开就只能扫当前分类。
    /// </summary>
    public bool CrossCategory { get; set; } = true;

    public void Normalize()
    {
        AppPath = (AppPath ?? "").Trim();
        FirstWord = (FirstWord ?? "").Trim();
        LastWord = (LastWord ?? "").Trim();
        if (DebugPort is < 1024 or > 65535) DebugPort = 9222;
        Pron = Pron is "美音" or "英音" ? Pron : "英美混音";
        Loop = Loop is "2次" or "3次" ? Loop : "1次";
    }
}

/// <summary>桌面窗口与托盘行为（0.5.0 起；只有桌面端读，守护逻辑不依赖）。</summary>
public sealed class UiConfig
{
    /// <summary>关闭窗口时缩到托盘（false = 关窗即退出）。</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>启动时只出托盘，不弹主窗口。</summary>
    public bool StartMinimized { get; set; }

    public int WindowWidth { get; set; } = 1120;
    public int WindowHeight { get; set; } = 760;
    public int WindowLeft { get; set; } = -1;
    public int WindowTop { get; set; } = -1;

    /// <summary>上次退出时是不是最大化（0.5.1 起）。</summary>
    public bool Maximized { get; set; }
    public string LastPage { get; set; } = "overview";

    /// <summary>light | dark | system</summary>
    public string Theme { get; set; } = "system";

    /// <summary>
    /// 首次启动的教程引导是否已经看过（0.7.0 起）。点「完成」或「跳过」都会置 true；
    /// 老版本配置里没有这个字段，升级上来时按「已看过」处理，不会突然挡在老师面前。
    /// </summary>
    public bool OnboardingDone { get; set; }

    /// <summary>教程当前进行到第几步（0 起，0.8.4 起持久化；完成后回到 0）。</summary>
    public int OnboardingStep { get; set; }

    /// <summary>教程是否被用户主动收起（收起后下次启动不再自动弹出，侧栏显示「继续教程」）。</summary>
    public bool OnboardingPaused { get; set; }

    public void Normalize()
    {
        WindowWidth = Math.Clamp(WindowWidth, 960, 3840);
        WindowHeight = Math.Clamp(WindowHeight, 620, 2160);
        if (WindowLeft is < -10000 or > 10000) WindowLeft = -1;
        if (WindowTop is < -10000 or > 10000) WindowTop = -1;
        if (string.IsNullOrWhiteSpace(LastPage)) LastPage = "overview";
        OnboardingStep = Math.Clamp(OnboardingStep, 0, 20);
        Theme = (Theme ?? "").Trim().ToLowerInvariant() switch
        {
            "light" => "light",
            "dark" => "dark",
            _ => "system"
        };
    }
}
