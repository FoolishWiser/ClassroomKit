namespace ClassroomKit.Agent.Shell;

public static class Paths
{
    public static string ExeDir => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

    public static string ExePath
    {
        get
        {
            var p = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
            return Path.Combine(ExeDir, "ClassroomKit.Agent.exe");
        }
    }

    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ClassroomKit");

    /// <summary>MSI 的 deferred 动作里 ProcessPath 指向 %WINDIR%\Installer\MSI*.tmp，任务必须用安装目录里的真实 exe。</summary>
    public static string ResolveExeIn(string? installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir)) return ExePath;
        var dir = installDir.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.Combine(dir, "ClassroomKit.Agent.exe");
    }

    public static string ConfigPath => Path.Combine(DataDir, "config.json");
    public static string LogDir => Path.Combine(DataDir, "logs");
    /// <summary>ClassInX 板书保存的界面坐标配方。</summary>
    public static string RecipePath => Path.Combine(DataDir, "ui-recipe.json");
    /// <summary>ClassIsland 课表快照与「已提醒过哪一节」的落盘状态。</summary>
    public static string LessonStatePath => Path.Combine(DataDir, "lesson-state.json");
    /// <summary>板书索引：续用提示、板书页历史都读它。</summary>
    public static string BoardIndexPath => Path.Combine(DataDir, "board-index.json");
    /// <summary>续用提示的去重/稍后状态。</summary>
    public static string BoardReusePath => Path.Combine(DataDir, "board-reuse.json");
    /// <summary>SYSTEM 护航任务专用目录（SYSTEM/管理员可写，普通用户只读）。</summary>
    public static string ServiceDir => Path.Combine(DataDir, "service");
    /// <summary>普通用户投递安装/命令请求的入口（只允许在这里创建文件）。</summary>
    public static string ServiceInboxDir => Path.Combine(ServiceDir, "inbox");
    /// <summary>升级包暂存区；SYSTEM 校验摘要后复制到这里再安装。</summary>
    public static string InstallStagingDir => Path.Combine(ServiceDir, "install-staging");
}
