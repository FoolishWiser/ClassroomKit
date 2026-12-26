using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClassroomKit.Core.ContextMenu;

public static class ContextMenuLedgerStates
{
    public const string HidePrepared = "hidePrepared";
    public const string Hidden = "hidden";
    public const string RestorePrepared = "restorePrepared";
    public const string NeedsAttention = "needsAttention";
    public static bool IsKnown(string? state) => state is HidePrepared or Hidden or RestorePrepared or NeedsAttention;
}

public sealed class ContextMenuLedgerRecord
{
    public Guid Id { get; set; }
    public ContextMenuTarget Target { get; set; } = new("files", ContextMenuHive.HKCU, ContextMenuRegistryView.Registry64, "");
    public string ValueName { get; set; } = "LegacyDisable";
    public string Value { get; set; } = "1";
    public string State { get; set; } = ContextMenuLedgerStates.Hidden;
    public string Origin { get; set; } = "v2";
    public DateTimeOffset RecordedAt { get; set; }
    public DateTimeOffset? HiddenAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid OperationId { get; set; }
    public string? Fingerprint { get; set; }
    public string? ConfirmedFingerprint { get; set; }
}

public sealed class ContextMenuLedgerDocument
{
    public int SchemaVersion { get; set; } = 2;
    public string Kind { get; set; } = "user";
    public long Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<ContextMenuLedgerRecord> Records { get; set; } = new();
}

public sealed record ContextMenuLedgerLoad(ContextMenuLedgerDocument Document, bool WasV1, string? RawV1, string? Error);

public interface IContextMenuLedgerStore
{
    ContextMenuLedgerLoad Load();
    void BackupV1(byte[] raw);
    void Save(ContextMenuLedgerDocument document);
    IDisposable AcquireLock();
}

public static class ContextMenuLedgerCodec
{
    private static readonly string[] V2RootKeys = { "schemaVersion", "kind", "revision", "updatedAt", "records" };
    private static readonly string[] V2RecordKeys = { "id", "target", "valueName", "value", "state", "origin", "recordedAt", "hiddenAt", "updatedAt", "operationId", "fingerprint", "confirmedFingerprint" };
    private static readonly string[] V2TargetKeys = { "scope", "hive", "view", "keyName" };

