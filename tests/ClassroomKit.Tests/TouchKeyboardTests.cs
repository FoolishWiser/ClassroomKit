using ClassroomKit.Core.Input;
using static ClassroomKit.Tests.Harness;

namespace ClassroomKit.Tests;

/// <summary>触屏轻点焦点策略与系统屏幕键盘单飞服务的纯逻辑测试（不访问真实屏幕键盘/UI）。</summary>
internal static class TouchKeyboardTests
{
    private const string SystemOskPath = @"C:\Windows\System32\osk.exe";

    private static TouchTextFocusTarget Editable(bool focused = false)
        => new(IsEnabled: true, IsReadOnly: false, IsVisible: true, IsWindowActive: true, IsWindowVisible: true, HasKeyboardFocus: focused);

    private static OskProcessSnapshot OskSnapshot(
        int processId = 100,
        bool? isAlive = true,
        int? sessionId = 1,
        string? imagePath = SystemOskPath,
        long mainWindowHandle = 0x1234,
        bool visible = true)
        => new()
        {
            ProcessId = processId,
            IsAlive = isAlive,
            SessionId = sessionId,
            ImagePath = imagePath,
            MainWindowHandle = mainWindowHandle,
            IsMainWindowVisible = visible,
        };

    private sealed class DelegateLauncher : ISystemKeyboardLauncher
    {
        private readonly Func<Task<SystemKeyboardLaunchResult?>> _launch;

        public DelegateLauncher(Func<Task<SystemKeyboardLaunchResult?>> launch) => _launch = launch;

        public int Calls;

        public async Task<SystemKeyboardLaunchResult> LaunchAsync()
        {
            Interlocked.Increment(ref Calls);
            return (await _launch())!;
        }
    }

    public static async Task RunAsync()
    {
        await Run("轻点未聚焦可编辑字段发展脉络：按下/移动在阈值内/抬起补调焦点", () =>
        {
            var policy = new TouchTextFocusPolicy(4, 4, 500);
            var target = Editable();
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(1, 10, 10, 1000, target), "按下");
            True(policy.IsTracking, "按下后应在跟踪");
            Eq(1, policy.TrackedDeviceId, "记录设备");
            Eq(TouchTextFocusDecision.Track, policy.OnTouchMove(1, 12, 13, target), "阈值内移动");
            Eq(TouchTextFocusDecision.Focus, policy.OnTouchUp(1, 12, 13, 1150, target), "抬起");
            False(policy.IsTracking, "抬起后停止跟踪");
        });

        await Run("已聚焦的可编辑字段不启动跟踪、不重复补调焦点", () =>
        {
            var policy = new TouchTextFocusPolicy();
            var focused = Editable(focused: true);
            Eq(TouchTextFocusDecision.Ignore, policy.OnTouchDown(1, 10, 10, 1000, focused), "按下");
            False(policy.IsTracking, "不应跟踪");
            Eq(TouchTextFocusDecision.Ignore, policy.OnTouchUp(1, 10, 10, 1100, focused), "抬起");
        });

        await Run("只读/禁用/不可见/窗口失活或不可见的字段都拒绝", () =>
        {
            var cases = new (string Name, TouchTextFocusTarget Target)[]
            {
                ("只读", new(true, true, true, true, true, false)),
                ("禁用", new(false, false, true, true, true, false)),
                ("字段不可见", new(true, false, false, true, true, false)),
                ("窗口未激活", new(true, false, true, false, true, false)),
                ("窗口不可见", new(true, false, true, true, false, false)),
            };
            foreach (var (name, target) in cases)
            {
                False(target.IsEditable, name + " 不应可编辑");
                var policy = new TouchTextFocusPolicy();
                Eq(TouchTextFocusDecision.Ignore, policy.OnTouchDown(1, 5, 5, 100, target), name + " 按下");
                False(policy.IsTracking, name + " 不应跟踪");
                Eq(TouchTextFocusDecision.Ignore, policy.OnTouchUp(1, 5, 5, 150, target), name + " 抬起");
            }
        });

