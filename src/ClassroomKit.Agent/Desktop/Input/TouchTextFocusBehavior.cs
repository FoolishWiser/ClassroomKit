using System;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using ClassroomKit.Core.Input;
using TextBox = System.Windows.Controls.TextBox;

namespace ClassroomKit.Agent.Desktop.Input;

/// <summary>
/// 限定用于可编辑 TextBox 的触控轻点焦点补助附加行为（不挂到只读日志、ComboBox、CheckBox 或全局样式）。
/// 只在触摸起点/移动/抬起/LostTouchCapture/LostKeyboardFocus 上观察；不设置 e.Handled、不合成鼠标或键盘输入、
/// 不改变文本/选区/光标位置；仅当抬手仍是轻点且字段尚未聚焦时，在 UI 线程异步补调一次 WPF 焦点。
/// 延迟回调带会话代次与请求令牌：卸载、禁用再启用、新触摸或失焦/取消后，旧回调不会影响新状态或抢焦点。
/// 它只改善 WPF 获取焦点这一步，并不直接调用或保证显示系统触摸键盘（由 Windows 决定）。
/// </summary>
public static class TouchTextFocusBehavior
{
    private static long _nextGeneration;

    private sealed class Session
    {
        public Session(TouchTextFocusPolicy policy, long generation)
        {
            Policy = policy;
            Generation = generation;
        }

        public TouchTextFocusPolicy Policy { get; }

        public long Generation { get; }

        public bool IsActive { get; private set; } = true;

        public FocusRequestGate FocusRequests { get; } = new();

