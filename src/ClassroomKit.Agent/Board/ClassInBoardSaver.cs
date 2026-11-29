using System.Diagnostics;
using ClassroomKit.Agent.Shell;
using ClassroomKit.Core.Board;
using ClassroomKit.Core.Logging;
using ClassroomKit.Core.Model;

namespace ClassroomKit.Agent.Board;

public sealed record BoardSaveStep(string Name, int ElapsedMs);

public sealed record BoardSaveResult(
    bool Ok,
    string Message,
    int ElapsedMs,
    IReadOnlyList<string> Files,
    IReadOnlyList<BoardSaveStep> Steps)
{
    /// <summary>这次是否顺手把 ClassInX 拉起来了。</summary>
    public bool Launched { get; init; }

    /// <summary>文件是否真的落盘（保存窗口没走完/失败时为 false）。</summary>
    public bool Saved { get; init; }

    /// <summary>保存后是否完成了清屏（关闭 ClassInX 也算清屏）。</summary>
    public bool Cleared { get; init; }

    /// <summary>清屏的说明；没做或失败时写原因。</summary>
    public string ClearMessage { get; init; } = "";
}

/// <summary>
/// 一键保存 ClassInX 板书：Ctrl+S → 保存至本地 → 三种格式全勾 → 保存（自动确认覆盖）→ 关闭 ClassInX。
/// 全轮询实现（25–40ms 一次），实测整条链路约 1.2 秒；旧固定 sleep 版要 6–7 秒。
/// </summary>
public sealed class ClassInBoardSaver
{
    private const string ProcessName = "ClassIn X";

    private static int _saving;

    /// <summary>续用提示等旁路用它判断：正在保存时不要弹窗抢焦点。</summary>
    public static bool IsSaving => Volatile.Read(ref _saving) != 0;

