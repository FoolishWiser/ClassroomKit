using System.Text;

namespace ClassroomKit.Core.ContextMenu;

public sealed record ContextMenuActionResult(bool Ok, string Message, bool NeedsConfirmation = false, bool ConfirmDrift = false, bool ConfirmLegacyV1 = false)
{
    public static ContextMenuActionResult Success(string message) => new(true, message);
    public static ContextMenuActionResult Fail(string message) => new(false, message);
    public bool NeedsAttentionConfirmation => NeedsConfirmation;
}

/// <summary>
/// 右键菜单只读盘点与当前用户 HKCU 安全写入服务。HKLM/32 位视图只读；不提供机器账本或提权。
/// 写操作只对白名单场景的直接动词键添加/删除精确 LegacyDisable REG_SZ "1"，使用 intent-first 账本。
/// </summary>
public sealed class ContextMenuService
{
    private readonly object _gate = new();
    private readonly IContextMenuReader _reader;
    private readonly IContextMenuWriter _writer;
    private readonly IContextMenuLedgerStore _ledger;
    private readonly Func<DateTimeOffset> _clock;
    private readonly bool _is64Bit;
    private DateTimeOffset _lastTimestamp = DateTimeOffset.MinValue;

    public ContextMenuService(IContextMenuReader reader, IContextMenuWriter writer, IContextMenuLedgerStore ledger, Func<DateTimeOffset>? clock = null, bool? is64Bit = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _clock = clock ?? (() => DateTimeOffset.Now);
        _is64Bit = is64Bit ?? Environment.Is64BitOperatingSystem;
    }

    /// <summary>载入持久化账本后恢复时间下界：新实例的墙上时钟可能因校时/跨时区早于已落盘记录，绝不能回写旧记录或倒退新时间。</summary>
    private void ObserveLedgerFloor(ContextMenuLedgerDocument? document)
    {
        if (document is null) return;
        var floor = document.UpdatedAt;
        foreach (var record in document.Records)
        {
            if (record.RecordedAt > floor) floor = record.RecordedAt;
            if (record.UpdatedAt > floor) floor = record.UpdatedAt;
            if (record.HiddenAt.HasValue && record.HiddenAt.Value > floor) floor = record.HiddenAt.Value;
        }
        if (floor > _lastTimestamp) _lastTimestamp = floor;
    }

    /// <summary>单调时间下界：外部校时可能回拨，账本时间戳不得因此倒退而被自身不变量判损坏。调用方均持 _gate。</summary>
    private DateTimeOffset Now()
    {
        var now = _clock();
        if (now < _lastTimestamp) now = _lastTimestamp;
        _lastTimestamp = now;
        return now;
    }

    /// <summary>只读展示时间：只夹取已有账本下界用于显示，不推进写入时钟，因此只读扫描不会污染后续写入时间戳。</summary>
    private DateTimeOffset PeekReadOnlyNow()
    {
        var now = _clock();
        return now < _lastTimestamp ? _lastTimestamp : now;
    }

    public ContextMenuScanResult Scan()
    {
        lock (_gate)
        {
            var now = PeekReadOnlyNow();
            var diagnostics = new List<ContextMenuDiagnostic>();
            var sources = new List<ContextMenuSource>();
            var scopeReads = new List<ContextMenuScopeRead>();
            // 扫描是严格只读路径：不取得独占锁、不创建目录或锁文件、不读写账本文件、不尝试整理或迁移账本。
            ContextMenuLedgerLoad? loaded = null;
            var ledgerUsable = false;
            string? ledgerError = null;
            try { loaded = _ledger.Load(); }
            catch (Exception ex) when (IsStoreFailure(ex)) { ledgerError = "无法读取右键菜单账本：" + ex.Message; }
            if (loaded?.Error is not null) ledgerError = loaded.Error;
            else if (loaded is not null) ledgerUsable = true;
            if (ledgerError is not null)
                    diagnostics.Add(new ContextMenuDiagnostic(null, null, null, "ledger", ledgerError));

                var scopesRead = new HashSet<string>(StringComparer.Ordinal);
                foreach (var hive in new[] { ContextMenuHive.HKCU, ContextMenuHive.HKLM })
                {
                    foreach (var view in _reader.AvailableViews.Distinct())
                    {
                        ContextMenuReadResult? rr = null;
                        try { rr = _reader.Read(hive, view); }
                        catch (Exception ex)
                        {
                            diagnostics.Add(new ContextMenuDiagnostic(hive, view, null, "reader", $"读取 {hive} {ViewLabel(view)} 失败：{ex.Message}"));
                        }
                        if (rr is null) continue;
                        sources.AddRange(rr.Sources);
                        diagnostics.AddRange(rr.Diagnostics);
                        scopeReads.AddRange(rr.ScopeReads);
                        foreach (var sr in rr.ScopeReads) scopesRead.Add(sr.ScopeId);
                    }
                }
                foreach (var scope in ContextMenuScopes.All)
                {
                    if (!scopeReads.Any(r => r.ScopeId == scope.Id))
                    {
                        var msg = "该场景未被成功枚举（不视为空）；请查看诊断";
                        diagnostics.Add(new ContextMenuDiagnostic(null, null, scope.Id, "not-scanned", msg));
                        scopeReads.Add(new ContextMenuScopeRead(scope.Id, false, msg));
                    }
                }

                var groups = BuildGroups(sources, loaded?.Document, ledgerUsable, ledgerError, diagnostics);
                var orphans = BuildOrphans(sources, loaded?.Document, ledgerUsable, ledgerError, scopeReads);
                return new ContextMenuScanResult
                {
                    Groups = groups,
                    Orphans = orphans,
                    Diagnostics = DedupeDiagnostics(diagnostics),
                    ScopeReads = scopeReads,
                    LedgerError = ledgerError,
                    LedgerUsable = ledgerUsable,
                    ScannedAt = now,
            };
        }
    }

    private static string ViewLabel(ContextMenuRegistryView view) => view == ContextMenuRegistryView.Registry64 ? "64 位视图" : "32 位视图";

