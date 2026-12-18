using System;
using System.Windows;
using System.Windows.Input;
using ClassroomKit.Agent.Desktop.Input;
using ClassroomKit.Core.Input;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using UserControl = System.Windows.Controls.UserControl;

namespace ClassroomKit.Agent.Desktop.Pages;

/// <summary>
/// 维词页面。除原有开始/取消/保存行为外，只在本页提供系统屏幕键盘（osk.exe）的明确备用入口：
/// 记住最近聚焦的维词可编辑字段，启动后仅在等待期间没有新交互/前台切换时把输入焦点交回该字段，
/// 否则保留用户当前焦点与选区并给出真实中性状态。不模拟键入、不自绘键盘；
/// 系统是否显示触摸键盘仍由 Windows 设置/策略决定。
/// </summary>
public partial class LabPage : UserControl
{
    private enum FocusRestoreResult
    {
        Restored,
        TargetUnavailable,
        WindowUnavailable,
        WindowNotForeground,
        FocusNotObtained,
        SupersededByInteraction,
    }

    private readonly SystemKeyboardService _systemKeyboard;
    private readonly FocusRestoreGuard _focusRestoreGuard = new();
    private TextBox? _lastWeiciInputTarget;
    private Window? _watchedWindow;
    private bool _systemKeyboardOpening;

    public LabPage() : this(new WindowsOskLauncher())
    {
    }

    internal LabPage(ISystemKeyboardLauncher launcher)
    {
        _systemKeyboard = new SystemKeyboardService(launcher);
        InitializeComponent();

        // 仅观察本页用户输入与主窗口失活，用于判断等待 OSK 结果期间本次自动恢复是否已被新交互取代；不拦截任何事件。
        PreviewMouseDown += OnLabPagePreviewMouseDown;
        PreviewTouchDown += OnLabPagePreviewTouchDown;
        PreviewKeyDown += OnLabPagePreviewKeyDown;
        Loaded += OnLabPageLoaded;
        Unloaded += OnLabPageUnloaded;
    }

