using System.Globalization;

namespace ClassroomKit.Core.ContextMenu;

public enum ContextMenuHive { HKCU, HKLM }

public enum ContextMenuRegistryView { Registry64, Registry32 }

public enum ContextMenuSourceKind { ClassicVerb, ShellExtension }

public enum ContextMenuSourceState { ReadOnly, Hideable, ManagedHidden, ForeignMarked, Drifted, Incomplete }

/// <summary>冻结的 10 个场景；界面/命令只能提交 scopeId，不能提交任意注册表路径。</summary>
public sealed record ContextMenuScope(string Id, string Title, string ClassesRelativePath)
{
    public string ShellRelativePath => ClassesRelativePath + "\\shell";
    public string ShellExtensionRelativePath => ClassesRelativePath + "\\shellex\\ContextMenuHandlers";
    public string ShellDisplayPath => @"HKCU\Software\Classes\" + ShellRelativePath;
}

public static class ContextMenuScopes
{
    public static IReadOnlyList<ContextMenuScope> All { get; } = new[]
    {
        new ContextMenuScope("files", "所有文件", "*"),
        new ContextMenuScope("all-filesystem-objects", "所有文件系统对象", "AllFilesystemObjects"),
        new ContextMenuScope("folder", "文件夹", "Directory"),
        new ContextMenuScope("folder-background", "文件夹空白处", "Directory\\Background"),
        new ContextMenuScope("desktop", "桌面", "DesktopBackground"),
        new ContextMenuScope("drive", "磁盘", "Drive"),
        new ContextMenuScope("computer", "此电脑", @"CLSID\{20D04FE0-3AEA-1069-A2D8-08002B30309D}"),
        new ContextMenuScope("recycle-bin", "回收站", @"CLSID\{645FF040-5081-101B-9F08-00AA002F954E}"),
        new ContextMenuScope("library", "库", "LibraryFolder"),
        new ContextMenuScope("unknown", "未知类型", "Unknown"),
    };

    public static ContextMenuScope? Find(string? id) =>
        All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    public static string IdFromLegacy(string scope) => scope switch
    {
        "files" => "files",
        "directory" => "folder",
        "background" => "folder-background",
        _ => "",
    };
}

public static class ContextMenuKeyName
{
    public static bool IsValid(string? keyName) =>
        !string.IsNullOrWhiteSpace(keyName) && keyName.Length <= 255 && keyName is not "." and not ".."
        && keyName.IndexOfAny(new[] { '\\', '/', '\0' }) < 0 && !keyName.Any(char.IsControl);

    public static string Clean(string? text, int max = 240)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var b = new System.Text.StringBuilder(Math.Min(text.Length, max));
        foreach (var ch in text)
        {
            if (b.Length >= max) { b.Append('…'); break; }
            // 清洗控制字符和双向覆盖字符，不改变注册表原值。
            if (char.IsControl(ch) || ch == '\u202A' || ch == '\u202B' || ch == '\u202C' || ch == '\u202D' || ch == '\u202E' || ch == '\u2066' || ch == '\u2067' || ch == '\u2068' || ch == '\u2069')
                b.Append(' ');
            else b.Append(ch);
        }
        return b.ToString().Trim();
    }
}

public sealed record ContextMenuTarget(string ScopeId, ContextMenuHive Hive, ContextMenuRegistryView View, string KeyName)
{
    public string ScopeTitle => ContextMenuScopes.Find(ScopeId)?.Title ?? ScopeId;
    public string HiveLabel => Hive == ContextMenuHive.HKCU ? "HKCU" : "HKLM";
    public string ViewLabel => View == ContextMenuRegistryView.Registry64 ? "64 位视图" : "32 位视图";
    public string IdentityKey => (ScopeId + "|" + Hive + "|" + View + "|" + KeyName).ToLowerInvariant();
}

