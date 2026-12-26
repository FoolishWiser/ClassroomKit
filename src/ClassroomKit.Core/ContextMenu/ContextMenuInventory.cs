namespace ClassroomKit.Core.ContextMenu;

public sealed class ContextMenuSourceStatus
{
    public ContextMenuSource Source { get; init; } = new();
    public ContextMenuSourceState State { get; init; }
    public bool CanHide { get; init; }
    public bool CanRestore { get; init; }
    public bool NeedsDriftConfirm { get; init; }
    public bool NeedsLegacyConfirm { get; init; }
    public string StatusText { get; init; } = "";
    public string ActionHint { get; init; } = "";
    public string StateKey => State switch
    {
        ContextMenuSourceState.Hideable => "actionable",
        ContextMenuSourceState.ManagedHidden => "managed-hidden",
        ContextMenuSourceState.ForeignMarked => "foreign",
        ContextMenuSourceState.Drifted => "drifted",
        ContextMenuSourceState.Incomplete => "incomplete",
        _ => "readonly",
    };
    public bool IsActionable => CanHide || CanRestore;
    public string DisplayName => ContextMenuKeyName.Clean(Source.DisplayName, 120) is { Length: > 0 } n ? n : Source.Target.KeyName;
    public string HiveLabel => Source.HiveLabel;
    public string ViewLabel => Source.ViewLabel;
    public string ControlText => Source.Kind == ContextMenuSourceKind.ShellExtension
        ? "只读盘点（不加载扩展、不修改）"
        : CanHide ? "可写入（仅当前用户）"
        : CanRestore ? (NeedsLegacyConfirm ? "可恢复（旧版账本，需额外确认）" : NeedsDriftConfirm ? "可恢复（状态已变，需额外确认）" : "可恢复（仅删除本工具标记）")
        : "只读";
    public string ButtonText => CanHide ? "对本用户写入隐藏标记…" : CanRestore ? "恢复本工具写入的标记…" : "只读（无写入操作）";
}

public sealed class ContextMenuGroup
{
    public string GroupKey { get; init; } = "";
    public ContextMenuScope Scope { get; init; } = ContextMenuScopes.All[0];
    public string KeyName { get; init; } = "";
    public ContextMenuSourceKind Kind { get; init; }
    public string DisplayName { get; init; } = "";
    public IReadOnlyList<ContextMenuSourceStatus> Sources { get; init; } = Array.Empty<ContextMenuSourceStatus>();
    public string ScopeTitle => Scope.Title;
    public string KindLabel => Kind == ContextMenuSourceKind.ClassicVerb ? "经典动词" : "Shell 扩展 · 只读";
    public string SourceCountText => Sources.Count + " 个物理来源";
    public bool HasMultipleSources => Sources.Count > 1;
    public bool HasWritable => Sources.Any(s => s.CanHide || s.CanRestore);
    public bool HasIncomplete => Sources.Any(s => s.State == ContextMenuSourceState.Incomplete);
    public bool HasDrift => Sources.Any(s => s.State == ContextMenuSourceState.Drifted);
    public string SourceBadgeText => string.Join(" / ", Sources.Select(s => s.HiveLabel + "·" + (s.Source.Target.View == ContextMenuRegistryView.Registry64 ? "64" : "32")).Distinct());
    public string SummaryText
    {
        get
        {
            var parts = new List<string>();
            var hide = Sources.Count(s => s.CanHide);
            var restore = Sources.Count(s => s.CanRestore);
            var drift = Sources.Count(s => s.State == ContextMenuSourceState.Drifted);
            var foreign = Sources.Count(s => s.State == ContextMenuSourceState.ForeignMarked);
            var incomplete = Sources.Count(s => s.State == ContextMenuSourceState.Incomplete);
            var ro = Sources.Count(s => s.State == ContextMenuSourceState.ReadOnly);
            if (hide > 0) parts.Add("可写入 " + hide);
            if (restore > 0) parts.Add("可恢复 " + restore);
            if (drift > 0) parts.Add("漂移/待处理 " + drift);
            if (foreign > 0) parts.Add("其他标记 " + foreign);
            if (ro > 0) parts.Add("只读 " + ro);
            if (incomplete > 0) parts.Add("读取不完整 " + incomplete);
            return string.Join(" · ", parts);
        }
    }
    public string SourceSummaryLine
    {
        get
        {
            var classic = Sources.Where(s => s.Source.Kind == ContextMenuSourceKind.ClassicVerb).ToList();
            if (classic.Count == 0) return Sources.Count == 1 ? "仅有 Shell 扩展来源（只读）" : "仅有 Shell 扩展来源（只读）";
            var hives = classic.Select(s => s.Source.HiveLabel).Distinct().ToList();
            if (hives.Count > 1) return "当前用户与所有用户均有来源；每个来源需分别确认，不代表 Explorer 已统一应用";
            if (hives[0] == "HKLM") return "仅 HKLM 来源：本期只读展示，不写入机器项";
            var writable = Sources.Any(s => s.CanHide || s.CanRestore);
            if (!writable && Sources.Count > 1) return "仅当前用户来源可管理；其余来源只读展示";
            return "仅当前用户 HKCU 来源可安全管理";
        }
    }
}

