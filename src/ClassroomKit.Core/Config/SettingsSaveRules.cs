using ClassroomKit.Core.Lesson;
using ClassroomKit.Core.Update;

namespace ClassroomKit.Core.Config;

/// <summary>一次表单规范化的结果：Ok=false 时 Error 说明原因，调用方不得落盘或提示成功。</summary>
public sealed record SettingsNormalization(bool Ok, string Value, string Error)
{
    public static SettingsNormalization Accept(string value) => new(true, value, "");
    public static SettingsNormalization Reject(string error) => new(false, "", error);
}

/// <summary>
/// 设置保存前的纯逻辑规范化/校验：界面保存与配置加载共用同一套规则，
/// 避免把非法输入悄悄落盘后再由下次启动「纠正」，或提示已保存其实没有生效。
/// </summary>
public static class SettingsSaveRules
{
    public const int MaxNameTemplateLength = 120;

    /// <summary>板书命名模板：空白回落默认模板；禁止控制字符与超长模板。</summary>
    public static SettingsNormalization NormalizeNameTemplate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return SettingsNormalization.Accept(BoardFileName.DefaultTemplate);
        var trimmed = text.Trim();
        if (trimmed.Any(char.IsControl))
            return SettingsNormalization.Reject("板书命名模板不能包含换行或控制字符");
        if (trimmed.Length > MaxNameTemplateLength)
            return SettingsNormalization.Reject($"板书命名模板不能超过 {MaxNameTemplateLength} 个字符");
        return SettingsNormalization.Accept(trimmed);
    }

    /// <summary>安装时间窗：留空 = 不限；非空必须是 HH:mm-HH:mm，并规范成两位小时/分钟。</summary>
    public static SettingsNormalization NormalizeInstallWindow(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return SettingsNormalization.Accept("");
        if (!InstallWindow.TryParse(text, out var start, out var end))
            return SettingsNormalization.Reject("安装时间窗格式无效，请填写 HH:mm-HH:mm（例如 22:00-06:00），留空表示不限时间");
        return SettingsNormalization.Accept($"{start.Hour:00}:{start.Minute:00}-{end.Hour:00}:{end.Minute:00}");
    }
}

/// <summary>设置保存反馈的统一文案：成功只说「已保存」，失败必须带「保存失败：原因」。</summary>
public static class SettingsSaveFeedback
{
    public static string Saved(string area) => $"{area}已保存";

    public static string Failed(string? reason)
    {
        var text = (reason ?? "").Trim();
        if (text.Length == 0) text = "未知原因";
        return "保存失败：" + text;
    }
}
