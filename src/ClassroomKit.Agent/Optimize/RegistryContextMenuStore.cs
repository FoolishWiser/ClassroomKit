using System.Security;
using ClassroomKit.Core.ContextMenu;
using Microsoft.Win32;

namespace ClassroomKit.Agent.Optimize;

/// <summary>真实注册表适配器：只读/只写 HKCU\Software\Classes 下由 Core 校验过的动词子键；绝不创建缺失键。</summary>
public sealed class RegistryContextMenuStore : IContextMenuRegistry
{
    public static string LedgerPath()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root)) root = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "";
        if (string.IsNullOrWhiteSpace(root)) root = Path.GetTempPath();
        return Path.Combine(root, "ClassroomKit", "context-menu-ledger.json");
    }

    public static ContextMenuManager CreateManager() => new(new RegistryContextMenuStore(), LedgerPath());

    public IReadOnlyList<string> GetSubKeyNames(string subKeyPath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, false);
            if (key is null) return Array.Empty<string>();
            return key.GetSubKeyNames() ?? Array.Empty<string>();
        }
        catch (Exception ex) when (IsAccessError(ex)) { throw new ContextMenuAccessException(ex.Message, ex); }
    }

    public bool KeyExists(string subKeyPath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, false);
            return key is not null;
        }
        catch (Exception ex) when (IsAccessError(ex)) { throw new ContextMenuAccessException(ex.Message, ex); }
    }

    public ContextMenuRegistryValue? GetValue(string subKeyPath, string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, false);
            if (key is null) return null;
            var names = key.GetValueNames() ?? Array.Empty<string>();
            var actual = names.FirstOrDefault(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase));
            if (actual is null) return null;
            var kind = key.GetValueKind(actual);
            var raw = key.GetValue(actual, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var text = kind is RegistryValueKind.String or RegistryValueKind.ExpandString ? raw as string ?? "" : null;
            return new ContextMenuRegistryValue(kind.ToString(), text);
        }
        catch (Exception ex) when (IsAccessError(ex)) { throw new ContextMenuAccessException(ex.Message, ex); }
    }

    public bool SetStringValue(string subKeyPath, string valueName, string value)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, true);
            if (key is null) return false;
            key.SetValue(valueName, value, RegistryValueKind.String);
            return true;
        }
        catch (Exception ex) when (IsAccessError(ex)) { throw new ContextMenuAccessException(ex.Message, ex); }
    }

    public bool DeleteValue(string subKeyPath, string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, true);
            if (key is null) return false;
            var names = key.GetValueNames() ?? Array.Empty<string>();
            var actual = names.FirstOrDefault(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase));
            if (actual is null) return false;
            key.DeleteValue(actual, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex) when (IsAccessError(ex)) { throw new ContextMenuAccessException(ex.Message, ex); }
    }

    private static bool IsAccessError(Exception ex) =>
        ex is UnauthorizedAccessException or SecurityException or IOException or InvalidOperationException or ObjectDisposedException;
}
