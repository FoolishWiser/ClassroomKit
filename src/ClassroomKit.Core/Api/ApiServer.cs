using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClassroomKit.Core.Board;
using ClassroomKit.Core.Config;
using ClassroomKit.Core.Hotspot;
using ClassroomKit.Core.Http;
using ClassroomKit.Core.Lesson;
using ClassroomKit.Core.Logging;
using ClassroomKit.Core.Model;
using ClassroomKit.Core.Update;

namespace ClassroomKit.Core.Api;

/// <summary>把 HTTP 请求映射到守护状态 / 配置 / 动作。</summary>
public sealed class ApiServer
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ConfigStore _config;
    private readonly AppLog _log;
    private readonly string _version;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;

    private HotspotGuard? _guard;

    public ApiServer(ConfigStore config, AppLog log, string version)
    {
        _config = config;
        _log = log;
        _version = version;
    }

    public string? Token => _config.Current.Token;

    /// <summary>fix-peers：force=true 表示调用方已确认可以断开当前在线设备。</summary>
    public Func<bool, CancellationToken, Task<(bool Ok, string Message, bool Throttled)>>? FixPeersAsync { get; set; }
    public Func<CancellationToken, Task<(bool Ok, string Message)>>? LaunchBcuAsync { get; set; }
    public Action? RequestExit { get; set; }
    public Func<object>? GetUplinks { get; set; }
    public Func<bool, (bool Ok, string Message)>? Uninstall { get; set; }
    /// <summary>冲突检测（参数：是否强制忽略冷却）。</summary>
    public Func<bool, (bool Ok, string Message)>? ConflictCheck { get; set; }
    /// <summary>板书/冲突相关状态。</summary>
    public Func<object>? GetBoard { get; set; }
    /// <summary>按用户选择处理冲突（keep-both/keep-classin/keep-seewo/keep-none）。</summary>
    public Func<string, (bool Ok, string Message)>? ConflictChoice { get; set; }
    /// <summary>预览冲突提示窗（不执行任何关闭动作）。</summary>
    public Func<(bool Ok, string Message)>? PreviewConflict { get; set; }
    public Action<UserSettings>? ApplySettings { get; set; }
    public Action<bool>? ApplyPolicy { get; set; }
    /// <summary>升级状态快照（GET /api/update）。</summary>
    public Func<object>? GetUpdate { get; set; }
    /// <summary>检查 GitHub 更新（参数：是否强制刷新），返回状态快照。</summary>
    public Func<bool, CancellationToken, Task<object>>? CheckUpdateAsync { get; set; }
    /// <summary>后台下载并安装新版本，立即返回当前状态。</summary>
    /// <summary>升级：后台下载 → 静默安装；调用本身立刻返回当前状态。</summary>
    public Func<CancellationToken, Task<object>>? StartUpgrade { get; set; }
    /// <summary>hosts 加速状态（GET /api/hosts）。</summary>
    public Func<object>? GetHosts { get; set; }
    /// <summary>手动刷新加速记录并写入 hosts（force=true 表示忽略「已能直连」的判断）。</summary>
    public Func<bool, CancellationToken, Task<(bool Ok, string Message)>>? RefreshHosts { get; set; }
    /// <summary>还原 hosts（删掉受管区块）。</summary>
    public Func<CancellationToken, Task<(bool Ok, string Message, bool Pending)>>? RestoreHosts { get; set; }
    /// <summary>安装/修复 SYSTEM 护航任务（会弹一次管理员授权）。</summary>
    public Func<(bool Ok, string Message)>? InstallService { get; set; }
    /// <summary>课表状态（GET /api/lesson）。</summary>
    public Func<object>? GetLesson { get; set; }
    /// <summary>ClassIsland 插件推送的课表快照。</summary>
    public Func<LessonSnapshot, (bool Ok, string Message)>? AcceptLesson { get; set; }
    /// <summary>清空课表状态（插件退出、课表被关掉）。</summary>
    public Action? ClearLesson { get; set; }
    /// <summary>保存板书并可选按上一节课改名（参数：保存后关闭、按课表改名、是否清屏）。</summary>
    public Func<bool, bool, bool?, BoardSaveOutcome>? SaveBoardNamed { get; set; }
    /// <summary>课后自动保存的当前状态（1.0.0 起）。</summary>
    public Func<BoardAutoSaveState>? GetBoardAutoSave { get; set; }
    /// <summary>课后自动保存动作：preview / cancel。</summary>
    public Func<string, (bool Ok, string Message)>? BoardAutoSaveAction { get; set; }
    /// <summary>一键自检报告（GET /api/diagnose）。</summary>
    public Func<CancellationToken, Task<object>>? Diagnose { get; set; }
    /// <summary>检查网络并按需复位网卡/重开热点（0.8.3）；返回是否成功与说明。</summary>
    public Func<CancellationToken, Task<(bool Ok, string Message)>>? RepairNetwork { get; set; }

    public sealed record UserSettings(string Ssid, string Passphrase, int TargetClients, bool AllowWifiUplink, string UplinkMode, bool FallbackToLan);

    public void AttachGuard(HotspotGuard guard) => _guard = guard;

    public async Task<HttpResponse> HandleAsync(HttpRequest request, CancellationToken ct)
    {
        try
        {
            if (request.Method == "OPTIONS") return new HttpResponse { Status = 204 };

            if (request.Path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAuthorized(request)) return HttpResponse.Text("unauthorized", 401);
                return await HandleApiAsync(request, ct);
            }

            // 0.8.2 起不再提供网页面板：除 /api 外一律 404，避免留下可被探测的静态目录。
            return HttpResponse.Text("not found", 404);
        }
        catch (Exception ex)
        {
            _log.Error($"API {request.Method} {request.Path} 异常：{ex.Message}");
            return HttpResponse.Text("internal error", 500);
        }
    }

    private bool IsAuthorized(HttpRequest request)
    {
        var expected = Token;
        if (string.IsNullOrEmpty(expected)) return false;
        // 只认请求头：URL 里的令牌会进日志、Referer 和浏览器历史。
        var supplied = request.Header("X-Token");
        if (string.IsNullOrEmpty(supplied)) return false;
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(supplied);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private async Task<HttpResponse> HandleApiAsync(HttpRequest request, CancellationToken ct)
    {
        var path = request.Path.TrimEnd('/').ToLowerInvariant();
        if (path.Length == 0) path = "/api";

        switch (path)
        {
            case "/api/state":
                return HttpResponse.Json(JsonSerializer.Serialize(StateDto(), Json));

            case "/api/uplinks":
            {
                var dto = GetUplinks?.Invoke() ?? new { mode = "auto", candidates = Array.Empty<object>() };
                return HttpResponse.Json(JsonSerializer.Serialize(dto, Json));
            }

            case "/api/board":
            {
                var dto = GetBoard?.Invoke() ?? new { };
                return HttpResponse.Json(JsonSerializer.Serialize(dto, Json));
            }

            case "/api/clients":
                return HttpResponse.Json(JsonSerializer.Serialize(ClientsDto(), Json));

            case "/api/logs":
            {
                var take = 100;
                if (int.TryParse(request.QueryValue("take"), out var t)) take = Math.Clamp(t, 1, 400);
                var lines = _log.Snapshot(take).Select(e => e.Format()).ToArray();
                return HttpResponse.Json(JsonSerializer.Serialize(new { lines }, Json));
            }

            case "/api/health":
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok = true, version = _version }, Json));

            case "/api/policy":
                return await PostAsync(request, body =>
                {
                    var enabled = ReadBool(body, "enabled") ?? throw new ApiException("缺少 enabled");
                    ApplyPolicy?.Invoke(enabled);
                    _log.Info($"Web UI 设置策略：{(enabled ? "开" : "关")}");
                    return new { ok = true, enabled };
                });

            case "/api/settings":
                return await PostAsync(request, body =>
                {
                    var cfg = _config.Current.Hotspot;
                    var ssid = ReadString(body, "ssid") ?? cfg.Ssid;
                    var pass = ReadString(body, "passphrase") ?? cfg.Passphrase;
                    var target = ReadInt(body, "targetClients") ?? cfg.TargetClients;
                    var allowWifi = ReadBool(body, "allowWifiUplink") ?? cfg.AllowWifiUplink;
                    var uplinkMode = ReadString(body, "uplinkMode") ?? _config.Current.Uplink.Mode;
                    var fallback = ReadBool(body, "fallbackToLan") ?? _config.Current.Uplink.FallbackToLan;

                    if (ssid.Length is < 1 or > 32) throw new ApiException("SSID 需 1–32 字符");
                    if (pass.Length is < 8 or > 63) throw new ApiException("密码需 8–63 字符");
                    if (target is < 1 or > 64) throw new ApiException("目标容量需 1–64");

                    ApplySettings?.Invoke(new UserSettings(ssid, pass, target, allowWifi, uplinkMode, fallback));
                    return new { ok = true };
                });

            case "/api/hosts":
                return HttpResponse.Json(JsonSerializer.Serialize(GetHosts?.Invoke() ?? new { supported = false }, Json));

            case "/api/lesson":
                return await HandleLessonAsync(request);

            case "/api/board-autosave":
                return await HandleBoardAutoSaveAsync(request);

            case "/api/update":
                return await HandleUpdateAsync(request, ct);

            case "/api/action":
                return await HandleActionAsync(request, ct);

            default:
                return HttpResponse.NotFound();
        }
    }

    /// <summary>GET 取当前状态；POST action=preview / cancel。</summary>
    private Task<HttpResponse> HandleBoardAutoSaveAsync(HttpRequest request)
    {
        if (request.Method == "GET")
        {
            var state = GetBoardAutoSave?.Invoke() ?? BoardAutoSaveState.Idle(DateTimeOffset.Now);
            return Task.FromResult(HttpResponse.Json(JsonSerializer.Serialize(state, Json)));
        }

        if (request.Method != "POST") return Task.FromResult(HttpResponse.Text("method not allowed", 405));
        if (BoardAutoSaveAction is null) return Task.FromResult(HttpResponse.Text("not supported", 409));

        var fields = ReadFields(request);
        if (!fields.TryGetValue("action", out var value) || string.IsNullOrWhiteSpace(value))
            return Task.FromResult(HttpResponse.Text("action required: preview / cancel", 400));
        var action = value.Trim().ToLowerInvariant();
        var (ok, message) = BoardAutoSaveAction(action);
        var current = GetBoardAutoSave?.Invoke() ?? BoardAutoSaveState.Idle(DateTimeOffset.Now);
        return Task.FromResult(HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, message, state = current }, Json), ok ? 200 : 400));
    }

    /// <summary>GET 取状态；POST action=check 检查更新，action=upgrade 后台下载并安装。</summary>
    private async Task<HttpResponse> HandleUpdateAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.Method == "GET")
        {
            return HttpResponse.Json(JsonSerializer.Serialize(GetUpdate?.Invoke() ?? new { phase = "unsupported" }, Json));
        }

        if (request.Method != "POST") return HttpResponse.Text("method not allowed", 405);

        var fields = ReadFields(request);
        var action = fields.TryGetValue("action", out var a) ? a.Trim().ToLowerInvariant() : "check";
        var force = !fields.TryGetValue("force", out var f) || f is "1" or "true" or "on" or "yes";

        switch (action)
        {
            case "check":
            {
                if (CheckUpdateAsync is null) return HttpResponse.Text("not supported", 409);
                var status = await CheckUpdateAsync(force, ct);
                return HttpResponse.Json(JsonSerializer.Serialize(status, Json));
            }

            case "upgrade":
            {
                if (StartUpgrade is null) return HttpResponse.Text("not supported", 409);
                _log.Info("面板请求升级：开始后台下载并安装");
                var upgradeStatus = await StartUpgrade(ct);
                return HttpResponse.Json(JsonSerializer.Serialize(upgradeStatus, Json));
            }

            default:
                return HttpResponse.Text("unknown update action", 400);
        }
    }

    /// <summary>GET 取课表状态；POST 由 ClassIsland 插件推送快照，action=clear 清空。</summary>
    private Task<HttpResponse> HandleLessonAsync(HttpRequest request)
    {
        if (request.Method == "GET")
        {
            var dto = GetLesson?.Invoke() ?? new { available = false };
            return Task.FromResult(HttpResponse.Json(JsonSerializer.Serialize(dto, Json)));
        }

        if (request.Method != "POST") return Task.FromResult(HttpResponse.Text("method not allowed", 405));

        var fields = ReadFields(request);
        if (fields.TryGetValue("action", out var clearAction) &&
            clearAction.Trim().Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            ClearLesson?.Invoke();
            _log.Info("课表状态已清空（ClassIsland 插件退出或课表关闭）");
            return Task.FromResult(HttpResponse.Json(JsonSerializer.Serialize(new { ok = true, action = "clear" }, Json)));
        }

        if (AcceptLesson is null) return Task.FromResult(HttpResponse.Text("not supported", 409));

        var snapshot = ParseLessonSnapshot(fields);
        var (ok, message) = AcceptLesson(snapshot);
        return Task.FromResult(HttpResponse.Json(
            JsonSerializer.Serialize(new { ok, message, state = snapshot.State }, Json), ok ? 200 : 400));
    }

    private static LessonSnapshot ParseLessonSnapshot(Dictionary<string, string> fields)
    {
        static string? Text(Dictionary<string, string> f, string key) =>
            f.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        static int Int(Dictionary<string, string> f, string key, int fallback) =>
            f.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : fallback;
        static bool Bool(Dictionary<string, string> f, string key) =>
            f.TryGetValue(key, out var v) && v is "1" or "true" or "on" or "yes";
        static DateTimeOffset? Moment(Dictionary<string, string> f, string key)
        {
            if (Text(f, key) is not { } raw) return null;
            return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var parsed) ? parsed : null;
        }

        return LessonSnapshot.FromClassIsland(
            state: (Text(fields, "state") ?? LessonStates.None).ToLowerInvariant(),
            currentSubject: Text(fields, "currentSubject"),
            nextSubject: Text(fields, "nextSubject"),
            previousSubject: Text(fields, "previousSubject"),
            nextStartAt: Moment(fields, "nextStartAt"),
            secondsToNext: Int(fields, "secondsToNext", 0),
            lessonIndex: Int(fields, "lessonIndex", 0),
            planLoaded: Bool(fields, "planLoaded"),
            at: Moment(fields, "at") ?? DateTimeOffset.Now,
            subjects: SplitSubjects(Text(fields, "subjects") ?? ""),
            previousLessonIndex: Int(fields, "previousLessonIndex", 0),
            nextLessonIndex: Int(fields, "nextLessonIndex", 0),
            currentStartAt: Moment(fields, "currentStartAt"),
            currentEndAt: Moment(fields, "currentEndAt"),
            nextEndAt: Moment(fields, "nextEndAt"),
            ordinalReliable: !fields.ContainsKey("ordinalReliable") || Bool(fields, "ordinalReliable")) with
        {
            PluginDir = Text(fields, "pluginDir"),
            PluginVersion = Text(fields, "pluginVersion")
        };
    }

    private static bool IsOn(string text) => text is "1" or "true" or "on" or "yes";

    /// <summary>把请求体解析成字段表：支持 JSON 对象、x-www-form-urlencoded，以及 ?a=b 查询串。</summary>
    private static Dictionary<string, string> ReadFields(HttpRequest request)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in request.Query) fields[kv.Key] = kv.Value;

        var body = request.BodyText.Trim();
        if (body.Length == 0) return fields;

        if (body.StartsWith('{'))
        {
            try
            {
                foreach (var prop in JsonDocument.Parse(body).RootElement.EnumerateObject())
                {
                    fields[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString() ?? "",
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        JsonValueKind.Null => "",
                        // 字符串数组（插件推上来的 subjects）拼成逗号分隔的文本，交给下游自己拆
                        JsonValueKind.Array => JoinStrings(prop.Value),
                        _ => prop.Value.ToString()
                    };
                }
            }
            catch { /* 非法 JSON 就当没有体 */ }
            return fields;
        }

        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = pair.IndexOf('=');
            var k = i < 0 ? pair : pair[..i];
            var v = i < 0 ? "" : pair[(i + 1)..];
            fields[Uri.UnescapeDataString(k.Replace('+', ' '))] = Uri.UnescapeDataString(v.Replace('+', ' '));
        }
        return fields;
    }

    /// <summary>
    /// 把字符串数组拼成逗号分隔的文本（插件推来的 subjects 就是这种）。
    /// 数组里混进非字符串元素时退回原来的 JSON 文本，让按 JSON 解析的调用方保持原行为。
    /// </summary>
    private static string JoinStrings(JsonElement array)
    {
        var parts = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Null) continue;
            if (item.ValueKind != JsonValueKind.String) return array.ToString();
            parts.Add(item.GetString() ?? "");
        }

        return string.Join(",", parts);
    }

    private async Task<HttpResponse> HandleActionAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.Method != "POST") return HttpResponse.Text("method not allowed", 405);
        var action = ReadFields(request).TryGetValue("action", out var a) ? a : "";

        switch (action)
        {
            case "start":
                ApplyPolicy?.Invoke(true);
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok = true, action, message = "已开启" }, Json));

            case "stop":
                ApplyPolicy?.Invoke(false);
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok = true, action, message = "已关闭" }, Json));

            case "ensure":
                ApplyPolicy?.Invoke(true);
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok = true, action, message = "已确保开启" }, Json));

            case "fix-peers":
            {
                if (FixPeersAsync is null) return HttpResponse.Text("not supported", 409);
                var force = ReadFields(request).TryGetValue("force", out var fv) &&
                            (fv is "1" or "true" or "on" or "yes");
                var (ok, message, throttled) = await FixPeersAsync(force, ct);
                _log.Info($"修复设备上限：{message}");
                var response = HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, message }, Json),
                    throttled ? 429 : ok ? 200 : 500);
                if (throttled) response.Headers["Retry-After"] = "30";
                return response;
            }

            case "bcu":
            {
                if (LaunchBcuAsync is null) return HttpResponse.Text("not supported", 409);
                var (ok, message) = await LaunchBcuAsync(ct);
                _log.Info($"拉起 BCU：{message}");
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, message }, Json), ok ? 200 : 500);
            }

            case "uninstall":
            {
                if (Uninstall is null) return HttpResponse.Text("not supported", 409);
                var keepData = ReadFields(request).TryGetValue("keepData", out var kd) &&
                               (kd is "1" or "true" or "on" or "yes");
                var (ok, message) = Uninstall(keepData);
                _log.Warn($"自我卸载：{message}");
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, message }, Json), ok ? 200 : 500);
            }

            case "save-classin-board":
            {
                if (SaveBoardNamed is null) return HttpResponse.Text("not supported", 409);
                var close = _config.Current.BoardSave.CloseAfterSave;
                var fields = ReadFields(request);
                if (fields.TryGetValue("closeAfterSave", out var c))
                    close = c is "1" or "true" or "on" or "yes";
                var outcome = SaveBoardNamed(close, _config.Current.BoardSave.NameWithLesson, null);
                _log.Info($"保存 ClassInX 板书：{outcome.Message}");
                return HttpResponse.Json(JsonSerializer.Serialize(new
                {
                    ok = outcome.Ok, saved = outcome.Saved, cleared = outcome.Cleared,
                    clearMessage = outcome.ClearMessage, archiveOk = outcome.ArchiveOk,
                    action, message = outcome.Message
                }, Json), outcome.Ok ? 200 : 500);
            }

            case "conflict-check":
            {
                if (ConflictCheck is null) return HttpResponse.Text("not supported", 409);
                var force = false;
                if (ReadFields(request).TryGetValue("force", out var f)) force = f is "1" or "true" or "on" or "yes";
                var (ok, message) = ConflictCheck(force);
                _log.Info($"板书冲突检测：{message}");
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, message }, Json), ok ? 200 : 409);
            }

            case "conflict-choice":
            {
                if (ConflictChoice is null) return HttpResponse.Text("not supported", 409);
                if (!ReadFields(request).TryGetValue("choice", out var choice) || string.IsNullOrWhiteSpace(choice))
                    throw new ApiException("缺少 choice 参数");
                var (ok, message) = ConflictChoice(choice.Trim());
                _log.Info($"板书冲突选择：{choice} → {message}");
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, choice, message }, Json), ok ? 200 : 500);
            }

            case "conflict-preview":
            {
                if (PreviewConflict is null) return HttpResponse.Text("not supported", 409);
                var (ok, message) = PreviewConflict();
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, message }, Json), ok ? 200 : 500);
            }

            case "rename-ssid":
            {
                var fields = ReadFields(request);
                var ssid = fields.TryGetValue("ssid", out var s) ? s.Trim() : "";
                if (ssid.Length == 0) ssid = MachineDefaults.DefaultSsid();
                if (Encoding.UTF8.GetByteCount(ssid) > MachineDefaults.MaxSsidBytes)
                    throw new ApiException($"热点名不能超过 {MachineDefaults.MaxSsidBytes} 字节（约 10 个汉字）");

                var regen = fields.TryGetValue("regeneratePassphrase", out var rp) &&
                            rp is "1" or "true" or "on" or "yes";
                var passphrase = regen ? MachineDefaults.DefaultPassphrase() : null;

                _config.Update(c =>
                {
                    c.Hotspot.Ssid = ssid;
                    if (passphrase is not null) c.Hotspot.Passphrase = passphrase;
                    return 0;
                });

                _log.Info($"热点名改为 {ssid}{(passphrase is null ? "" : "，并重新生成密码")}");
                return HttpResponse.Json(JsonSerializer.Serialize(new
                {
                    ok = true,
                    action,
                    ssid,
                    passphrase,
                    message = "已保存；下一次巡检会自动重启热点生效，已连接的设备需要重新连接"
                }, Json));
            }

            case "conflict-snooze":
            {
                var fields = ReadFields(request);
                var clear = fields.TryGetValue("clear", out var clearValue) && IsOn(clearValue);
                var snooze = fields.TryGetValue("snooze", out var snoozeValue) && IsOn(snoozeValue);
                if (!clear && !snooze)
                {
                    return HttpResponse.Text("conflict-snooze 需要显式传 snooze=1（今天不再提醒）或 clear=1（恢复提醒）", 400);
                }
                var date = snooze && !clear ? ConflictSnooze.Today(DateTimeOffset.Now) : "";
                _config.Update(c =>
                {
                    c.Conflict.SnoozeDate = date;
                    return 0;
                });

                _log.Info(snooze ? $"板书冲突提示：今天（{date}）不再提醒" : "板书冲突提示：已恢复提醒");
                return HttpResponse.Json(JsonSerializer.Serialize(new
                {
                    ok = true,
                    action,
                    snoozeDate = date,
                    snoozeText = ConflictSnooze.Describe(date, DateTimeOffset.Now),
                    message = snooze ? "今天不再弹板书冲突提示，明天自动恢复" : "已恢复板书冲突提示"
                }, Json));
            }

            case "hosts-refresh":
            {
                if (RefreshHosts is null) return HttpResponse.Text("not supported", 409);
                var (ok, message) = await RefreshHosts(true, ct);
                _log.Info($"hosts 加速：{message}");
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, message }, Json), ok ? 200 : 500);
            }

            case "hosts-restore":
            {
                if (RestoreHosts is null) return HttpResponse.Text("not supported", 409);
                var (ok, message, pending) = await RestoreHosts(ct);
                _log.Info($"hosts 还原：{message}");
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, message, pending }, Json), ok ? 200 : 500);
            }

            case "install-service":
            {
                if (InstallService is null) return HttpResponse.Text("not supported", 409);
                var (ok, message) = InstallService();
                _log.Info($"安装护航任务：{message}");
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, message }, Json), ok ? 200 : 500);
            }

            case "update-config":
            {
                var fields = ReadFields(request);
                _config.Update(c =>
                {
                    if (fields.TryGetValue("checkOnBoot", out var boot))
                        c.Update.CheckOnBoot = IsOn(boot);
                    if (fields.TryGetValue("autoInstall", out var auto))
                        c.Update.AutoInstall = IsOn(auto);
                    if (fields.TryGetValue("installWithClients", out var withClients))
                        c.Update.InstallWithClients = IsOn(withClients);
                    if (fields.TryGetValue("installWindow", out var window))
                        c.Update.InstallWindow = InstallWindow.Normalize(window);
                    if (fields.TryGetValue("checkIntervalHours", out var hours) && int.TryParse(hours, out var h))
                        c.Update.CheckIntervalHours = Math.Clamp(h, 0, 168);
                    return 0;
                });

                var cfg = _config.Current.Update;
                _log.Info($"更新设置已保存：开机检查={cfg.CheckOnBoot}｜自动安装={cfg.AutoInstall}｜时间窗={InstallWindow.Describe(cfg.InstallWindow)}｜每 {cfg.CheckIntervalHours} 小时检查");
                return HttpResponse.Json(JsonSerializer.Serialize(new
                {
                    ok = true,
                    action,
                    checkOnBoot = cfg.CheckOnBoot,
                    autoInstall = cfg.AutoInstall,
                    installWithClients = cfg.InstallWithClients,
                    installWindow = cfg.InstallWindow,
                    checkIntervalHours = cfg.CheckIntervalHours,
                    message = "已保存"
                }, Json));
            }

            case "board-save":
            {
                var fields = ReadFields(request);
                if (SaveBoardNamed is null) return HttpResponse.Text("not supported", 409);

                var close = _config.Current.BoardSave.CloseAfterSave;
                if (fields.TryGetValue("closeAfterSave", out var closeValue)) close = IsOn(closeValue);

                var named = _config.Current.BoardSave.NameWithLesson;
                if (fields.TryGetValue("nameWithLesson", out var namedValue)) named = IsOn(namedValue);

                bool? clear = null;
                if (fields.TryGetValue("clearAfterSave", out var clearValue)) clear = IsOn(clearValue);

                var outcome = SaveBoardNamed(close, named, clear);
                _log.Info($"保存 ClassInX 板书：{outcome.Message}");
                return HttpResponse.Json(
                    JsonSerializer.Serialize(new
                    {
                        ok = outcome.Ok, saved = outcome.Saved, cleared = outcome.Cleared,
                        clearMessage = outcome.ClearMessage, archiveOk = outcome.ArchiveOk,
                        action, closeAfterSave = close, nameWithLesson = named, message = outcome.Message
                    }, Json),
                    outcome.Ok ? 200 : 500);
            }

            case "board-config":
            {
                var fields = ReadFields(request);
                _config.Update(c =>
                {
                    if (fields.TryGetValue("nameWithLesson", out var named)) c.BoardSave.NameWithLesson = IsOn(named);
                    if (fields.TryGetValue("nameTemplate", out var template))
                        c.BoardSave.NameTemplate = string.IsNullOrWhiteSpace(template)
                            ? BoardFileName.DefaultTemplate
                            : template.Trim();
                    if (fields.TryGetValue("closeAfterSave", out var close)) c.BoardSave.CloseAfterSave = IsOn(close);
                    if (fields.TryGetValue("includeLessonInName", out var lessonName)) c.BoardSave.IncludeLessonInName = IsOn(lessonName);
                    if (fields.TryGetValue("subjectFolders", out var folders)) c.BoardSave.SubjectFolders = IsOn(folders);
                    if (fields.TryGetValue("clearAfterSave", out var clear)) c.BoardSave.ClearAfterSave = IsOn(clear);
                    if (fields.TryGetValue("clearKey", out var key)) c.BoardSave.ClearKey = key;
                    if (fields.TryGetValue("reusePrompt", out var reuse)) c.BoardSave.ReusePrompt = IsOn(reuse);
                    c.BoardSave.Normalize();
                    return 0;
                });

                var board = _config.Current.BoardSave;
                _log.Info($"板书设置已保存：按课表改名={board.NameWithLesson}｜模板={board.NameTemplate}");
                return HttpResponse.Json(JsonSerializer.Serialize(new
                {
                    ok = true,
                    action,
                    nameWithLesson = board.NameWithLesson,
                    nameTemplate = board.NameTemplate,
                    closeAfterSave = board.CloseAfterSave,
                    includeLessonInName = board.IncludeLessonInName,
                    subjectFolders = board.SubjectFolders,
                    clearAfterSave = board.ClearAfterSave,
                    clearKey = board.ClearKey,
                    reusePrompt = board.ReusePrompt,
                    message = "已保存"
                }, Json));
            }

            case "board-autosave":
            {
                if (BoardAutoSaveAction is null) return HttpResponse.Text("not supported", 409);
                var sub = ReadFields(request).TryGetValue("action", out var requested) ? requested : "preview";
                var (ok, message) = BoardAutoSaveAction(sub);
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok, action = "board-autosave", sub, message, state = GetBoardAutoSave?.Invoke() }, Json), ok ? 200 : 500);
            }

            case "board-reminder-preview":
            {
                if (BoardAutoSaveAction is null) return HttpResponse.Text("not supported", 409);
                var (ok, message) = BoardAutoSaveAction("preview");
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, message, state = GetBoardAutoSave?.Invoke() }, Json), ok ? 200 : 500);
            }

            case "board-reminder-snooze":
                return HttpResponse.Json(JsonSerializer.Serialize(new
                {
                    ok = false,
                    action,
                    message = "1.0 起改为自动保存板书，不再支持稍后提醒"
                }, Json), 410);

            case "lesson-config":
            {
                var fields = ReadFields(request);
                _config.Update(c =>
                {
                    if (fields.TryGetValue("enabled", out var enabled)) c.Lesson.Enabled = IsOn(enabled);
                    if (fields.TryGetValue("onlyWhenClassInBoard", out var only))
                        c.Lesson.OnlyWhenClassInBoard = IsOn(only);
                    if (fields.TryGetValue("staleMinutes", out var stale) && int.TryParse(stale, out var st2))
                        c.Lesson.StaleMinutes = st2;
                    if (fields.TryGetValue("subjects", out var subjects))
                        c.Lesson.Subjects = SplitSubjects(subjects);
                    if (fields.TryGetValue("skipBreakNames", out var skip))
                        c.Lesson.SkipBreakNames = SplitSubjects(skip);

                    c.Lesson.Normalize();
                    return 0;
                });

                var lesson = _config.Current.Lesson;
                var scope = lesson.Subjects.Count == 0 ? "所有科目" : string.Join("、", lesson.Subjects);
                _log.Info($"课后保存设置已保存：{(lesson.Enabled ? "开" : "关")}｜生效科目：{scope}｜跳过课间：{(lesson.SkipBreakNames.Count == 0 ? "无" : string.Join("、", lesson.SkipBreakNames))}");
                return HttpResponse.Json(JsonSerializer.Serialize(new
                {
                    ok = true,
                    action,
                    enabled = lesson.Enabled,
                    onlyWhenClassInBoard = lesson.OnlyWhenClassInBoard,
                    staleMinutes = lesson.StaleMinutes,
                    subjects = lesson.Subjects,

                    message = "已保存"
                }, Json));
            }

            case "lesson-clear":
                ClearLesson?.Invoke();
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok = true, action, message = "已清空课表状态" }, Json));

            case "rotate-token":
            {
                var token = ConfigStore.NewToken();
                _config.Update(c => { c.Token = token; return 0; });
                _log.Warn("API 请求重置访问令牌：旧令牌立即失效，ClassIsland 插件需要在设置页重新读取");
                return HttpResponse.Json(JsonSerializer.Serialize(new
                {
                    ok = true,
                    action,
                    token,
                    message = "令牌已重置；旧令牌立即失效，ClassIsland 插件需要在设置页重新读取"
                }, Json));
            }

            case "diagnose":
            {
                if (Diagnose is null) return HttpResponse.Text("not supported", 409);
                var report = await Diagnose(ct);
                return HttpResponse.Json(JsonSerializer.Serialize(report, Json));
            }

            case "repair-network":
            {
                if (RepairNetwork is null) return HttpResponse.Text("not supported", 409);
                var (ok, message) = await RepairNetwork(ct);
                _log.Info($"检查并修复网络：{message}");
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok, action, message }, Json), ok ? 200 : 500);
            }

            case "exit":
                RequestExit?.Invoke();
                return HttpResponse.Json(JsonSerializer.Serialize(new { ok = true, action }, Json));

            default:
                return HttpResponse.Text("unknown action", 400);
        }
    }

    /// <summary>面板/插件把「生效科目」按逗号分隔的文本传上来；中英文逗号、分号、顿号都认。</summary>
    private static List<string> SplitSubjects(string text) =>
        LessonSubjects.Normalize((text ?? "").Split(new[] { ',', '，', ';', '；', '、' }, StringSplitOptions.RemoveEmptyEntries));

    private Task<HttpResponse> PostAsync(HttpRequest request, Func<JsonElement, object> work)
    {
        if (request.Method != "POST") return Task.FromResult(HttpResponse.Text("method not allowed", 405));
        var body = JsonSerializer.SerializeToElement(ReadFields(request));

        try
        {
            var result = work(body);
            return Task.FromResult(HttpResponse.Json(JsonSerializer.Serialize(result, Json)));
        }
        catch (ApiException ex)
        {
            return Task.FromResult(HttpResponse.Json(
                JsonSerializer.Serialize(new { ok = false, error = ex.Message }, Json), 400));
        }
    }

    private object StateDto()
    {
        var cfg = _config.Current;
        var snap = _guard?.LastSnapshot ?? TetheringSnapshot.Empty;
        return new
        {
            version = _version,
            configSchema = cfg.SchemaVersion,
            legacyDefaults = MachineDefaults.IsLegacy(cfg.Hotspot.Ssid, cfg.Hotspot.Passphrase),
            startedAt = _startedAt,
            uptimeSec = (int)(DateTimeOffset.Now - _startedAt).TotalSeconds,
            enabled = cfg.Hotspot.Enabled,
            guardState = _guard?.State.ToString() ?? "Unknown",
            hotspot = new
            {
                state = snap.OperationalState.ToString(),
                ssid = cfg.Hotspot.Ssid,
                passphrase = cfg.Hotspot.Passphrase,
                band = cfg.Hotspot.Band,
                clients = snap.ClientCount,
                maxClients = snap.MaxClientCount,
                targetClients = cfg.Hotspot.TargetClients,
                registryPeers = cfg.Hotspot.RegistryPeers,
                allowWifiUplink = cfg.Hotspot.AllowWifiUplink,
                noConnectionsTimeout = snap.NoConnectionsTimeoutEnabled,
                currentSsid = snap.CurrentSsid
            },
            uplink = new
            {
                available = snap.UplinkAvailable,
                isWifi = snap.UplinkIsWifi,
                name = snap.UplinkName,
                id = snap.UplinkId,
                hasInternet = snap.UplinkHasInternet,
                reason = snap.UplinkReason,
                mode = cfg.Uplink.Mode,
                fallbackToLan = cfg.Uplink.FallbackToLan
            },
            capability = snap.Capability.ToString(),
            restartCount = _guard?.RestartCount ?? 0,
            selfHeal = new
            {
                enabled = cfg.Hotspot.SelfHealEnabled,
                aggressive = cfg.Hotspot.RestartAdapterOnIdleNoRx,
                repairCount = _guard?.RepairCount ?? 0,
                lastRepairAt = _guard?.LastRepairAt,
                lastRepairMessage = _guard?.LastRepairMessage,
                lastRepairOk = _guard?.LastRepairOk
            },
            lastSuccess = _guard?.LastSuccess,
            lastError = _guard?.LastError,
            capacityWarning = _guard?.CapabilityWarning,
            bcu = new { enabled = cfg.Bcu.Enabled, path = cfg.Bcu.Path },
            boardSave = new
            {
                enabled = cfg.BoardSave.Enabled,
                closeAfterSave = cfg.BoardSave.CloseAfterSave,
                nameWithLesson = cfg.BoardSave.NameWithLesson,
                nameTemplate = cfg.BoardSave.NameTemplate,
                includeLessonInName = cfg.BoardSave.IncludeLessonInName,
                subjectFolders = cfg.BoardSave.SubjectFolders,
                clearAfterSave = cfg.BoardSave.ClearAfterSave,
                clearKey = cfg.BoardSave.ClearKey,
                reusePrompt = cfg.BoardSave.ReusePrompt
            },
            lesson = GetLesson?.Invoke(),
            boardAutoSave = GetBoardAutoSave?.Invoke(),
            conflict = new
            {
                enabled = cfg.Conflict.Enabled,
                cooldownMinutes = cfg.Conflict.CooldownMinutes,
                snoozeDate = cfg.Conflict.SnoozeDate,
                snoozeText = ConflictSnooze.Describe(cfg.Conflict.SnoozeDate, DateTimeOffset.Now)
            },
            hosts = GetHosts?.Invoke()
        };
    }

    private object ClientsDto()
    {
        var cfg = _config.Current;
        var clients = _guard?.Clients ?? Array.Empty<TetherClient>();
        return new
        {
            targetClients = cfg.Hotspot.TargetClients,
            count = clients.Count,
            clients = clients.Select(c => new
            {
                mac = c.Mac,
                hostName = c.HostName,
                ip = c.Ip,
                connectedAt = c.ConnectedAt,
                uptimeSec = c.Uptime is null ? (int?)null : (int)c.Uptime.Value.TotalSeconds
            }).ToArray()
        };
    }

    private static string? ReadString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? ReadInt(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var parsed)) return parsed;
        return null;
    }

    private static bool? ReadBool(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => v.GetString()?.Trim().ToLowerInvariant() switch
            {
                "1" or "true" or "on" or "yes" => true,
                "0" or "false" or "off" or "no" => false,
                _ => (bool?)null
            },
            _ => null
        };
    }

    private sealed class ApiException(string message) : Exception(message);
}