        await Run("移动超过水平或垂直拖动阈值即取消，抬手不再补焦点", () =>
        {
            foreach (var (dx, dy) in new[] { (4.1, 0.0), (0.0, -4.1) })
            {
                var policy = new TouchTextFocusPolicy(4, 4, 500);
                var target = Editable();
                Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(7, 20, 20, 1000, target));
                Eq(TouchTextFocusDecision.Cancel, policy.OnTouchMove(7, 20 + dx, 20 + dy, target), "越界移动");
                False(policy.IsTracking, "越界后停止跟踪");
                Eq(TouchTextFocusDecision.Ignore, policy.OnTouchUp(7, 20, 20, 1100, target), "之后抬手不再处理");
            }
        });

        await Run("恰好等于拖动阈值仍算轻点（含负方向）", () =>
        {
            var policy = new TouchTextFocusPolicy(4, 4, 500);
            var target = Editable();
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(3, 10, 10, 0, target));
            Eq(TouchTextFocusDecision.Track, policy.OnTouchMove(3, 6, 14, target), "边界移动");
            Eq(TouchTextFocusDecision.Focus, policy.OnTouchUp(3, 6, 14, 1, target), "边界抬起");
        });

        await Run("抬手位置超出阈值会取消", () =>
        {
            var policy = new TouchTextFocusPolicy(4, 4, 500);
            var target = Editable();
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(3, 10, 10, 0, target));
            Eq(TouchTextFocusDecision.Cancel, policy.OnTouchUp(3, 15, 10, 100, target), "抬手越界");
            False(policy.IsTracking, "取消后停止跟踪");
        });

        await Run("长按超过最长轻点时间不干预，临界值/零耗时尚可", () =>
        {
            var target = Editable();
            var longPress = new TouchTextFocusPolicy(4, 4, 500);
            Eq(TouchTextFocusDecision.Track, longPress.OnTouchDown(1, 0, 0, 1000, target));
            Eq(TouchTextFocusDecision.Cancel, longPress.OnTouchUp(1, 0, 0, 1501, target), "超过 500ms");

            var boundary = new TouchTextFocusPolicy(4, 4, 500);
            Eq(TouchTextFocusDecision.Track, boundary.OnTouchDown(1, 0, 0, 1000, target));
            Eq(TouchTextFocusDecision.Focus, boundary.OnTouchUp(1, 0, 0, 1500, target), "恰好 500ms");

            var zero = new TouchTextFocusPolicy(4, 4, 500);
            Eq(TouchTextFocusDecision.Track, zero.OnTouchDown(1, 0, 0, 1000, target));
            Eq(TouchTextFocusDecision.Focus, zero.OnTouchUp(1, 0, 0, 1000, target), "零耗时");

            var clockBack = new TouchTextFocusPolicy(4, 4, 500);
            Eq(TouchTextFocusDecision.Track, clockBack.OnTouchDown(1, 0, 0, 1000, target));
            Eq(TouchTextFocusDecision.Cancel, clockBack.OnTouchUp(1, 0, 0, 999, target), "时间倒退视为无效");
        });

        await Run("失焦会取消仍按住的候选轻点，之后不会抢回焦点", () =>
        {
            var policy = new TouchTextFocusPolicy();
            var target = Editable();
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(2, 0, 0, 0, target));
            Eq(TouchTextFocusDecision.Cancel, policy.OnFocusLost(), "失焦");
            False(policy.IsTracking, "失焦后停止跟踪");
            Eq(TouchTextFocusDecision.Ignore, policy.OnTouchUp(2, 0, 0, 50, target), "之后抬手");
            Eq(TouchTextFocusDecision.Ignore, policy.OnFocusLost(), "未跟踪时失焦");
        });

        await Run("失去触摸捕获只取消当前被跟踪设备，其他设备不串扰", () =>
        {
            var policy = new TouchTextFocusPolicy();
            var target = Editable();
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(1, 0, 0, 0, target));
            Eq(TouchTextFocusDecision.Ignore, policy.OnLostTouchCapture(2), "其他设备失去捕获");
            True(policy.IsTracking, "不应影响设备 1");
            Eq(TouchTextFocusDecision.Cancel, policy.OnLostTouchCapture(1), "当前设备失去捕获");
            False(policy.IsTracking, "取消后停止跟踪");
            Eq(TouchTextFocusDecision.Ignore, policy.OnTouchUp(1, 0, 0, 10, target), "之后抬手");
        });

        await Run("触摸过程中字段失效、禁用或窗口失活会取消", () =>
        {
            var cases = new (string Name, TouchTextFocusTarget Target)[]
            {
                ("窗口失活", new(true, false, true, false, true, false)),
                ("字段只读", new(true, true, true, true, true, false)),
                ("字段禁用", new(false, false, true, true, true, false)),
                ("字段隐藏", new(true, false, false, true, true, false)),
            };
            foreach (var (name, target) in cases)
            {
                var policy = new TouchTextFocusPolicy();
                Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(5, 10, 10, 0, Editable()));
                Eq(TouchTextFocusDecision.Cancel, policy.OnTouchMove(5, 10, 10, target), name + " 移动");
                False(policy.IsTracking, name + " 应停止跟踪");
                Eq(TouchTextFocusDecision.Ignore, policy.OnTouchUp(5, 10, 10, 10, Editable()), name + " 后续抬起");
            }
        });

        await Run("抬手时字段已不可编辑或窗口已失活则不补焦点", () =>
        {
            var policy = new TouchTextFocusPolicy();
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(1, 0, 0, 0, Editable()));
            Eq(TouchTextFocusDecision.Cancel, policy.OnTouchUp(1, 0, 0, 10, new(true, false, true, false, true, false)), "抬手时失活");
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(2, 0, 0, 0, Editable()));
            Eq(TouchTextFocusDecision.Cancel, policy.OnTouchUp(2, 0, 0, 10, new(false, false, true, true, true, false)), "抬手时禁用");
            False(policy.IsTracking, "均应停止跟踪");
        });

        await Run("抬手时已自然聚焦则返回 AlreadyFocused，不重复补调", () =>
        {
            var policy = new TouchTextFocusPolicy();
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(1, 0, 0, 0, Editable()));
            Eq(TouchTextFocusDecision.AlreadyFocused, policy.OnTouchUp(1, 0, 0, 80, Editable(focused: true)), "已聚焦");
            False(policy.IsTracking, "结束跟踪");
        });

        await Run("多触点/额外手指不干扰正在跟踪的轻点", () =>
        {
            var policy = new TouchTextFocusPolicy(4, 4, 500);
            var target = Editable();
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(1, 10, 10, 1000, target));
            Eq(TouchTextFocusDecision.Ignore, policy.OnTouchDown(2, 50, 50, 1010, target), "第二指按下");
            Eq(TouchTextFocusDecision.Ignore, policy.OnTouchMove(2, 200, 200, target), "第二指大幅移动");
            Eq(TouchTextFocusDecision.Ignore, policy.OnTouchUp(2, 200, 200, 1050, target), "第二指抬起");
            Eq(TouchTextFocusDecision.Ignore, policy.OnLostTouchCapture(2), "第二指失去捕获");
            Eq(1, policy.TrackedDeviceId, "仍跟踪第一指");
            Eq(TouchTextFocusDecision.Track, policy.OnTouchMove(1, 11, 11, target), "第一指阈值内移动");
            Eq(TouchTextFocusDecision.Focus, policy.OnTouchUp(1, 11, 11, 1100, target), "第一指抬起");
            False(policy.IsTracking, "最终停止跟踪");
        });

        await Run("重复按下不会重置起点或建立第二次跟踪", () =>
        {
            var policy = new TouchTextFocusPolicy(4, 4, 500);
            var target = Editable();
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(1, 10, 10, 1000, target));
            Eq(TouchTextFocusDecision.Ignore, policy.OnTouchDown(1, 100, 100, 1010, target), "重复按下");
            Eq(TouchTextFocusDecision.Track, policy.OnTouchMove(1, 14, 10, target), "仍以原起点判定");
            Eq(TouchTextFocusDecision.Focus, policy.OnTouchUp(1, 14, 10, 1100, target), "抬起");
        });

        await Run("一次抬手后下一次触摸可重新开始", () =>
        {
            var policy = new TouchTextFocusPolicy();
            var target = Editable();
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(1, 0, 0, 0, target));
            Eq(TouchTextFocusDecision.Focus, policy.OnTouchUp(1, 0, 0, 50, target));
            False(policy.IsTracking, "第一次结束");
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(2, 0, 0, 100, target), "下一次按下");
            Eq(TouchTextFocusDecision.Focus, policy.OnTouchUp(2, 0, 0, 150, target), "下一次抬起");
        });

        await Run("非有限坐标、非正阈值/时长回退默认值", () =>
        {
            var policy = new TouchTextFocusPolicy(double.NaN, 0, 0);
            var target = Editable();
            Eq(TouchTextFocusDecision.Ignore, policy.OnTouchDown(1, double.NaN, 0, 0, target), "NaN 按下");
            False(policy.IsTracking, "无效坐标不跟踪");
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(1, 0, 0, 0, target));
            Eq(TouchTextFocusDecision.Cancel, policy.OnTouchMove(1, 4.1, 0, target), "回退到默认阈值 4");
            Eq(TouchTextFocusDecision.Track, policy.OnTouchDown(2, 0, 0, 0, target));
            Eq(TouchTextFocusDecision.Focus, policy.OnTouchUp(2, 0, 0, 500, target), "回退到默认 500ms");
        });

        await Run("OSK 单飞：并发连点只调用一次启动器并共享结果", async () =>
        {
            var gate = new TaskCompletionSource<SystemKeyboardLaunchResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var launcher = new DelegateLauncher(() => gate.Task);
            var service = new SystemKeyboardService(launcher);
            False(service.IsLaunching, "初始不在途");
            var tasks = Enumerable.Range(0, 8).Select(_ => service.OpenAsync()).ToArray();
            True(service.IsLaunching, "应在途中");
            True(tasks.All(t => ReferenceEquals(t, tasks[0])), "并发调用应返回同一个启动任务");
            gate.SetResult(SystemKeyboardLaunchResult.Started());
            var results = await Task.WhenAll(tasks);
            Eq(1, launcher.Calls, "启动器只应被调用一次");
            True(results.All(r => r.Outcome == SystemKeyboardLaunchOutcome.Started && r.IsSuccess), "所有点击共享同一次启动结果");
            False(service.IsLaunching, "结束后不在途");
        });

        await Run("OSK 单飞：完成后再次点击会重新检测/启动", async () =>
        {
            int calls = 0;
            var launcher = new DelegateLauncher(() =>
            {
                calls++;
                return Task.FromResult<SystemKeyboardLaunchResult?>(
                    calls == 1 ? SystemKeyboardLaunchResult.Started() : SystemKeyboardLaunchResult.AlreadyRunning());
            });
            var service = new SystemKeyboardService(launcher);
            var first = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.Started, first.Outcome, "第一次启动");
            var second = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.AlreadyRunning, second.Outcome, "第二次发现已在运行");
            Eq(2, calls, "完成后每次都重新询问启动器");
            True(second.IsSuccess, "已有 osk 算成功结果，由界面给出调出说明");
            False(service.IsLaunching, "结束后不在途");
        });

        await Run("OSK 已在运行时返回 AlreadyRunning，不假装启动也不重复启动", async () =>
        {
            var launcher = new DelegateLauncher(() => Task.FromResult<SystemKeyboardLaunchResult?>(SystemKeyboardLaunchResult.AlreadyRunning()));
            var service = new SystemKeyboardService(launcher);
            var result = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.AlreadyRunning, result.Outcome);
            Eq(1, launcher.Calls, "只询问一次启动器");
        });

        await Run("OSK 启动失败返回 Failed 并保留原因，随后可重试成功", async () =>
        {
            int calls = 0;
            var launcher = new DelegateLauncher(() =>
            {
                calls++;
                return Task.FromResult<SystemKeyboardLaunchResult?>(calls == 1
                    ? SystemKeyboardLaunchResult.Failed("系统策略禁用")
                    : SystemKeyboardLaunchResult.Started());
            });
            var service = new SystemKeyboardService(launcher);
            var failed = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.Failed, failed.Outcome);
            False(failed.IsSuccess, "失败不算成功");
            Contains(failed.Detail ?? "", "系统策略禁用", "失败原因");
            False(service.IsLaunching, "失败后清除在途标记");
            var retried = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.Started, retried.Outcome, "重试成功");
            Eq(2, calls, "失败后再次点击应真正重试");
        });

        await Run("OSK 启动器抛异常转为可重试的 Failed，不向上抛出", async () =>
        {
            int calls = 0;
            var launcher = new DelegateLauncher(() =>
            {
                calls++;
                if (calls == 1) throw new InvalidOperationException("模拟启动异常");
                return Task.FromResult<SystemKeyboardLaunchResult?>(SystemKeyboardLaunchResult.Started());
            });
            var service = new SystemKeyboardService(launcher);
            var failed = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.Failed, failed.Outcome);
            Contains(failed.Detail ?? "", "模拟启动异常", "异常原因");
            False(service.IsLaunching, "异常后清除在途标记");
            var retried = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.Started, retried.Outcome, "异常后仍可重试成功");
            Eq(2, calls);
        });

        await Run("OSK 启动器返回 null 视为失败且不泄漏在途状态", async () =>
        {
            int calls = 0;
            var launcher = new DelegateLauncher(() =>
            {
                calls++;
                return Task.FromResult<SystemKeyboardLaunchResult?>(calls == 1 ? null : SystemKeyboardLaunchResult.Started());
            });
            var service = new SystemKeyboardService(launcher);
            var failed = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.Failed, failed.Outcome);
            False(string.IsNullOrWhiteSpace(failed.Detail), "应带上失败说明");
            False(service.IsLaunching, "返回空结果后应清除在途标记");
            var retried = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.Started, retried.Outcome);
        });

        await Run("OSK 在途异常/失败期间并发点击仍共享同一结果", async () =>
        {
            var gate = new TaskCompletionSource<SystemKeyboardLaunchResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var launcher = new DelegateLauncher(() => gate.Task);
            var service = new SystemKeyboardService(launcher);
            var first = service.OpenAsync();
            var second = service.OpenAsync();
            gate.SetException(new InvalidOperationException("后台失败"));
            var results = await Task.WhenAll(first, second);
            Eq(1, launcher.Calls, "在途期间第二次点击不重复调用");
            True(results.All(r => r.Outcome == SystemKeyboardLaunchOutcome.Failed), "两个调用者都收到 Failed");
            True(results.All(r => (r.Detail ?? "").Contains("后台失败")), "包含失败原因");
            False(service.IsLaunching, "完成后可重新开始");
            var future = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.Failed, future.Outcome, "后续新请求仍可用（此假启动器仍返回同一个已失败任务）");
        });

        await Run("OSK 判定：当前会话且来自系统目录并有可见窗口才算可用", () =>
        {
            var snapshot = OskSnapshot();
            True(OskProcessRules.IsUsableCurrentSessionOsk(snapshot, 1, SystemOskPath), "标准当前会话 OSK");
            True(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(imagePath: "c:\\WINDOWS\\system32\\OSK.EXE"), 1, SystemOskPath), "路径大小写不敏感");
            True(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(imagePath: @"C:\Windows\System32\.\osk.exe"), 1, SystemOskPath), "路径规范化后匹配");
            True(OskProcessRules.HasUsableOsk(new[] { snapshot }, 1, SystemOskPath), "列表中存在可用 OSK");
        });

        await Run("OSK 判定：其他会话的同名 osk 进程不当作已在运行", () =>
        {
            var otherSession = OskSnapshot(processId: 101, sessionId: 2);
            False(OskProcessRules.IsUsableCurrentSessionOsk(otherSession, 1, SystemOskPath), "跨会话同名进程");
            False(OskProcessRules.HasUsableOsk(new[] { otherSession }, 1, SystemOskPath), "仅有跨会话进程时不应认为已在运行");
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(sessionId: 0), 1, SystemOskPath), "会话 0 不是当前会话 1");
            True(OskProcessRules.HasUsableOsk(new[] { otherSession, OskSnapshot(processId: 102, sessionId: 1) }, 1, SystemOskPath), "跳过跨会话后仍能识别当前会话的有效 OSK");
        });

        await Run("OSK 判定：不同路径或不同文件名的同名进程被跳过", () =>
        {
            foreach (var path in new[] { @"C:\Temp\osk.exe", @"D:\Windows\System32\osk.exe", @"C:\Windows\System32\osk.exe.bak", @"C:\Windows\System32\other.exe", @"C:\Windows\System32\..\Temp\osk.exe" })
            {
                False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(imagePath: path), 1, SystemOskPath), "路径不符：" + path);
            }
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(), 1, @"C:\Windows\System32\other.exe"), "期望路径不是系统 osk.exe");
            True(OskProcessRules.HasUsableOsk(new[] { OskSnapshot(imagePath: @"C:\Temp\osk.exe"), OskSnapshot(processId: 103, imagePath: @"C:\Windows\System32\osk.exe") }, 1, SystemOskPath), "跳过路径不符进程后仍能识别真正的系统 OSK");
        });

        await Run("OSK 判定：退出状态查询失败（无权/不可用）或已退出都跳过", () =>
        {
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(isAlive: null), 1, SystemOskPath), "退出状态不可用");
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(isAlive: false), 1, SystemOskPath), "已退出");
            False(OskProcessRules.HasUsableOsk(new[] { OskSnapshot(isAlive: null), OskSnapshot(processId: 104, isAlive: false) }, 1, SystemOskPath), "全部未知或已退出时不再把进程当作运行中");
            True(OskProcessRules.HasUsableOsk(new[] { OskSnapshot(isAlive: null), OskSnapshot(processId: 105, isAlive: false), OskSnapshot(processId: 106, isAlive: true) }, 1, SystemOskPath), "跳过未知/已退出后识别确实存活且可用的 OSK");
        });

        await Run("OSK 判定：会话或映像路径查询失败/无权（null、空白、非法）跳过", () =>
        {
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(sessionId: null), 1, SystemOskPath), "会话查询失败");
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(imagePath: null), 1, SystemOskPath), "映像路径无权读取");
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(imagePath: "   "), 1, SystemOskPath), "映像路径为空白");
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(imagePath: "C:\\Windows\\System32\\osk.exe\0"), 1, SystemOskPath), "映像路径非法");
            False(OskProcessRules.HasUsableOsk(new[] { OskSnapshot(sessionId: null), OskSnapshot(processId: 107, imagePath: null) }, 1, SystemOskPath), "查询失败的进程不得冒充已在运行");
        });

        await Run("OSK 判定：无主窗口句柄或窗口不可见都跳过", () =>
        {
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(mainWindowHandle: 0, visible: true), 1, SystemOskPath), "句柄为 0");
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(visible: false), 1, SystemOskPath), "窗口不可见/隐藏");
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(mainWindowHandle: 0, visible: false), 1, SystemOskPath), "无窗口且不可见");
            True(OskProcessRules.HasUsableOsk(new[] { OskSnapshot(visible: false), OskSnapshot(processId: 108, mainWindowHandle: 0), OskSnapshot(processId: 109) }, 1, SystemOskPath), "跳过不可用窗口后识别真正可见的 OSK");
        });

        await Run("OSK 判定：当前会话或系统 OSK 路径未知时不认定已在运行", () =>
        {
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(), null, SystemOskPath), "当前会话未知");
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(), -1, SystemOskPath), "当前会话非法");
            False(OskProcessRules.HasUsableOsk(new[] { OskSnapshot() }, null, SystemOskPath), "会话未知时列表也不认定");
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(), 1, null), "系统 OSK 路径未知");
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(), 1, "   "), "系统 OSK 路径空白");
            False(OskProcessRules.IsUsableCurrentSessionOsk(OskSnapshot(), 1, @"C:\Windows\System32\notepad.exe"), "期望路径不是 osk.exe");
        });

        await Run("OSK 判定：空引用/空列表返回未在运行，多种不满足条件的同名进程不会被误认", () =>
        {
            False(OskProcessRules.IsUsableCurrentSessionOsk(null, 1, SystemOskPath), "空快照");
            False(OskProcessRules.HasUsableOsk(null, 1, SystemOskPath), "空列表引用");
            False(OskProcessRules.HasUsableOsk(Array.Empty<OskProcessSnapshot>(), 1, SystemOskPath), "空列表");
            var decoys = new[]
            {
                OskSnapshot(processId: 201, sessionId: 2),
                OskSnapshot(processId: 202, imagePath: @"C:\Temp\osk.exe"),
                OskSnapshot(processId: 203, isAlive: null),
                OskSnapshot(processId: 204, sessionId: null),
                OskSnapshot(processId: 205, imagePath: null),
                OskSnapshot(processId: 206, visible: false),
                OskSnapshot(processId: 207, mainWindowHandle: 0),
                OskSnapshot(processId: 208, isAlive: false),
            };
            False(OskProcessRules.HasUsableOsk(decoys, 1, SystemOskPath), "跨会话/路径不符/查询失败/退出/不可见混合列表不应误判");
            True(OskProcessRules.HasUsableOsk(decoys.Append(OskSnapshot(processId: 209)).ToArray(), 1, SystemOskPath), "列表中真正有效的 OSK 仍被认可");
        });

        await Run("焦点回调版本闸门：新请求会取代旧回调令牌", () =>
        {
            var gate = new FocusRequestGate();
            long first = gate.Issue();
            True(gate.IsCurrent(first), "刚签发的令牌有效");
            long second = gate.Issue();
            False(gate.IsCurrent(first), "被新请求取代的旧令牌失效");
            True(gate.IsCurrent(second), "最新令牌有效");
        });

        await Run("焦点回调版本闸门：取消/卸载后旧令牌失效，新请求可重新生效", () =>
        {
            var gate = new FocusRequestGate();
            False(gate.IsCurrent(0), "零令牌永远无效");
            long token = gate.Issue();
            gate.Invalidate();
            False(gate.IsCurrent(token), "取消后旧令牌失效");
            long next = gate.Issue();
            True(token != next, "新请求使用新令牌");
            True(gate.IsCurrent(next), "重新签发后新令牌有效");
        });

        await Run("OSK 已请求但未确认：StartRequested 透传并允许后续重试", async () =>
        {
            int calls = 0;
            var launcher = new DelegateLauncher(() =>
            {
                calls++;
                return Task.FromResult<SystemKeyboardLaunchResult?>(calls == 1
                    ? SystemKeyboardLaunchResult.StartRequested()
                    : SystemKeyboardLaunchResult.Started());
            });
            var service = new SystemKeyboardService(launcher);
            var first = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.StartRequested, first.Outcome, "未确认结果单独返回，不伪装 Started");
            True(first.IsSuccess, "已请求启动不是启动失败");
            False(service.IsLaunching, "未确认结果返回后清除在途标记");
            var retried = await service.OpenAsync();
            Eq(SystemKeyboardLaunchOutcome.Started, retried.Outcome, "后续点击可再次核实/启动并得到已确认结果");
            Eq(2, calls, "未确认不是单飞永久锁");
        });

        await Run("自动恢复票据：捕获后没有新交互时允许恢复", () =>
        {
            var guard = new FocusRestoreGuard();
            var ticket = guard.Capture();
            True(guard.CanAutoRestore(ticket), "无新交互/失活时票据有效");
        });

        await Run("自动恢复票据：等待期间新用户交互（如轻点另一维词字段）后旧票据失效", () =>
        {
            var guard = new FocusRestoreGuard();
            var beforeClick = guard.Capture();
            // 点击按钮本身的输入发生在捕获之前：捕获后再记录才代表等待期间的新交互。
            var duringWait = guard.Capture();
            True(guard.CanAutoRestore(duringWait), "等待开始时票据有效");
            guard.RecordUserInteraction();
            False(guard.CanAutoRestore(duringWait), "等待期间出现新交互后旧票据失效，不得自动恢复旧目标");
            False(guard.CanAutoRestore(beforeClick), "更早的票据同样失效");
            var nextAction = guard.Capture();
            True(guard.CanAutoRestore(nextAction), "重新捕获只对下一次操作生效");
            guard.RecordUserInteraction();
            guard.RecordUserInteraction();
            False(guard.CanAutoRestore(nextAction), "多次新交互后该票据仍失效");
        });

        await Run("自动恢复票据：窗口失活/切前台后旧票据失效且重新捕获前不会复活", () =>
        {
            var guard = new FocusRestoreGuard();
            var ticket = guard.Capture();
            guard.RecordWindowDeactivated();
            False(guard.CanAutoRestore(ticket), "窗口失活后旧票据失效");
            guard.RecordUserInteraction();
            False(guard.CanAutoRestore(ticket), "后续交互不会让旧票据复活");
            var fresh = guard.Capture();
            True(guard.CanAutoRestore(fresh), "新的捕获在无后续交互时有效");
            guard.RecordWindowDeactivated();
            False(guard.CanAutoRestore(fresh), "再次失活使新票据失效");
        });
    }
}
