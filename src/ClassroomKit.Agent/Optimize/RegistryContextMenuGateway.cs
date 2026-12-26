using System.Globalization;
using System.Security;
using ClassroomKit.Core.ContextMenu;
using Microsoft.Win32;

namespace ClassroomKit.Agent.Optimize;

public sealed class RegistryContextMenuReader : IContextMenuReader
{
    private static readonly RegistryView[] Views64 = { RegistryView.Registry64, RegistryView.Registry32 };
    private static readonly RegistryView[] Views32 = { RegistryView.Registry32 };

    public IReadOnlyList<ContextMenuRegistryView> AvailableViews => Environment.Is64BitOperatingSystem
        ? new[] { ContextMenuRegistryView.Registry64, ContextMenuRegistryView.Registry32 }
        : new[] { ContextMenuRegistryView.Registry32 };

    private static RegistryView ToRegView(ContextMenuRegistryView view) =>
        view == ContextMenuRegistryView.Registry64 ? RegistryView.Registry64 : RegistryView.Registry32;

    private static bool IsReadFailure(Exception ex) =>
        ex is UnauthorizedAccessException or SecurityException or IOException or InvalidOperationException or PlatformNotSupportedException or ArgumentException;

    private static RegistryKey? TryOpen(RegistryKey root, string path, bool writable, out string? error)
    {
        error = null;
        try { return root.OpenSubKey(path, writable); }
        catch (Exception ex) when (IsReadFailure(ex)) { error = ex.Message; return null; }
    }

    private static string[] TrySubKeyNames(RegistryKey key, out string? error)
    {
        error = null;
        try { return key.GetSubKeyNames() ?? Array.Empty<string>(); }
        catch (Exception ex) when (IsReadFailure(ex)) { error = ex.Message; return Array.Empty<string>(); }
    }