/// <summary>仅存在于本工具账本、当前枚举不到经典动词来源的记录；只能明确确认后仅归档账本，不重建键或值。</summary>
public sealed class ContextMenuOrphanRecord
{
    public ContextMenuLedgerRecord Record { get; init; } = new();
    public string RecordId => Record.Id.ToString("D");
    public string DisplayName => ContextMenuKeyName.Clean(Record.Target.KeyName, 120) is { Length: > 0 } n ? n : Record.Target.KeyName;
    public string ScopeTitle => Record.Target.ScopeTitle;
    public string RegistryPath => ContextMenuPaths.ShellKeyPath(Record.Target);
    public string OriginText => Record.Origin == "v1" ? "旧版 v1 账本（无基线指纹）" : "v2 账本";
    public string StateText => Record.State switch
    {
        ContextMenuLedgerStates.Hidden => "hidden：账本记为已隐藏，但当前未枚举到来源",
        ContextMenuLedgerStates.HidePrepared => "hidePrepared：仅保留未提交的隐藏意图，当前未枚举到来源",
        ContextMenuLedgerStates.RestorePrepared => "restorePrepared：仅保留未完成的恢复意图，当前未枚举到来源",
        ContextMenuLedgerStates.NeedsAttention => "needsAttention：上次操作未确认，当前未枚举到来源",
        _ => "未知账本状态",
    };
    public string FingerprintText => Record.Fingerprint is null ? "未记录" : Record.Fingerprint;
    public string DetailText => $"账本记录 ID：{RecordId} · {OriginText} · {StateText}\n登记路径：{RegistryPath}\n基线指纹：{FingerprintText} · 登记 {Record.RecordedAt:yyyy-MM-dd HH:mm:ss zzz} · 更新 {Record.UpdatedAt:yyyy-MM-dd HH:mm:ss zzz}";
    public string ActionHint => "当前只读诊断：不会重建键、写值、删除注册表值或自动恢复。若确认不再需要此记录，可明确确认后仅从本工具账本移除（不操作注册表）。";
    public string ArchiveButtonText => "仅归档账本记录…";
}

public sealed class ContextMenuScanResult
{
    public IReadOnlyList<ContextMenuGroup> Groups { get; init; } = Array.Empty<ContextMenuGroup>();
    public IReadOnlyList<ContextMenuOrphanRecord> Orphans { get; init; } = Array.Empty<ContextMenuOrphanRecord>();
    public IReadOnlyList<ContextMenuDiagnostic> Diagnostics { get; init; } = Array.Empty<ContextMenuDiagnostic>();
    public IReadOnlyList<ContextMenuScopeRead> ScopeReads { get; init; } = Array.Empty<ContextMenuScopeRead>();
    public string? LedgerError { get; init; }
    public bool LedgerUsable { get; init; } = true;
    public DateTimeOffset ScannedAt { get; init; }
    public int LogicalCount => Groups.Count;
    public int PhysicalSourceCount => Groups.Sum(g => g.Sources.Count);
    public int HideableSourceCount => Groups.Sum(g => g.Sources.Count(s => s.CanHide));
    public int ManagedHiddenCount => Groups.Sum(g => g.Sources.Count(s => s.CanRestore && s.State == ContextMenuSourceState.ManagedHidden));
    public int ForeignMarkedCount => Groups.Sum(g => g.Sources.Count(s => s.State == ContextMenuSourceState.ForeignMarked));
    public int DriftedCount => Groups.Sum(g => g.Sources.Count(s => s.State == ContextMenuSourceState.Drifted));
    public int IncompleteCount => Groups.Sum(g => g.Sources.Count(s => s.State == ContextMenuSourceState.Incomplete));
    public bool HasPartialRead => IncompleteCount > 0 || Diagnostics.Count > 0 || !LedgerUsable;
    public int CountForScope(string? scopeId) => string.IsNullOrEmpty(scopeId) || scopeId == "all" ? Groups.Count : Groups.Count(g => string.Equals(g.Scope.Id, scopeId, StringComparison.OrdinalIgnoreCase));
}