    private ContextMenuLedgerDocument ReconcileDocument(ContextMenuLedgerDocument sourceDoc, DateTimeOffset now, out bool changed, out List<string> notes)
    {
        ObserveLedgerFloor(sourceDoc);
        var doc = CloneDocument(sourceDoc);
        notes = new List<string>();
        changed = false;
        var mutated = false;
        for (var i = doc.Records.Count - 1; i >= 0; i--)
        {
            var r = doc.Records[i];
            if (r.State is not (ContextMenuLedgerStates.HidePrepared or ContextMenuLedgerStates.RestorePrepared)) continue;
            var source = ReadClassic(r.Target, out _);
            if (source is null || !string.IsNullOrWhiteSpace(source.ReadError))
            {
                notes.Add(r.Target.KeyName + "：" + r.State + " 回读不完整，保留原记录等待人工处理");
                continue;
            }
            if (r.State == ContextMenuLedgerStates.HidePrepared)
            {
                if (source.LegacyDisable is null)
                {
                    doc.Records.RemoveAt(i); changed = true; mutated = true;
                    notes.Add(r.Target.KeyName + "：hidePrepared 回读完整且无值，仅清理未提交意图");
                }
                else if (source.LegacyDisable.IsExactString("1") && source.IsOrdinaryClassicVerb && r.Fingerprint is not null && string.Equals(r.Fingerprint, source.Fingerprint, StringComparison.Ordinal))
                {
                    r.State = ContextMenuLedgerStates.Hidden; r.HiddenAt ??= now; r.UpdatedAt = now; changed = true; mutated = true;
                    notes.Add(r.Target.KeyName + "：hidePrepared 回读精确 1 且指纹吻合，仅整理为 hidden");
                }
                else
                {
                    r.State = ContextMenuLedgerStates.NeedsAttention; r.UpdatedAt = now; changed = true; mutated = true;
                    notes.Add(r.Target.KeyName + "：hidePrepared 回读不吻合/不完整，仅标 needsAttention，不删除值");
                }
            }
            else // restorePrepared
            {
                if (source.LegacyDisable is null)
                {
                    doc.Records.RemoveAt(i); changed = true; mutated = true;
                    notes.Add(r.Target.KeyName + "：restorePrepared 回读值已不存在，仅移除账本记录");
                }
                else
                {
                    r.State = ContextMenuLedgerStates.NeedsAttention; r.UpdatedAt = now; changed = true; mutated = true;
                    notes.Add(r.Target.KeyName + "：restorePrepared 回读仍存在值，仅标 needsAttention，不自动重删");
                }
            }
        }
        if (mutated || changed)
        {
            doc.Revision++;
            doc.UpdatedAt = now;
        }
        return doc;
    }

    public ContextMenuActionResult ReconcileLedger()
    {
        lock (_gate)
        {
            IDisposable fileLock;
            try { fileLock = _ledger.AcquireLock(); }
            catch (Exception ex) when (IsStoreFailure(ex)) { return ContextMenuActionResult.Fail("无法取得账本锁：" + ex.Message + "（未修改任何内容）"); }
            using (fileLock)
            {
                ContextMenuLedgerLoad loaded;
                try { loaded = _ledger.Load(); }
                catch (Exception ex) when (IsStoreFailure(ex)) { return ContextMenuActionResult.Fail("无法读取账本：" + ex.Message); }
                if (loaded.Error is not null) return ContextMenuActionResult.Fail(loaded.Error);
                ObserveLedgerFloor(loaded.Document);
                var doc = ReconcileDocument(loaded.Document, Now(), out var changed, out var notes);
                if (!changed) return ContextMenuActionResult.Success("账本无需整理；未修改注册表");
                try { Persist(loaded, doc); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or System.Security.SecurityException)
                {
                    return ContextMenuActionResult.Fail("账本整理保存失败，原账本保持不变：" + ex.Message);
                }
                return ContextMenuActionResult.Success("仅整理账本（未写注册表）：" + string.Join("；", notes));
            }
        }
    }

    /// <summary>用户明确确认后仅归档本工具账本记录；绝不删除/修改注册表值，不恢复系统。</summary>
    public ContextMenuActionResult ArchiveRecord(string scopeId, ContextMenuRegistryView view, string keyName, bool confirm = false)
    {
        lock (_gate)
        {
            var target = ValidateTargetArgs(scopeId, view, keyName, out var argError);
            if (target is null) return ContextMenuActionResult.Fail(argError);
            if (!confirm) return new ContextMenuActionResult(false, "归档只会移除本工具账本记录，不会删除或恢复注册表值。请明确确认后重试。", NeedsConfirmation: true, ConfirmDrift: true);
            IDisposable fileLock;
            try { fileLock = _ledger.AcquireLock(); }
            catch (Exception ex) when (IsStoreFailure(ex)) { return ContextMenuActionResult.Fail("无法取得账本锁：" + ex.Message + "（未修改任何内容）"); }
            using (fileLock)
            {
                ContextMenuLedgerLoad loaded;
                try { loaded = _ledger.Load(); }
                catch (Exception ex) when (IsStoreFailure(ex)) { return ContextMenuActionResult.Fail("无法读取账本：" + ex.Message); }
                if (loaded.Error is not null) return ContextMenuActionResult.Fail(loaded.Error);
                ObserveLedgerFloor(loaded.Document);
                var rec = loaded.Document.Records.FirstOrDefault(r => string.Equals(r.Target.IdentityKey, target.IdentityKey, StringComparison.OrdinalIgnoreCase));
                if (rec is null) return ContextMenuActionResult.Fail("没有对应的本工具账本记录，未做任何修改");
                var eligibility = CheckArchiveEligibility(rec, target);
                if (!eligibility.Ok) return ContextMenuActionResult.Fail(eligibility.Message);
                var doc = CloneDocument(loaded.Document);
                doc.Records.RemoveAll(r => r.Id == rec.Id);
                doc.Revision++;
                doc.UpdatedAt = Now();
                try { Persist(loaded, doc); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or System.Security.SecurityException) { return ContextMenuActionResult.Fail("归档账本保存失败，原账本保持不变：" + ex.Message); }
                return ContextMenuActionResult.Success("已仅归档本工具账本记录；未修改注册表，也未恢复或接管任何菜单值：" + ContextMenuKeyName.Clean(rec.Target.KeyName, 100));
            }
        }
    }

