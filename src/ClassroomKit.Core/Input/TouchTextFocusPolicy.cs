namespace ClassroomKit.Core.Input;

/// <summary>触控轻点补助在单个事件上的判定结果。</summary>
public enum TouchTextFocusDecision
{
    /// <summary>不跟踪、不处理；事件继续按 WPF 默认方式冒泡。</summary>
    Ignore,
    /// <summary>仍是一个候选轻点，继续跟踪。</summary>
    Track,
    /// <summary>抬手确认是轻点且字段尚未正确聚焦：可在 UI 线程异步补调焦点。</summary>
    Focus,
    /// <summary>抬手时字段已聚焦，不再重复干预。</summary>
    AlreadyFocused,
    /// <summary>移动超过拖动阈值、长按超时、失焦/失去捕获或字段已不可编辑：取消本次跟踪。</summary>
    Cancel,
}

/// <summary>字段在某一时刻的只读快照；由 WPF 附加行为采集，策略本身不依赖 WPF。</summary>
public readonly record struct TouchTextFocusTarget(
    bool IsEnabled,
    bool IsReadOnly,
    bool IsVisible,
    bool IsWindowActive,
    bool IsWindowVisible,
    bool HasKeyboardFocus)
{
    /// <summary>字段当前可接收输入，且所在窗口处于激活/可见状态。</summary>
    public bool IsEditable => IsEnabled && !IsReadOnly && IsVisible && IsWindowActive && IsWindowVisible;

    /// <summary>只有尚未正确聚焦的可编辑字段才需要在轻点抬手时补调焦点。</summary>
    public bool IsEligibleForTap => IsEditable && !HasKeyboardFocus;
}

/// <summary>
/// 限定到单个可编辑 TextBox 的触控轻点状态机。只跟踪一个触摸设备，不处理输入事件本身。
/// 拖动阈值与轻点最长持续时间由调用方注入（WPF 层传入系统拖动阈值），便于纯逻辑单测。
/// </summary>
public sealed class TouchTextFocusPolicy
{
    public const double DefaultDragThreshold = 4.0;
    public const long DefaultMaxTapDurationMs = 500;

    private readonly double _horizontalDragThreshold;
    private readonly double _verticalDragThreshold;
    private readonly long _maxTapDurationMs;
    private int? _trackedDeviceId;
    private double _startX;
    private double _startY;
    private long _downTimestampMs;

    public TouchTextFocusPolicy(
        double horizontalDragThreshold = DefaultDragThreshold,
        double verticalDragThreshold = DefaultDragThreshold,
        long maxTapDurationMs = DefaultMaxTapDurationMs)
    {
        _horizontalDragThreshold = NormalizeThreshold(horizontalDragThreshold);
        _verticalDragThreshold = NormalizeThreshold(verticalDragThreshold);
        _maxTapDurationMs = maxTapDurationMs > 0 ? maxTapDurationMs : DefaultMaxTapDurationMs;
    }

    public bool IsTracking => _trackedDeviceId.HasValue;

    public int? TrackedDeviceId => _trackedDeviceId;

    /// <summary>触摸按下：只有首个落在可编辑且未聚焦字段上的触摸会被跟踪；额外手指/重复按下被忽略。</summary>
    public TouchTextFocusDecision OnTouchDown(int deviceId, double x, double y, long timestampMs, in TouchTextFocusTarget target)
    {
        if (_trackedDeviceId.HasValue) return TouchTextFocusDecision.Ignore;
        if (!target.IsEligibleForTap) return TouchTextFocusDecision.Ignore;
        if (!IsFinite(x, y)) return TouchTextFocusDecision.Ignore;
        _trackedDeviceId = deviceId;
        _startX = x;
        _startY = y;
        _downTimestampMs = timestampMs;
        return TouchTextFocusDecision.Track;
    }

    /// <summary>触摸移动：仍在此字段上且未超过系统拖动阈值为候选轻点；窗口失活/字段失效/移动越界会永久取消本次轻点。</summary>
    public TouchTextFocusDecision OnTouchMove(int deviceId, double x, double y, in TouchTextFocusTarget target)
    {
        if (_trackedDeviceId != deviceId) return TouchTextFocusDecision.Ignore;
        if (!target.IsEditable || !IsFinite(x, y) || !WithinDragThreshold(x, y))
        {
            Reset();
            return TouchTextFocusDecision.Cancel;
        }
        return TouchTextFocusDecision.Track;
    }

    /// <summary>触摸抬起：仅同一设备、仍在阈值与时长内、字段仍可编辑且尚未聚焦时返回 Focus。</summary>
    public TouchTextFocusDecision OnTouchUp(int deviceId, double x, double y, long timestampMs, in TouchTextFocusTarget target)
    {
        if (_trackedDeviceId != deviceId) return TouchTextFocusDecision.Ignore;
        bool withinThreshold = IsFinite(x, y) && WithinDragThreshold(x, y);
        long elapsed = timestampMs - _downTimestampMs;
        bool withinDuration = elapsed >= 0 && elapsed <= _maxTapDurationMs;
        Reset();
        if (!withinThreshold || !withinDuration || !target.IsEditable) return TouchTextFocusDecision.Cancel;
        return target.HasKeyboardFocus ? TouchTextFocusDecision.AlreadyFocused : TouchTextFocusDecision.Focus;
    }

    /// <summary>字段失去键盘焦点：放弃仍未抬手的候选轻点，避免稍后把焦点抢回。</summary>
    public TouchTextFocusDecision OnFocusLost()
    {
        if (!_trackedDeviceId.HasValue) return TouchTextFocusDecision.Ignore;
        Reset();
        return TouchTextFocusDecision.Cancel;
    }

    /// <summary>失去触摸捕获：只有当前被跟踪的设备才会取消；其他设备不串扰。</summary>
    public TouchTextFocusDecision OnLostTouchCapture(int deviceId)
    {
        if (_trackedDeviceId != deviceId) return TouchTextFocusDecision.Ignore;
        Reset();
        return TouchTextFocusDecision.Cancel;
    }

    public void Reset()
    {
        _trackedDeviceId = null;
        _startX = 0;
        _startY = 0;
        _downTimestampMs = 0;
    }

    private bool WithinDragThreshold(double x, double y) =>
        Math.Abs(x - _startX) <= _horizontalDragThreshold && Math.Abs(y - _startY) <= _verticalDragThreshold;

    private static bool IsFinite(double x, double y) => double.IsFinite(x) && double.IsFinite(y);

    private static double NormalizeThreshold(double value) =>
        double.IsFinite(value) && value > 0 ? value : DefaultDragThreshold;
}