    /// <summary>ClassInX 的进程名在不同版本里是「ClassIn X」「ClassInX」「ClassIn」，不能只认一个。</summary>
    private static bool IsClassInProcess(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Replace(" ", "").Contains("classin", StringComparison.OrdinalIgnoreCase);

    private readonly AppLog _log;
    private readonly UiRecipe _recipe;
    private readonly Func<BoardSaveConfig>? _config;

    public ClassInBoardSaver(AppLog log, UiRecipe recipe, Func<BoardSaveConfig>? config = null)
    {
        _log = log;
        _recipe = recipe;
        _config = config;
    }

    public UiRecipe Recipe => _recipe;

    /// <summary>保存目录：我的文档\ClassIn X Files（ClassIn 的默认落盘位置）。</summary>
    public static string SaveFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ClassIn X Files");

    public BoardSaveResult Save(bool closeAfterSave) => Save(closeAfterSave, null, null);

    /// <param name="launchIfNeeded">null = 用配置里的 boardSave.launchIfNeeded。</param>
    public BoardSaveResult Save(bool closeAfterSave, bool? launchIfNeeded) => Save(closeAfterSave, launchIfNeeded, null);

    /// <summary>当前正在跑的保存；退出/卸载超时时用它请求取消。</summary>
    private static CancellationTokenSource? _currentSave;

    /// <summary>请求取消正在进行的保存（关闭程序/卸载时用）。</summary>
    public static void CancelCurrentSave()
    {
        try { _currentSave?.Cancel(); }
        catch { /* 已经结束 */ }
    }

    /// <param name="clearAfterSave">null = 用配置里的 boardSave.clearAfterSave。</param>
    public BoardSaveResult Save(bool closeAfterSave, bool? launchIfNeeded, bool? clearAfterSave, string? clearKey = null,
        CancellationToken ct = default)
    {
        // 上一次保存如果被打断（窗口提前关闭、进程被杀），可能留下按住的 ALT / 鼠标键，
        // 那样整机键盘鼠标都会「像坏了」——开始前先清一次，结束时无论成败再清一次。
        if (Interlocked.Exchange(ref _saving, 1) == 1)
            return new BoardSaveResult(false, "正在保存上一份板书，请稍候再试", 0,
                Array.Empty<string>(), Array.Empty<BoardSaveStep>());

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _currentSave = linked;
        Input.ReleaseAllInputs();
        try
        {
            return SaveCore(closeAfterSave, launchIfNeeded, clearAfterSave, clearKey, linked.Token);
        }
        catch (OperationCanceledException)
        {
            _log.Info("板书保存已取消");
            return new BoardSaveResult(false, "板书保存已取消", 0, Array.Empty<string>(), Array.Empty<BoardSaveStep>());
        }
        finally
        {
            if (ReferenceEquals(_currentSave, linked)) _currentSave = null;
            Input.ReleaseAllInputs();
            Interlocked.Exchange(ref _saving, 0);
        }
    }

    private BoardSaveResult SaveCore(bool closeAfterSave, bool? launchIfNeeded, bool? clearAfterSave, string? clearKey,
        CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        var steps = new List<BoardSaveStep>();
        void Step(string name)
        {
            var at = (int)total.ElapsedMilliseconds;
            steps.Add(new BoardSaveStep(name, at));
            _log.Info($"  · 板书保存步骤「{name}」@ {at} ms");
        }

        // 所有等待都走这里：退出/自动保存超时时能在一个 sleep 周期内真正停下来。
        void Pause(int ms)
        {
            if (ct.WaitHandle.WaitOne(ms)) throw new OperationCanceledException(ct);
        }

        ct.ThrowIfCancellationRequested();
        var startedAt = DateTime.Now.AddSeconds(-2);
        var (screenW, screenH) = WindowScanner.ScreenSize();

        var board = FindBoardWindow(screenW, screenH);
        var launched = false;
        if (board is null)
        {
            // ClassInX 只是被最小化（没关闭）时，GetWindowRect 返回 (-32000,-32000)，
            // CoversScreen 判定永远不成立 —— 这里先把它还原，再重新找板书窗口。
            var restored = RestoreMinimizedClassIn();
            if (restored > 0)
            {
                Step($"还原最小化的 ClassInX（{restored} 个窗口）");
                board = WaitFor(() => FindBoardWindow(screenW, screenH), 4000, ct);
                if (board is not null) Step("板书窗口已还原");
            }
        }

        if (board is null)
        {
            var cfg = _config?.Invoke() ?? new BoardSaveConfig();
            if (!(launchIfNeeded ?? cfg.LaunchIfNeeded))
            {
                return Fail("没有找到 ClassInX 板书窗口：请先在 ClassInX 里打开板书再点这个菜单", total, steps);
            }

            var timeoutSec = cfg.LaunchTimeoutSec <= 0 ? 60 : cfg.LaunchTimeoutSec;

            if (!ClassInLauncher.IsRunning())
            {
                var (ok, message, path) = ClassInLauncher.Start(cfg.ClassInPath, _log);
                if (!ok) return Fail(message, total, steps);
                launched = true;
                Step(path is null ? "启动 ClassInX" : "启动 ClassInX：" + Path.GetFileName(path));
                board = WaitFor(() => FindBoardWindow(screenW, screenH), timeoutSec * 1000);
            }
            else
            {
                Step("ClassInX 已在运行");

                // 有可见窗口却没有板书：多半停在启动台（或者板书窗藏在后面/最小化）——
                // 先给 8 秒缓冲，仍找不到就立刻给出可操作的提示，不再让老师干等一分钟。
                board = WaitFor(() => FindBoardWindow(screenW, screenH), Math.Min(8, timeoutSec) * 1000);
                if (board is null && HasVisibleClassInWindows())
                {
                    BringClassInToFront();
                    return Fail("ClassInX 已经在运行，但没找到板书窗口（可能停在「启动台 / 主界面」，"
                        + "或板书窗口还最小化着）：请先在 ClassInX 里进入课堂、打开板书（窗口标题是 Classroom_…）"
                        + "再点这个菜单。如果板书已经打开，点一下托盘菜单会自动把它还原到前台。",
                        total, steps, launched);
                }

                if (board is null) board = WaitFor(() => FindBoardWindow(screenW, screenH), timeoutSec * 1000, ct);
            }

            if (board is null)
            {
                var head = launched
                    ? $"已启动 ClassInX，但 {timeoutSec} 秒内没等到板书窗口"
                    : $"ClassInX 正在运行，但 {timeoutSec} 秒内没等到板书窗口";
                BringClassInToFront();
                return Fail(head + "：请先在 ClassInX 里进入课堂并打开板书（窗口标题是 Classroom_…），"
                    + "再点这个菜单；学校网络慢时可把 config.json 的 boardSave.launchTimeoutSec 调大",
                    total, steps, launched);
            }
            Step("板书窗口已就绪");
        }
        Step("找到板书窗口");

        // 学校一体机可能是 150% 缩放（DPI 144）：窗口矩形是物理像素，配方是 96 DPI 下量的，
        // 所有配方坐标都要按实际尺寸折算。
        var uiScale = Native.GetDpiForWindow(new IntPtr(board.Handle)) / 96.0;
        if (uiScale < 0.5 || uiScale > 3) uiScale = 1;

        // 上一次失败可能留下 ClassInX 的模态小提示框，模态框会让主窗口拒绝被激活 → 先清掉。
        CleanupStrayDialogs(screenW, screenH, uiScale);

        if (!Input.ForceForeground(board.Handle))
        {
            return Fail("无法把 ClassInX 切到前台（可能被别的全屏程序挡住），请先点一下 ClassInX 窗口再试", total, steps);
        }
        Step("聚焦板书窗口");

        // 冷启动的 ClassInX 有时第一下 Ctrl+S 还在初始化里，按两次并给足等待时间。
        var share = CtrlSAndWait(screenW, screenH, 6000, uiScale, out var notice, ct);
        if (share is null && notice is null)
        {
            Pause(400);
            share = CtrlSAndWait(screenW, screenH, 4000, uiScale, out notice, ct);
        }

        if (share is null && notice is not null)
        {
            // 空板书（或别的拒存原因）时 ClassInX 只弹一个小「提示」框，Ctrl+S 就不会再有后续对话框。
            var green = Input.FindGreenButton(notice.X, notice.Y, notice.Width, notice.Height);
            if (green is not null) Input.Click(green.Value.X, green.Value.Y);
            Step("关闭 ClassInX 提示框");
            return Fail("ClassInX 弹了提示「" + notice.Title + "」（常见原因是板书内容为空）："
                + "请先在板书上写点内容，再点这个菜单", total, steps, launched);
        }

        if (share is null)
        {
            // 常见情形：ClassInX 刚被拉起来，停在「启动台 / 主界面」，此时 Ctrl+S 什么也不会发生。
            var inClassroom = board.Title.StartsWith("Classroom", StringComparison.OrdinalIgnoreCase);
            var hint = inClassroom
                ? "Ctrl+S 没有弹出「保存和分享板书」窗口：请点一下板书区域让 ClassInX 拿到键盘焦点后再试"
                : "ClassInX 已经打开并切到前台，但当前停在「启动台 / 主界面」，没有课堂板书可保存："
                  + "请先在 ClassInX 里进入课堂、打开板书（窗口标题是 Classroom_…）再点这个菜单";
            return Fail(hint, total, steps, launched);
        }
        Step("弹出保存对话框");

        // 每台机器的 ClassInX 版本/缩放可能不一样，先把对话框拍下来，坐标点偏了能一眼看出来。
        var shareShot = DiagnosticPath("share");
        if (Input.CaptureRegion(share.X, share.Y, share.Width, share.Height, shareShot))
        {
            _log.Info($"板书保存诊断：保存对话框 {share.Width}×{share.Height} @ {share.X},{share.Y}"
                + $" DPI={Native.GetDpiForWindow(new IntPtr(share.Handle))}，截图 {shareShot}");
        }

        // 150% 缩放下对话框是 1230×672，配方是 96 DPI 下的 820×448，差 1.5 倍。
        // 相对对话框的坐标必须按实际尺寸折算，否则会点到预览区/登录卡片上（面板当然不出现）。
        var (shareScaleX, shareScaleY) = _recipe.ScaleFor(share.Width, share.Height);
        int Rx(int v) => (int)Math.Round(v * shareScaleX);
        int Ry(int v) => (int)Math.Round(v * shareScaleY);
        _log.Info($"板书保存诊断：坐标比例 {shareScaleX:F2}×{shareScaleY:F2}"
            + $"（对话框 {share.Width}×{share.Height}，配方 {_recipe.SaveLocal.ShareWidth}×{_recipe.SaveLocal.ShareHeight}）");

        // 对话框可能只是弹出来但没拿到焦点，先切到前台，免得第一下点击被吞掉。
        Input.ForceForeground(share.Handle);
        Pause(150);

        // ClassInX 会把「保存至本地」面板贴着鼠标/对话框往下弹。150% 缩放下对话框
        // 本身就有 672 高、底边已经超出屏幕，“保存”按钮和勾选框会贴到任务栏上，
        // 也容易被右下角通知盖住。先把对话框整体往上拖，面板跟着上来。
        share = EnsureDialogOnScreen(share, screenW, screenH);

        // 记下点击前的窗口，点完只认“新冒出来的”那个，避免再把登录卡片/弹层当面板。
        var beforeWindows = WindowScanner.Scan()
            .Where(w => IsClassInProcess(w.ProcessName))
            .Select(w => w.Handle)
            .ToHashSet();
        var tile = FindSaveLocalTile(share)
                   ?? (share.X + Rx(_recipe.SaveLocal.SaveLocalX), share.Y + Ry(_recipe.SaveLocal.SaveLocalY));

        // 面板会按鼠标位置决定弹出方向：先移到对话框上方停一下再点图标，
        // 让面板尽量往上弹，避开任务栏和通知区。
        Input.MoveTo(share.X + share.Width / 2, share.Y + 28);
        Pause(300);
        Input.Click(tile.X, tile.Y);
        var panel = WaitForSavePanel(share, beforeWindows, tile, ct);
        if (panel is null)
        {
            // 把现场留下来：窗口清单 + 对话框截图，下次看日志就能判断是慢、点偏了还是界面变了。
            var screenShot = DiagnosticPath("nopanel");
            Input.CaptureRegion(0, 0, screenW, screenH, screenShot);
            _log.Info("板书保存诊断：10 秒内没等到保存面板；全屏截图 " + screenShot
                + "；ClassInX 可见窗口 " + DescribeWindows());
            Input.SendEscape();
            return Fail("没有弹出「保存至本地」面板（已等 10 秒）：可能是 ClassInX 反应慢，"
                + "或对话框布局变了。稍等再点一次；仍不行请把 logs 里的 board-diag 截图发出来", total, steps);
        }
        Step("弹出保存面板");

        // 不同机器/缩放下面板尺寸不一样（150% 缩放下配方 340×278 会变成 510×417），
        // 面板内坐标按宽高比例折算，不能直接用配方像素。
        var sx = panel.Width / (double)_recipe.SaveLocal.PanelWidth;
        var sy = panel.Height / (double)_recipe.SaveLocal.PanelHeight;
        int Px(int v) => (int)Math.Round(v * sx);
        int Py(int v) => (int)Math.Round(v * sy);

        _log.Info($"板书保存诊断：保存面板 {panel.Width}×{panel.Height} [{panel.ClassName}] @ {panel.X},{panel.Y}，"
            + $"按 {sx:F2}×{sy:F2} 折算坐标");

        if (Math.Abs(sx - 1) > 0.03 || Math.Abs(sy - 1) > 0.03)
        {
            var panelShot = DiagnosticPath("panel");
            Input.CaptureRegion(panel.X, panel.Y, panel.Width, panel.Height, panelShot);
            _log.Warn($"保存面板和配方不一致：{panel.Width}×{panel.Height} [{panel.ClassName}]，"
                + $"按 {sx:F2}×{sy:F2} 折算坐标，截图 {panelShot}");
        }

        // 刚出现时像素还没画好，先等采样稳定（连续两次一致）
        WaitStable(panel, 400, sx, sy);

        // 面板里优先按像素找勾选框行和绿色保存按钮：ClassInX 的面板高宽比和配方对不上
        // （150% 下 510×519，按比例推出来是 510×417），直接折算式点不准。
        var clicked = 0;
        var located = TryLocatePanelControls(panel, ref clicked, out var saveButton);
        if (located)
        {
            _log.Info($"板书保存诊断：视觉定位成功，保存按钮 @ {saveButton.X},{saveButton.Y}");
        }
        else
        {
            // 兜底：老版本界面/颜色变了时，仍按配方折算点击
            var boxes = new (string Name, int X, int Y)[]
            {
                (".edb", Px(_recipe.SaveLocal.EdbX), Py(_recipe.SaveLocal.CheckboxY)),
                (".png", Px(_recipe.SaveLocal.PngX), Py(_recipe.SaveLocal.CheckboxY)),
                (".pdf", Px(_recipe.SaveLocal.PdfX), Py(_recipe.SaveLocal.CheckboxY))
            };

            foreach (var box in boxes)
            {
                var (x, y) = (panel.X + box.X, panel.Y + box.Y);
                if (Input.IsChecked(x, y)) continue;

                Input.Click(x, y);
                clicked++;

                // 点完等界面重绘：最多 600ms 内读到勾选就算成功
                var ok = false;
                for (var i = 0; i < 12; i++)
                {
                    Pause(50);
                    if (Input.IsChecked(x, y)) { ok = true; break; }
                }

                if (!ok)
                {
                    CaptureFailure(panel, screenW, screenH, "checkbox");
                    ClosePanels(panel, share);
                    return Fail($"勾选框状态不对（{box.Name} 未能勾上），界面可能变了，请用「重新探测」后再试。"
                        + $"诊断截图已存到 {Paths.LogDir}（board-checkbox-*.png），发给我们能直接看出界面差在哪",
                        total, steps);
                }
            }
        }

        if (clicked > 0) Step($"补勾 {clicked} 个格式");
        Step("三种格式已确认");

        // 勾选格式后面板可能重排，点保存前再抓一次绿色按钮；抓不到才退回配方坐标。
        var (saveX, saveY) = located
            ? saveButton
            : (panel.X + Px(_recipe.SaveLocal.SaveButtonX), panel.Y + Py(_recipe.SaveLocal.SaveButtonY));
        var freshButton = FindSaveButton(panel);
        if (freshButton is not null)
        {
            (saveX, saveY) = freshButton.Value;
            located = true;
        }

        _log.Info($"板书保存诊断：点击保存 @ {saveX},{saveY}"
            + $"（视觉定位={located}，面板前台={Input.IsForeground(panel.Handle)}）");
        Input.ForceForeground(panel.Handle);
        Pause(120);
        var clickAt = DateTime.Now.AddMilliseconds(-300);
        Input.Click(saveX, saveY);

        // 有的机器上第一下点击只把面板激活、不触发按钮（尤其是自动保存时焦点不在 ClassInX）。
        // 等 1.2 秒：没新文件、面板还在、也没弹覆盖确认，就补点一次。
        var clickDeadline = Environment.TickCount64 + 1200;
        while (Environment.TickCount64 < clickDeadline)
        {
            if (NewFiles(clickAt).Count > 0 || WindowGone(panel)) break;
            Pause(60);
        }
        if (NewFiles(clickAt).Count == 0 && !WindowGone(panel)
            && FindOverwriteDialog(shareScaleX, shareScaleY) is null)
        {
            _log.Warn("板书保存诊断：第一次点保存没有产生文件，补点一次");
            Input.ForceForeground(panel.Handle);
            Pause(150);
            Input.Click(saveX, saveY);
        }

        // 覆盖确认：每个已存在的文件弹一次「…已经存在，是否替换它？」
        var confirmed = 0;
        var files = new List<string>();
        var deadline = DateTime.Now.AddSeconds(8);
        while (DateTime.Now < deadline)
        {
            var prompt = FindOverwriteDialog(shareScaleX, shareScaleY);
            if (prompt is not null)
            {
                Input.Click(prompt.X + (int)Math.Round(_recipe.Overwrite.YesX * shareScaleX),
                    prompt.Y + (int)Math.Round(_recipe.Overwrite.YesY * shareScaleY));
                confirmed++;
                Pause(40);
                continue;
            }

            files = NewFiles(startedAt);
            if (FilesComplete(files)) break;
            Pause(30);
        }
        if (confirmed > 0) Step($"确认覆盖 {confirmed} 次");

        // ClassInX 会先建出 0 字节的 .pdf/.png/.edb，再把内容写进去；
        // 0.8.0 起必须等到 PDF 有 %PDF- 头并且都写完了才算成功，否则老师拿到的是 0 kB 的板书。
        files = WaitFilesComplete(startedAt, TimeSpan.FromSeconds(15), ct);
        if (files.Count < 2)
        {
            var found = files.Count == 0 ? "没有发现新文件" : "只发现 " + string.Join("、", files.Select(Path.GetFileName));
            ClosePanels(panel, share);
            return Fail($"保存没有完成：{found}（目标目录 {SaveFolder}）", total, steps);
        }
        if (!FilesComplete(files))
        {
            var sizes = string.Join("、", files.OrderBy(x => x).Select(x => $"{Path.GetFileName(x)} {SizeOf(x)} 字节"));
            ClosePanels(panel, share);
            return Fail($"文件写了一半（{sizes}），请等 ClassInX 保存完再试一次。目标目录 {SaveFolder}", total, steps);
        }
        Step("文件已落盘");

        // ClassInX 点完「保存」后还会做收尾：有的版本先留在保存对话框里把 .edb/.png/.pdf 写完、
        // 锁释放掉，再自己把窗口收掉。文件非空不代表它已经放手；这时立刻结束进程，可能让最后
        // 一个文件只写了一半。所以先等这次定位到的保存窗口自然消失，再决定要不要关闭 ClassInX。
        var windowsGone = WaitForSaveWindows(panel, share, 3000, ct);
        if (!windowsGone)
        {
            // 等不到自然关闭再替它关：发 WM_CLOSE 后继续等，确认窗口真的没了才继续。
            ClosePanels(panel, share);
            windowsGone = WaitForSaveWindows(panel, share, 5000, ct);
            Step(windowsGone ? "保存窗口已关闭" : "保存窗口仍未关闭");
        }
        else
        {
            Step("保存窗口已自行关闭");
        }

        var cleared = false;
        var clearMessage = "";
        if (closeAfterSave)
        {
            if (!windowsGone)
            {
                // 窗口还在说明 ClassInX 还没放开文件。宁可留着它让老师手动关，也不在保存途中杀进程。
                return new BoardSaveResult(true, $"板书已保存（{files.Count} 个文件），但保存窗口没有消失，已保留 ClassInX 未关闭", (int)total.ElapsedMilliseconds, files, steps)
                {
                    Launched = launched,
                    Saved = true,
                    ClearMessage = "保存窗口没有消失，未清屏"
                };
            }

            var killed = KillClassIn();
            Step(killed ? "已关闭 ClassInX" : "关闭 ClassInX 失败（请手动关）");
            if (killed)
            {
                cleared = true;
                clearMessage = "关闭 ClassInX 已清屏";
            }

            if (!killed)
            {
                return new BoardSaveResult(true, $"板书已保存（{files.Count} 个文件），但没能关闭 ClassInX", (int)total.ElapsedMilliseconds, files, steps)
                {
                    Launched = launched,
                    Saved = true,
                    ClearMessage = "没能关闭 ClassInX，未清屏"
                };
            }
        }

        var clearWanted = clearAfterSave ?? (_config?.Invoke() ?? new BoardSaveConfig()).ClearAfterSave;
        if (!cleared && clearWanted)
        {
            var current = FindBoardWindow(screenW, screenH);
            if (current is null)
            {
                clearMessage = "板书窗口已关闭，无需清屏";
                cleared = true;
            }
            else
            {
                var (ok, message) = BoardScreenCleaner.TryClear(current, clearKey ?? (_config?.Invoke() ?? new BoardSaveConfig()).ClearKey, _log);
                cleared = ok;
                clearMessage = message;
                Step(ok ? "已清屏" : "清屏失败");
            }
        }
        else if (!clearWanted)
        {
            clearMessage = "保存后清屏已关闭";
        }

        _log.Info($"板书已保存：{string.Join("、", files.Select(Path.GetFileName))}，耗时 {total.ElapsedMilliseconds} ms");
        return new BoardSaveResult(true, $"板书已保存（{files.Count} 个文件，耗时 {total.ElapsedMilliseconds} ms）", (int)total.ElapsedMilliseconds, files, steps)
        {
            Launched = launched,
            Saved = true,
            Cleared = cleared,
            ClearMessage = clearMessage
        };
    }

    private BoardSaveResult Fail(string message, Stopwatch total, List<BoardSaveStep> steps, bool launched = false)
    {
        _log.Warn($"保存板书失败：{message}");
        return new BoardSaveResult(false, message, (int)total.ElapsedMilliseconds, Array.Empty<string>(), steps)
        {
            Launched = launched
        };
    }

    /// <summary>把最小化的 ClassInX 窗口还原（SwRestore），返回还原了几个。</summary>
    private static int RestoreMinimizedClassIn()
    {
        var restored = 0;
        foreach (var window in WindowScanner.Scan().Where(w =>
                     w.Visible && w.Minimized && IsClassInProcess(w.ProcessName)))
        {
            if (Native.ShowWindow(new IntPtr(window.Handle), Native.SwRestore)) restored++;
        }
        return restored;
    }

    /// <summary>ClassInX 是否有可见的顶层窗口（用来区分“还在启动/全隐藏”和“停在启动台”）。</summary>
    private static bool HasVisibleClassInWindows() => WindowScanner.Scan().Any(w =>
        w.Visible && IsClassInProcess(w.ProcessName));

    /// <summary>没等到板书时，把 ClassInX 的窗口（通常停在启动台）切到前台，省得老师找窗口。</summary>
    private static void BringClassInToFront()
    {
        // 最小化窗口的尺寸不可信，先还原再挑最大的那个。
        foreach (var minimized in WindowScanner.Scan().Where(w =>
                     w.Visible && w.Minimized && IsClassInProcess(w.ProcessName)))
        {
            Native.ShowWindow(new IntPtr(minimized.Handle), Native.SwRestore);
            Thread.Sleep(120);
        }

        var biggest = WindowScanner.Scan()
            .Where(w => w.Visible && IsClassInProcess(w.ProcessName))
            .OrderByDescending(w => (long)w.Width * w.Height)
            .FirstOrDefault();
        if (biggest is not null) Input.ForceForeground(biggest.Handle);
    }

    /// <summary>
    /// 板书窗口的标题形如 Classroom_0_0；ClassInX 的启动台 / 全屏壳窗口标题只有「ClassIn X」。
    /// 只按「铺满屏幕」挑会把最小化时冒出来的全屏壳当成板书窗口（然后 Ctrl+S 毫无反应），
    /// 所以标题必须以 Classroom 开头，再用是否铺满屏幕、面积大小排序。
    /// </summary>
    private static WindowInfo? FindBoardWindow(int screenW, int screenH)
    {
        var windows = WindowScanner.Scan();
        return windows
            .Where(w => w.Visible && IsClassInProcess(w.ProcessName))
            .Where(w => IsBoardTitle(w.Title))
            .OrderByDescending(w => w.CoversScreen(screenW, screenH))
            .ThenByDescending(w => (long)w.Width * w.Height)
            .FirstOrDefault();
    }

    private static bool IsBoardTitle(string title) =>
        title.StartsWith("Classroom", StringComparison.OrdinalIgnoreCase);

    /// <summary>给续用提示用：按当前屏幕找一个可见的 ClassInX 板书窗口；没有返回 null。</summary>
    public static WindowInfo? LocateBoardWindow()
    {
        var (width, height) = WindowScanner.ScreenSize();
        return FindBoardWindow(width, height);
    }

    /// <summary>按一次 Ctrl+S，然后等「保存和分享板书」对话框或小提示框出现。</summary>
    private WindowInfo? CtrlSAndWait(int screenW, int screenH, int waitMs, double uiScale, out WindowInfo? notice,
        CancellationToken ct = default)
    {
        // ClassInX 的面板位置跟着“按 Ctrl+S 时鼠标在哪”走。老师是从右下角托盘点的保存，
        // 指针停在屏幕底部，弹出的「保存和分享板书」对话框和「保存至本地」面板就一路贴到
        // 任务栏上，勾选框和保存按钮会被挡住。先把虚拟指针挪到屏幕上方，再按 Ctrl+S。
        Input.MoveTo(screenW / 2, Math.Max(72, screenH / 6));
        WaitOrThrow(ct, 180);
        Input.SendCtrlS();
        notice = null;
        var deadline = Environment.TickCount64 + waitMs;
        while (Environment.TickCount64 < deadline)
        {
            var share = FindShareDialog(screenW, screenH);
            if (share is not null) return share;
            notice = FindNoticeDialog(uiScale);
            if (notice is not null) return null;
            WaitOrThrow(ct, 30);
        }
        return null;
    }

    /// <summary>清掉 ClassInX 遗留的模态小提示框 / 保存对话框，避免主窗口被拒绝激活。</summary>
    private void CleanupStrayDialogs(int screenW, int screenH, double uiScale)
    {
        for (var i = 0; i < 3; i++)
        {
            var notice = FindNoticeDialog(uiScale);
            if (notice is not null)
            {
                var green = Input.FindGreenButton(notice.X, notice.Y, notice.Width, notice.Height);
                if (green is not null) Input.Click(green.Value.X, green.Value.Y);
                else Input.SendEscape();
                _log.Info("清掉了 ClassInX 遗留的提示框");
                Thread.Sleep(150);
                continue;
            }

            var share = FindShareDialog(screenW, screenH);
            if (share is not null)
            {
                Input.SendEscape();
                _log.Info("清掉了 ClassInX 遗留的保存对话框");
                Thread.Sleep(200);
                continue;
            }

            break;
        }
    }

    /// <summary>
    /// ClassInX 的小提示框（例如「黑板内容为空」）：宽 200–520、高 100–320，
    /// 并且标题/类名要像提示框。以前只按尺寸抓第一个，学生列表、资源库这种
    /// 同样大小的窗口会被当成提示框，然后被盲点“确定”（报告 55）。
    /// </summary>
    private static WindowInfo? FindNoticeDialog(double uiScale)
    {
        var minW = (int)Math.Round(200 * uiScale);
        var maxW = (int)Math.Round(520 * uiScale);
        var minH = (int)Math.Round(100 * uiScale);
        var maxH = (int)Math.Round(320 * uiScale);
        var (screenW, screenH) = WindowScanner.ScreenSize();
        return WindowScanner.Scan()
            .Where(w => w.Visible && IsClassInProcess(w.ProcessName))
            .Where(w => w.Width >= minW && w.Width <= maxW && w.Height >= minH && w.Height <= maxH)
            .Where(w => !IsBoardTitle(w.Title))
            .Where(w => w.Width < screenW * 0.9 || w.Height < screenH * 0.9)
            .Where(w => NoticeScore(w) > 0)
            .OrderByDescending(NoticeScore)
            .FirstOrDefault();
    }

    /// <summary>提示框的标题/类名线索；没有线索的窗口一律不点（宁可只按 Escape）。</summary>
    private static int NoticeScore(WindowInfo w)
    {
        var title = w.Title ?? "";
        var cls = w.ClassName ?? "";
        var score = 0;
        if (title.Contains("提示", StringComparison.Ordinal)) score += 4;
        if (title.Contains("确定", StringComparison.Ordinal)) score += 2;
        if (title.Contains("ClassIn", StringComparison.OrdinalIgnoreCase)) score += 2;
        if (cls.Contains("ClassIn", StringComparison.OrdinalIgnoreCase)) score += 2;
        if (cls == "#32770") score += 1;
        return score;
    }

    private WindowInfo? FindShareDialog(int screenW, int screenH)
    {
        var windows = WindowScanner.Scan();
        return windows.FirstOrDefault(w =>
            w.Visible && IsClassInProcess(w.ProcessName) &&
            (w.Title == "Form" || _recipe.MatchesShare(w.Width, w.Height)));
    }

    /// <summary>
    /// 点完「保存至本地」后等面板出现。学校一体机比测试机慢，这里最多等 10 秒；
    /// 2.5 秒还没出现就补点一次（第一次点击可能只是把对话框激活）。
    /// 面板尺寸按对话框的缩放比例推算；优先认“点完之后新出现”的窗口。
    /// </summary>
    private WindowInfo? WaitForSavePanel(WindowInfo share, HashSet<long> before, (int X, int Y) tile,
        CancellationToken ct = default)
    {
        var (expectedW, expectedH) = _recipe.ExpectedPanel(share.Width, share.Height);

        var startedAt = Environment.TickCount64;
        var reclicked = false;
        while (Environment.TickCount64 - startedAt < 10000)
        {
            var panel = FindSavePanel(expectedW, expectedH, before, share);
            if (panel is not null) return panel;

            if (!reclicked && Environment.TickCount64 - startedAt >= 2500)
            {
                reclicked = true;
                var (sw, sh) = WindowScanner.ScreenSize();
                var shot = DiagnosticPath("share-after-click");
                Input.CaptureRegion(0, 0, sw, sh, shot);
                _log.Info($"板书保存诊断：点「保存至本地」后 2.5 秒还没面板（预期 {expectedW}×{expectedH}），"
                    + $"先拍一张 {shot} 再补点一次");
                Input.Click(tile.X, tile.Y);
            }
            WaitOrThrow(ct, 120);
        }

        // 最后兜底：挑尺寸最接近预期的一个，不再随便抓第一个（那样会抓成登录卡片/弹层）。
        var fallback = WindowScanner.Scan()
            .Where(w => w.Visible && IsClassInProcess(w.ProcessName))
            .Where(w => w.Width is >= 200 and <= 1200 && w.Height is >= 150 and <= 1000)
            .Where(w => !w.Title.StartsWith("Classroom", StringComparison.OrdinalIgnoreCase))
            .Where(w => !(w.X == share.X && w.Y == share.Y && w.Width == share.Width && w.Height == share.Height))
            .Where(w => OverlapsShare(w, share))
            .OrderBy(w => Math.Abs(w.Width - expectedW) / (double)expectedW + Math.Abs(w.Height - expectedH) / (double)expectedH)
            .FirstOrDefault();
        if (fallback is not null)
        {
            _log.Warn($"保存面板尺寸和配方不一致（实际 {fallback.Width}×{fallback.Height}，预期 {expectedW}×{expectedH}，"
                + $"配方 {_recipe.SaveLocal.PanelWidth}×{_recipe.SaveLocal.PanelHeight}），按比例兜底");
        }
        return fallback;
    }

    private static string DescribeWindows() =>
        string.Join("；", WindowScanner.Scan()
            .Where(w => IsClassInProcess(w.ProcessName))
            .OrderByDescending(w => (long)w.Width * w.Height)
            .Take(8)
            .Select(w => $"{(string.IsNullOrEmpty(w.Title) ? "(无标题)" : w.Title)} {w.Width}×{w.Height}"
                + $" [{w.ClassName}]" + (w.Minimized ? "(最小化)" : "")));

    private static string DiagnosticPath(string tag) =>
        Path.Combine(Paths.LogDir, $"board-{tag}-{DateTime.Now:yyyyMMdd-HHmmss}.png");

    /// <summary>失败时把面板和整屏都拍下来（老师只要把 logs 里最新的 board-*.png 发过来）。</summary>
    private void CaptureFailure(WindowInfo panel, int screenW, int screenH, string tag)
    {
        var screenShot = DiagnosticPath(tag + "-screen");
        var panelShot = DiagnosticPath(tag + "-panel");
        Input.CaptureRegion(0, 0, screenW, screenH, screenShot);
        Input.CaptureRegion(panel.X, panel.Y, panel.Width, panel.Height, panelShot);
        _log.Info($"板书保存诊断：截图 {panelShot}、{screenShot}；窗口 " + DescribeWindows());
    }

    /// <summary>在保存对话框截图里找「保存至本地」的黄橙色圆图标，返回屏幕坐标；找不到返回 null 由调用方用配方坐标。</summary>
    private (int X, int Y)? FindSaveLocalTile(WindowInfo share)
    {
        try
        {
            using var bmp = Input.CaptureBitmap(share.X, share.Y, share.Width, share.Height);
            if (bmp is null) return null;

            var blobs = ScreenVision.FindBlobs(bmp, ScreenVision.IsYellow, 300)
                .Where(b => b.Width is >= 14 and <= 90 && b.Height is >= 14 and <= 90)
                .Where(b => b.CenterX > bmp.Width * 0.55 && b.CenterY < bmp.Height * 0.6)
                .OrderByDescending(b => b.Area)
                .ToList();
            if (blobs.Count == 0) return null;

            var tile = blobs[0];
            _log.Info($"板书保存诊断：视觉定位「保存至本地」图标 @ 对话框内 {tile.CenterX},{tile.CenterY}"
                + $"（{tile.Width}×{tile.Height}，{tile.Area} px），配方值 {_recipe.SaveLocal.SaveLocalX},{_recipe.SaveLocal.SaveLocalY}");
            return (share.X + tile.CenterX, share.Y + tile.CenterY);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 对话框底边超出屏幕时，抓住标题栏把它往上拖到完整可见，
    /// 这样贴着它下方弹出的「保存至本地」面板也会整体上移。
    /// </summary>
    private WindowInfo EnsureDialogOnScreen(WindowInfo share, int screenW, int screenH)
    {
        var overflow = share.Y + share.Height - (screenH - 12);
        if (overflow <= 8) return share;

        var newY = Math.Max(8, share.Y - overflow - 16);
        var grabX = share.X + Math.Min(240, Math.Max(80, share.Width / 3));
        var grabY = share.Y + 22;
        _log.Info($"板书保存诊断：对话框底边超出屏幕 {overflow}px，先拖到 y={newY}（保存面板随之上升）");
        try
        {
            Input.DragTo(grabX, grabY, grabX, newY + 22);
            Thread.Sleep(300);
            return FindShareDialog(screenW, screenH) ?? share with { Y = newY };
        }
        catch (Exception ex)
        {
            _log.Warn($"上移对话框失败（{ex.Message}），继续用原位");
            return share;
        }
    }

    /// <summary>
    /// 在面板截图里找勾选框那一行和绿色「保存」按钮。找到就把没勾的格式（一般是 .pdf）点掉，
    /// 保存按钮坐标通过 saveButton 返回；找不到返回 false，调用方退回配方坐标。
    /// </summary>
    private bool TryLocatePanelControls(WindowInfo panel, ref int clicked, out (int X, int Y) saveButton)
    {
        saveButton = default;
        try
        {
            using var bmp = Input.CaptureBitmap(panel.X, panel.Y, panel.Width, panel.Height);
            if (bmp is null) return false;

            var blobs = ScreenVision.FindBlobs(bmp, ScreenVision.IsGreen, 40);
            var buttons = blobs
                .Where(b => b.Width >= 50 && b.Height >= 18 && b.Area >= 600)
                .OrderByDescending(b => b.Area)
                .ToList();
            if (buttons.Count == 0) return false;

            var save = buttons[0];
            saveButton = (panel.X + save.CenterX, panel.Y + save.CenterY);

            // 勾选框：保存按钮上方、同一水平线上的小绿块
            var marks = blobs
                .Where(b => b.Area is >= 40 and <= 1500 && b.Width <= 45 && b.Height <= 45)
                .Where(b => b.CenterY < save.MinY)
                .ToList();
            if (marks.Count < 2) return true;

            var row = marks
                .GroupBy(m => m.CenterY / 10)
                .OrderByDescending(g => g.Count())
                .First()
                .OrderBy(m => m.CenterX)
                .ToList();
            if (row.Count < 2) return true;

            var step = row.Count >= 3
                ? (row[^1].CenterX - row[0].CenterX) / (row.Count - 1)
                : row[1].CenterX - row[0].CenterX;
            if (step <= 0 || step > bmp.Width / 2) return true;

            // 第三个框（.pdf）默认不勾：按前两个的间距推位置，点一下
            var pdfX = row[^1].CenterX + step;
            var pdfY = row[0].CenterY;
            if (pdfX < bmp.Width - 8 && !Input.IsChecked(panel.X + pdfX, panel.Y + pdfY))
            {
                Input.Click(panel.X + pdfX, panel.Y + pdfY);
                clicked++;
                Thread.Sleep(150);
            }

            _log.Info($"板书保存诊断：视觉定位勾选框 y={pdfY}（x={string.Join("/", row.Select(m => m.CenterX))}，间距 {step}），"
                + $"保存按钮 {save.Width}×{save.Height} @ 面板内 {save.CenterX},{save.CenterY}");
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 只找绿色「保存」按钮，不碰勾选框。勾选格式后版面可能变化，点保存前用它重新取一次坐标。
    /// </summary>
    private (int X, int Y)? FindSaveButton(WindowInfo panel)
    {
        try
        {
            using var bmp = Input.CaptureBitmap(panel.X, panel.Y, panel.Width, panel.Height);
            if (bmp is null) return null;

            var save = ScreenVision.FindBlobs(bmp, ScreenVision.IsGreen, 40)
                .Where(b => b.Width >= 50 && b.Height >= 18 && b.Area >= 600)
                .OrderByDescending(b => b.Area)
                .FirstOrDefault();
            if (save.Area <= 0) return null;

            return (panel.X + save.CenterX, panel.Y + save.CenterY);
        }
        catch
        {
            return null;
        }
    }

    private WindowInfo? FindSavePanel(int expectedW, int expectedH, HashSet<long>? before, WindowInfo share)
    {
        var windows = WindowScanner.Scan()
            .Where(w => w.Visible && IsClassInProcess(w.ProcessName))
            .Where(w => IsLikelyPanel(w, expectedW, expectedH) && OverlapsShare(w, share))
            .ToList();

        // 点完之后新出现的窗口优先（登录卡片/启动台这些老窗口不会被误选）。
        var fresh = before is null ? null : windows.Where(w => !before.Contains(w.Handle)).ToList();
        var match = fresh?.FirstOrDefault();
        if (match is not null) return match;

        return windows.OrderBy(w => Math.Abs(w.Width - expectedW) + Math.Abs(w.Height - expectedH)).FirstOrDefault();
    }

    /// <summary>
    /// 面板尺寸容差放宽：ClassInX 的面板高度会随路径/文字行数变（150% 下实测 510×519，按 1.5 推算只有 417），
    /// 所以宽度卡紧、高度只要求落在合理区间。
    /// </summary>
    private static bool IsLikelyPanel(WindowInfo w, int expectedW, int expectedH) =>
        w.Width >= expectedW * 0.8 && w.Width <= expectedW * 1.3 &&
        w.Height >= expectedH * 0.85 && w.Height <= expectedH * 2.0;

    /// <summary>面板是保存对话框里的子窗口，必须和对话框有足够的重叠（避免把别处的登录卡片当面板）。</summary>
    private static bool OverlapsShare(WindowInfo w, WindowInfo share)
    {
        var x1 = Math.Max(w.X, share.X);
        var y1 = Math.Max(w.Y, share.Y);
        var x2 = Math.Min(w.X + w.Width, share.X + share.Width);
        var y2 = Math.Min(w.Y + w.Height, share.Y + share.Height);
        if (x2 <= x1 || y2 <= y1) return false;
        var overlap = (long)(x2 - x1) * (y2 - y1);
        return overlap * 10 >= (long)w.Width * w.Height * 6;
    }

    private static bool NearSize(int actual, int expected) =>
        Math.Abs(actual - expected) <= Math.Max(12, (int)Math.Round(expected * 0.18));

    private WindowInfo? FindOverwriteDialog(double scaleX, double scaleY)
    {
        var expectedW = (int)Math.Round(_recipe.Overwrite.Width * scaleX);
        var expectedH = (int)Math.Round(_recipe.Overwrite.Height * scaleY);
        return WindowScanner.Scan().FirstOrDefault(w =>
            w.Visible && IsClassInProcess(w.ProcessName) &&
            NearSize(w.Width, expectedW) && NearSize(w.Height, expectedH));
    }

    private static void WaitStable(WindowInfo panel, int maxMs, double sx, double sy)
    {
        var deadline = DateTime.Now.AddMilliseconds(maxMs);
        var (x, y) = (panel.X + (int)Math.Round(25 * sx), panel.Y + (int)Math.Round(211 * sy));
        var previous = Input.Sample(x, y, 11, 11);
        while (DateTime.Now < deadline)
        {
            Thread.Sleep(40);
            var current = Input.Sample(x, y, 11, 11);
            if (Math.Abs(current.Mean - previous.Mean) < 1.5 && current.Green == previous.Green) return;
            previous = current;
        }
    }

    private static T? WaitFor<T>(Func<T?> probe, int timeoutMs, CancellationToken ct = default) where T : class
    {
        var deadline = DateTime.Now.AddMilliseconds(timeoutMs);
        while (DateTime.Now < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var value = probe();
            if (value is not null) return value;
            WaitOrThrow(ct, 25);
        }
        return null;
    }

    /// <summary>等到三个文件都真的写完：PDF 必须有 %PDF- 头，其余文件至少非空。</summary>
    private static List<string> WaitFilesComplete(DateTime since, TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.Now + timeout;
        var files = NewFiles(since);
        var lastSignature = "";
        var stableSince = DateTime.MinValue;
        while (DateTime.Now < deadline)
        {
            files = NewFiles(since);
            if (FilesComplete(files))
            {
                // 版本不同导出的文件数量不一样（2–4 个），不能写死 3 个；改成「PDF 完整 + 所有文件大小连续 400ms 不变」。
                var signature = string.Join("|", files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .Select(x => x + ":" + SizeOf(x)));
                if (signature == lastSignature)
                {
                    if ((DateTime.Now - stableSince).TotalMilliseconds >= 400) return files;
                }
                else
                {
                    lastSignature = signature;
                    stableSince = DateTime.Now;
                }
            }
            else
            {
                lastSignature = "";
            }
            WaitOrThrow(ct, 100);
        }
        return files;
    }

    private static bool FilesComplete(IReadOnlyList<string> files)
    {
        if (files.Count < 2) return false;
        var hasPdf = false;
        foreach (var file in files)
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext == ".pdf")
            {
                hasPdf = true;
                if (!BoardFileCheck.LooksComplete(file)) return false;
                continue;
            }

            if (SizeOf(file) <= 0) return false;
        }
        return hasPdf;
    }

    private static long SizeOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static List<string> NewFiles(DateTime since)
    {
        var result = new List<string>();
        try
        {
            if (!Directory.Exists(SaveFolder)) return result;
            foreach (var file in Directory.EnumerateFiles(SaveFolder))
            {
                try
                {
                    if (File.GetLastWriteTime(file) >= since) result.Add(file);
                }
                catch
                {
                    // 文件正在写，跳过
                }
            }
        }
        catch
        {
            // 目录暂时不可读
        }
        return result;
    }

    /// <summary>等到这次定位到的保存窗口真的消失（句柄销毁或不再可见），而不是只看文件大小。</summary>
    private static bool WaitForSaveWindows(WindowInfo? panel, WindowInfo? share, int timeoutMs,
        CancellationToken ct = default)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (WindowGone(panel) && WindowGone(share)) return true;
            WaitOrThrow(ct, 40);
        }
        return WindowGone(panel) && WindowGone(share);
    }

    /// <summary>可取消的 sleep：取消时抛 OperationCanceledException，让保存流程尽快收尾。</summary>
    private static void WaitOrThrow(CancellationToken ct, int ms)
    {
        if (ms <= 0) { ct.ThrowIfCancellationRequested(); return; }
        if (ct.WaitHandle.WaitOne(ms)) throw new OperationCanceledException(ct);
    }

    private static bool WindowGone(WindowInfo? window)
    {
        if (window is null) return true;

        // Qt 的 QDialog::done() 默认只是隐藏，不一定销毁句柄；用户看到窗口消失就算保存流程结束。
        var handle = new IntPtr(window.Handle);
        return !Native.IsWindow(handle) || !Native.IsWindowVisible(handle);
    }

    private static void ClosePanels(WindowInfo? panel, WindowInfo? share)
    {
        try
        {
            if (panel is not null) Native.PostMessage(new IntPtr(panel.Handle), Native.WmClose, IntPtr.Zero, IntPtr.Zero);
            if (share is not null) Native.PostMessage(new IntPtr(share.Handle), Native.WmClose, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // 关不掉就算了，下一次 Ctrl+S 会重新弹
        }
    }

    private static readonly string[] ProcessNames = { ProcessName, "ClassInX", "ClassIn" };

    /// <summary>
    /// 结束整个 ClassInX（含子进程），不问未保存内容。
    /// 返回 true 的条件是三个可能的进程名都不再存活——不能只看 "ClassIn X" 一个名字，
    /// 否则某些版本实际叫 ClassInX/ClassIn 时，明明已经退出却会报「关闭失败」。
    /// </summary>
    public static bool KillClassIn()
    {
        if (!AnyProcessRunning()) return true;

        foreach (var name in ProcessNames)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(3000);
                }
                catch
                {
                    // 进程可能已退出
                }
                finally
                {
                    p.Dispose();
                }
            }
        }

        // 给进程树留出收尾时间，再按「全部进程名」确认。
        for (var i = 0; i < 50; i++)
        {
            if (!AnyProcessRunning()) return true;
            Thread.Sleep(100);
        }
        return !AnyProcessRunning();
    }

    public static bool IsClassInRunning() => AnyProcessRunning();

    private static bool AnyProcessRunning()
    {
        foreach (var name in ProcessNames)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Length > 0) return true;
            }
            finally
            {
                foreach (var p in processes) p.Dispose();
            }
        }
        return false;
    }
}