public enum ContextMenuKindFilter { All, ClassicVerb, ShellExtension }
public enum ContextMenuHiveFilter { All, Hkcu, Hklm, Multiple }
public enum ContextMenuViewFilter { All, Registry64, Registry32 }
public enum ContextMenuStateFilter { All, Actionable, ManagedHidden, ForeignMarked, ReadOnly, Drifted, Incomplete }

public sealed record ContextMenuQuery(
    string? ScopeId = null,
    string? SearchText = null,
    ContextMenuKindFilter Kind = ContextMenuKindFilter.All,
    ContextMenuHiveFilter Hive = ContextMenuHiveFilter.All,
    ContextMenuViewFilter View = ContextMenuViewFilter.All,
    ContextMenuStateFilter State = ContextMenuStateFilter.All);

public sealed record ContextMenuQueryResult(IReadOnlyList<ContextMenuGroup> Groups, int MatchedSourceCount, int TotalSourceCount);

public static class ContextMenuInventory
{
    public static ContextMenuQueryResult Query(IReadOnlyList<ContextMenuGroup> groups, ContextMenuQuery query)
    {
        var search = string.IsNullOrWhiteSpace(query.SearchText) ? null : query.SearchText.Trim();
        var scopeId = string.IsNullOrWhiteSpace(query.ScopeId) || query.ScopeId == "all" ? null : query.ScopeId;
        var result = new List<ContextMenuGroup>();
        var matchedSources = 0;
        foreach (var g in groups)
        {
            if (scopeId is not null && !string.Equals(g.Scope.Id, scopeId, StringComparison.OrdinalIgnoreCase)) continue;
            if (query.Kind == ContextMenuKindFilter.ClassicVerb && g.Kind != ContextMenuSourceKind.ClassicVerb) continue;
            if (query.Kind == ContextMenuKindFilter.ShellExtension && g.Kind != ContextMenuSourceKind.ShellExtension) continue;
            if (query.Hive == ContextMenuHiveFilter.Hkcu && !g.Sources.Any(s => s.Source.Target.Hive == ContextMenuHive.HKCU)) continue;
            if (query.Hive == ContextMenuHiveFilter.Hklm && !g.Sources.Any(s => s.Source.Target.Hive == ContextMenuHive.HKLM)) continue;
            if (query.Hive == ContextMenuHiveFilter.Multiple && g.Sources.Select(s => s.Source.Target.Hive).Distinct().Count() < 2) continue;
            if (query.View == ContextMenuViewFilter.Registry64 && !g.Sources.Any(s => s.Source.Target.View == ContextMenuRegistryView.Registry64)) continue;
            if (query.View == ContextMenuViewFilter.Registry32 && !g.Sources.Any(s => s.Source.Target.View == ContextMenuRegistryView.Registry32)) continue;

            var groupSearchMatch = search is null || MatchesGroup(g, search);
            var matched = 0;
            foreach (var s in g.Sources)
            {
                if (!MatchesState(s, query.State)) continue;
                if (search is not null && !groupSearchMatch && !MatchesSource(s, search)) continue;
                matched++;
            }
            if (matched == 0) continue;
            result.Add(g);
            matchedSources += matched;
        }
        return new ContextMenuQueryResult(result, matchedSources, groups.Sum(g => g.Sources.Count));
    }