    private static bool TryFindValueName(RegistryKey key, string name, out string actual)
    {
        var names = key.GetValueNames() ?? Array.Empty<string>();
        foreach (var n in names)
        {
            // 默认注册表值的真实名字就是空串 ""；必须用 found 布尔，绝不能用 actual.Length>0 判存在。
            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) { actual = n; return true; }
        }
        actual = "";
        return false;
    }

    private static bool FindValueName(RegistryKey key, string name, out string actual) => TryFindValueName(key, name, out actual);

    private static ContextMenuValue? ReadValue(RegistryKey key, string valueName)
    {
        if (!TryFindValueName(key, valueName, out var actual)) return null;
        var kind = key.GetValueKind(actual);
        var raw = key.GetValue(actual, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return ToValue(kind, raw);
    }

    private static ContextMenuValue ToValue(RegistryValueKind kind, object? raw)
    {
        if (kind is RegistryValueKind.String or RegistryValueKind.ExpandString)
            return new ContextMenuValue(kind.ToString(), raw as string ?? "");
        // 原始值编码无歧义、保留类型与字节：MultiString 逐元素带长度，Binary/None/Unknown 等字节数组转完整十六进制，数值定宽。
        var data = kind switch
        {
            RegistryValueKind.MultiString => EncodeMultiString(raw as string[] ?? Array.Empty<string>()),
            RegistryValueKind.Binary or RegistryValueKind.None or RegistryValueKind.Unknown => EncodeBytes(raw),
            RegistryValueKind.DWord => "0x" + unchecked((uint)(raw is null ? 0 : Convert.ToInt64(raw, CultureInfo.InvariantCulture))).ToString("X8", CultureInfo.InvariantCulture),
            RegistryValueKind.QWord => "0x" + unchecked((ulong)(raw is null ? 0 : Convert.ToInt64(raw, CultureInfo.InvariantCulture))).ToString("X16", CultureInfo.InvariantCulture),
            _ => raw is null ? "" : Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "",
        };
        return new ContextMenuValue(kind.ToString(), null, data);
    }

    private static string EncodeMultiString(string[] items)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(items.Length).Append('|');
        foreach (var item in items) sb.Append(item.Length).Append(':').Append(item);
        return sb.ToString();
    }

    private static string EncodeBytes(object? raw)
    {
        if (raw is byte[] bytes) return Convert.ToHexString(bytes);
        if (raw is null) return "";
        if (raw is System.Collections.IEnumerable seq and not string)
        {
            var list = new List<byte>();
            foreach (var item in seq) list.Add(Convert.ToByte(item, CultureInfo.InvariantCulture));
            return Convert.ToHexString(list.ToArray());
        }
        return Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "";
    }

    private static string CleanValueText(ContextMenuValue? value, int max)
    {
        if (value is null) return "";
        return ContextMenuKeyName.Clean(value.Text ?? value.Data ?? "", max);
    }

    public ContextMenuReadResult Read(ContextMenuHive hive, ContextMenuRegistryView view)
    {
        var sources = new List<ContextMenuSource>();
        var diagnostics = new List<ContextMenuDiagnostic>();
        var scopeReads = new List<ContextMenuScopeRead>();
        var rv = ToRegView(view);
        RegistryKey? baseKey;
        try
        {
            baseKey = RegistryKey.OpenBaseKey(hive == ContextMenuHive.HKCU ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, rv);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            diagnostics.Add(new ContextMenuDiagnostic(hive, view, null, "open-root", (hive == ContextMenuHive.HKCU ? "HKCU" : "HKLM") + " " + ViewName(view) + " 基项打开失败：" + ex.Message));
            return new ContextMenuReadResult { Diagnostics = diagnostics };
        }

        using (baseKey)
        {
            foreach (var scope in ContextMenuScopes.All)
            {
                var scopeErrors = new List<string>();
                var classesPath = ContextMenuPaths.ClassesPath(hive);
                // ---- classic shell verbs ----
                var shellPath = classesPath + "\\" + scope.ShellRelativePath;
                using (var shellRoot = TryOpen(baseKey, shellPath, false, out var shellErr))
                {
                    if (shellErr is not null)
                    {
                        scopeErrors.Add("无法打开 " + shellPath + "：" + shellErr);
                        diagnostics.Add(new ContextMenuDiagnostic(hive, view, scope.Id, "read-shell", scopeErrors[^1]));
                    }
                    else if (shellRoot is not null)
                    {
                        foreach (var keyName in TrySubKeyNames(shellRoot, out var namesErr))
                        {
                            if (namesErr is not null)
                            {
                                scopeErrors.Add("无法枚举 " + shellPath + "：" + namesErr);
                                diagnostics.Add(new ContextMenuDiagnostic(hive, view, scope.Id, "enum-shell", scopeErrors[^1]));
                                break;
                            }
                            var target = new ContextMenuTarget(scope.Id, hive, view, keyName);
                            try
                            {
                                using var verbKey = shellRoot.OpenSubKey(keyName, false);
                                if (verbKey is null)
                                {
                                    scopeErrors.Add("枚举后无法打开 " + shellPath + "\\" + keyName);
                                    diagnostics.Add(new ContextMenuDiagnostic(hive, view, scope.Id, "open-verb", scopeErrors[^1]));
                                    continue;
                                }
                                sources.Add(ReadClassicVerb(verbKey, target));
                            }
                            catch (Exception ex) when (IsReadFailure(ex))
                            {
                                var msg = "读取失败：" + ex.Message;
                                scopeErrors.Add((shellPath + "\\" + keyName) + " " + msg);
                                diagnostics.Add(new ContextMenuDiagnostic(hive, view, scope.Id, "read-verb", scopeErrors[^1]));
                                sources.Add(new ContextMenuSource
                                {
                                    Target = target, Kind = ContextMenuSourceKind.ClassicVerb, DisplayName = keyName,
                                    ReadError = msg, IsOrdinaryClassicVerb = false, UnsupportedReason = msg,
                                });
                            }
                        }
                    }
                }

                // ---- shellex\ContextMenuHandlers (read-only registration text, never load/execute) ----
                var sxPath = classesPath + "\\" + scope.ShellExtensionRelativePath;
                using (var sxRoot = TryOpen(baseKey, sxPath, false, out var sxErr))
                {
                    if (sxErr is not null)
                    {
                        scopeErrors.Add("无法打开 " + sxPath + "：" + sxErr);
                        diagnostics.Add(new ContextMenuDiagnostic(hive, view, scope.Id, "read-shellex", scopeErrors[^1]));
                    }
                    else if (sxRoot is not null)
                    {
                        foreach (var handlerName in TrySubKeyNames(sxRoot, out var hNamesErr))
                        {
                            if (hNamesErr is not null)
                            {
                                scopeErrors.Add("无法枚举 " + sxPath + "：" + hNamesErr);
                                diagnostics.Add(new ContextMenuDiagnostic(hive, view, scope.Id, "enum-shellex", scopeErrors[^1]));
                                break;
                            }
                            var target = new ContextMenuTarget(scope.Id, hive, view, handlerName);
                            try
                            {
                                using var handlerKey = sxRoot.OpenSubKey(handlerName, false);
                                if (handlerKey is null)
                                {
                                    scopeErrors.Add("枚举后无法打开 " + sxPath + "\\" + handlerName);
                                    diagnostics.Add(new ContextMenuDiagnostic(hive, view, scope.Id, "open-shellex", scopeErrors[^1]));
                                    continue;
                                }
                                sources.Add(ReadShellExtension(handlerKey, target, rv));
                            }
                            catch (Exception ex) when (IsReadFailure(ex))
                            {
                                var msg = "读取失败：" + ex.Message;
                                scopeErrors.Add((sxPath + "\\" + handlerName) + " " + msg);
                                diagnostics.Add(new ContextMenuDiagnostic(hive, view, scope.Id, "read-shellex-entry", scopeErrors[^1]));
                                sources.Add(new ContextMenuSource
                                {
                                    Target = target, Kind = ContextMenuSourceKind.ShellExtension, DisplayName = handlerName,
                                    ReadError = msg, ResolutionNote = msg,
                                });
                            }
                        }
                    }
                }

                scopeReads.Add(new ContextMenuScopeRead(scope.Id, scopeErrors.Count == 0, scopeErrors.Count == 0 ? null : string.Join("；", scopeErrors)));
            }
        }
        return new ContextMenuReadResult { Sources = sources, Diagnostics = diagnostics, ScopeReads = scopeReads };
    }

    private static string ViewName(ContextMenuRegistryView view) => view == ContextMenuRegistryView.Registry64 ? "Registry64" : "Registry32";

    private static void CollectRawKeyFields(RegistryKey? key, string prefix, List<ContextMenuFingerprintField> fields, bool skipLegacyDisable)
    {
        if (key is null)
        {
            fields.Add(new(prefix + "/@present", new ContextMenuValue("Presence", "0")));
            return;
        }
        fields.Add(new(prefix + "/@present", new ContextMenuValue("Presence", "1")));
        foreach (var actual in key.GetValueNames() ?? Array.Empty<string>())
        {
            if (skipLegacyDisable && string.Equals(actual, "LegacyDisable", StringComparison.OrdinalIgnoreCase)) continue;
            var raw = ReadValue(key, actual);
            fields.Add(new(prefix + "/" + actual.ToLowerInvariant(), raw));
        }
    }

    private static ContextMenuSource ReadClassicVerb(RegistryKey verbKey, ContextMenuTarget target)
    {
        var displayValue = ReadValue(verbKey, "");
        var displayName = ContextMenuKeyName.Clean(displayValue?.Text ?? "", 120);
        if (displayName.Length == 0) displayName = target.KeyName;

        var legacy = ReadValue(verbKey, "LegacyDisable");
        var programmatic = FindValueName(verbKey, "ProgrammaticAccessOnly", out _);
        var subCommandsValue = ReadValue(verbKey, "SubCommands");
        var subCommands = subCommandsValue is null ? null : CleanValueText(subCommandsValue, 120);
        var extended = ReadValue(verbKey, "ExtendedSubCommandsKey");
        var appliesToValue = ReadValue(verbKey, "AppliesTo");
        var appliesTo = appliesToValue is null ? null : CleanValueText(appliesToValue, 240) is { Length: > 0 } a ? a : "(存在 AppliesTo)";

        var nestedShell = false;
        try { using var nested = verbKey.OpenSubKey("shell", false); nestedShell = nested is not null; }
        catch (Exception ex) when (IsReadFailure(ex)) { throw; }

        using var commandKey = verbKey.OpenSubKey("command", false);
        var commandValue = commandKey is null ? null : ReadValue(commandKey, "");
        var commandIsString = commandValue is not null && commandValue.IsStringKind;
        var commandText = commandValue?.Text is { Length: > 0 } s ? ContextMenuKeyName.Clean(s, 400) : "";
        var delegateInVerb = ReadValue(verbKey, "DelegateExecute");
        var delegateInCommand = commandKey is not null && FindValueName(commandKey, "DelegateExecute", out _);
        var handlerInCommand = commandKey is not null && FindValueName(commandKey, "ExplorerCommandHandler", out _);
        var hasDelegate = delegateInVerb is not null || delegateInCommand || handlerInCommand;
        var delegateText = delegateInVerb is not null ? CleanValueText(delegateInVerb, 160) : null;

        // 指纹取原始未清洗事实：verb/command 下全部原始值（排除 LegacyDisable）及嵌套 shell 标志。
        var fingerprintFields = new List<ContextMenuFingerprintField>();
        CollectRawKeyFields(verbKey, "verb", fingerprintFields, skipLegacyDisable: true);
        fingerprintFields.Add(new("verb/@nested-shell", new ContextMenuValue("Presence", nestedShell ? "1" : "0")));
        CollectRawKeyFields(commandKey, "command", fingerprintFields, skipLegacyDisable: false);

        string? unsupported = null;
        if (programmatic) unsupported = "存在 ProgrammaticAccessOnly 等其他标记，不接管";
        else if (subCommandsValue is not null) unsupported = "存在 SubCommands（子菜单，即使为空也视为子菜单），只读";
        else if (extended is not null) unsupported = "存在 ExtendedSubCommandsKey（动态子菜单），只读";
        else if (nestedShell) unsupported = "存在嵌套 shell 子菜单，只读";
        else if (hasDelegate) unsupported = "存在 DelegateExecute/ExplorerCommandHandler 委托，只读";
        else if (commandKey is null || commandValue is null) unsupported = "缺少直接 command 默认命令，只读";
        else if (!commandIsString) unsupported = "command 默认值不是字符串类型（" + commandValue.Kind + "），只读";

        var source = new ContextMenuSource
        {
            Target = target, Kind = ContextMenuSourceKind.ClassicVerb, DisplayName = displayName,
            CommandText = commandText, HasCommand = commandValue is not null, CommandIsString = commandIsString,
            IsOrdinaryClassicVerb = unsupported is null, UnsupportedReason = unsupported,
            LegacyDisable = legacy, HasProgrammaticAccessOnly = programmatic,
            SubCommands = subCommandsValue is null ? null : (subCommands!.Length == 0 ? "(空)" : subCommands),
            DelegateExecute = delegateText ?? (hasDelegate ? "(存在委托)" : null),
            AppliesTo = appliesTo,
        };
        return new ContextMenuSource
        {
            Target = source.Target, Kind = source.Kind, DisplayName = source.DisplayName, CommandText = source.CommandText,
            HasCommand = source.HasCommand, CommandIsString = source.CommandIsString, IsOrdinaryClassicVerb = source.IsOrdinaryClassicVerb,
            UnsupportedReason = source.UnsupportedReason, LegacyDisable = source.LegacyDisable, HasProgrammaticAccessOnly = source.HasProgrammaticAccessOnly,
            SubCommands = source.SubCommands, DelegateExecute = source.DelegateExecute, AppliesTo = source.AppliesTo,
            Fingerprint = ContextMenuFingerprint.Build(target, ContextMenuSourceKind.ClassicVerb, fingerprintFields),
        };
    }

    private static ContextMenuSource ReadShellExtension(RegistryKey handlerKey, ContextMenuTarget target, RegistryView rv)
    {
        var display = ReadValue(handlerKey, "");
        var rawClsid = ContextMenuKeyName.Clean(display?.Text ?? display?.Data ?? "", 200);
        var clsid = rawClsid.Length > 0 ? rawClsid : target.KeyName;
        var fingerprintFields = new List<ContextMenuFingerprintField>();
        CollectRawKeyFields(handlerKey, "handler", fingerprintFields, skipLegacyDisable: false);
        var resolvedName = ResolveClassName(rv, clsid, out var moduleName, out var modulePath, out var note, fingerprintFields);
        var displayName = ContextMenuKeyName.Clean(resolvedName ?? target.KeyName, 120);
        if (displayName.Length == 0) displayName = target.KeyName;
        if (rawClsid.Length == 0) note = "处理器键缺少默认 CLSID 值；已回退展示键名。" + note;
        var source = new ContextMenuSource
        {
            Target = target, Kind = ContextMenuSourceKind.ShellExtension, DisplayName = displayName,
            Clsid = rawClsid.Length > 0 ? rawClsid : (LooksClsid(target.KeyName) ? target.KeyName : null),
            ModuleValueName = moduleName, ModulePath = modulePath, ResolutionNote = note,
        };
        return new ContextMenuSource
        {
            Target = source.Target, Kind = source.Kind, DisplayName = source.DisplayName, Clsid = source.Clsid,
            ModuleValueName = source.ModuleValueName, ModulePath = source.ModulePath, ResolutionNote = source.ResolutionNote,
            Fingerprint = ContextMenuFingerprint.Build(target, ContextMenuSourceKind.ShellExtension, fingerprintFields),
        };
    }

    private static bool LooksClsid(string text)
    {
        if (text.Length < 3 || text[0] != '{' || text[^1] != '}') return false;
        return Guid.TryParse(text, out _);
    }

    private static RegistryKey? OpenClassesKey(RegistryHive hive, RegistryView view, string relative, out string? error)
    {
        error = null;
        RegistryKey? baseKey = null;
        try
        {
            baseKey = RegistryKey.OpenBaseKey(hive, view);
            return baseKey.OpenSubKey(@"Software\Classes\" + relative, false);
        }
        catch (Exception ex) when (IsReadFailure(ex)) { error = ex.Message; return null; }
        finally { baseKey?.Dispose(); }
    }

    private static ContextMenuValue? ReadDefaultAt(RegistryHive hive, RegistryView view, string relative, out bool existed, out string? error)
    {
        existed = false;
        error = null;
        using var key = OpenClassesKey(hive, view, relative, out error);
        if (key is null) return null;
        existed = true;
        try { return ReadValue(key, ""); }
        catch (Exception ex) when (IsReadFailure(ex)) { error = ex.Message; return null; }
    }

    private static string ResolveClassName(RegistryView rv, string clsid, out string? moduleName, out string? modulePath, out string note, List<ContextMenuFingerprintField> fingerprintFields)
    {
        moduleName = null;
        modulePath = null;
        if (!ContextMenuKeyName.IsValid(clsid))
        {
            note = "CLSID 含非法键名字符，未解析名称与模块来源。";
            return "";
        }
        clsid = clsid.Trim();
        var notes = new List<string>();
        string? className = null;
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            var val = ReadDefaultAt(hive, rv, @"CLSID\" + clsid, out _, out var err);
            if (val is not null) fingerprintFields.Add(new($"clsid/{clsid.ToLowerInvariant()}/name/{hive.ToString().ToLowerInvariant()}", val));
            if (val is not null && !string.IsNullOrWhiteSpace(val.Text))
            {
                className = ContextMenuKeyName.Clean(val.Text!, 120);
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(className)) notes.Add("无法解析 CLSID 可读名称（未找到注册默认名或读取受限）");

        foreach (var sub in new[] { "InprocServer32", "LocalServer32" })
        {
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                var val = ReadDefaultAt(hive, rv, @"CLSID\" + clsid + @"\" + sub, out _, out var err);
                if (val is not null) fingerprintFields.Add(new($"clsid/{clsid.ToLowerInvariant()}/{sub.ToLowerInvariant()}/{hive.ToString().ToLowerInvariant()}", val));
                if (val is not null && !string.IsNullOrWhiteSpace(val.Text))
                {
                    moduleName = sub + "（默认值）";
                    modulePath = ContextMenuKeyName.Clean(val.Text!, 500);
                    goto foundModule;
                }
            }
        }
        notes.Add("未解析到 InprocServer32/LocalServer32 模块注册值（仅展示注册文本，不加载模块）");
        foundModule:
        note = string.Join(" ", notes);
        return className ?? "";
    }
}

/// <summary>当前用户 HKCU 的窄写入器：只在已存在、Core 校验过的经典动词键写/删 LegacyDisable；拒绝 HKLM。</summary>
public sealed class RegistryContextMenuWriter : IContextMenuWriter
{
    // 窄写入器的最后一道前置重验：在 intent 已落盘后重新打开已有键，只有普通直接动词才允许写/删。
    public bool SetLegacyDisable(ContextMenuTarget target, string value)
    {
        if (target.Hive != ContextMenuHive.HKCU) throw new InvalidOperationException("本期只允许写 HKCU 当前用户右键菜单项");
        if (value != "1") throw new InvalidOperationException("只允许写入固定字符串 1");
        using var check = OpenVerb(target, writable: false);
        if (check is null || !IsOrdinaryDirectVerb(check) || HasValue(check, "LegacyDisable")) return false;
        using var key = OpenVerb(target, writable: true);
        if (key is null || HasValue(key, "LegacyDisable") || !IsOrdinaryDirectVerb(key)) return false;
        key.SetValue("LegacyDisable", "1", RegistryValueKind.String);
        return true;
    }

    public bool DeleteLegacyDisable(ContextMenuTarget target)
    {
        if (target.Hive != ContextMenuHive.HKCU) throw new InvalidOperationException("本期只允许写 HKCU 当前用户右键菜单项");
        using var check = OpenVerb(target, writable: false);
        if (check is null || !IsOrdinaryDirectVerb(check) || !IsExactLegacyOne(check)) return false;
        using var key = OpenVerb(target, writable: true);
        if (key is null || !IsOrdinaryDirectVerb(key) || !IsExactLegacyOne(key)) return false;
        if (!TryFind(key, "LegacyDisable", out var actual)) return false;
        key.DeleteValue(actual, throwOnMissingValue: false);
        return true;
    }

    private static bool HasValue(RegistryKey key, string name) => TryFind(key, name, out _);

    private static bool TryFind(RegistryKey key, string name, out string actual)
    {
        foreach (var n in key.GetValueNames() ?? Array.Empty<string>())
        {
            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) { actual = n; return true; }
        }
        actual = "";
        return false;
    }

    private static bool IsExactLegacyOne(RegistryKey key)
    {
        if (!TryFind(key, "LegacyDisable", out var actual)) return false;
        try
        {
            return key.GetValueKind(actual) == RegistryValueKind.String
                && key.GetValue(actual, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string == "1";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsOrdinaryDirectVerb(RegistryKey verb)
    {
        try
        {
            if (HasValue(verb, "SubCommands") || HasValue(verb, "ExtendedSubCommandsKey") || HasValue(verb, "ProgrammaticAccessOnly") || HasValue(verb, "DelegateExecute")) return false;
            using (var nested = verb.OpenSubKey("shell", false)) { if (nested is not null) return false; }
            using var command = verb.OpenSubKey("command", false);
            if (command is null) return false;
            if (HasValue(command, "DelegateExecute") || HasValue(command, "ExplorerCommandHandler")) return false;
            var names = command.GetValueNames() ?? Array.Empty<string>();
            if (!names.Any(n => n.Length == 0)) return false;
            var kind = command.GetValueKind("");
            return kind is RegistryValueKind.String or RegistryValueKind.ExpandString;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static RegistryKey? OpenVerb(ContextMenuTarget target, bool writable)
    {
        if (ContextMenuScopes.Find(target.ScopeId) is null || !ContextMenuKeyName.IsValid(target.KeyName))
            throw new InvalidOperationException("目标不在右键菜单场景白名单或键名非法");
        var rv = target.View == ContextMenuRegistryView.Registry64 ? RegistryView.Registry64 : RegistryView.Registry32;
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, rv);
        return baseKey.OpenSubKey(ContextMenuPaths.ShellKeyPath(target), writable);
    }
}

public static class ContextMenuRuntimeFactory
{
    public static string LedgerPath()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root)) root = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "";
        if (string.IsNullOrWhiteSpace(root)) root = Path.GetTempPath();
        return Path.Combine(root, "ClassroomKit", "context-menu-ledger.json");
    }

    public static ContextMenuService Create() => new(
        new RegistryContextMenuReader(),
        new RegistryContextMenuWriter(),
        new ContextMenuLedgerFileStore(LedgerPath(), Environment.Is64BitOperatingSystem));
}
