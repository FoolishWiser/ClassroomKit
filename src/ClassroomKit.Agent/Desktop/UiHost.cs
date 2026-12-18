using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Application = System.Windows.Application;

namespace ClassroomKit.Agent.Desktop;

/// <summary>桌面主窗口的宿主：懒创建窗口、全局主题、单实例唤醒信号。</summary>
internal static class UiHost
{
    private const string ShowEventName = @"Global\ClassroomKit.Show";

    private static Application? _app;
    private static AgentRuntime? _runtime;
    private static MainWindow? _window;
    private static EventWaitHandle? _showEvent;
    private static Board.BoardReuseWatcher? _reuseWatcher;
    private static bool _fontReady;
    private static Exception? _windowError;
    private static int _shuttingDown;

    /// <summary>主题切换后触发，参数是解析后的 Light / Dark。</summary>
    public static event Action<string>? ThemeChanged;

    public static bool EffectiveThemeIsDark { get; private set; }

    /// <summary>面板里的破坏性操作确认：集中在这里，视图模型不直接弹系统对话框。</summary>
    public static bool Confirm(string title, string message)
    {
        try
        {
            return System.Windows.MessageBox.Show(message, title, System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning) == System.Windows.MessageBoxResult.Yes;
        }
        catch (Exception ex)
        {
            Shell.CrashLog.Write("confirm", ex);
            return false;
        }
    }

    public static void Initialize(Application app, AgentRuntime runtime, bool trayOnly = false, bool forceShow = false)
    {
        _app = app;
        _runtime = runtime;
        ApplyTheme(runtime.Config.Current.Ui.Theme);

        // 0.8.1：内嵌鸿蒙字体；探测失败回退微软雅黑，并把结果写进日志方便排查。
        // 1.2.0：只驻留托盘时先不加载 —— 两套字体约 16MB，首次还要解包到本地目录，
        // 等真正要显示主界面时再由 EnsureFont 处理（Styles.xaml 里有微软雅黑兜底，
        // MainWindow 用的是 DynamicResource，晚一点设置也能生效）。
        // 谓词必须与下面 Show() 的判断完全一致，否则会出现「不显示窗口却先加载 16MB 字体」。
        var willShow = forceShow || (!trayOnly && !runtime.Config.Current.Ui.StartMinimized);
        if (willShow) EnsureFont(runtime);
        else runtime.Log.Info("界面字体推迟到第一次打开主界面时加载（只驻留托盘）");

        // 转换器挂在 Application 级：页面在挂进窗口之前就要解析 StaticResource。
        app.Resources["PageVisibility"] = new PageVisibilityConverter();
        app.Resources["BoolVisibility"] = new System.Windows.Controls.BooleanToVisibilityConverter();

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        _reuseWatcher = new Board.BoardReuseWatcher(
            runtime.Log,
            () => runtime.Lesson.State().Snapshot,
            runtime.Archive,
            runtime.ReuseStore,
            () => runtime.Config.Current.BoardSave);
        _reuseWatcher.Start();
        app.Exit += (_, _) => { _reuseWatcher?.Dispose(); _reuseWatcher = null; };

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out _);
        var thread = new Thread(WaitForShowSignal) { IsBackground = true, Name = "ClassroomKit.ShowSignal" };
        thread.Start();