    private (bool Ok, string Message) CheckArchiveEligibility(ContextMenuLedgerRecord rec, ContextMenuTarget target)
    {
        // 归档只解除本工具账本归属，绝不改注册表；健康 hidden / 可恢复漂移必须走恢复流程，不能无谓丢弃所有权。
        if (rec.State == ContextMenuLedgerStates.NeedsAttention)
            return (true, "needsAttention");
        if (rec.State is not (ContextMenuLedgerStates.Hidden or ContextMenuLedgerStates.HidePrepared or ContextMenuLedgerStates.RestorePrepared))
            return (false, "不支持的账本状态，禁止归档；未修改任何内容");
        ContextMenuReadResult rr;
        try { rr = _reader.Read(ContextMenuHive.HKCU, target.View); }
        catch (Exception ex) { return (false, "无法回读注册表以确认可安全归档：" + ex.Message + "；未修改任何内容"); }
        if (rr is null || !rr.ScopeReads.Any(s => string.Equals(s.ScopeId, target.ScopeId, StringComparison.Ordinal) && s.Complete))
            return (false, "对应场景回读不完整；不能确认已存在可恢复的标记，禁止归档（未修改任何内容）");
        var matches = rr.Sources.Where(s => s.Kind == ContextMenuSourceKind.ClassicVerb
            && s.Target.Hive == ContextMenuHive.HKCU && s.Target.View == target.View
            && string.Equals(s.Target.ScopeId, target.ScopeId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(s.Target.KeyName, target.KeyName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count > 1) return (false, "回读出现重复来源，无法确认稳定性，禁止归档；未修改任何内容");
        if (matches.Count == 0)
            return (true, "目标键已不存在");
        var source = matches[0];
        if (!string.IsNullOrWhiteSpace(source.ReadError))
            return (false, "目标来源回读不完整，禁止归档：" + source.ReadError);
        var legacy = source.LegacyDisable;
        if (legacy is null)
        {
            if (rec.State == ContextMenuLedgerStates.Hidden)
                return (true, "hidden 记录对应值已不存在（漂移）");
            return (true, rec.State == ContextMenuLedgerStates.HidePrepared ? "未提交 hidePrepared 且当前无标记" : "restorePrepared 且当前标记已不存在");
        }
        if (rec.State == ContextMenuLedgerStates.Hidden && !legacy.IsExactString("1"))
            return (true, "当前 LegacyDisable 已不是本工具写入的字符串 1（漂移），不接管别家值");
        if (rec.State == ContextMenuLedgerStates.Hidden && legacy.IsExactString("1"))
            return (false, "当前仍存在精确 LegacyDisable 字符串 1，可能为本工具标记；健康或需确认的隐藏项不能直接归档，请先恢复或处理漂移后再归档（未修改任何内容）");
        return (false, "当前仍存在 LegacyDisable 标记，不能直接归档；请先刷新并按提示恢复或人工处理（未修改任何内容）");
    }

    private static IReadOnlyList<ContextMenuDiagnostic> DedupeDiagnostics(List<ContextMenuDiagnostic> diags)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ContextMenuDiagnostic>();
        foreach (var d in diags)
        {
            if (seen.Add(d.Key)) result.Add(d);
        }
        return result;
    }

    private List<ContextMenuGroup> BuildGroups(List<ContextMenuSource> sources, ContextMenuLedgerDocument? document, bool ledgerUsable, string? ledgerError, List<ContextMenuDiagnostic> diagnostics)
    {
        var records = new Dictionary<string, ContextMenuLedgerRecord>(StringComparer.OrdinalIgnoreCase);
        if (ledgerUsable && document is not null)
        {
            foreach (var r in document.Records) records[r.Target.IdentityKey] = r;
        }

        var statuses = new List<ContextMenuSourceStatus>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            if (source is null) continue;
            var physical = source.Kind + "|" + source.Target.IdentityKey;
            if (!seen.Add(physical))
            {
                diagnostics.Add(new ContextMenuDiagnostic(source.Target.Hive, source.Target.View, source.Target.ScopeId, "duplicate-source", "重复物理来源已去重：" + source.Target.KeyName));
                continue;
            }
            ContextMenuLedgerRecord? record = null;
            if (source.Kind == ContextMenuSourceKind.ClassicVerb && source.Target.Hive == ContextMenuHive.HKCU)
                records.TryGetValue(source.Target.IdentityKey, out record);
            statuses.Add(Classify(source, record, ledgerUsable, ledgerError));
        }

        var groups = new List<ContextMenuGroup>();
        foreach (var g in statuses.GroupBy(s => s.Source.Kind + "|" + s.Source.Target.ScopeId + "|" + s.Source.Target.KeyName, StringComparer.OrdinalIgnoreCase))
        {
            var list = g.OrderBy(s => s.Source.Target.Hive == ContextMenuHive.HKCU ? 0 : 1)
                        .ThenBy(s => s.Source.Target.View == ContextMenuRegistryView.Registry64 ? 0 : 1)
                        .ThenBy(s => s.Source.Target.KeyName, StringComparer.OrdinalIgnoreCase)
                        .ToList();
            var first = list[0].Source;
            var scope = ContextMenuScopes.Find(first.Target.ScopeId) ?? ContextMenuScopes.All[0];
            groups.Add(new ContextMenuGroup
            {
                GroupKey = first.Kind + "|" + scope.Id + "|" + first.Target.KeyName.ToLowerInvariant(),
                Scope = scope,
                KeyName = first.Target.KeyName,
                Kind = first.Kind,
                DisplayName = list.Select(s => ContextMenuKeyName.Clean(s.Source.DisplayName, 120)).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? first.Target.KeyName,
                Sources = list,
            });
        }
        return groups.OrderBy(g => ScopeOrder(g.Scope.Id)).ThenBy(g => g.Kind == ContextMenuSourceKind.ClassicVerb ? 0 : 1).ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.KeyName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<ContextMenuOrphanRecord> BuildOrphans(List<ContextMenuSource> sources, ContextMenuLedgerDocument? document, bool ledgerUsable, string? ledgerError, List<ContextMenuScopeRead> scopeReads)
    {
        // 只有账本可用且本次盘点覆盖完整时才诊断孤立记录；任何读取不完整都不把“未枚举到”当“键已消失”。
        if (!ledgerUsable || ledgerError is not null || document is null || scopeReads.Count == 0 || scopeReads.Any(r => !r.Complete)) return new();
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sources)
        {
            if (s is not null && s.Kind == ContextMenuSourceKind.ClassicVerb && s.Target.Hive == ContextMenuHive.HKCU)
                present.Add(s.Target.IdentityKey);
        }
        return document.Records
            .Where(r => !present.Contains(r.Target.IdentityKey))
            .OrderBy(r => ScopeOrder(r.Target.ScopeId)).ThenBy(r => r.Target.KeyName, StringComparer.OrdinalIgnoreCase)
            .Select(r => new ContextMenuOrphanRecord { Record = r }).ToList();
    }

