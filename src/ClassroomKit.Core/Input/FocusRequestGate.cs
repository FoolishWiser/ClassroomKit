namespace ClassroomKit.Core.Input;

/// <summary>
/// 延迟焦点回调的版本闸门：每次安排新回调或取消/卸载/失焦时推进版本，旧回调携带的令牌随即失效。
/// 纯逻辑且线程安全，便于单独验证“旧回调被取代/失效后不再生效”。
/// </summary>
public sealed class FocusRequestGate
{
    private long _version;

    /// <summary>登记一次新的待执行回调并返回其令牌；此前签发的所有令牌同时失效。</summary>
    public long Issue() => Interlocked.Increment(ref _version);

    /// <summary>取消所有尚未执行的回调（卸载、禁用、新触摸开始、失焦等场景）。</summary>
    public void Invalidate() => Interlocked.Increment(ref _version);

    public bool IsCurrent(long token) => token != 0 && Interlocked.Read(ref _version) == token;
}
