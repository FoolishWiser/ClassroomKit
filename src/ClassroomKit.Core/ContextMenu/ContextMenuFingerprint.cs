using System.Security.Cryptography;
using System.Text;

namespace ClassroomKit.Core.ContextMenu;

/// <summary>参与指纹的原始注册表事实；Value 为 null 表示仅存在标记/字段缺失，不做展示清洗。</summary>
public sealed record ContextMenuFingerprintField(string Name, ContextMenuValue? Value);

/// <summary>
/// E02 稳定指纹：目标身份 + 允许的元数据注册值原始类型/未展开原文或规范字节；绝不含 LegacyDisable，也不使用清洗/截断文本。
/// 仅用于变化检测（同账户/管理员仍可改账本），不是密码学所有权证明。
/// </summary>
public static class ContextMenuFingerprint
{
    public static string Build(ContextMenuTarget target, ContextMenuSourceKind kind, IEnumerable<ContextMenuFingerprintField> fields)
    {
        var sb = new StringBuilder();
        Part(sb, "target.scope", target.ScopeId.ToLowerInvariant());
        Part(sb, "target.hive", target.Hive.ToString());
        Part(sb, "target.view", target.View.ToString());
        Part(sb, "target.key", target.KeyName.ToLowerInvariant());
        Part(sb, "target.kind", kind.ToString());
        var ordered = fields
            .Select((f, i) => (f, i))
            .OrderBy(x => x.f.Name, StringComparer.Ordinal)
            .ThenBy(x => x.f.Value?.Canonical ?? "\0absent", StringComparer.Ordinal)
            .ThenBy(x => x.i)
            .Select(x => x.f);
        foreach (var field in ordered)
        {
            Part(sb, "field.name", field.Name);
            if (field.Value is null)
            {
                Part(sb, "field.state", "absent");
                continue;
            }
            Part(sb, "field.state", "present");
            Part(sb, "field.kind", field.Value.Kind);
            Part(sb, "field.unreadable", field.Value.Unreadable ? "1" : "0");
            Part(sb, "field.text", field.Value.Text);
            Part(sb, "field.data", field.Value.Data);
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void Part(StringBuilder sb, string key, string? value)
    {
        sb.Append(key).Append('=');
        if (value is null) { sb.Append("-1:\n"); return; }
        sb.Append(value.Length).Append(':').Append(value).Append('\n');
    }
}
