namespace ClassroomKit.Core.ContextMenu;

/// <summary>当前用户经典右键菜单安全可逆管理：仅操作 HKCU\Software\Classes 下三个固定动词根的直接子键。</summary>
public sealed class ContextMenuManager
{
    private const string ClassesRoot = @"Software\Classes";
    private const string LegacyDisableName = "LegacyDisable";
    private readonly object _gate = new();
    private readonly IContextMenuRegistry _registry;
    private readonly ContextMenuLedgerStore _ledger;

    public ContextMenuManager(IContextMenuRegistry registry, string ledgerPath)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        if (string.IsNullOrWhiteSpace(ledgerPath)) throw new ArgumentException("账本路径不能为空", nameof(ledgerPath));
        _ledger = new ContextMenuLedgerStore(ledgerPath);
    }

    public string LedgerPath => _ledger.FilePath;

    public static bool IsValidKeyName(string? keyName) =>
        !string.IsNullOrWhiteSpace(keyName) && keyName.Length <= 255 && keyName is not "." and not ".."
        && keyName.IndexOfAny(new[] { '\\', '/', '\0' }) < 0 && !keyName.Any(char.IsControl);

    private static string LedgerKey(string scope, string keyName) => scope + "|" + keyName;
    private static string RelPath(ContextMenuScopeInfo scope, string keyName) => ClassesRoot + "\\" + scope.RegistrySubKey + "\\" + keyName;
    private static string DisplayPath(ContextMenuScopeInfo scope, string keyName) => @"HKCU\" + RelPath(scope, keyName);
    private static ContextMenuActionResult Fail(string message) => new(false, message);

    public ContextMenuListResult List()
    {
        lock (_gate)
        {
            var errors = new List<string>();
            var loaded = _ledger.Load();
            var ledgerUsable = loaded.Error is null;
            if (loaded.Error is not null) errors.Add(loaded.Error);
            var (entries, matched, readOk) = ReadEntries(loaded.Entries, errors, ledgerUsable);
            if (ledgerUsable)
            {
                foreach (var rec in loaded.Entries)
                {
                    if (!matched.Contains(LedgerKey(rec.Scope, rec.KeyName)) && readOk.Contains(rec.Scope))
                        errors.Add($"账本不一致：{rec.Scope} › {rec.KeyName} 在当前注册表中已不存在（未修改注册表，请手动检查账本）");
                }
            }
            return new ContextMenuListResult(entries, errors);
        }
    }

    private (List<ContextMenuEntry> Entries, HashSet<string> Matched, HashSet<string> ReadOk) ReadEntries(
        IReadOnlyList<ContextMenuLedgerEntry> ledgerEntries, List<string> errors, bool ledgerUsable)
    {
        var records = new Dictionary<string, ContextMenuLedgerEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in ledgerEntries) records[LedgerKey(e.Scope, e.KeyName)] = e;
        var entries = new List<ContextMenuEntry>();
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var readOk = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scope in ContextMenuScopes.All)
        {
            var root = ClassesRoot + "\\" + scope.RegistrySubKey;
            IReadOnlyList<string> names;
            try { names = _registry.GetSubKeyNames(root); }
            catch (Exception ex) { errors.Add($"无法读取 {scope.DisplayRoot}：{ex.Message}"); continue; }
            readOk.Add(scope.Key);
            foreach (var keyName in names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (!IsValidKeyName(keyName)) continue;
                var id = LedgerKey(scope.Key, keyName);
                records.TryGetValue(id, out var record);
                if (record is not null) matched.Add(id);
                var verbPath = root + "\\" + keyName;
                try
                {
                    var displayValue = _registry.GetValue(verbPath, "");
                    var commandValue = _registry.GetValue(verbPath + "\\command", "");
                    var legacy = _registry.GetValue(verbPath, LegacyDisableName);
                    var displayName = CleanText(displayValue, keyName, 120);
                    var commandText = CleanText(commandValue, "（未找到命令文本）", 400);
                    var status = "显示中";
                    var canHide = ledgerUsable;
                    var canRestore = false;
                    var managedHidden = false;
                    var foreign = false;
                    var mismatch = false;
                    if (record is not null)
                    {
                        if (legacy is { Kind: "String", Text: "1" })
                        {
                            managedHidden = true; canHide = false; canRestore = true; status = "已由本工具隐藏，可恢复";
                        }
                        else
                        {
                            mismatch = true; canHide = false; status = "账本不一致：当前 LegacyDisable 已被修改或缺失，未接管";
                            errors.Add($"账本不一致：「{displayName}」（{DisplayPath(scope, keyName)}）与记录不匹配，未修改注册表，请手动检查");
                        }
                    }
                    else if (legacy is not null)
                    {
                        foreign = true; canHide = false; status = "已有 LegacyDisable（非本工具管理，不接管）";
                    }
                    else if (!ledgerUsable)
                    {
                        canHide = false; status = "显示中（账本不可用，只读）";
                    }
                    entries.Add(new ContextMenuEntry(scope.Key, scope.Title, keyName, displayName, DisplayPath(scope, keyName),
                        commandText, status, canHide, canRestore, managedHidden, foreign, mismatch));
                }
                catch (Exception ex) { errors.Add($"读取 {DisplayPath(scope, keyName)} 失败：{ex.Message}"); }
            }
        }
        return (entries, matched, readOk);
    }

    private static string CleanText(ContextMenuRegistryValue? value, string fallback, int max)
    {
        if (value is null) return fallback;
        if (value.Text is null) return $"（非字符串值：{value.Kind}）";
        var cleaned = new string(value.Text.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray()).Trim();
        if (cleaned.Length == 0) return fallback;
        return cleaned.Length <= max ? cleaned : cleaned[..max] + "…";
    }

    private static string DescribeValue(ContextMenuRegistryValue value) =>
        value.Kind != "String" ? $"类型 {value.Kind}" : value.Text is null ? "空值" : "\"" + value.Text + "\"";

    public ContextMenuActionResult Hide(string scopeKey, string keyName)
    {
        lock (_gate)
        {
            if (ContextMenuScopes.Find(scopeKey) is not { } scope) return Fail("未知的右键菜单位置，未修改注册表");
            if (!IsValidKeyName(keyName)) return Fail("非法的右键菜单项名称，未修改注册表");
            var loaded = _ledger.Load();
            if (loaded.Error is not null) return Fail(loaded.Error + "（未修改注册表）");
            var id = LedgerKey(scope.Key, keyName);
            if (loaded.Entries.Any(e => string.Equals(LedgerKey(e.Scope, e.KeyName), id, StringComparison.OrdinalIgnoreCase)))
                return Fail("账本已有该条目的隐藏记录，未重复修改；如状态不一致请先检查账本");
            var verbPath = RelPath(scope, keyName);
            try
            {
                if (!_registry.KeyExists(verbPath))
                    return Fail($"条目不存在或已被移除：{DisplayPath(scope, keyName)}（未修改注册表）");
                if (_registry.GetValue(verbPath, LegacyDisableName) is not null)
                    return Fail("该条目已有 LegacyDisable（可能由系统、WPS 或其他工具设置），本工具不接管，未修改注册表");
                var display = CleanText(_registry.GetValue(verbPath, ""), keyName, 120);
                var records = loaded.Entries.ToList();
                records.Add(new ContextMenuLedgerEntry { Scope = scope.Key, KeyName = keyName, HiddenAt = DateTimeOffset.Now });
                try { _ledger.Save(records); }
                catch (IOException ex) { return Fail(ex.Message + "（未修改注册表）"); }
                bool written;
                try { written = _registry.SetStringValue(verbPath, LegacyDisableName, "1"); }
                catch (Exception ex)
                {
                    var rolledBack = TryRemoveLedgerRecord(id);
                    var note = rolledBack ? "已回滚账本记录" : "账本回滚失败，请手动检查账本文件";
                    return Fail($"无法写入 LegacyDisable：{ex.Message}；未隐藏该条目（{note}）");
                }
                if (!written)
                {
                    var rolledBack = TryRemoveLedgerRecord(id);
                    var note = rolledBack ? "已回滚账本记录" : "账本回滚失败，请手动检查账本文件";
                    return Fail("条目不存在或无法打开，未修改注册表（" + note + "）");
                }
                return new ContextMenuActionResult(true, $"已隐藏「{display}」：仅写入 LegacyDisable=1，可在本页恢复");
            }
            catch (Exception ex)
            {
                return Fail($"无法访问该右键菜单项：{ex.Message}（未修改注册表）");
            }
        }
    }

    public ContextMenuActionResult Restore(string scopeKey, string keyName)
    {
        lock (_gate)
        {
            if (ContextMenuScopes.Find(scopeKey) is not { } scope) return Fail("未知的右键菜单位置，未修改注册表");
            if (!IsValidKeyName(keyName)) return Fail("非法的右键菜单项名称，未修改注册表");
            var loaded = _ledger.Load();
            if (loaded.Error is not null) return Fail(loaded.Error + "（未修改注册表）");
            var id = LedgerKey(scope.Key, keyName);
            if (!loaded.Entries.Any(e => string.Equals(LedgerKey(e.Scope, e.KeyName), id, StringComparison.OrdinalIgnoreCase)))
                return Fail("没有本工具写入的隐藏记录，不会删除已有 LegacyDisable（不接管，未修改注册表）");
            var verbPath = RelPath(scope, keyName);
            try
            {
                var legacy = _registry.GetValue(verbPath, LegacyDisableName);
                if (legacy is null)
                    return Fail("账本与当前注册表不一致：条目或 LegacyDisable 已不存在，未修改注册表，请手动检查");
                if (legacy is not { Kind: "String", Text: "1" })
                    return Fail($"账本与当前注册表不一致：LegacyDisable 当前为 {DescribeValue(legacy)}，不是本工具写入的字符串 1，未修改注册表");
                var display = CleanText(_registry.GetValue(verbPath, ""), keyName, 120);
                bool deleted;
                try { deleted = _registry.DeleteValue(verbPath, LegacyDisableName); }
                catch (Exception ex) { return Fail($"无法删除 LegacyDisable：{ex.Message}；注册表未改动，账本保留"); }
                if (!deleted) return Fail("条目或 LegacyDisable 在恢复前已消失，未修改注册表，账本保留");
                var remaining = loaded.Entries.Where(e => !string.Equals(LedgerKey(e.Scope, e.KeyName), id, StringComparison.OrdinalIgnoreCase)).ToList();
                try { _ledger.Save(remaining); }
                catch (IOException ex) { return Fail($"已删除 LegacyDisable，但更新账本失败：{ex.Message}；请刷新并手动检查"); }
                return new ContextMenuActionResult(true, $"已恢复「{display}」：仅删除本工具写入的 LegacyDisable，未改动其他值");
            }
            catch (Exception ex) { return Fail($"无法访问该右键菜单项：{ex.Message}（未修改注册表）"); }
        }
    }

    private bool TryRemoveLedgerRecord(string id)
    {
        try
        {
            var loaded = _ledger.Load();
            if (loaded.Error is not null) return false;
            var kept = loaded.Entries.Where(e => !string.Equals(LedgerKey(e.Scope, e.KeyName), id, StringComparison.OrdinalIgnoreCase)).ToList();
            _ledger.Save(kept);
            return true;
        }
        catch { return false; }
    }
}
