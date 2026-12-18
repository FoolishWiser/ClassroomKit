namespace ClassroomKit.Core.Input;

/// <summary>按钮按下时捕获的交互票据；等待异步结果后用它核对期间是否出现新的用户交互/前台切换。</summary>
public readonly record struct FocusRestoreTicket(long Version);

/// <summary>
/// 自动焦点恢复守卫：点击“打开系统屏幕键盘”时捕获版本；等待期间只要出现新的用户输入
/// （例如轻点另一维词字段或点击页面其它控件/按键）或主窗口失活，版本即推进，旧票据失效。
/// 失效后调用方必须放弃自动恢复，不调用 Activate/SetFocusedElement/Focus，也不改动当前焦点或选区。
/// 纯逻辑且线程安全，便于独立测试。
/// </summary>
public sealed class FocusRestoreGuard
{
    private long _version;

    public FocusRestoreTicket Capture() => new(Interlocked.Read(ref _version));

    /// <summary>记录新的用户交互（新维词字段取得焦点、页面内鼠标/触摸/按键等）。</summary>
    public void RecordUserInteraction() => Interlocked.Increment(ref _version);

    /// <summary>记录主窗口失活（用户切到其他应用或其它前台切换）。</summary>
    public void RecordWindowDeactivated() => Interlocked.Increment(ref _version);

    /// <summary>仅当捕获票据后没有任何新的用户交互或窗口失活时才允许自动恢复。</summary>
    public bool CanAutoRestore(FocusRestoreTicket ticket) => Interlocked.Read(ref _version) == ticket.Version;
}