    private static int ScopeOrder(string scopeId)
    {
        var all = ContextMenuScopes.All;
        for (var i = 0; i < all.Count; i++) if (all[i].Id == scopeId) return i;
        return all.Count;
    }

    private static ContextMenuSourceStatus Status(ContextMenuSource s, ContextMenuSourceState state, string text, bool canHide = false, bool canRestore = false, bool driftConfirm = false, bool legacyConfirm = false) => new()
    {
        Source = s, State = state, StatusText = text, CanHide = canHide, CanRestore = canRestore, NeedsDriftConfirm = driftConfirm, NeedsLegacyConfirm = legacyConfirm,
        ActionHint = canHide ? "点击详情中的按钮，仅向当前用户此来源写入 LegacyDisable REG_SZ 1" : canRestore ? "点击详情中的按钮，仅删除本工具写入的精确 LegacyDisable 字符串 1" : "只读：不提供写入或接管操作",
    };

    private static ContextMenuSourceStatus Classify(ContextMenuSource s, ContextMenuLedgerRecord? record, bool ledgerUsable, string? ledgerError)
    {
        var readError = s.ReadError;
        if (s.Kind == ContextMenuSourceKind.ShellExtension)
        {
            if (!string.IsNullOrWhiteSpace(readError))
                return Status(s, ContextMenuSourceState.Incomplete, "Shell 扩展只读来源读取不完整：" + readError);
            return Status(s, ContextMenuSourceState.ReadOnly, "Shell 扩展只读：仅展示注册表解析结果，不加载处理器/不修改/不接管");
        }

        if (!ContextMenuKeyName.IsValid(s.Target.KeyName))
            return Status(s, ContextMenuSourceState.ReadOnly, "键名不符合保守约束，仅只读展示，不写入");
        if (!string.IsNullOrWhiteSpace(readError))
            return Status(s, ContextMenuSourceState.Incomplete, "读取不完整，禁止写入：" + readError);
        if (!s.IsOrdinaryClassicVerb)
        {
            var reason = string.IsNullOrWhiteSpace(s.UnsupportedReason) ? "不是普通直接动词（子菜单/委托/命令缺失或非字符串），只读不写入" : s.UnsupportedReason!;
            return Status(s, ContextMenuSourceState.ReadOnly, "只读：" + reason);
        }
        var isHkcu = s.Target.Hive == ContextMenuHive.HKCU;
        if (isHkcu && !ledgerUsable)
            return Status(s, ContextMenuSourceState.Incomplete, "账本不可用，禁止写入；仅只读展示观察值" + (string.IsNullOrWhiteSpace(ledgerError) ? "" : "：" + ledgerError));

        if (record is null)
        {
            if (s.LegacyDisable is not null)
                return Status(s, ContextMenuSourceState.ForeignMarked, "已有其他 LegacyDisable 标记（" + s.LegacyDisable.Display + "），无本工具账本归属，不接管");
            if (s.HasProgrammaticAccessOnly)
                return Status(s, ContextMenuSourceState.ForeignMarked, "存在 ProgrammaticAccessOnly 等其他标记，非本工具管理，不接管");
            if (!isHkcu)
                return Status(s, ContextMenuSourceState.ReadOnly, "HKLM 来源：当前版本只读展示，不提供机器写入");
            if (string.IsNullOrEmpty(s.Fingerprint))
                return Status(s, ContextMenuSourceState.Incomplete, "无法建立稳定指纹，禁止写入");
            return Status(s, ContextMenuSourceState.Hideable, "未发现 LegacyDisable；当前用户来源可写入隐藏标记", canHide: true);
        }

        // 存在本域 HKCU 账本记录。任何异常/漂移均不自动修复；只在精确匹配下允许保守恢复。
        var legacy = s.LegacyDisable;
        var originLegacy = record.Origin == "v1";
        var sameFingerprint = record.Fingerprint is not null && string.Equals(record.Fingerprint, s.Fingerprint, StringComparison.Ordinal);
        var confirmedFingerprint = record.ConfirmedFingerprint is not null && string.Equals(record.ConfirmedFingerprint, s.Fingerprint, StringComparison.Ordinal);

        if (record.State == ContextMenuLedgerStates.Hidden)
        {
            if (legacy is null)
                return Status(s, ContextMenuSourceState.Drifted, "账本记录为 hidden，但当前 LegacyDisable 不存在（漂移/孤立记录）；只读，不自动重建或删除记录");
            if (!legacy.IsExactString("1"))
                return Status(s, ContextMenuSourceState.Drifted, "账本记录为 hidden，但当前 LegacyDisable=" + legacy.Display + "，不是本工具写入的字符串 1；漂移只读，不删除别家值");
            if (originLegacy)
                return Status(s, ContextMenuSourceState.ManagedHidden, "旧版 v1 账本记录（无指纹）；当前值为精确字符串 1，可恢复但缺少指纹，需明确确认旧版风险", canRestore: true, legacyConfirm: true);
            if (record.Fingerprint is null)
                return Status(s, ContextMenuSourceState.Drifted, "账本记录缺少基线指纹，无法核对稳定性；只读不自动恢复");
            if (sameFingerprint)
                return Status(s, ContextMenuSourceState.ManagedHidden, "本工具已写入隐藏标记（账本 hidden）；指纹与隐藏时基线一致，可恢复", canRestore: true);
            if (confirmedFingerprint)
                return Status(s, ContextMenuSourceState.ManagedHidden, "指纹已由用户明确确认变化，当前值仍为精确字符串 1；可按本工具记录恢复", canRestore: true);
            return Status(s, ContextMenuSourceState.Drifted, "当前指纹与隐藏时基线不一致；仅可经额外明确确认后恢复（只删除精确字符串 1）", canRestore: true, driftConfirm: true);
        }

        if (record.State == ContextMenuLedgerStates.HidePrepared)
        {
            if (legacy is null)
                return Status(s, ContextMenuSourceState.Drifted, "账本仅保留未提交的 hidePrepared 意图，当前无 LegacyDisable；可确认后仅清理账本（不再写注册表）", canRestore: true, driftConfirm: true);
            if (!legacy.IsExactString("1"))
                return Status(s, ContextMenuSourceState.Drifted, "未提交的 hidePrepared 与当前 LegacyDisable=" + legacy.Display + " 不一致；不自动覆盖/删除，请人工检查");
            if (record.Fingerprint is null || !sameFingerprint)
                return Status(s, ContextMenuSourceState.Drifted, "未提交的 hidePrepared 指纹与当前不一致；只读待人工检查，不自动删除");
            if (originLegacy)
                return Status(s, ContextMenuSourceState.Drifted, "旧版迁移记录处于未提交 hidePrepared 状态，需人工检查；不自动恢复", canRestore: true, driftConfirm: true, legacyConfirm: true);
            return Status(s, ContextMenuSourceState.Drifted, "上次隐藏已写入精确 1，但账本仍为 hidePrepared；可经额外确认后按恢复流程清理", canRestore: true, driftConfirm: true);
        }

        if (record.State == ContextMenuLedgerStates.RestorePrepared)
        {
            if (legacy is null)
                return Status(s, ContextMenuSourceState.Drifted, "上次恢复意图后当前已无 LegacyDisable；无需再删注册表，可确认清理账本记录", canRestore: true, driftConfirm: true);
            if (legacy.IsExactString("1"))
                return Status(s, ContextMenuSourceState.Drifted, "上次恢复意图未确认完成且当前仍为精确字符串 1；不自动重删，需额外明确确认后重试", canRestore: true, driftConfirm: true);
            return Status(s, ContextMenuSourceState.Drifted, "restorePrepared 状态与当前 LegacyDisable=" + legacy.Display + " 不一致；只读，不自动删除或覆盖");
        }

        return Status(s, ContextMenuSourceState.Drifted, "账本记录需要人工处理（needsAttention）；不自动改动注册表或清账本，仅可人工归档");
    }

