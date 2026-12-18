using ClassroomKit.Agent.Tray;

namespace ClassroomKit.Agent.Desktop;

/// <summary>进程级宿主：守护运行时 + 托盘；WPF Application 只负责消息循环。</summary>
internal sealed class AgentHost : IDisposable
{
    private readonly TrayController _tray;
    private readonly Board.AutoSaveCountdownOverlay _autoSaveOverlay;

    public AgentHost()
    {
        Runtime = new AgentRuntime();
        Runtime.Start();
        _tray = new TrayController(Runtime, UiHost.Shutdown);
        Runtime.ExitRequested = _tray.RequestExit;
        Runtime.ConflictWatcher.PromptRequested = _tray.ShowConflictDialog;
        Runtime.PreviewConflictRequested = _tray.ShowConflictPreview;
        // 倒计时弹窗由 Agent 自己的 UI 消息循环驱动，不依赖主窗口或 ClassIsland 通知。
        _autoSaveOverlay = new Board.AutoSaveCountdownOverlay(Runtime);
    }

    public AgentRuntime Runtime { get; }

    public void Dispose()
    {
        try { _autoSaveOverlay.Dispose(); } catch { }
        try { _tray.Dispose(); } catch { }
        try { Runtime.Dispose(); } catch { }
    }
}
