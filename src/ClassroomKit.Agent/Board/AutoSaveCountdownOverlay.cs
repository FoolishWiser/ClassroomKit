using System.Windows.Threading;
using ClassroomKit.Core.Lesson;

namespace ClassroomKit.Agent.Board;

/// <summary>
/// 自动保存倒计时弹窗控制器：在 Agent 的 UI 消息循环里低频读取 BoardAutoSaveTracker.State，
/// 仅按其状态显示/更新/隐藏同一个复用窗口。预览与真实倒计时共用此窗；不写状态机、不模拟输入。
/// </summary>
internal sealed class AutoSaveCountdownOverlay : IDisposable
{
    private readonly AgentRuntime _runtime;
    private readonly DispatcherTimer? _timer;
    private AutoSaveCountdownWindow? _window;
    private AutoSaveOverlayModel _last = AutoSaveOverlayModel.Hidden;
    private bool _failedLogged;
    private bool _disposed;

    public AutoSaveCountdownOverlay(AgentRuntime runtime)
    {
        _runtime = runtime;
        if (!Environment.UserInteractive)
        {
            try { _runtime.Log.Info("自动保存倒计时弹窗：当前非交互会话，不创建置顶提示窗"); } catch { }
            return;
        }
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
    }

    private void Poll()
    {
        if (_disposed) return;
        try
        {
            var model = AutoSaveOverlayModel.From(_runtime.AutoSave.State);
            if (model == _last) return;
            if (!model.Visible)
            {
                if (_window is { IsDisposed: false, Visible: true }) _window.Hide();
                _last = model;
                return;
            }
            if (_window is null || _window.IsDisposed) _window = new AutoSaveCountdownWindow();
            _window.ApplyModel(model);
            if (!_window.Visible) _window.Show(); // ShowWithoutActivation + WS_EX_NOACTIVATE：不 Activate、不抢键盘焦点
            _last = model;
        }
        catch (Exception ex)
        {
            if (_failedLogged) return;
            _failedLogged = true;
            try { _runtime.Log.Warn("自动保存倒计时弹窗更新失败（不影响保存流程）：" + ex.Message); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _timer?.Stop(); } catch { }
        try
        {
            if (_window is { IsDisposed: false }) _window.Close();
            _window?.Dispose();
        }
        catch { }
        _window = null;
    }
}
