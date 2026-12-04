using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClassroomKit.Core.Board;
using ClassroomKit.Core.Hosts;
using ClassroomKit.Core.Lesson;
using ClassroomKit.Core.Hotspot;
using ClassroomKit.Core.Model;
using ClassroomKit.Core.Update;

namespace ClassroomKit.Core.Config;

public sealed class ConfigStore
{
    private readonly object _gate = new();
    private AppConfig _config;

    public string FilePath { get; }

    public ConfigStore(string filePath)
    {
        FilePath = filePath;
        var loaded = LoadCore(filePath, out var corrupt, out var tokenGenerated);
        if (corrupt)
        {
            // 读失败不等于首次运行：先备份坏文件，绝不覆盖原件。
            // 再尝试最近一次成功保存的副本：热点密码/token 不能每次启动都重新随机，否则手机和插件全连不上。
            CorruptBackupPath = BackupCorrupt(filePath);
            var recovered = TryLoadGood(filePath);
            if (recovered is not null)
            {
                _config = recovered;
                CreatedNew = false;
                LoadError = CorruptBackupPath is null
                    ? "配置文件无法解析，已从最近一次可用配置恢复"
                    : $"配置文件无法解析，已备份到 {CorruptBackupPath}，并从最近一次可用配置恢复";
                return;
            }

            LoadError = CorruptBackupPath is null
                ? "配置文件无法解析，本次使用临时配置（原文件未覆盖）"
                : $"配置文件无法解析，已备份到 {CorruptBackupPath}，本次使用临时配置（原文件未覆盖）";
            _config = CreateDefault();
            CreatedNew = false;
            return;
        }

        _config = loaded ?? CreateDefault();
        CreatedNew = loaded is null;

        // 老版本写出来的配置里没有 onboardingDone 字段：升级上来的老用户不弹首次引导。
        // 新建配置会立刻落盘并写入该字段（false），之后是否弹只看 createdNew 与用户是否点过完成。
        var legacy = loaded is not null && !HasOnboardingField(filePath);
        if (legacy) loaded!.Ui.OnboardingDone = true;

        // 配置里 token 被清空时 LoadCore 会补一个新的；补出来的值也要落盘，
        // 否则内存里的 token 和磁盘不一致，插件重启后又对不上（报告 22）。
        var dirty = loaded is null || legacy || tokenGenerated;
        if (loaded is not null && loaded.SchemaVersion < CurrentSchemaVersion)
        {
            MigratedFrom = loaded.SchemaVersion;
            Migrate(loaded);
            dirty = true;
        }

        if (dirty)
        {
            try { SaveLocked(_config); } catch { /* 无写权限时退化为内存配置 */ }
        }
    }

    /// <summary>当前配置结构版本。</summary>
    public const int CurrentSchemaVersion = 10;

    /// <summary>本次加载从哪个结构版本迁移过来；0 表示没有迁移。</summary>
    public int MigratedFrom { get; private set; }

    /// <summary>
    /// 本次启动是不是拿不到已有配置（文件不存在或内容坏掉），即真正的空白配置。
    /// 教程引导只在「空白配置 + 用户没看完」时自动弹出（0.7.0 起）。
    /// </summary>
    public bool CreatedNew { get; }

    /// <summary>配置损坏时的说明；正常为 null。</summary>
    public string? LoadError { get; }

    /// <summary>配置损坏时备份出来的文件路径；没有备份则为 null。</summary>
    public string? CorruptBackupPath { get; }