/// <summary>原样读取结果：Kind 为注册表类型名，Text 为字符串型原值（未展开），Data 为非字符串型的规范文本。</summary>
public sealed record ContextMenuValue(string Kind, string? Text, string? Data = null, bool Unreadable = false)
{
    public bool IsString => !Unreadable && Kind == "String";
    public bool IsExactString(string expected) => IsString && Text == expected;
    public bool IsStringKind => !Unreadable && Kind is "String" or "ExpandString";
    public string RawText => Text ?? Data ?? "";
    public string Canonical => Kind + "|" + (Unreadable ? "<unreadable>" : RawText);
    public string Display => Unreadable ? "读取失败" : Kind switch
    {
        "String" => "\"" + (Text ?? "") + "\"",
        "ExpandString" => "REG_EXPAND_SZ \"" + (Text ?? "") + "\"",
        "DWord" => "REG_DWORD " + (Data ?? Text ?? ""),
        "QWord" => "REG_QWORD " + (Data ?? Text ?? ""),
        "MultiString" => "REG_MULTI_SZ",
        "Binary" => "REG_BINARY",
        "None" => "REG_NONE",
        _ => Kind,
    };
}

public sealed class ContextMenuSource
{
    public ContextMenuTarget Target { get; init; } = new("", ContextMenuHive.HKCU, ContextMenuRegistryView.Registry64, "");
    public ContextMenuSourceKind Kind { get; init; } = ContextMenuSourceKind.ClassicVerb;
    public string ScopeTitle => Target.ScopeTitle;
    public string DisplayName { get; init; } = "";
    public string CommandText { get; init; } = "";
    public bool HasCommand { get; init; }
    public bool CommandIsString { get; init; }
    public bool IsOrdinaryClassicVerb { get; init; }
    public string? UnsupportedReason { get; init; }
    public string? OtherMarkerReason { get; init; }
    public ContextMenuValue? LegacyDisable { get; init; }
    public bool HasProgrammaticAccessOnly { get; init; }
    public string? SubCommands { get; init; }
    public string? DelegateExecute { get; init; }
    public string? AppliesTo { get; init; }
    public string? Fingerprint { get; init; }
    public string? ReadError { get; init; }
    public string? Clsid { get; init; }
    public string? ModuleValueName { get; init; }
    public string? ModulePath { get; init; }
    public string? ResolutionNote { get; init; }
    public bool IsShellExtension => Kind == ContextMenuSourceKind.ShellExtension;
    public bool IsComplete => ReadError is null;
    public string RegistryPath => ContextMenuPaths.SourcePath(this);
    public string KindLabel => Kind == ContextMenuSourceKind.ClassicVerb ? "经典动词" : "Shell 扩展（只读）";
    public string HiveLabel => Target.HiveLabel;
    public string ViewLabel => Target.ViewLabel;
    public string SourceBadge => Target.HiveLabel + " · " + Target.ViewLabel;
    public string CommandDisplay => Kind == ContextMenuSourceKind.ShellExtension
        ? "Shell 扩展只读（不加载处理器、不执行命令）"
        : string.IsNullOrEmpty(CommandText) ? (HasCommand ? "（命令为空或非字符串）" : "（未找到 command 默认命令）") : CommandText;
    public string DetailText
    {
        get
        {
            var parts = new List<string>();
            if (Kind == ContextMenuSourceKind.ShellExtension)
            {
                parts.Add("CLSID：" + (string.IsNullOrEmpty(Clsid) ? "未解析" : Clsid));
                parts.Add("模块来源值：" + (ModuleValueName ?? "未解析"));
                parts.Add("模块路径：" + (string.IsNullOrEmpty(ModulePath) ? "未解析" : ModulePath));
                if (!string.IsNullOrEmpty(ResolutionNote)) parts.Add("解析说明：" + ResolutionNote);
            }
            else
            {
                parts.Add("命令：" + CommandDisplay);
                if (!string.IsNullOrEmpty(AppliesTo)) parts.Add("条件显示 AppliesTo：" + AppliesTo);
                if (!string.IsNullOrEmpty(SubCommands)) parts.Add("SubCommands：" + SubCommands);
                if (!string.IsNullOrEmpty(DelegateExecute)) parts.Add("DelegateExecute：" + DelegateExecute);
                parts.Add("LegacyDisable：" + (LegacyDisable is null ? "不存在" : LegacyDisable.Display));
                if (HasProgrammaticAccessOnly) parts.Add("ProgrammaticAccessOnly：存在（其它标记，不接管）");
                if (!string.IsNullOrEmpty(UnsupportedReason)) parts.Add("只读原因：" + UnsupportedReason);
                if (!string.IsNullOrEmpty(ReadError)) parts.Add("读取错误：" + ReadError);
            }
            return string.Join("\n", parts);
        }
    }
}

