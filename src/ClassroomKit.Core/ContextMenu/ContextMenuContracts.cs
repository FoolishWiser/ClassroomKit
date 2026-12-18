namespace ClassroomKit.Core.ContextMenu;

public sealed record ContextMenuScopeInfo(string Key, string Title, string RegistrySubKey, string DisplayRoot);

public static class ContextMenuScopes
{
    public static IReadOnlyList<ContextMenuScopeInfo> All { get; } = new[]
    {
        new ContextMenuScopeInfo("files", "所有文件", @"*\shell", @"HKCU\Software\Classes\*\shell"),
        new ContextMenuScopeInfo("directory", "文件夹", @"Directory\shell", @"HKCU\Software\Classes\Directory\shell"),
        new ContextMenuScopeInfo("background", "文件夹空白处", @"Directory\Background\shell", @"HKCU\Software\Classes\Directory\Background\shell")
    };
    public static ContextMenuScopeInfo? Find(string? key) => All.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.Ordinal));
}

public sealed record ContextMenuRegistryValue(string Kind, string? Text);

public interface IContextMenuRegistry
{
    IReadOnlyList<string> GetSubKeyNames(string subKeyPath);
    bool KeyExists(string subKeyPath);
    ContextMenuRegistryValue? GetValue(string subKeyPath, string valueName);
    bool SetStringValue(string subKeyPath, string valueName, string value);
    bool DeleteValue(string subKeyPath, string valueName);
}

public sealed class ContextMenuAccessException : Exception
{
    public ContextMenuAccessException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed record ContextMenuEntry(
    string ScopeKey, string ScopeTitle, string KeyName, string DisplayName, string RegistryPath, string CommandText,
    string Status, bool CanHide, bool CanRestore, bool IsManagedHidden, bool IsForeignDisabled, bool HasLedgerMismatch);

public sealed record ContextMenuListResult(IReadOnlyList<ContextMenuEntry> Entries, IReadOnlyList<string> Errors);
public sealed record ContextMenuActionResult(bool Ok, string Message);