        public void Invalidate()
        {
            if (!IsActive) return;
            IsActive = false;
            Policy.Reset();
            FocusRequests.Invalidate();
        }
    }

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(TouchTextFocusBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty SessionProperty = DependencyProperty.RegisterAttached(
        "Session",
        typeof(Session),
        typeof(TouchTextFocusBehavior),
        new PropertyMetadata(null));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box) return;
        Detach(box);
        if (e.NewValue is true) Attach(box);
    }

    private static Session CreateSession()
    {
        var policy = new TouchTextFocusPolicy(
            SystemParameters.MinimumHorizontalDragDistance,
            SystemParameters.MinimumVerticalDragDistance,
            TouchTextFocusPolicy.DefaultMaxTapDurationMs);
        return new Session(policy, Interlocked.Increment(ref _nextGeneration));
    }

    private static void Attach(TextBox box)
    {
        box.SetValue(SessionProperty, CreateSession());
        box.PreviewTouchDown += OnPreviewTouchDown;
        box.PreviewTouchMove += OnPreviewTouchMove;
        box.PreviewTouchUp += OnPreviewTouchUp;
        box.LostTouchCapture += OnLostTouchCapture;
        box.LostKeyboardFocus += OnLostKeyboardFocus;
        box.Loaded += OnLoaded;
        box.Unloaded += OnUnloaded;
    }

    private static void Detach(TextBox box)
    {
        box.PreviewTouchDown -= OnPreviewTouchDown;
        box.PreviewTouchMove -= OnPreviewTouchMove;
        box.PreviewTouchUp -= OnPreviewTouchUp;
        box.LostTouchCapture -= OnLostTouchCapture;
        box.LostKeyboardFocus -= OnLostKeyboardFocus;
        box.Loaded -= OnLoaded;
        box.Unloaded -= OnUnloaded;
        if (box.GetValue(SessionProperty) is Session session)
        {
            session.Invalidate();
            box.ClearValue(SessionProperty);
        }
    }

    private static Session? GetActiveSession(TextBox box) =>
        box.GetValue(SessionProperty) is Session session && session.IsActive ? session : null;

    private static TouchTextFocusTarget Snapshot(TextBox box)
    {
        var window = Window.GetWindow(box);
        return new TouchTextFocusTarget(
            IsEnabled: box.IsEnabled,
            IsReadOnly: box.IsReadOnly,
            IsVisible: box.IsVisible,
            IsWindowActive: window is { IsActive: true },
            IsWindowVisible: window is { IsVisible: true },
            HasKeyboardFocus: box.IsKeyboardFocusWithin);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (!GetIsEnabled(box)) return;
        if (box.GetValue(SessionProperty) is Session current && current.IsActive) return;
        if (box.GetValue(SessionProperty) is Session stale) stale.Invalidate();
        // 卸载时旧会话已失效；重新加载后启用新代次，旧回调仍因会话引用/代次不符而无效。
        box.SetValue(SessionProperty, CreateSession());
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (box.GetValue(SessionProperty) is not Session session) return;
        session.Invalidate();
        box.ClearValue(SessionProperty);
    }

    private static void OnPreviewTouchDown(object? sender, TouchEventArgs e)
    {
        if (sender is not TextBox box) return;
        var session = GetActiveSession(box);
        if (session is null) return;
        var point = e.GetTouchPoint(box).Position;
        // 返回值仅用于状态机；不设置 e.Handled，WPF 默认触摸/焦点处理保持不变。
        var decision = session.Policy.OnTouchDown(e.TouchDevice.Id, point.X, point.Y, Environment.TickCount64, Snapshot(box));
        if (decision == TouchTextFocusDecision.Track) session.FocusRequests.Invalidate();
    }

    private static void OnPreviewTouchMove(object? sender, TouchEventArgs e)
    {
        if (sender is not TextBox box) return;
        var session = GetActiveSession(box);
        if (session is null) return;
        var point = e.GetTouchPoint(box).Position;
        session.Policy.OnTouchMove(e.TouchDevice.Id, point.X, point.Y, Snapshot(box));
    }

    private static void OnPreviewTouchUp(object? sender, TouchEventArgs e)
    {
        if (sender is not TextBox box) return;
        var session = GetActiveSession(box);
        if (session is null) return;
        var point = e.GetTouchPoint(box).Position;
        var decision = session.Policy.OnTouchUp(e.TouchDevice.Id, point.X, point.Y, Environment.TickCount64, Snapshot(box));
        if (decision == TouchTextFocusDecision.Focus) ScheduleFocus(box, session);
    }

    private static void OnLostTouchCapture(object? sender, TouchEventArgs e)
    {
        if (sender is not TextBox box) return;
        var session = GetActiveSession(box);
        if (session is null) return;
        if (session.Policy.OnLostTouchCapture(e.TouchDevice.Id) == TouchTextFocusDecision.Cancel)
            session.FocusRequests.Invalidate();
    }

    private static void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox box) return;
        // 焦点只是从 TextBox 移到其内部的编辑子元素时不算真正失焦。
        if (box.IsKeyboardFocusWithin) return;
        var session = GetActiveSession(box);
        if (session is null) return;
        session.Policy.OnFocusLost();
        // 不论是否仍在跟踪，失焦都让尚未执行的旧补助回调失效，避免稍后把焦点抢回。
        session.FocusRequests.Invalidate();
    }

    private static void ScheduleFocus(TextBox box, Session session)
    {
        if (!session.IsActive) return;
        long requestVersion = session.FocusRequests.Issue();
        try
        {
            // 等当前触摸事件与 WPF 默认类处理都结束，再以输入优先级补调焦点。
            box.Dispatcher.BeginInvoke(
                DispatcherPriority.Input,
                new Action(() => ApplyFocus(box, session, requestVersion)));
        }
        catch (InvalidOperationException)
        {
            // 窗口/Dispatcher 正在关闭：放弃本次补助即可，下一次轻点仍可重试，不影响输入管线。
        }
    }

    private static void ApplyFocus(TextBox box, Session session, long requestVersion)
    {
        try
        {
            // 先校验会话代次与请求令牌：卸载、禁用再启用、新触摸/失焦取消或旧回调被新回调取代时直接放弃。
            if (!session.IsActive) return;
            if (!ReferenceEquals(box.GetValue(SessionProperty), session)) return;
            if (GetActiveSession(box) is not Session current || current.Generation != session.Generation) return;
            if (!session.FocusRequests.IsCurrent(requestVersion)) return;

            // 调度期间窗口可能已失活、字段可能被禁用/隐藏或已由默认处理完成聚焦；执行前重新检查。
            if (!box.IsLoaded) return;
            var snapshot = Snapshot(box);
            if (!snapshot.IsEditable || snapshot.HasKeyboardFocus) return;
            var window = Window.GetWindow(box);
            if (window is null || !window.IsActive || !window.IsVisible || window.WindowState == WindowState.Minimized) return;

            var scope = FocusManager.GetFocusScope(box) ?? window;
            FocusManager.SetFocusedElement(scope, box);
            box.Focus();
            Keyboard.Focus(box);
        }
        catch (InvalidOperationException)
        {
            // 控件正在卸载或窗口已关闭：忽略，仅影响这一次可选补助。
        }
    }
}
