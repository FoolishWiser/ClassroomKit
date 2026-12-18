namespace ClassroomKit.Core.Input;

public enum SystemKeyboardLaunchOutcome
{
    /// <summary>启动请求后已在有界时间内核实到当前会话中出现可用的系统屏幕键盘窗口。</summary>
    Started,
    /// <summary>已向 Windows 发出启动请求，但在有界等待内未核实到可用键盘窗口；界面必须如实说明“已请求、可能未显示”，不得宣称已打开。</summary>
    StartRequested,
    /// <summary>系统屏幕键盘已在当前会话运行且窗口可见；不重复启动，由界面给出如何调出/切换的说明。</summary>
    AlreadyRunning,
    /// <summary>系统拒绝、程序缺失或其他异常；可由用户稍后重试。</summary>
    Failed,
}

/// <summary>启动系统屏幕键盘的结果；Detail 仅在 Failed 时携带简短原因，不含用户输入。</summary>
public sealed record SystemKeyboardLaunchResult(SystemKeyboardLaunchOutcome Outcome, string? Detail = null)
{
    public bool IsSuccess => Outcome != SystemKeyboardLaunchOutcome.Failed;

    public static SystemKeyboardLaunchResult Started() => new(SystemKeyboardLaunchOutcome.Started);

    public static SystemKeyboardLaunchResult StartRequested() => new(SystemKeyboardLaunchOutcome.StartRequested);

    public static SystemKeyboardLaunchResult AlreadyRunning() => new(SystemKeyboardLaunchOutcome.AlreadyRunning);

    public static SystemKeyboardLaunchResult Failed(string? detail = null) => new(
        SystemKeyboardLaunchOutcome.Failed,
        string.IsNullOrWhiteSpace(detail) ? null : detail.Trim());
}

/// <summary>系统屏幕键盘启动器抽象；生产实现调用 Windows 自带 osk.exe，测试用假实现验证。/// </summary>
public interface ISystemKeyboardLauncher
{
    Task<SystemKeyboardLaunchResult> LaunchAsync();
}

/// <summary>
/// 系统屏幕键盘入口的单飞服务：同一时刻最多一个启动请求，连点共享同一结果；
/// 启动器失败或抛异常会转为 Failed 且不会卡住后续重试。不关闭、不结束、不操控已有或新启动的 OSK。
/// </summary>
public sealed class SystemKeyboardService
{
    private readonly ISystemKeyboardLauncher _launcher;
    private readonly object _gate = new();
    private Task<SystemKeyboardLaunchResult>? _inFlight;

    public SystemKeyboardService(ISystemKeyboardLauncher launcher)
    {
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
    }

    public bool IsLaunching
    {
        get
        {
            lock (_gate) return _inFlight is { IsCompleted: false };
        }
    }

    public Task<SystemKeyboardLaunchResult> OpenAsync()
    {
        lock (_gate)
        {
            if (_inFlight is { IsCompleted: false }) return _inFlight;
            var task = LaunchCoreAsync();
            _inFlight = task;
            return task;
        }
    }

    private async Task<SystemKeyboardLaunchResult> LaunchCoreAsync()
    {
        // 先让出控制权，保证 OpenAsync 在启动器真正执行前已把任务登记为在途。
        await Task.Yield();
        try
        {
            var result = await _launcher.LaunchAsync().ConfigureAwait(false);
            return result ?? SystemKeyboardLaunchResult.Failed("屏幕键盘启动器没有返回结果");
        }
        catch (Exception ex)
        {
            var detail = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
            return SystemKeyboardLaunchResult.Failed(detail);
        }
        finally
        {
            lock (_gate) _inFlight = null;
        }
    }
}