    public static ContextMenuLedgerLoad ParseUser(ReadOnlySpan<byte> utf8, bool is64Bit)
    {
        try
        {
            if (utf8.IsEmpty) return Error("右键菜单账本为空或损坏，已停止写入");
            using var doc = JsonDocument.Parse(utf8.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Error("右键菜单账本根节点不是对象，已停止写入");
            // v2 使用 schemaVersion=2；真实 v1 fixture 使用 version=1，两者不混用。
            if (root.TryGetProperty("schemaVersion", out var schemaEl))
            {
                if (schemaEl.ValueKind != JsonValueKind.Number || !schemaEl.TryGetInt32(out var schemaVersion) || schemaVersion != 2)
                    return Error("右键菜单账本 schemaVersion 未知或无效，已停止写入");
                return ParseV2(root);
            }
            if (root.TryGetProperty("version", out var versionEl))
            {
                if (versionEl.ValueKind != JsonValueKind.Number || !versionEl.TryGetInt32(out var legacyVersion) || legacyVersion != 1)
                    return Error("旧版右键菜单账本 version 不是 1，已停止写入");
                return ParseV1(root, is64Bit);
            }
            return Error("右键菜单账本缺少 schemaVersion/version，已停止写入");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            return Error("右键菜单账本损坏或不可解析，已停止写入：" + ex.Message);
        }
    }

    private static ContextMenuLedgerLoad Error(string message) =>
        new(new ContextMenuLedgerDocument(), false, null, message);

    private static bool OnlyKeys(JsonElement obj, string[] allowed)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (!allowed.Contains(p.Name, StringComparer.Ordinal)) return false;
        }
        return true;
    }

    private static bool TryString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return false;
        value = el.GetString();
        return true;
    }

    private static bool TryNullableString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.String) return false;
        value = el.GetString();
        return true;
    }

    private static bool TryTimestamp(JsonElement obj, string name, bool nullable, out DateTimeOffset? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var el)) return false;
        if (nullable && el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.String) return false;
        if (!DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)) return false;
        value = parsed;
        return true;
    }

    private static bool IsFingerprint(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string? TryStr(JsonElement obj, string name) => TryString(obj, name, out var v) ? v : null;

    private static ContextMenuLedgerLoad ParseV2(JsonElement root)
    {
        if (!OnlyKeys(root, V2RootKeys)) return Error("右键菜单账本含未知字段，已停止写入");
        if (!TryString(root, "kind", out var kind) || kind != "user") return Error("右键菜单账本 kind 不是 user，已停止写入");
        if (!root.TryGetProperty("revision", out var revEl) || revEl.ValueKind != JsonValueKind.Number || !revEl.TryGetInt64(out var revision) || revision < 0)
            return Error("右键菜单账本 revision 无效，已停止写入");
        if (!TryTimestamp(root, "updatedAt", false, out var updatedAtNullable) || !updatedAtNullable.HasValue) return Error("右键菜单账本 updatedAt 无效，已停止写入");
        var updatedAt = updatedAtNullable.Value;
        if (!root.TryGetProperty("records", out var recordsEl) || recordsEl.ValueKind != JsonValueKind.Array)
            return Error("右键菜单账本 records 不是数组，已停止写入");
        var doc = new ContextMenuLedgerDocument { SchemaVersion = 2, Kind = "user", Revision = revision, UpdatedAt = updatedAt, Records = new() };
        var ids = new HashSet<Guid>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var recEl in recordsEl.EnumerateArray())
        {
            if (recEl.ValueKind != JsonValueKind.Object || !OnlyKeys(recEl, V2RecordKeys)) return Error("右键菜单账本记录格式或字段无效，已停止写入");
            if (!TryString(recEl, "id", out var idText) || !Guid.TryParse(idText, out var id) || id == Guid.Empty) return Error("右键菜单账本记录 ID 无效，已停止写入");
            if (!Guid.TryParse(TryStr(recEl, "operationId"), out var operationId) || operationId == Guid.Empty) return Error("右键菜单账本 operationId 无效，已停止写入");
            if (!recEl.TryGetProperty("target", out var targetEl) || targetEl.ValueKind != JsonValueKind.Object || !OnlyKeys(targetEl, V2TargetKeys))
                return Error("右键菜单账本 target 格式无效，已停止写入");
            if (!TryString(targetEl, "scope", out var scopeId) || ContextMenuScopes.Find(scopeId) is null) return Error("右键菜单账本目标场景无效，已停止写入");
            // 枚举只接受精确白名单文本；拒绝 "0"/"1"、逗号拼接或其它大小写变体，避免 Enum.TryParse 数值误收。
            if (!TryString(targetEl, "hive", out var hiveText) || !string.Equals(hiveText, "HKCU", StringComparison.Ordinal))
                return Error("用户右键菜单账本只能包含精确 HKCU 目标，已停止写入");
            var hive = ContextMenuHive.HKCU;
            if (!TryString(targetEl, "view", out var viewText) || viewText is not ("Registry64" or "Registry32"))
                return Error("右键菜单账本目标视图必须是精确 Registry64 或 Registry32，已停止写入");
            var view = string.Equals(viewText, "Registry64", StringComparison.Ordinal) ? ContextMenuRegistryView.Registry64 : ContextMenuRegistryView.Registry32;
            if (!TryString(targetEl, "keyName", out var keyName) || !ContextMenuKeyName.IsValid(keyName)) return Error("右键菜单账本目标键名无效，已停止写入");
            if (!TryString(recEl, "valueName", out var valueName) || valueName != "LegacyDisable") return Error("右键菜单账本 valueName 非本工具固定值，已停止写入");
            if (!TryString(recEl, "value", out var value) || value != "1") return Error("右键菜单账本 value 非本工具固定值，已停止写入");
            if (!TryString(recEl, "state", out var state) || !ContextMenuLedgerStates.IsKnown(state)) return Error("右键菜单账本状态无效，已停止写入");
            if (!TryString(recEl, "origin", out var origin) || origin is not ("v1" or "v2")) return Error("右键菜单账本 origin 无效，已停止写入");
            if (!TryTimestamp(recEl, "recordedAt", false, out var recordedAtNullable) || !recordedAtNullable.HasValue
                || !TryTimestamp(recEl, "updatedAt", false, out var recUpdatedAtNullable) || !recUpdatedAtNullable.HasValue) return Error("右键菜单账本记录时间无效，已停止写入");
            var recordedAt = recordedAtNullable.Value;
            var recUpdatedAt = recUpdatedAtNullable.Value;
            if (!TryTimestamp(recEl, "hiddenAt", true, out var hiddenAt)) return Error("右键菜单账本 hiddenAt 无效，已停止写入");
            if (!TryNullableString(recEl, "fingerprint", out var fingerprint) || !TryNullableString(recEl, "confirmedFingerprint", out var confirmed)) return Error("右键菜单账本指纹字段无效，已停止写入");
            if (fingerprint is not null && !IsFingerprint(fingerprint)) return Error("右键菜单账本指纹格式无效，已停止写入");
            if (confirmed is not null && !IsFingerprint(confirmed)) return Error("右键菜单账本确认指纹格式无效，已停止写入");
            if (origin == "v1" && fingerprint is not null) return Error("旧版迁移记录不应伪造指纹，已停止写入");
            if (!ids.Add(id)) return Error("右键菜单账本包含重复 ID，已停止写入");
            var target = new ContextMenuTarget(scopeId!, hive, view, keyName!);
            if (!targets.Add(target.IdentityKey)) return Error("右键菜单账本包含重复目标，已停止写入");
            doc.Records.Add(new ContextMenuLedgerRecord
            {
                Id = id, Target = target, ValueName = valueName!, Value = value!, State = state!, Origin = origin!,
                RecordedAt = recordedAt, HiddenAt = hiddenAt, UpdatedAt = recUpdatedAt, OperationId = operationId,
                Fingerprint = fingerprint, ConfirmedFingerprint = confirmed,
            });
        }
        var invariantError = ValidateV2Invariants(doc);
        if (invariantError is not null) return Error("右键菜单账本损坏，不满足状态/指纹/时间不变量，已停止写入：" + invariantError);
        return new ContextMenuLedgerLoad(doc, false, null, null);
    }

    /// <summary>校验本服务真实生成路径的 v2 不变量；旧版迁移记录仅允许由真实转换产生的状态。</summary>
    private static string? ValidateV2Invariants(ContextMenuLedgerDocument doc)
    {
        if (doc.Records.Count > 0 && doc.Revision < 1) return "含记录账本的 revision 必须至少为 1";
        foreach (var r in doc.Records)
        {
            var name = r.Target.ScopeId + "/" + r.Target.KeyName + "[" + r.State + "]";
            if (r.RecordedAt > r.UpdatedAt) return name + " 的 recordedAt 晚于 updatedAt";
            if (r.UpdatedAt > doc.UpdatedAt) return name + " 的 updatedAt 晚于账本 updatedAt";
            if (r.HiddenAt.HasValue && (r.HiddenAt.Value < r.RecordedAt || r.HiddenAt.Value > r.UpdatedAt))
                return name + " 的 hiddenAt 不在 recordedAt 与 updatedAt 之间";
            if (r.Origin == "v2" && r.Fingerprint is null) return name + " 的 v2 记录缺少基线指纹";
            if (r.Origin == "v1")
            {
                if (r.Fingerprint is not null) return name + " 的 v1 记录不应含基线指纹";
                if (!r.HiddenAt.HasValue) return name + " 的 v1 记录缺少原始 hiddenAt";
                if (r.State == ContextMenuLedgerStates.HidePrepared) return name + " 的 v1 记录不可处于 hidePrepared";
            }
            switch (r.State)
            {
                case ContextMenuLedgerStates.Hidden:
                    if (!r.HiddenAt.HasValue) return name + " 的 hidden 记录缺少 hiddenAt";
                    if (r.ConfirmedFingerprint is not null) return name + " 的 hidden 记录不应含确认指纹";
                    if (r.Origin == "v1" && (r.RecordedAt != r.HiddenAt.Value || r.HiddenAt.Value != r.UpdatedAt)) return name + " 的 v1 hidden 时间应一致";
                    break;
                case ContextMenuLedgerStates.HidePrepared:
                    if (r.Origin != "v2") return name + " 的 hidePrepared 只能由 v2 写入";
                    if (r.HiddenAt.HasValue) return name + " 的未提交 hidePrepared 不应含 hiddenAt";
                    if (r.ConfirmedFingerprint is not null) return name + " 的未提交 hidePrepared 不应含确认指纹";
                    break;
                case ContextMenuLedgerStates.RestorePrepared:
                    if (r.Origin == "v1" && (r.ConfirmedFingerprint is null || !r.HiddenAt.HasValue))
                        return name + " 的 v1 restorePrepared 必须保留原 hiddenAt 并记录确认指纹";
                    break;
                case ContextMenuLedgerStates.NeedsAttention:
                    // 可由未提交 hidePrepared（无 hiddenAt/确认指纹）或恢复/整理失败（可保留二者）产生。
                    break;
                default:
                    return name + " 状态未知";
            }
        }
        return null;
    }

    private static ContextMenuLedgerLoad ParseV1(JsonElement root, bool is64Bit)
    {
        var allowed = new[] { "version", "entries" };
        if (!OnlyKeys(root, allowed)) return Error("旧版右键菜单账本含未知字段，已停止写入");
        if (!root.TryGetProperty("version", out var legacyVer) || legacyVer.ValueKind != JsonValueKind.Number || !legacyVer.TryGetInt32(out var vNum) || vNum != 1)
            return Error("旧版右键菜单账本 version 必须精确为数字 1，已停止写入");
        if (!root.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Array) return Error("旧版右键菜单账本 entries 无效，已停止写入");
        var doc = new ContextMenuLedgerDocument { SchemaVersion = 2, Kind = "user", Revision = 0, UpdatedAt = DateTimeOffset.UnixEpoch, Records = new() };
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var view = is64Bit ? ContextMenuRegistryView.Registry64 : ContextMenuRegistryView.Registry32;
        var entryKeys = new[] { "scope", "keyName", "valueName", "value", "hiddenAt" };
        foreach (var e in entriesEl.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || !OnlyKeys(e, entryKeys)) return Error("旧版右键菜单账本记录格式无效，已停止写入");
            if (!TryString(e, "scope", out var oldScope)) return Error("旧版右键菜单账本缺少 scope，已停止写入");
            var scopeId = ContextMenuScopes.IdFromLegacy(oldScope ?? "");
            if (scopeId.Length == 0) return Error("旧版右键菜单账本场景不受支持，已停止写入");
            if (!TryString(e, "keyName", out var keyName) || !ContextMenuKeyName.IsValid(keyName)) return Error("旧版右键菜单账本键名无效，已停止写入");
            if (!TryString(e, "valueName", out var valueName) || valueName != "LegacyDisable") return Error("旧版右键菜单账本 valueName 非本工具固定值，已停止写入");
            if (!TryString(e, "value", out var value) || value != "1") return Error("旧版右键菜单账本 value 非本工具固定值，已停止写入");
            if (!TryTimestamp(e, "hiddenAt", false, out var hiddenAtNullable) || !hiddenAtNullable.HasValue) return Error("旧版右键菜单账本 hiddenAt 无效，已停止写入");
            var hiddenAt = hiddenAtNullable.Value;
            var target = new ContextMenuTarget(scopeId, ContextMenuHive.HKCU, view, keyName!);
            if (!targets.Add(target.IdentityKey)) return Error("旧版右键菜单账本包含重复目标，已停止写入");
            var seed = Encoding.UTF8.GetBytes("v1|" + target.IdentityKey + "|" + hiddenAt.ToString("O", CultureInfo.InvariantCulture));
            var hash = SHA256.HashData(seed);
            var guidBytes = new byte[16];
            Array.Copy(hash, guidBytes, 16);
            var id = new Guid(guidBytes);
            doc.Records.Add(new ContextMenuLedgerRecord
            {
                Id = id, Target = target, ValueName = "LegacyDisable", Value = "1", State = ContextMenuLedgerStates.Hidden,
                Origin = "v1", RecordedAt = hiddenAt, HiddenAt = hiddenAt, UpdatedAt = hiddenAt, OperationId = id,
                Fingerprint = null, ConfirmedFingerprint = null,
            });
            if (hiddenAt > doc.UpdatedAt) doc.UpdatedAt = hiddenAt;
        }
        return new ContextMenuLedgerLoad(doc, true, null, null);
    }

    public static byte[] Serialize(ContextMenuLedgerDocument document)
    {
        if (document.Kind != "user" || document.SchemaVersion != 2) throw new InvalidOperationException("账本类型或版本无效");
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", 2);
            w.WriteString("kind", "user");
            w.WriteNumber("revision", document.Revision);
            w.WriteString("updatedAt", document.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
            w.WriteStartArray("records");
            foreach (var r in document.Records)
            {
                w.WriteStartObject();
                w.WriteString("id", r.Id.ToString("D"));
                w.WriteStartObject("target");
                w.WriteString("scope", r.Target.ScopeId);
                w.WriteString("hive", "HKCU");
                w.WriteString("view", r.Target.View.ToString());
                w.WriteString("keyName", r.Target.KeyName);
                w.WriteEndObject();
                w.WriteString("valueName", "LegacyDisable");
                w.WriteString("value", "1");
                w.WriteString("state", r.State);
                w.WriteString("origin", r.Origin);
                w.WriteString("recordedAt", r.RecordedAt.ToString("O", CultureInfo.InvariantCulture));
                if (r.HiddenAt.HasValue) w.WriteString("hiddenAt", r.HiddenAt.Value.ToString("O", CultureInfo.InvariantCulture));
                else w.WriteNull("hiddenAt");
                w.WriteString("updatedAt", r.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
                w.WriteString("operationId", r.OperationId.ToString("D"));
                if (r.Fingerprint is null) w.WriteNull("fingerprint"); else w.WriteString("fingerprint", r.Fingerprint);
                if (r.ConfirmedFingerprint is null) w.WriteNull("confirmedFingerprint"); else w.WriteString("confirmedFingerprint", r.ConfirmedFingerprint);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }
}

/// <summary>用户账本文件（%LOCALAPPDATA%\ClassroomKit\context-menu-ledger.json）+ 同目录锁；不写 AppConfig。</summary>
public sealed class ContextMenuLedgerFileStore : IContextMenuLedgerStore
{
    private readonly bool _is64Bit;
    public string FilePath { get; }
    public string LockPath => FilePath + ".lock";
    public string BackupPath => Path.Combine(Path.GetDirectoryName(FilePath) ?? ".", "context-menu-ledger.v1.bak.json");

    public ContextMenuLedgerFileStore(string filePath, bool is64Bit = true)
    {
        if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("账本路径不能为空", nameof(filePath));
        FilePath = filePath;
        _is64Bit = is64Bit;
    }

    public ContextMenuLedgerLoad Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return new ContextMenuLedgerLoad(new ContextMenuLedgerDocument(), false, null, null);
            var bytes = File.ReadAllBytes(FilePath);
            var loaded = ContextMenuLedgerCodec.ParseUser(bytes, _is64Bit);
            if (loaded.Error is not null) return loaded;
            return loaded.WasV1 ? new ContextMenuLedgerLoad(loaded.Document, true, Convert.ToBase64String(bytes), null) : loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new ContextMenuLedgerLoad(new ContextMenuLedgerDocument(), false, null, "无法读取右键菜单账本：" + ex.Message);
        }
    }

    public void BackupV1(byte[] raw)
    {
        EnsureDirectory();
        if (File.Exists(BackupPath))
        {
            var existing = File.ReadAllBytes(BackupPath);
            if (!existing.AsSpan().SequenceEqual(raw)) throw new IOException("已有旧版账本备份且内容不同，拒绝覆盖：" + BackupPath);
            return;
        }
        AtomicWrite(BackupPath, raw, overwrite: false);
    }

    public void Save(ContextMenuLedgerDocument document)
    {
        EnsureDirectory();
        AtomicWrite(FilePath, ContextMenuLedgerCodec.Serialize(document), overwrite: true);
    }

    public IDisposable AcquireLock()
    {
        EnsureDirectory();
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                var fs = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return fs;
            }
            catch (IOException) when (attempt < 19)
            {
                Thread.Sleep(50);
            }
        }
        throw new IOException("右键菜单账本正被另一个操作占用，请稍后重试");
    }

    private void EnsureDirectory()
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    private static void AtomicWrite(string path, byte[] bytes, bool overwrite)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            File.Move(tmp, path, overwrite);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