    private static bool IsStoreFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException;

    private static ContextMenuTarget? ValidateTargetArgs(string? scopeId, ContextMenuRegistryView view, string? keyName, out string error)
    {
        error = "";
        if (ContextMenuScopes.Find(scopeId) is null) { error = "未知的右键菜单场景，未修改注册表"; return null; }
        if (view is not (ContextMenuRegistryView.Registry64 or ContextMenuRegistryView.Registry32)) { error = "未知的注册表视图，未修改注册表"; return null; }
        if (!ContextMenuKeyName.IsValid(keyName)) { error = "非法的右键菜单项名称，未修改注册表"; return null; }
        return new ContextMenuTarget(scopeId!, ContextMenuHive.HKCU, view, keyName!);
    }

    private ContextMenuSource? ReadClassic(ContextMenuTarget target, out string error)
    {
        error = "";
        try
        {
            var rr = _reader.Read(ContextMenuHive.HKCU, target.View);
            var sources = rr.Sources.Where(s => s.Kind == ContextMenuSourceKind.ClassicVerb
                && string.Equals(s.Target.ScopeId, target.ScopeId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Target.KeyName, target.KeyName, StringComparison.OrdinalIgnoreCase)
                && s.Target.Hive == ContextMenuHive.HKCU && s.Target.View == target.View).ToList();
            if (sources.Count == 0)
            {
                error = "未读取到该经典动词来源（条目可能不存在或读取失败），未修改注册表";
                return null;
            }
            if (sources.Count > 1)
            {
                error = "读取到重复的目标来源，无法唯一确认，未修改注册表";
                return null;
            }
            return sources[0];
        }
        catch (Exception ex)
        {
            error = "无法读取目标来源：" + ex.Message + "，未修改注册表";
            return null;
        }
    }

    private static ContextMenuLedgerDocument CloneDocument(ContextMenuLedgerDocument doc)
    {
        var clone = new ContextMenuLedgerDocument { SchemaVersion = doc.SchemaVersion, Kind = doc.Kind, Revision = doc.Revision, UpdatedAt = doc.UpdatedAt, Records = new() };
        foreach (var r in doc.Records)
            clone.Records.Add(CloneRecord(r));
        return clone;
    }

    private static ContextMenuLedgerRecord CloneRecord(ContextMenuLedgerRecord r) => new()
    {
        Id = r.Id, Target = r.Target with { }, ValueName = r.ValueName, Value = r.Value, State = r.State, Origin = r.Origin,
        RecordedAt = r.RecordedAt, HiddenAt = r.HiddenAt, UpdatedAt = r.UpdatedAt, OperationId = r.OperationId,
        Fingerprint = r.Fingerprint, ConfirmedFingerprint = r.ConfirmedFingerprint,
    };

    private void Persist(ContextMenuLedgerLoad loaded, ContextMenuLedgerDocument doc)
    {
        if (loaded.WasV1)
        {
            if (loaded.RawV1 is null) throw new IOException("旧版账本备份数据缺失，拒绝迁移");
            _ledger.BackupV1(Convert.FromBase64String(loaded.RawV1));
        }
        _ledger.Save(doc);
    }

