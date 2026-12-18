using System.Text.Json;

namespace ClassroomKit.Core.ContextMenu;

public sealed class ContextMenuLedgerEntry
{
    public string Scope { get; set; } = "";
    public string KeyName { get; set; } = "";
    public string ValueName { get; set; } = "LegacyDisable";
    public string Value { get; set; } = "1";
    public DateTimeOffset HiddenAt { get; set; }
}

public sealed class ContextMenuLedgerDocument
{
    public int Version { get; set; } = 1;
    public List<ContextMenuLedgerEntry> Entries { get; set; } = new();
}

public sealed record ContextMenuLedgerLoad(IReadOnlyList<ContextMenuLedgerEntry> Entries, string? Error);

/// <summary>独立账本（默认 %LOCALAPPDATA%\ClassroomKit\context-menu-ledger.json），不写 AppConfig。</summary>
public sealed class ContextMenuLedgerStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public string FilePath { get; }
    public ContextMenuLedgerStore(string filePath) => FilePath = filePath;

    public ContextMenuLedgerLoad Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new(Array.Empty<ContextMenuLedgerEntry>(), null);
            var json = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(json)) return new(Array.Empty<ContextMenuLedgerEntry>(), "右键菜单账本为空或损坏，已停止修改：" + FilePath);
            var doc = JsonSerializer.Deserialize<ContextMenuLedgerDocument>(json, Options);
            if (doc is null || doc.Version != 1 || doc.Entries is null)
                return new(Array.Empty<ContextMenuLedgerEntry>(), "右键菜单账本版本或格式无效，已停止修改：" + FilePath);
            var result = new List<ContextMenuLedgerEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in doc.Entries)
            {
                if (e is null || ContextMenuScopes.Find(e.Scope) is null || !IsValidKey(e.KeyName) || !seen.Add(e.Scope + "|" + e.KeyName))
                    return new(Array.Empty<ContextMenuLedgerEntry>(), "右键菜单账本包含无效或重复记录，已停止修改：" + FilePath);
                if (e.ValueName != "LegacyDisable" || e.Value != "1")
                    return new(Array.Empty<ContextMenuLedgerEntry>(), "右键菜单账本包含非本工具写入的值，已停止修改：" + FilePath);
                result.Add(e);
            }
            return new(result, null);
        }
        catch (Exception ex)
        {
            return new(Array.Empty<ContextMenuLedgerEntry>(), "无法读取右键菜单账本：" + ex.Message);
        }
    }

    private static bool IsValidKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.Length <= 255 && key is not "." and not ".."
        && key.IndexOfAny(new[] { '\\', '/', '\0' }) < 0 && !key.Any(char.IsControl);

    public void Save(IReadOnlyList<ContextMenuLedgerEntry> entries)
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(new ContextMenuLedgerDocument { Entries = entries.ToList() }, Options);
            var tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, json);
                File.Move(tmp, FilePath, true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch (Exception ex)
        {
            throw new IOException("写入右键菜单账本失败：" + ex.Message, ex);
        }
    }
}