    private static bool MatchesState(ContextMenuSourceStatus s, ContextMenuStateFilter filter) => filter switch
    {
        ContextMenuStateFilter.All => true,
        ContextMenuStateFilter.Actionable => s.CanHide || s.CanRestore,
        ContextMenuStateFilter.ManagedHidden => s.State == ContextMenuSourceState.ManagedHidden,
        ContextMenuStateFilter.ForeignMarked => s.State == ContextMenuSourceState.ForeignMarked,
        ContextMenuStateFilter.ReadOnly => s.State == ContextMenuSourceState.ReadOnly,
        ContextMenuStateFilter.Drifted => s.State == ContextMenuSourceState.Drifted,
        ContextMenuStateFilter.Incomplete => s.State == ContextMenuSourceState.Incomplete,
        _ => true,
    };

    private static bool MatchesGroup(ContextMenuGroup g, string search)
    {
        if (Contains(search, g.DisplayName) || Contains(search, g.KeyName) || Contains(search, g.Scope.Title) || Contains(search, g.KindLabel) || Contains(search, g.SummaryText)) return true;
        return g.Sources.Any(s => MatchesSource(s, search));
    }

    private static bool MatchesSource(ContextMenuSourceStatus s, string search)
    {
        var src = s.Source;
        return Contains(search, s.StatusText) || Contains(search, s.StateKey) || Contains(search, s.ControlText)
            || Contains(search, src.DisplayName) || Contains(search, src.Target.KeyName) || Contains(search, src.RegistryPath)
            || Contains(search, src.CommandText) || Contains(search, src.CommandDisplay) || Contains(search, src.Clsid) || Contains(search, src.ModulePath)
            || Contains(search, src.ModuleValueName) || Contains(search, src.ResolutionNote) || Contains(search, src.UnsupportedReason)
            || Contains(search, src.HiveLabel) || Contains(search, src.ViewLabel);
    }

    private static bool Contains(string? haystack, string? needle) =>
        !string.IsNullOrEmpty(haystack) && !string.IsNullOrEmpty(needle) && haystack.Contains(needle!, StringComparison.OrdinalIgnoreCase);

    public static string BuildFingerprint(ContextMenuSource source)
    {
        // 纯函数只用于验证测试/内存假：真实指纹由 Reader 汇总原始字段后写入 source.Fingerprint；此方法保留稳定序列化语义。
        var sb = new System.Text.StringBuilder();
        sb.Append("v2\nscope=").Append(source.Target.ScopeId.ToLowerInvariant()).Append('\n');
        sb.Append("hive=").Append(source.Target.Hive).Append('\n');
        sb.Append("view=").Append(source.Target.View).Append('\n');
        sb.Append("key=").Append(source.Target.KeyName.ToLowerInvariant()).Append('\n');
        sb.Append("kind=").Append(source.Kind).Append('\n');
        sb.Append("display=").Append(source.DisplayName).Append('\n');
        sb.Append("command=").Append(source.CommandText).Append('\n');
        sb.Append("hasCommand=").Append(source.HasCommand ? '1' : '0').Append('\n');
        sb.Append("commandString=").Append(source.CommandIsString ? '1' : '0').Append('\n');
        sb.Append("ordinary=").Append(source.IsOrdinaryClassicVerb ? '1' : '0').Append('\n');
        sb.Append("unsupported=").Append(source.UnsupportedReason ?? "").Append('\n');
        sb.Append("other=").Append(source.OtherMarkerReason ?? "").Append('\n');
        sb.Append("progOnly=").Append(source.HasProgrammaticAccessOnly ? '1' : '0').Append('\n');
        sb.Append("sub=").Append(source.SubCommands ?? "").Append('\n');
        sb.Append("delegate=").Append(source.DelegateExecute ?? "").Append('\n');
        sb.Append("applies=").Append(source.AppliesTo ?? "").Append('\n');
        sb.Append("clsid=").Append(source.Clsid ?? "").Append('\n');
        sb.Append("moduleName=").Append(source.ModuleValueName ?? "").Append('\n');
        sb.Append("modulePath=").Append(source.ModulePath ?? "").Append('\n');
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }
}