    public ContextMenuActionResult HideCurrentUser(string scopeId, ContextMenuRegistryView view, string keyName)
    {
        lock (_gate)
        {
            var target = ValidateTargetArgs(scopeId, view, keyName, out var argError);
            if (target is null) return ContextMenuActionResult.Fail(argError);
            IDisposable fileLock;
            try { fileLock = _ledger.AcquireLock(); }
            catch (Exception ex) when (IsStoreFailure(ex)) { return ContextMenuActionResult.Fail("无法取得账本锁：" + ex.Message + "（未修改注册表）"); }
            using (fileLock)
            {
                ContextMenuLedgerLoad loaded;
                try { loaded = _ledger.Load(); }
                catch (Exception ex) when (IsStoreFailure(ex)) { return ContextMenuActionResult.Fail("无法读取账本：" + ex.Message + "（未修改注册表）"); }
                if (loaded.Error is not null) return ContextMenuActionResult.Fail(loaded.Error + "（未修改注册表）");
                ObserveLedgerFloor(loaded.Document);

                var source = ReadClassic(target, out var readError);
                if (source is null) return ContextMenuActionResult.Fail(readError);
                if (!string.IsNullOrWhiteSpace(source.ReadError)) return ContextMenuActionResult.Fail("读取不完整，禁止写入：" + source.ReadError);
                if (!source.IsOrdinaryClassicVerb) return ContextMenuActionResult.Fail("不是可管理的普通直接动词：" + (source.UnsupportedReason ?? "子菜单/委托/命令缺失或非字符串") + "（未修改注册表）");
                if (source.LegacyDisable is not null) return ContextMenuActionResult.Fail("已有 LegacyDisable（" + source.LegacyDisable.Display + "），非本工具管理，不接管，未修改注册表");
                if (source.HasProgrammaticAccessOnly) return ContextMenuActionResult.Fail("存在 ProgrammaticAccessOnly 等其他标记，不接管，未修改注册表");
                if (string.IsNullOrEmpty(source.Fingerprint)) return ContextMenuActionResult.Fail("无法建立稳定指纹，未修改注册表");
                if (loaded.Document.Records.Any(r => string.Equals(r.Target.IdentityKey, target.IdentityKey, StringComparison.OrdinalIgnoreCase)))
                    return ContextMenuActionResult.Fail("账本已有该目标记录，不覆盖或重复隐藏；请刷新检查或人工处理漂移（未修改注册表）");

                var now = Now();
                var doc = CloneDocument(loaded.Document);
                var opId = Guid.NewGuid();
                var rec = new ContextMenuLedgerRecord
                {
                    Id = Guid.NewGuid(), Target = target, ValueName = "LegacyDisable", Value = "1",
                    State = ContextMenuLedgerStates.HidePrepared, Origin = "v2", RecordedAt = now, HiddenAt = null,
                    UpdatedAt = now, OperationId = opId, Fingerprint = source.Fingerprint, ConfirmedFingerprint = null,
                };
                doc.Records.Add(rec);
                doc.Revision++;
                doc.UpdatedAt = now;
                try { Persist(loaded, doc); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or System.Security.SecurityException)
                {
                    return ContextMenuActionResult.Fail("保存隐藏意图账本失败：" + ex.Message + "（未修改注册表）");
                }

                bool wrote = false;
                bool writeThrew = false;
                string writeError = "";
                try { wrote = _writer.SetLegacyDisable(target, "1"); }
                catch (Exception ex) { wrote = false; writeThrew = true; writeError = ex.Message; }

                bool MarkAttention(out string saveError)
                {
                    saveError = "";
                    rec.State = ContextMenuLedgerStates.NeedsAttention;
                    rec.UpdatedAt = Now();
                    doc.Revision++;
                    doc.UpdatedAt = rec.UpdatedAt;
                    try { _ledger.Save(doc); return true; }
                    catch (Exception ex) when (IsStoreFailure(ex)) { saveError = ex.Message; return false; }
                }

                var backSource = ReadClassic(target, out var backReadError);
                var readbackComplete = backSource is not null && string.IsNullOrWhiteSpace(backSource.ReadError);
                var back = readbackComplete ? backSource!.LegacyDisable : null;

                // 只有 writer 明确成功（无异常返回 true）且完整回读精确 String "1" 才可提交 hidden；
                // 写抛错/返回 false 即使回读恰好为 1 也属归属不明，只保留意图并标 needsAttention，不重写不删除。
                if (readbackComplete && back is not null && back.IsExactString("1") && wrote && !writeThrew)
                {
                    rec.State = ContextMenuLedgerStates.Hidden;
                    rec.HiddenAt = Now();
                    rec.UpdatedAt = rec.HiddenAt.Value;
                    doc.Revision++;
                    doc.UpdatedAt = rec.UpdatedAt;
                    try
                    {
                        _ledger.Save(doc);
                    }
                    catch (Exception ex) when (IsStoreFailure(ex))
                    {
                        return ContextMenuActionResult.Fail("已写入并回读核实 LegacyDisable 为字符串 1，但账本提交 hidden 失败：" + ex.Message + "；当前未确认成功，请刷新检查（磁盘可能保留 hidePrepared），不要视为已完成");
                    }
                    return ContextMenuActionResult.Success("已为当前用户写入 LegacyDisable=1，并回读核实为字符串 1，账本已记录；仅此来源，不代表 Explorer 已实际隐藏或其它来源消失");
                }

                if (!readbackComplete)
                {
                    var reason = backSource?.ReadError;
                    if (string.IsNullOrWhiteSpace(reason)) reason = backReadError;
                    if (string.IsNullOrWhiteSpace(reason)) reason = "未取得可读的回读来源";
                    var marked = MarkAttention(out var saveError);
                    return ContextMenuActionResult.Fail("写入后无法完整回读确认（" + reason + "）；" + (marked ? "账本已标记 needsAttention" : "标记 needsAttention 失败：" + saveError + "，账本保留 hidePrepared") + "；未确认成功，不重写、不删除且不回滚意图，请刷新检查");
                }

                if (back is not null)
                {
                    var otherBack = back;
                    if (otherBack.IsExactString("1"))
                    {
                        var marked = MarkAttention(out var saveError);
                        return ContextMenuActionResult.Fail("回读值为字符串 1，但写入器" + (writeThrew ? "抛出异常：" + writeError : "未报告成功") + "，无法确认该值来源；" + (marked ? "账本保留并标记 needsAttention" : "标记 needsAttention 失败：" + saveError + "，账本保留 hidePrepared") + "；未确认成功，不重写、不删除，请人工检查");
                    }
                    var otherMarked = MarkAttention(out var otherSaveError);
                    return ContextMenuActionResult.Fail("写入后回读值为 " + otherBack.Display + "，不是本工具写入的字符串 1；" + (otherMarked ? "账本保留并标记 needsAttention" : "标记 needsAttention 失败：" + otherSaveError + "，账本保留 hidePrepared") + "；未覆盖或删除该值，请人工检查（" + (writeError.Length > 0 ? writeError : "写入返回 " + wrote) + "）");
                }

                if (wrote && !writeThrew)
                {
                    var absentMarked = MarkAttention(out var absentSaveError);
                    return ContextMenuActionResult.Fail("写入器报告成功，但完整回读未观察到 LegacyDisable；无法确认写入是否发生或已被外部删除；" + (absentMarked ? "账本已标记 needsAttention" : "标记 needsAttention 失败：" + absentSaveError + "，账本保留 hidePrepared") + "；未重写或回滚，请刷新检查");
                }

                // 仅在完整可读回读明确无值，且 writer 未报告成功（返回 false 或抛异常）时，才回滚 pending 意图；绝不删除注册表值。
                var rollbackDoc = CloneDocument(loaded.Document);
                rollbackDoc.Revision++;
                rollbackDoc.UpdatedAt = Now();
                try
                {
                    _ledger.Save(rollbackDoc);
                }
                catch (Exception ex) when (IsStoreFailure(ex))
                {
                    return ContextMenuActionResult.Fail("写入未成功（" + (writeError.Length > 0 ? writeError : "写入器返回 false 且完整回读无 LegacyDisable") + "），且回滚账本失败：" + ex.Message + "；账本保留 hidePrepared，请手动检查，未确认隐藏");
                }
                return ContextMenuActionResult.Fail("无法写入 LegacyDisable：" + (writeError.Length > 0 ? writeError : "条目不存在、没有权限或完整回读无该值") + "；已回滚本工具 pending 记录，未隐藏该条目");
            }
        }
    }

