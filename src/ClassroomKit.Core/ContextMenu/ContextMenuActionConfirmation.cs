namespace ClassroomKit.Core.ContextMenu;

/// <summary>应用内确认所针对的右键菜单写动作；仅是界面/账本动作，绝不代表执行菜单命令。</summary>
public enum ContextMenuWriteAction { Hide, Restore, ArchiveLedger }

/// <summary>一次等待用户确认的写动作。应用内预确认始终先于任何服务/写入器调用；CoreGuard 表示服务在首次确认后仍要求二次确认。</summary>
public sealed record ContextMenuPendingAction(
    ContextMenuWriteAction Action,
    ContextMenuTarget Target,
    bool CoreGuard = false,
    bool ConfirmDrift = false,
    bool ConfirmLegacyV1 = false,
    string? CoreMessage = null,
    string? SourceStatus = null)
{
    public string Prompt => ContextMenuActionConfirmation.Build(Action, Target, CoreGuard, CoreMessage, SourceStatus);
    public string ConfirmButtonText => ContextMenuActionConfirmation.ConfirmButtonText(Action, CoreGuard);
}

/// <summary>生成写入前的应用内确认文案：明确动作、Hive/视图/场景/条目键、规范路径、当前状态与影响范围。纯函数，不读写注册表。</summary>
public static class ContextMenuActionConfirmation
{
    public static string ActionLabel(ContextMenuWriteAction action) => action switch
    {
        ContextMenuWriteAction.Hide => "隐藏此右键菜单项（仅当前用户的经典直接动词）",
        ContextMenuWriteAction.Restore => "恢复此右键菜单项（仅移除本工具写入的标记）",
        ContextMenuWriteAction.ArchiveLedger => "仅归档本工具账本记录（不修改注册表）",
        _ => "未知动作（不会执行）",
    };

    public static string ConfirmButtonText(ContextMenuWriteAction action, bool coreGuard)
    {
        if (coreGuard) return "再次确认并继续";
        return action switch
        {
            ContextMenuWriteAction.Hide => "确认隐藏（仅当前用户）",
            ContextMenuWriteAction.Restore => "确认恢复（仅删本工具标记）",
            ContextMenuWriteAction.ArchiveLedger => "确认仅归档账本",
            _ => "确认执行",
        };
    }

    public static string ImpactText(ContextMenuWriteAction action) => action switch
    {
        ContextMenuWriteAction.Hide => "只在此条目键下添加字符串值 LegacyDisable=\"1\"，并先写入独立账本记录；不删除键、不覆盖或删除其他值、不执行命令文本、不停止整个右键菜单、不改 HKLM/HKCR、不提权。",
        ContextMenuWriteAction.Restore => "只有账本记录且当前 LegacyDisable 仍精确为本工具写入的字符串 \"1\" 才删除这个值，并更新独立账本；不删除键或其他值、不执行命令文本、不改 HKLM/HKCR、不提权。若来源指纹漂移或账本为旧版，还会单独请求再次确认。",
        ContextMenuWriteAction.ArchiveLedger => "仅从本工具账本移除记录；绝不修改、恢复或删除任何注册表键/值，不执行命令文本，不改 HKLM/HKCR、不提权。",
        _ => "未知动作不会修改任何内容。",
    };