    private static bool HasOnboardingField(string filePath)
    {
        try
        {
            return File.ReadAllText(filePath).Contains("\"onboardingDone\"", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // 读不到就当作老配置：宁可少弹一次引导，也不要在老师上课时突然挡屏
            return false;
        }
    }

    /// <summary>
    /// 结构迁移：只补字段/盖章，绝不改用户已有值。
    /// v0 → v1 只加 schemaVersion：热点名与密码原样保留，避免升级时把正在上课的机器热点改名。
    /// v2 → v3 只加 lesson（课表联动）与 boardSave 的改名设置，同样不改任何已有值。
    /// v3 → v4 只把「0.3.x 的默认自动安装窗口 02:00-05:00」改成不限（用户自己填过的窗口原样保留）。
    /// v4 → v5 只加 ui 段（桌面窗口尺寸/主题/关窗行为），不改任何已有值。
    /// v5 → v6 只给 ui 段补 maximized（上次是否最大化），同样不改任何已有值。
    /// v6 → v7 只给 tray 段补保存菜单开关、给 update 段补 UpdatePlugin，不改任何已有值。
    /// v7 → v8 只把旧默认模板换成带 {节次} 的新默认；用户自定义模板原样保留。
    /// v8 → v9 删除 lesson.saveConnectedClasses（连堂课间不再保存），其它值不动。
    /// v9 → v10 补回 lesson.saveContinuous（默认 false，仍是连堂课间不保存），其它值不动。
    /// 改机器名/热点名的动作由用户显式触发（面板按钮 / rename-ssid）。
    /// </summary>
    private static void Migrate(AppConfig cfg)
    {
        if (cfg.SchemaVersion < 0) cfg.SchemaVersion = 0;
        if (cfg.SchemaVersion < 4 && cfg.Update is { } update && update.InstallWindow == "02:00-05:00")
        {
            // 0.3.x 默认把升级锁在凌晨，教室机器一关机就永远等不到；改成不限，用户自填的窗口不动
            update.InstallWindow = "";
        }
        if (cfg.SchemaVersion < 8 && cfg.BoardSave is { } board)
        {
            // v7 之前没有这四个字段，反序列化后的默认值本来就是 false；不要再强制覆盖，
            // 否则用户手工写进配置的值会在升级时被静默改掉（报告 21）。
            if (board.NameTemplate == "{科目}_{日期}_{时间}")
            {
                // 只认旧默认，用户自己写过的模板绝不覆盖
                board.NameTemplate = BoardFileName.DefaultTemplate;
            }
        }
        if (cfg.SchemaVersion < 10 && cfg.Lesson is { } lesson)
        {
            // 1.1.1 重新给连堂课间保存一个显式开关，默认仍是「不保存」，保持 1.1.0 的行为。
            lesson.SaveContinuous = false;
        }
        cfg.SchemaVersion = CurrentSchemaVersion;
    }

    public AppConfig Current
    {
        get { lock (_gate) { return _config; } }
    }

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static AppConfig CreateDefault() => new()
    {
        SchemaVersion = CurrentSchemaVersion,
        Token = NewToken(),
        Hotspot = new HotspotConfig()
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static AppConfig? Load(string filePath) => LoadCore(filePath, out _, out _);

    private static AppConfig? LoadCore(string filePath, out bool corrupt)
        => LoadCore(filePath, out corrupt, out _);

    private static AppConfig? LoadCore(string filePath, out bool corrupt, out bool tokenGenerated)
    {
        tokenGenerated = false;
        corrupt = false;
        try
        {
            if (!File.Exists(filePath)) return null;
            var json = File.ReadAllText(filePath);
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            if (cfg is null)
            {
                corrupt = true;
                return null;
            }
            cfg.Hotspot ??= new HotspotConfig();
            cfg.Uplink ??= new UplinkConfig();
            if (string.IsNullOrWhiteSpace(cfg.Uplink.Mode)) cfg.Uplink.Mode = UplinkSelector.Auto;
            cfg.Bcu ??= new BcuConfig();
            cfg.Update ??= new UpdateConfig();
            if (cfg.Update.Mirrors is null || cfg.Update.Mirrors.Length == 0)
                cfg.Update.Mirrors = new[] { "https://ghproxy.net/" };
            cfg.Update.CheckIntervalHours = Math.Clamp(cfg.Update.CheckIntervalHours, 0, 168);
            cfg.Update.InstallWindow = InstallWindow.Normalize(cfg.Update.InstallWindow);
            cfg.Tray ??= new TrayConfig();
            cfg.Tray.Normalize();
            cfg.Habits ??= new HabitsConfig();
            cfg.Habits.Normalize();
            cfg.BoardSave ??= new BoardSaveConfig();
            cfg.BoardSave.Normalize();
            cfg.Weici ??= new WeiciConfig();
            cfg.Weici.Normalize();
            cfg.Lesson ??= new LessonConfig();
            cfg.Lesson.Normalize();
            cfg.Ui ??= new UiConfig();
            cfg.Ui.Normalize();
            cfg.Conflict ??= new ConflictConfig();
            if (cfg.Conflict.CooldownMinutes is < 1 or > 1440) cfg.Conflict.CooldownMinutes = 40;
            if (ConflictSnooze.Parse(cfg.Conflict.SnoozeDate) is null) cfg.Conflict.SnoozeDate = "";
            cfg.Conflict.ExtraFullscreenProcesses ??= new List<string>();
            cfg.Conflict.IgnoreProcesses ??= new List<string>();
            cfg.Conflict.IgnoreProcesses = cfg.Conflict.IgnoreProcesses
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            cfg.Hosts ??= new HostsConfig();
            if (cfg.Hosts.Sources is null || cfg.Hosts.Sources.Count == 0)
                cfg.Hosts.Sources = new List<string>(HostsAccelerator.DefaultSources);
            if (cfg.Hosts.RefreshHours is < 1 or > 720) cfg.Hosts.RefreshHours = 24;
            if (string.IsNullOrWhiteSpace(cfg.Token)) { cfg.Token = NewToken(); tokenGenerated = true; }
            if (cfg.Port is < 1024 or > 65535) cfg.Port = 36037;
            if (cfg.Hotspot.GuardIntervalSec < 3) cfg.Hotspot.GuardIntervalSec = 3;
            if (cfg.Hotspot.GuardIntervalSec > 300) cfg.Hotspot.GuardIntervalSec = 300;
            if (cfg.Hotspot.GuardIntervalMaxSec < cfg.Hotspot.GuardIntervalSec)
                cfg.Hotspot.GuardIntervalMaxSec = Math.Max(cfg.Hotspot.GuardIntervalSec, 60);
            if (cfg.Hotspot.GuardIntervalMaxSec > 300) cfg.Hotspot.GuardIntervalMaxSec = 300;
            if (cfg.Hotspot.TargetClients < 1) cfg.Hotspot.TargetClients = 10;
            return cfg;
        }
        catch
        {
            corrupt = true;
            return null;
        }
    }

    /// <summary>
    /// 把无法解析的配置复制到同目录的 .bad-时间 文件；失败返回 null。
    /// 坏文件里可能还有 token/热点密码：备份时置空，只保留结构给维护者看。
    /// 只留最近 5 份，否则每次启动都留一个，半年后就是一个塞满密码的目录。
    /// </summary>
    private static string? BackupCorrupt(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            var backup = $"{filePath}.bad-{DateTime.Now:yyyyMMdd-HHmmss}";
            var n = 2;
            while (File.Exists(backup)) backup = $"{filePath}.bad-{DateTime.Now:yyyyMMdd-HHmmss}-{n++}";

            var text = File.ReadAllText(filePath);
            text = Regex.Replace(text, @"(?i)(""(?:token|passphrase)""\s*:\s*"")[^""]*", "$1");
            File.WriteAllText(backup, text);

            try
            {
                var dir = Path.GetDirectoryName(filePath) ?? ".";
                var name = Path.GetFileName(filePath) + ".bad-";
                var old = Directory.EnumerateFiles(dir, name + "*")
                    .OrderByDescending(p => Path.GetFileName(p), StringComparer.Ordinal)
                    .Skip(5)
                    .ToList();
                foreach (var p in old) File.Delete(p);
            }
            catch { /* 清理失败不影响本次恢复 */ }

            return backup;
        }
        catch
        {
            return null;
        }
    }

    public void Save()
    {
        lock (_gate) { SaveLocked(_config); }
    }

    /// <summary>把保存放到线程池：面板上的保存不再卡住 UI 线程，磁盘慢时也不冻结窗口。</summary>
    public Task SaveAsync() => Task.Run(Save);

    /// <summary>原子地修改配置并落盘。</summary>
    public T Update<T>(Func<AppConfig, T> mutator)
    {
        lock (_gate)
        {
            // 先留一份内存快照：写盘失败（磁盘满、文件被占用）时把内存值回滚，
            // 否则界面显示已改、配置文件里还是旧值，下次重启又变回去。
            var snapshot = JsonSerializer.Serialize(_config, JsonOptions);
            try
            {
                var result = mutator(_config);
                SaveLocked(_config);
                return result;
            }
            catch
            {
                try
                {
                    var restored = JsonSerializer.Deserialize<AppConfig>(snapshot, JsonOptions);
                    if (restored is not null) _config = restored;
                }
                catch { /* 连回滚都失败时保持原对象，至少把原始异常抛给调用方 */ }
                throw;
            }
        }
    }

    /// <summary>原子地修改配置并落盘（不需要返回值时用）。</summary>
    public void Mutate(Action<AppConfig> mutator) => Update(c => { mutator(c); return true; });

    /// <summary>在线程池里修改并写盘，返回是否成功；异常由调用方提示。</summary>
    public async Task<T> UpdateAsync<T>(Func<AppConfig, T> mutator)
        => await Task.Run(() => Update(mutator)).ConfigureAwait(false);

    /// <summary>在线程池里修改并写盘（不需要返回值时用）。</summary>
    public Task MutateAsync(Action<AppConfig> mutator)
        => UpdateAsync(c => { mutator(c); return true; });

    private void SaveLocked(AppConfig cfg)
    {
        var json = JsonSerializer.Serialize(cfg, JsonOptions);
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
            try { File.Copy(FilePath, FilePath + ".good", overwrite: true); } catch { /* 副本只是兜底 */ }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败不影响主文件 */ }
        }
    }

    /// <summary>最近一次成功保存的配置副本；主文件坏掉时用它恢复，避免密码/token 重新随机。</summary>
    private static AppConfig? TryLoadGood(string filePath)
    {
        try
        {
            var good = filePath + ".good";
            return File.Exists(good) ? LoadCore(good, out _) : null;
        }
        catch
        {
            return null;
        }
    }
}