    public ContextMenuActionResult RestoreCurrentUser(string scopeId, ContextMenuRegistryView view, string keyName, bool confirmLegacyV1 = false, bool confirmDrift = false)
    {
        lock (_gate)
        {
            var target = ValidateTargetArgs(scopeId, view, keyName, out var argError);
            if (target is null) return ContextMenuActionResult.Fail(argError);
            IDisposable fileLock;
            try { fileLock = _ledger.AcquireLock(); }
            catch (Exception ex) when (IsStoreFailure(ex)) { return ContextMenuActionResult.Fail("无法取得账本锁：" + ex.Message + "（未修改注册表）"); }
            using (fileLock)
            {
                ContextMenuLedgerLoad loaded;
                try { loaded = _ledger.Load(); }
                catch (Exception ex) when (IsStoreFailure(ex)) { return ContextMenuActionResult.Fail("无法读取账本：" + ex.Message + "（未修改注册表）"); }
                if (loaded.Error is not null) return ContextMenuActionResult.Fail(loaded.Error + "（未修改注册表）");
                ObserveLedgerFloor(loaded.Document);

                var rec = loaded.Document.Records.FirstOrDefault(r => string.Equals(r.Target.IdentityKey, target.IdentityKey, StringComparison.OrdinalIgnoreCase));
                if (rec is null) return ContextMenuActionResult.Fail("没有本工具写入的隐藏记录，不会删除已有 LegacyDisable 或别家值（未修改注册表）");

                var source = ReadClassic(target, out var readError);
                if (source is null) return ContextMenuActionResult.Fail(readError + "（漂移/孤立记录，未修改注册表）");
                if (!string.IsNullOrWhiteSpace(source.ReadError)) return ContextMenuActionResult.Fail("读取不完整，禁止恢复：" + source.ReadError + "（未修改注册表）");
                if (!source.IsOrdinaryClassicVerb) return ContextMenuActionResult.Fail("目标已不是普通直接动词：" + (source.UnsupportedReason ?? "状态已变化") + "（未修改注册表）");
                var legacy = source.LegacyDisable;
                var display = string.IsNullOrWhiteSpace(source.DisplayName) ? target.KeyName : ContextMenuKeyName.Clean(source.DisplayName, 120);

                if (rec.Origin == "v1" && !confirmLegacyV1)
                    return new ContextMenuActionResult(false, "这是旧版 v1 账本记录，缺少指纹，无法区分键被删除重建；恢复只删除当前精确字符串 1。请明确确认旧版风险后重试。", NeedsConfirmation: true, ConfirmLegacyV1: true);

                if (rec.State == ContextMenuLedgerStates.NeedsAttention)
                    return ContextMenuActionResult.Fail("账本记录处于 needsAttention：不自动改注册表或凭猜测清账本；请人工检查，未修改注册表");

                if (rec.State == ContextMenuLedgerStates.Hidden)
                {
                    if (legacy is null) return ContextMenuActionResult.Fail("账本与注册表不一致：LegacyDisable 已不存在，不自动重建或删除（未修改注册表）");
                    if (!legacy.IsExactString("1")) return ContextMenuActionResult.Fail("账本与注册表不一致：当前 LegacyDisable=" + legacy.Display + "，不是本工具写入的字符串 1；不删除别家值（未修改注册表）");
                    if (rec.Origin != "v1")
                    {
                        if (rec.Fingerprint is null) return ContextMenuActionResult.Fail("账本缺少基线指纹，无法核对，未修改注册表");
                        var same = string.Equals(rec.Fingerprint, source.Fingerprint, StringComparison.Ordinal);
                        var confirmed = rec.ConfirmedFingerprint is not null && string.Equals(rec.ConfirmedFingerprint, source.Fingerprint, StringComparison.Ordinal);
                        if (!same && !confirmed && !confirmDrift)
                            return new ContextMenuActionResult(false, "当前来源指纹与隐藏时基线不一致（或尚未确认）。额外确认后，仅会删除本工具记录的精确字符串 1 并更新账本，请确认变化来自你知情的系统/软件更新。", NeedsConfirmation: true, ConfirmDrift: true);
                    }
                }
                else if (rec.State == ContextMenuLedgerStates.HidePrepared)
                {
                    if (legacy is null)
                    {
                        if (!confirmDrift && rec.Origin != "v1")
                            return new ContextMenuActionResult(false, "上次隐藏仅留下未提交的 hidePrepared 意图，当前没有 LegacyDisable。确认后只会清理本工具账本记录，不再写注册表。", NeedsConfirmation: true, ConfirmDrift: true);
                        // 无值可删：仅移除 pending 记录。
                        return CompleteLedgerCleanup(loaded.Document, rec, "当前已不存在 LegacyDisable，未执行删除；上次隐藏仅留下未提交的账本意图，已仅清理该账本记录，未修改注册表（无法确认此前是否曾写入）");
                    }
                    if (!legacy.IsExactString("1")) return ContextMenuActionResult.Fail("hidePrepared 状态与当前 LegacyDisable=" + legacy.Display + " 不一致；不自动删除，未修改注册表");
                    if (rec.Fingerprint is null || !string.Equals(rec.Fingerprint, source.Fingerprint, StringComparison.Ordinal))
                        return ContextMenuActionResult.Fail("hidePrepared 指纹与当前不一致，不能确认归属；未修改注册表");
                    if (!confirmDrift)
                        return new ContextMenuActionResult(false, "上次隐藏已写入精确 1，但账本仍是未提交的 hidePrepared。额外确认后只删除这个由本工具记录的精确字符串 1 并清理账本。", NeedsConfirmation: true, ConfirmDrift: true);
                }
                else if (rec.State == ContextMenuLedgerStates.RestorePrepared)
                {
                    if (legacy is null)
                        return CompleteLedgerCleanup(loaded.Document, rec, "LegacyDisable 已不存在，已清理上次恢复留下的账本记录（未再改动注册表）");
                    if (legacy.IsExactString("1"))
                    {
                        if (!confirmDrift)
                            return new ContextMenuActionResult(false, "上次恢复尚未确认完成且当前 LegacyDisable 仍为字符串 1（可能删除未成功或外部重建）。额外确认后才会再次只删除这个精确值并清理账本。", NeedsConfirmation: true, ConfirmDrift: true);
                    }
                    else return ContextMenuActionResult.Fail("restorePrepared 与当前 LegacyDisable=" + legacy.Display + " 不一致；不自动删除或覆盖，未修改注册表");
                }
                else
                {
                    return ContextMenuActionResult.Fail("未知的账本状态，未修改注册表");
                }

                if (legacy is null || !legacy.IsExactString("1"))
                    return ContextMenuActionResult.Fail("当前值不是本工具可恢复的精确字符串 1；未修改注册表");

                var now = Now();
                var doc = CloneDocument(loaded.Document);
                var targetRec = doc.Records.First(r => r.Id == rec.Id);
                targetRec.State = ContextMenuLedgerStates.RestorePrepared;
                targetRec.UpdatedAt = now;
                if (confirmDrift || rec.Origin == "v1") targetRec.ConfirmedFingerprint = source.Fingerprint;
                doc.Revision++;
                doc.UpdatedAt = now;
                try { Persist(loaded, doc); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or System.Security.SecurityException)
                {
                    return ContextMenuActionResult.Fail("保存恢复意图账本失败：" + ex.Message + "（未修改注册表）");
                }

                bool deleted;
                string deleteError = "";
                try { deleted = _writer.DeleteLegacyDisable(target); }
                catch (Exception ex) { deleted = false; deleteError = ex.Message; }

                var backSource = ReadClassic(target, out var backReadError);
                if (backSource is not null && string.IsNullOrWhiteSpace(backSource.ReadError) && backSource.LegacyDisable is null)
                {
                    // 仅当写入器明确返回 true 且无异常时，才可称本次由本工具删除；false/异常即使回读无值也可能已被别家移除。
                    if (deleted && deleteError.Length == 0)
                        return CompleteLedgerCleanup(doc, targetRec, "写入器报告成功删除且完整回读核实 LegacyDisable 已不存在；未删键、未改其他值，已移除账本记录");
                    var attribution = deleteError.Length > 0 ? "删除调用抛出异常：" + deleteError : "写入器返回 false（未报告删除成功）";
                    return CompleteLedgerCleanup(doc, targetRec,
                        "完整回读 LegacyDisable 现已不存在，但无法确认本次由本工具删除（" + attribution + "；可能已由其他程序或先前操作移除）。未确认本次恢复成功，仅清理本工具账本记录",
                        confirmedSuccess: false);
                }
                if (backSource?.LegacyDisable is not null)
                {
                    var backLegacy = backSource.LegacyDisable;
                    if (backLegacy.IsExactString("1"))
                        return ContextMenuActionResult.Fail("删除后回读 LegacyDisable 仍为字符串 1；未确认恢复，账本保留 restorePrepared，请刷新或人工检查（" + (deleteError.Length > 0 ? deleteError : "删除返回 " + deleted) + "）");
                    // 外部改成其他值：标记需要人工处理（不覆盖/不删除该值）。
                    return MarkAttentionAfterRestore(loaded, doc, targetRec, "删除后回读 LegacyDisable 变为 " + backLegacy.Display + "，不是预期的“不存在”；已停止，请人工检查（" + (deleteError.Length > 0 ? deleteError : "删除返回 " + deleted) + "）");
                }
                return ContextMenuActionResult.Fail("删除请求后无法回读确认目标值不存在：" + (string.IsNullOrWhiteSpace(backReadError) ? "读取结果不完整" : backReadError) + "；账本保留 restorePrepared，未确认成功，请刷新检查（" + (deleteError.Length > 0 ? deleteError : "删除返回 " + deleted) + "）");
            }
        }
    }

