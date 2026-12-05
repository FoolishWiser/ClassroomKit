using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ClassroomKit.Core.Logging;
using ClassroomKit.Core.Model;
using ClassroomKit.Core.Weici;

namespace ClassroomKit.Agent.Weici;

/// <summary>
/// 维词自动领读：拉起/连接 Electron 的调试端口，注入 automation.js，再调用
/// window.__WAR.start(首词, 尾词, {pron, loop, dryRun})。
/// 只操作维词页面本身，不读取账号、密码，也不碰其它窗口。
/// </summary>
public sealed class WeiciRunner
{
    public const string DefaultAppPath = @"C:\Program Files\weici-teaching\weici-teaching.exe";
    private readonly AppLog _log;

    public WeiciRunner(AppLog log) => _log = log;

    private static int _running;

    /// <summary>同一时间只允许一次领读：UI 的按钮状态挡不住第二个入口/重复注入。</summary>
    public async Task<WeiciResult> RunAsync(WeiciConfig config, Action<string> log, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            return WeiciResult.Fail("ALREADY_RUNNING", "已有一次自动领读在运行，请先取消或等它结束");

        try
        {
            return await RunCoreAsync(config, log, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private async Task<WeiciResult> RunCoreAsync(WeiciConfig config, Action<string> log, CancellationToken ct)
    {
        // 配置对象是活的：启动/扫描可能要几十秒，期间面板改动不能影响这一次领读。
        config = JsonSerializer.Deserialize<WeiciConfig>(JsonSerializer.Serialize(config)) ?? config;

        var app = EnsureApp(config, log, ct);
        if (app is not null) return app;

        var list = await WeiciCdp.ListAsync(config.DebugPort, ct).ConfigureAwait(false);
        var all = WeiciCdp.Targets(list);
        if (all.Count == 0) return WeiciResult.Fail("NO_TARGET", "找不到维词窗口");
        var targets = all.Where(t => IsWeiciTarget(t.Url, t.Title)).ToList();
        if (targets.Count == 0)
            return WeiciResult.Fail("PORT_NOT_WEICI", $"调试端口 {config.DebugPort} 上的页面不是维词（可能被别的 Electron 程序占用），请换一个端口");

        var js = LoadScript();
        var primary = new List<string>();
        var navigable = new List<string>();

        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            using var cdp = new WeiciCdp();
            try
            {
                await cdp.ConnectAsync(target.WebSocketUrl, ct).ConfigureAwait(false);
                await cdp.EvalAsync(js, false, 8000, ct).ConfigureAwait(false);
                var probe = await cdp.EvalAsync("window.__WAR.probe()", false, 5000, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(probe);
                var root = doc.RootElement;
                var hasParent = root.TryGetProperty("hasParent", out var hp) && hp.ValueKind == JsonValueKind.True;
                var atLogin = root.TryGetProperty("atLogin", out var al) && al.ValueKind == JsonValueKind.True;
                var width = root.TryGetProperty("w", out var w) && w.TryGetInt32(out var wi) ? wi : 0;
                log($"窗口 宽={width} 状态={(hasParent ? "维克多页面" : atLogin ? "登录/主页" : "其他页面，跳过")}");
                if (hasParent) primary.Add(target.WebSocketUrl);
                else if (atLogin) navigable.Add(target.WebSocketUrl);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Info("维词窗口探测失败：" + ex.Message);
            }
        }

        var order = primary.Concat(navigable).ToList();
        if (order.Count == 0) return WeiciResult.Fail("NO_MAIN_WINDOW", "没有找到可操作的维词主界面");

        var expression = "(async function(){ var r = await window.__WAR.start(" +
            JsonSerializer.Serialize(config.FirstWord) + "," +
            JsonSerializer.Serialize(config.LastWord) + ",{" +
            "pron:" + JsonSerializer.Serialize(config.Pron) + "," +
            "loop:" + JsonSerializer.Serialize(config.Loop) + "," +
            "crossCategory:" + (config.CrossCategory ? "true" : "false") + "," +
            "dryRun:" + (config.DryRun ? "true" : "false") + "}); return JSON.stringify(r); })()";

        // 跨分类最多要翻 85 个单元，240 秒不够；超时后页面可能已经进入设置页，所以取消/超时都要尽力停一次。
        var timeoutMs = config.CrossCategory ? 900000 : 240000;
        Exception? last = null;
        foreach (var ws in order)
        {
            ct.ThrowIfCancellationRequested();
            using var cdp = new WeiciCdp();
            try
            {
                await cdp.ConnectAsync(ws, ct).ConfigureAwait(false);
                await cdp.EvalAsync(js, false, 8000, ct).ConfigureAwait(false);
                var raw = await cdp.EvalAsync(expression, true, timeoutMs, ct).ConfigureAwait(false);
                var parsed = Parse(raw);
                if (parsed.Code is "NEED_LOGIN" or "NO_VICTOR_PAGE")
                {
                    log("这个窗口还没登录，换下一个窗口");
                    continue;
                }

                return parsed;
            }
            catch (OperationCanceledException)
            {
                // ct 取消时页面里的 start() 还在跑：原连接已被取消，必须新开一条连接发 stop。
                await TryStopAsync(ws).ConfigureAwait(false);
                throw;
            }
            catch (TimeoutException ex)
            {
                // 页面脚本超时也可能已经点过「开始」：用新连接请求停止，别让它在后台继续领读。
                await TryStopAsync(ws).ConfigureAwait(false);
                last = ex;
                log("页面脚本超时，已请求停止（页面可能仍在执行，请先在维词里点停止再重试）：" + ex.Message);
            }
            catch (Exception ex)
            {
                last = ex;
                log("窗口执行失败：" + ex.Message);
            }
        }

        return WeiciResult.Fail("FAILED", last?.Message ?? "没有窗口能执行领读");
    }

    private static async Task TryStopAsync(string webSocketUrl)
    {
        try
        {
            using var cdp = new WeiciCdp();
            using var stopCts = new CancellationTokenSource(3000);
            await cdp.ConnectAsync(webSocketUrl, stopCts.Token).ConfigureAwait(false);
            await cdp.EvalAsync("window.__WAR.stop()", false, 1500, stopCts.Token).ConfigureAwait(false);
        }
        catch { /* 页面已关闭或端口已断时尽力而为 */ }
    }

    private static WeiciResult Parse(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
            var code = root.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
            var message = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            if (message.Length == 0) message = Describe(code, root);
            return new WeiciResult(ok, code, message, raw);
        }
        catch
        {
            return new WeiciResult(false, "BAD_RESULT", raw, raw);
        }
    }

    private static string Describe(string code, JsonElement root) => code switch
    {
        "STARTED" => DescribeStarted(root),
        "READY" => "已到领读设置页（试运行没有点开始）",
        "NEED_CREDENTIALS" => "维词登录页是空账号密码；请先在维词里登录一次",
        "LOGIN_FAILED" => "维词登录失败，请先在维词里手动登录",
        "NEED_LOGIN" => "维词还没登录",
        "NO_VICTOR_PAGE" => "当前页面不是维克多词表页",
        "WORD_NOT_FOUND" => "没找到指定的首词或尾词；请检查拼写或换一个单元",
        "NO_FIRST_WORD" => "首词不能为空",
        "NO_START_BUTTON" => "没有找到「开始」按钮，本次没有真正开始领读",
        "START_NOT_CONFIRMED" => "点了「开始」但设置对话框没有关闭，本次没有真正开始领读",
        "ALREADY_RUNNING" => "已经有一次自动领读在运行，请先取消或等它结束",
        "SETTING_NOT_APPLIED" => "发音或播放次数没有设置成功，请确认维词版本里的选项文字是否变了",
        "STOPPED" => "已按请求停止领读",
        "PORT_NOT_WEICI" => "调试端口上的页面不是维词，可能被别的程序占用",
        "ORDER_REVERSED" => "首词在尾词后面，请对调",
        "UNIT_NOT_LOADED" => "单元没有加载完成",
        "SELECT_MISMATCH" => "勾选词数与目标不一致",
        "NO_UNITS" => "词表里没有单元",
        "NO_WEICI_MENU" => "左侧菜单里没有找到「维词」；请确认已登录、菜单已加载",
        "NO_BOOK" => "没有取到书籍列表；请确认网络和登录状态",
        "BOOK_LIST_FAILED" => "读取书籍列表失败；请确认维词已登录后重试",
        "NO_BOOK_CHANGE" => "当前维词版本不支持自动切书；请手动切到维词页后重试",
        "BOOK_CHANGE_FAILED" => "自动切换到《新高中英语词汇》失败；请手动切到维词页后重试",
        "CATEGORY_API_MISSING" => "这个维词版本没有切换分类的接口；请关掉「自动跨分类」或手动切到目标分类后重试",
        "CATEGORY_FAILED" => "读取维词分类失败；请确认网络和登录状态后重试",
        "NO_DIALOG" => "没有弹出「领读/默写设置」对话框",
        "NEED_DEBUG_PORT" => "维词已经运行但没有调试端口，请先完全退出再重试",
        "NO_APP" => "找不到或启动不了维词主程序",
        _ => ""
    };

    /// <summary>把页面脚本算好的区间写进提示，老师才知道这次到底领了哪一段。</summary>
    private static string DescribeStarted(JsonElement root)
    {
        var unit = root.TryGetProperty("unit", out var u) ? u.GetString() ?? "" : "";
        var count = root.TryGetProperty("count", out var c) && c.TryGetInt32(out var n) ? n : 0;
        if (unit.Length == 0 || count <= 0) return "已开始领读";

        var cross = root.TryGetProperty("cross", out var cr) && cr.ValueKind == JsonValueKind.True;
        if (cross) return $"已开始领读：{unit}（跨单元），共 {count} 词";

        var firstPos = root.TryGetProperty("firstPos", out var fp) && fp.TryGetInt32(out var f) ? f : 0;
        var lastPos = root.TryGetProperty("lastPos", out var lp) && lp.TryGetInt32(out var l) ? l : 0;
        if (firstPos <= 0 || lastPos <= 0) return $"已开始领读：{unit}，共 {count} 词";
        return $"已开始领读：{unit} 第 {firstPos} 个词 → 第 {lastPos} 个词，共 {count} 词";
    }

    private WeiciResult? EnsureApp(WeiciConfig config, Action<string> log, CancellationToken ct)
    {
        var port = config.DebugPort;
        var list = WeiciCdp.ListAsync(port, ct).GetAwaiter().GetResult();
        var existing = WeiciCdp.Targets(list);
        if (existing.Count > 0)
        {
            if (!existing.Any(t => IsWeiciTarget(t.Url, t.Title)))
                return WeiciResult.Fail("PORT_NOT_WEICI", $"调试端口 {port} 已被别的程序占用，请换一个端口");
            log("已连接运行中的维词程序");
            return null;
        }

        if (Process.GetProcessesByName("weici-teaching").Length > 0)
            return WeiciResult.Fail("NEED_DEBUG_PORT", "维词已经在运行，但没有开启调试端口；请先完全退出维词，再用「一键启动」重开");

        var app = string.IsNullOrWhiteSpace(config.AppPath) ? DefaultAppPath : config.AppPath.Trim();
        if (!File.Exists(app)) return WeiciResult.Fail("NO_APP", "找不到维词主程序：" + app);

        log("正在启动维词程序（调试模式）…");
        Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", null);
        var psi = new ProcessStartInfo(app, $"--remote-debugging-port={port}")
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(app) ?? ""
        };
        Process? started = null;
        try { started = Process.Start(psi); }
        catch (Exception ex)
        {
            return WeiciResult.Fail("NO_APP", "启动维词失败：" + ex.Message);
        }

        for (var i = 0; i < 60; i++)
        {
            ct.WaitHandle.WaitOne(800);
            ct.ThrowIfCancellationRequested();
            var probe = WeiciCdp.ListAsync(port, ct).GetAwaiter().GetResult();
            if (WeiciCdp.Targets(probe).Count > 0)
            {
                log($"维词已启动（调试端口 {port}）；首次使用请先登录");
                Thread.Sleep(2500);
                return null;
            }
        }

        // 是我们拉起来的进程就收回去，别在后台留一个没有调试端口的维词。
        try { if (started is { HasExited: false }) started.Kill(); } catch { }
        return WeiciResult.Fail("NO_APP", "等待维词调试端口超时，已关闭本次启动的维词；请确认安装路径和端口后重试");
    }

    private static bool IsWeiciTarget(string url, string title)
    {
        var text = (url + " " + title).ToLowerInvariant();
        return text.Contains("weici") || text.Contains("victor");
    }

    private static string LoadScript()
    {
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.EndsWith("automation.js", StringComparison.OrdinalIgnoreCase)) continue;
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream is null) continue;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        throw new InvalidOperationException("内嵌的 automation.js 不存在");
    }
}