        // 开机自启只到托盘（--tray），或者配置了「启动时只驻留托盘」时都不弹主界面；
        // 但升级/安装完成带 --show 时必须打开，否则用户要自己点托盘。
        if (willShow)
            app.Dispatcher.BeginInvoke(new Action(Show));
    }

    /// <summary>按需加载界面字体（托盘常驻模式推迟到第一次打开主界面）。</summary>
    private static void EnsureFont(AgentRuntime runtime)
    {
        if (_fontReady) return;
        var app = _app;
        if (app is null) return;

        try
        {
            var font = FontCatalog.Resolve(out var embeddedFont);
            app.Resources["AppFont"] = font;
            _fontReady = true;
            runtime.Log.Info(embeddedFont
                ? "界面字体：HarmonyOS Sans SC（内嵌，" + FontCatalog.Diagnostic + "）"
                : "界面字体：Microsoft YaHei UI（内嵌字体不可用，已回退：" + FontCatalog.Diagnostic + "）");
        }
        catch (Exception ex)
        {
            // 失败就继续用 Styles.xaml 里的微软雅黑兜底，下次打开主界面再试。
            runtime.Log.Warn("界面字体加载失败，先用系统字体：" + ex.Message);
        }
    }

    /// <summary>浅色/深色跟着系统走时，系统切换外观要立刻生效。</summary>
    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.VisualStyle) return;
        var app = _app;
        if (app is null) return;
        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_runtime?.Config.Current.Ui.Theme is "light" or "dark") return;
            ApplyTheme("system");
        }));
    }

    /// <summary>另一个实例想打开主界面时调用（第二个进程退出前）。</summary>
    public static void SignalShow()
    {
        try
        {
            using var handle = EventWaitHandle.OpenExisting(ShowEventName);
            handle.Set();
        }
        catch
        {
            // 主实例还没起来 / 没有权限：忽略
        }
    }

    private static void WaitForShowSignal()
    {
        while (true)
        {
            var handle = _showEvent;
            if (handle is null) return;
            handle.WaitOne();

            // 这一拍 Show 抛异常不能把循环带出去：线程一退，托盘再点「打开主界面」就永远没反应了
            try
            {
                _app?.Dispatcher.BeginInvoke(new Action(Show));
            }
            catch
            {
                // 忽略这一拍，等下个唤醒信号
            }
        }
    }

    public static void Show()
    {
        if (_app is null || _runtime is null) return;
        EnsureFont(_runtime);
        if (_window is null)
        {
            if (_windowError is not null)
            {
                System.Windows.MessageBox.Show(
                    "主界面上次创建失败，主程序仍在托盘里运行。\n\n" + _windowError.GetType().Name + "：" + _windowError.Message
                    + "\n\n请把日志（" + Shell.Paths.LogDir + "）发给维护者，或重启程序再试。",
                    "ClassroomKit", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                _window = new MainWindow(_runtime);
                var created = _window;
                created.SourceInitialized += (_, _) => Backdrop.Apply(created, EffectiveThemeIsDark);
                ClosedHook(_window);
            }
            catch (Exception ex)
            {
                // 页面 XAML 坏掉时不能让托盘一起消失：记住错误，下次点「打开主界面」给出可读提示。
                _windowError = ex;
                var log = Shell.CrashLog.Write("mainwindow", ex);
                try
                {
                    System.Windows.MessageBox.Show(
                        "主界面打不开，但主程序还在托盘里运行（热点与护航空仍可用）。\n\n" + ex.GetType().Name + "：" + ex.Message
                        + (string.IsNullOrWhiteSpace(log) ? "" : "\n\n日志：" + log),
                        "ClassroomKit", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                catch { }
                return;
            }
        }

        // 只有在窗口原本不可见或最小化时才抢前台并闪一下 Topmost：
        // 已经在前台时反复切 Topmost 会把用户正在用的别的程序顶掉（焦点来回跳，看着就像死机）。
        var needForeground = !_window.IsVisible || _window.WindowState == WindowState.Minimized;

        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        if (!needForeground) return;

        _window.Activate();
        _window.Topmost = true;
        _window.Topmost = false;
    }

    /// <summary>托盘「自检并修复…」：打开主界面后切到自检页并触发一次现有只读扫描。</summary>
    public static void ShowDiagnose()
    {
        var app = _app;
        if (app is null || _runtime is null) return;
        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(new Action(ShowDiagnose));
            return;
        }
        Show();
        _window?.BeginDiagnoseScan();
    }

    private static void ClosedHook(MainWindow window) => window.Closed += (_, _) => _window = null;

    public static void ApplyThemeFromConfig()
    {
        if (_runtime is null) return;
        ApplyTheme(_runtime.Config.Current.Ui.Theme);
    }

    private static void ApplyTheme(string theme)
    {
        var app = Application.Current;
        if (app is null) return;

        var name = theme switch
        {
            "light" => "Light",
            "dark" => "Dark",
            _ => IsSystemDark() ? "Dark" : "Light"
        };
        EffectiveThemeIsDark = name == "Dark";

        var merged = app.Resources.MergedDictionaries;
        merged.Clear();
        merged.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/ClassroomKit.Agent;component/Desktop/Themes/{name}.xaml", UriKind.Absolute)
        });
        merged.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/ClassroomKit.Agent;component/Desktop/Themes/Styles.xaml", UriKind.Absolute)
        });

        if (_window is not null) Backdrop.Apply(_window, EffectiveThemeIsDark);
        ThemeChanged?.Invoke(name);
    }

    private static bool IsSystemDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch
        {
            return false;
        }
    }

    public static void Shutdown()
    {
        // 退出时如果正在保存板书，先等它收尾：保存会按键鼠，半路退出会把 Ctrl/Alt 留在按下状态。
        // 不能在 UI 线程上 Thread.Sleep 忙等——消息循环被堵住，保存流程自己的 Dispatcher 回调也跑不了。
        if (Interlocked.Exchange(ref _shuttingDown, 1) == 1) return;
        var app = _app;
        if (app is null)
        {
            TryReleaseInputs();
            return;
        }

        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(new Action(() => ShutdownOnUi()));
            return;
        }

        ShutdownOnUi();
    }

    private static void ShutdownOnUi()
    {
        var app = _app;
        if (app is null) return;
        if (_window is { } window)
        {
            window.IsEnabled = false;
            window.Title = "ClassroomKit - 正在保存板书…";
        }

        var started = DateTime.UtcNow;
        var cancelRequested = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) =>
        {
            var saving = ClassroomKit.Agent.Board.ClassInBoardSaver.IsSaving;
            var elapsed = (DateTime.UtcNow - started).TotalSeconds;
            if (saving && !cancelRequested && elapsed < 60) return;

            // 等满 60 秒还在保存：请求取消，再给 5 秒收尾；还不结束就强制退出。
            if (saving && !cancelRequested)
            {
                cancelRequested = true;
                ClassroomKit.Agent.Board.ClassInBoardSaver.CancelCurrentSave();
                return;
            }
            if (saving && elapsed < 65) return;

            timer.Stop();
            TryReleaseInputs();
            try { app.Shutdown(); } catch { }
        };
        timer.Start();
    }

    private static void TryReleaseInputs()
    {
        try { ClassroomKit.Agent.Board.Input.ReleaseAllInputs(); } catch { }
    }
}