    private ContextMenuActionResult CompleteLedgerCleanup(ContextMenuLedgerDocument currentDoc, ContextMenuLedgerRecord rec, string successMessage, bool confirmedSuccess = true)
    {
        // 基于本次恢复已保存的最新 prepared 文档克隆，保留 Revision 单调递增，随后仅移除目标记录。
        var doc = CloneDocument(currentDoc);
        doc.Records.RemoveAll(r => r.Id == rec.Id);
        doc.Revision++;
        doc.UpdatedAt = Now();
        try { _ledger.Save(doc); }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return ContextMenuActionResult.Fail("注册表值已不存在或无需改动，但更新账本失败：" + ex.Message + "；请刷新检查或手动清理账本记录");
        }
        var message = successMessage + "：" + ContextMenuKeyName.Clean(rec.Target.KeyName, 100);
        return confirmedSuccess ? ContextMenuActionResult.Success(message) : ContextMenuActionResult.Fail(message);
    }

    private ContextMenuActionResult MarkAttentionAfterRestore(ContextMenuLedgerLoad loaded, ContextMenuLedgerDocument preparedDoc, ContextMenuLedgerRecord targetRec, string failureMessage)
    {
        try
        {
            var attention = CloneDocument(preparedDoc);
            var r = attention.Records.First(x => x.Id == targetRec.Id);
            r.State = ContextMenuLedgerStates.NeedsAttention;
            r.UpdatedAt = Now();
            attention.Revision++;
            attention.UpdatedAt = r.UpdatedAt;
            _ledger.Save(attention);
            return ContextMenuActionResult.Fail(failureMessage + "；已标记 needsAttention，未删除或覆盖外部值");
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return ContextMenuActionResult.Fail(failureMessage + "；且标记 needsAttention 失败：" + ex.Message + "，账本可能保留 restorePrepared");
        }
    }
}