public sealed record ContextMenuScopeRead(string ScopeId, bool Complete, string? Error);

public sealed record ContextMenuDiagnostic(ContextMenuHive? Hive, ContextMenuRegistryView? View, string? ScopeId, string Kind, string Message)
{
    public string Key => (Hive?.ToString() ?? "-") + "|" + (View?.ToString() ?? "-") + "|" + (ScopeId ?? "-") + "|" + Kind + "|" + Message;
}

public sealed class ContextMenuReadResult
{
    public IReadOnlyList<ContextMenuSource> Sources { get; init; } = Array.Empty<ContextMenuSource>();
    public IReadOnlyList<ContextMenuDiagnostic> Diagnostics { get; init; } = Array.Empty<ContextMenuDiagnostic>();
    public IReadOnlyList<ContextMenuScopeRead> ScopeReads { get; init; } = Array.Empty<ContextMenuScopeRead>();
}

/// <summary>只读盘点抽象：由 Agent 用显式 HKCU/HKLM 基项与 64/32 位视图实现；只返回结构化来源。</summary>
public interface IContextMenuReader
{
    IReadOnlyList<ContextMenuRegistryView> AvailableViews { get; }
    ContextMenuReadResult Read(ContextMenuHive hive, ContextMenuRegistryView view);
}

/// <summary>窄写入器：只在已校验的 HKCU 目标上添加/删除 LegacyDisable；不暴露任意路径/值，也不用于 HKLM。</summary>
public interface IContextMenuWriter
{
    bool SetLegacyDisable(ContextMenuTarget target, string value);
    bool DeleteLegacyDisable(ContextMenuTarget target);
}

public static class ContextMenuPaths
{
    public static string ClassesPath(ContextMenuHive hive) => hive == ContextMenuHive.HKCU ? @"Software\Classes" : @"SOFTWARE\Classes";

    public static string ShellKeyPath(ContextMenuTarget target)
    {
        var scope = ContextMenuScopes.Find(target.ScopeId) ?? throw new ArgumentException("未知场景", nameof(target));
        return ClassesPath(target.Hive) + "\\" + scope.ShellRelativePath + "\\" + target.KeyName;
    }

    public static string ShellExtKeyPath(ContextMenuTarget target)
    {
        var scope = ContextMenuScopes.Find(target.ScopeId) ?? throw new ArgumentException("未知场景", nameof(target));
        return ClassesPath(target.Hive) + "\\" + scope.ShellExtensionRelativePath + "\\" + target.KeyName;
    }

    public static string SourcePath(ContextMenuSource source)
    {
        var hive = source.Target.Hive == ContextMenuHive.HKCU ? @"HKCU\Software\Classes" : @"HKLM\SOFTWARE\Classes";
        var scope = ContextMenuScopes.Find(source.Target.ScopeId);
        if (scope is null) return hive + "\\?\\" + source.Target.KeyName;
        var rel = source.Kind == ContextMenuSourceKind.ClassicVerb
            ? scope.ShellRelativePath + "\\" + source.Target.KeyName
            : scope.ShellExtensionRelativePath + "\\" + source.Target.KeyName;
        return hive + "\\" + rel;
    }
}