    public static string Build(ContextMenuWriteAction action, ContextMenuTarget target, bool coreGuard = false, string? coreMessage = null, string? sourceStatus = null)
    {
        var key = ContextMenuKeyName.Clean(target.KeyName, 255);
        var scopeTitle = ContextMenuKeyName.Clean(target.ScopeTitle, 80);
        var hive = target.HiveLabel;
        var view = target.ViewLabel;
        string fullPath;
        try
        {
            // 路径仅用清洗后的键名展示，绝不把控制字符或原始键名直接拼进提示；实际写入路径始终由服务白名单重新验证。
            var root = target.Hive == ContextMenuHive.HKCU ? "HKCU\\" : "HKLM\\";
            fullPath = root + ContextMenuPaths.ShellKeyPath(target with { KeyName = key });
        }
        catch (ArgumentException) { fullPath = "未知路径（不会执行）"; }
        var isCurrentUser = target.Hive == ContextMenuHive.HKCU;
        var audience = isCurrentUser ? "仅当前用户（HKCU）" : "非当前用户（本工具拒绝执行）";
        var sb = new System.Text.StringBuilder();
        if (coreGuard)
        {
            sb.AppendLine("需要再次确认：服务在首次确认后报告额外风险或未完成的账本意图，尚未完成此操作。");
            if (!string.IsNullOrWhiteSpace(coreMessage)) sb.AppendLine("服务提示：" + ContextMenuKeyName.Clean(coreMessage, 500));
        }
        else
        {
            sb.AppendLine("写入前确认（当前用户）：此时尚未调用服务、写入器或修改任何内容。");
        }
        sb.AppendLine("动作：" + ActionLabel(action));
        sb.AppendLine($"目标：Hive={hive}（{audience}） · View={view} · 场景={scopeTitle} · 条目键={key}");
        sb.AppendLine("规范路径：" + fullPath);
        if (!string.IsNullOrWhiteSpace(sourceStatus)) sb.AppendLine("当前状态：" + ContextMenuKeyName.Clean(sourceStatus, 240));
        sb.AppendLine("影响范围（" + audience + "）：" + (isCurrentUser ? ImpactText(action) : "非当前用户目标会被拒绝，不会调用写入器或修改任何内容。"));
        sb.AppendLine("取消不会调用写入器，也不会修改注册表或账本；只支持当前用户 HKCU 的经典直接动词，不触碰 HKLM/HKCR。");
        return sb.ToString().TrimEnd();
    }
}

/// <summary>应用层写动作确认闸门：未确认前不暴露可执行请求；取消不执行；Core 要求二次确认时保留精确目标并再次等待确认。</summary>
public sealed class ContextMenuActionGate
{
    private ContextMenuPendingAction? _pending;
    private ContextMenuPendingAction? _active;
    public ContextMenuPendingAction? Pending => _pending;
    public bool IsBusy => _active is not null;
    public bool IsBusyOrPending => _active is not null || _pending is not null;

    public bool TryRequest(ContextMenuWriteAction action, ContextMenuTarget target, string? sourceStatus, out ContextMenuPendingAction request)
    {
        if (IsBusyOrPending || !Enum.IsDefined(typeof(ContextMenuWriteAction), action)
            || target.Hive != ContextMenuHive.HKCU || !ContextMenuKeyName.IsValid(target.KeyName)
            || ContextMenuScopes.Find(target.ScopeId) is null
            || string.Equals(ContextMenuScopes.Find(target.ScopeId)?.Id, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            request = null!;
            return false;
        }
        request = new ContextMenuPendingAction(action, target, SourceStatus: sourceStatus);
        _pending = request;
        return true;
    }

    /// <summary>只有用户明确确认后才把待确认请求交给执行方且恰好交付一次；被取消或已消费时返回 false。</summary>
    public bool TryConfirm(out ContextMenuPendingAction request)
    {
        if (_active is not null || _pending is null) { request = null!; return false; }
        request = _pending;
        _pending = null;
        _active = request;
        return true;
    }

    /// <summary>取消仅丢弃尚未确认的请求；执行中的请求不可取消，也不受影响。</summary>
    public void Cancel()
    {
        if (_active is not null) return;
        _pending = null;
    }

    /// <summary>结束一次已确认执行；Core 要求二次确认时基于同一精确目标生成新的待确认项，否则清空。</summary>
    public ContextMenuPendingAction? Complete(ContextMenuActionResult? result)
    {
        var active = _active;
        _active = null;
        if (active is null) return null;
        if (result is null || !result.NeedsConfirmation)
        {
            _pending = null;
            return null;
        }
        // 风险确认在同一已确认流程内累计：v1 旧账本先要求 legacy，执行 restorePrepared 时又要求 drift；
        // 不能丢掉前一轮已确认的标记，否则会永久交替要求确认而无法完成。开始新 TryRequest 时标记从头开始。
        _pending = active with
        {
            CoreGuard = true,
            ConfirmDrift = active.ConfirmDrift || result.ConfirmDrift,
            ConfirmLegacyV1 = active.ConfirmLegacyV1 || result.ConfirmLegacyV1,
            CoreMessage = result.Message,
        };
        return _pending;
    }
}