    private void OnLabPageLoaded(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(_watchedWindow, window)) return;
        if (_watchedWindow is not null) _watchedWindow.Deactivated -= OnWatchedWindowDeactivated;
        _watchedWindow = window;
        if (window is not null) window.Deactivated += OnWatchedWindowDeactivated;
    }

    private void OnLabPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (_watchedWindow is null) return;
        _watchedWindow.Deactivated -= OnWatchedWindowDeactivated;
        _watchedWindow = null;
    }

    private void OnWatchedWindowDeactivated(object? sender, EventArgs e) => _focusRestoreGuard.RecordWindowDeactivated();

    private void OnLabPagePreviewMouseDown(object sender, MouseButtonEventArgs e) => _focusRestoreGuard.RecordUserInteraction();

    private void OnLabPagePreviewTouchDown(object? sender, TouchEventArgs e) => _focusRestoreGuard.RecordUserInteraction();

    private void OnLabPagePreviewKeyDown(object sender, KeyEventArgs e) => _focusRestoreGuard.RecordUserInteraction();

    private void WeiciInput_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox box) return;
        // 新的维词字段取得焦点（包括用户在等待 OSK 期间轻点另一字段）都视为新的用户交互，并使待恢复票据失效。
        _focusRestoreGuard.RecordUserInteraction();
        if (IsUsableWeiciInput(box)) _lastWeiciInputTarget = box;
    }

    private async void OpenSystemKeyboard_Click(object sender, RoutedEventArgs e)
    {
        if (_systemKeyboardOpening)
        {
            ShowSystemKeyboardStatus("正在打开系统屏幕键盘，请稍候…", false);
            return;
        }

        var window = Window.GetWindow(this);
        if (window is null || !window.IsVisible || !window.IsActive)
        {
            ShowSystemKeyboardStatus("主窗口当前未激活。请先切回 ClassroomKit 主窗口，再点「打开系统屏幕键盘」。", true);
            return;
        }

        var target = ResolveWeiciKeyboardTarget();
        if (target is null)
        {
            ShowSystemKeyboardStatus("当前没有可用的维词输入框。请先回到本页，并确认输入框处于可见、启用、可编辑状态后重试。", true);
            return;
        }

        // 票据在本次按钮 Click 之后捕获；等待期间的任何新交互/窗口失活都会使本次自动恢复失效。
        var interactionTicket = _focusRestoreGuard.Capture();
        _lastWeiciInputTarget = target;
        _systemKeyboardOpening = true;
        try
        {
            ShowSystemKeyboardStatus("正在打开系统屏幕键盘…", false);
            var result = await _systemKeyboard.OpenAsync();
            var label = GetWeiciFieldLabel(target);
            switch (result.Outcome)
            {
                case SystemKeyboardLaunchOutcome.Started:
                {
                    var restore = RestoreTargetFocus(window, target, interactionTicket);
                    ShowSystemKeyboardStatus("系统屏幕键盘已确认打开。" + DescribeFocusRestore(restore, label), false);
                    break;
                }
                case SystemKeyboardLaunchOutcome.StartRequested:
                {
                    var restore = RestoreTargetFocus(window, target, interactionTicket);
                    ShowSystemKeyboardStatus(
                        "已请求 Windows 启动系统屏幕键盘，但在等待时间内还没有确认到键盘窗口，可能稍后才显示或未能显示。"
                        + DescribeFocusRestore(restore, label)
                        + "如果稍后仍没有键盘，请检查 Windows 的屏幕键盘/触摸键盘设置，或再点一次此按钮重试。",
                        false);
                    break;
                }
                case SystemKeyboardLaunchOutcome.AlreadyRunning:
                {
                    var restore = RestoreTargetFocus(window, target, interactionTicket);
                    ShowSystemKeyboardStatus(
                        "系统屏幕键盘（osk.exe）已在当前会话运行；如果没有看到键盘窗口，请点任务栏上的屏幕键盘把它调出来，或关闭后重试。"
                        + DescribeFocusRestore(restore, label),
                        false);
                    break;
                }
                default:
                {
                    var detail = string.IsNullOrWhiteSpace(result.Detail) ? "系统未能启动 osk.exe" : result.Detail!.Trim().TrimEnd('。');
                    ShowSystemKeyboardStatus($"打开系统屏幕键盘失败：{detail}。请检查 Windows 系统策略或稍后重试。", true);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            // 服务已把启动器异常转为 Failed；这里只兜底 UI 边界，绝不改为模拟键入。
            ShowSystemKeyboardStatus($"打开系统屏幕键盘失败：{ex.Message.Trim().TrimEnd('。')}。请稍后重试。", true);
        }
        finally
        {
            _systemKeyboardOpening = false;
        }
    }

    private TextBox? ResolveWeiciKeyboardTarget()
    {
        if (!IsVisible) return null;
        if (IsUsableWeiciInput(_lastWeiciInputTarget)) return _lastWeiciInputTarget;

        // 没有最近目标（或最近目标已不可用）时，按页面顺序回退到首个可编辑字段；首词永远优先。
        var candidates = new[] { WeiciFirstWordBox, WeiciLastWordBox, WeiciAppPathBox, WeiciPortBox };
        foreach (var candidate in candidates)
        {
            if (IsUsableWeiciInput(candidate)) return candidate;
        }
        return null;
    }

    private static bool IsUsableWeiciInput(TextBox? box)
    {
        return box is not null
            && box.IsLoaded
            && box.IsVisible
            && box.IsEnabled
            && !box.IsReadOnly
            && box.IsHitTestVisible;
    }

    private static string GetWeiciFieldLabel(TextBox box)
    {
        if (box.Name == "WeiciFirstWordBox") return "首词";
        if (box.Name == "WeiciLastWordBox") return "尾词";
        if (box.Name == "WeiciAppPathBox") return "维词主程序路径";
        if (box.Name == "WeiciPortBox") return "调试端口";
        return "维词输入框";
    }

    private FocusRestoreResult RestoreTargetFocus(Window window, TextBox target, FocusRestoreTicket interactionTicket)
    {
        // 先保留目标不可用/窗口不可用的准确原因，再检查本次恢复是否已被等待期间的新交互取代。
        if (!IsUsableWeiciInput(target)) return FocusRestoreResult.TargetUnavailable;

        try
        {
            if (!window.IsLoaded || !window.IsVisible || window.WindowState == WindowState.Minimized)
                return FocusRestoreResult.WindowUnavailable;

            // 不调用 window.Activate()：用户若在等待期间切到其他应用或轻点其他维词字段，票据已失效，
            // 这里直接放弃自动恢复，绝不抢回前台、不改动旧 target/新目标的光标或选区。
            if (!_focusRestoreGuard.CanAutoRestore(interactionTicket)) return FocusRestoreResult.SupersededByInteraction;

            // 仅在主窗口从点击到结果返回始终仍激活且票据未被取代时，才把焦点交回仍可编辑的目标。
            if (!window.IsActive) return FocusRestoreResult.WindowNotForeground;
            if (!IsUsableWeiciInput(target)) return FocusRestoreResult.TargetUnavailable;

            if (!target.IsKeyboardFocusWithin)
            {
                var scope = FocusManager.GetFocusScope(target) ?? window;
                FocusManager.SetFocusedElement(scope, target);
                target.Focus();
                Keyboard.Focus(target);
            }
            if (target.IsKeyboardFocusWithin)
            {
                _lastWeiciInputTarget = target;
                return FocusRestoreResult.Restored;
            }
            return FocusRestoreResult.FocusNotObtained;
        }
        catch (InvalidOperationException)
        {
            return FocusRestoreResult.FocusNotObtained;
        }
    }

    private static string DescribeFocusRestore(FocusRestoreResult result, string label) => result switch
    {
        FocusRestoreResult.Restored => $"输入焦点已回到「{label}」。",
        FocusRestoreResult.TargetUnavailable => $"原目标输入框「{label}」已不可用（可能已离开维词页，或被隐藏、禁用、设为只读），未把输入焦点交回；请回到本页后轻点可编辑输入框再试。",
        FocusRestoreResult.WindowUnavailable => "主窗口当前不可用（已隐藏或最小化），未把输入焦点交回；请先切回主窗口再重试。",
        FocusRestoreResult.WindowNotForeground => $"主窗口未能保持前台激活，未把输入焦点交回「{label}」；请切回主窗口并轻点要输入的字段后重试。",
        FocusRestoreResult.SupersededByInteraction => "等待期间检测到新的焦点变化或前台切换，因此本次没有自动切换输入焦点，也不会改动您当前的焦点或选区；请以当前输入框为准，需要时再轻点要输入的位置。",
        _ => $"主窗口处于激活状态，但「{label}」未能取得输入焦点；请轻点该输入框后重试。",
    };

    private void ShowSystemKeyboardStatus(string text, bool error)
    {
        SystemKeyboardStatusText.Text = text;
        SystemKeyboardStatusText.Visibility = Visibility.Visible;
        SystemKeyboardStatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "Danger" : "TextSecondary");
    }
}
