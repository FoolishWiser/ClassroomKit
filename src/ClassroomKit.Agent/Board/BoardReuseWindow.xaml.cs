using System.Windows;
using System.Windows.Threading;
using ClassroomKit.Core.Board;

namespace ClassroomKit.Agent.Board;

/// <summary>
/// 下一节同科目时弹出的独立置顶小窗。它不是主窗口的遮罩：主窗口可能最小化在托盘，
/// 这个提示仍然要能出现在 ClassInX 上面。
/// </summary>
public partial class BoardReuseWindow : Window
{
    private readonly BoardReuseTarget _target;
    private readonly Func<BoardReuseTarget, bool> _onReuse;
    private readonly Action<BoardReuseTarget> _onSnooze;
    private readonly Action<BoardReuseTarget> _onDismiss;
    private readonly Action<BoardReuseTarget>? _onAutoSnooze;
    private readonly bool _preview;

    public BoardReuseWindow(BoardReuseTarget target, Func<BoardReuseTarget, bool> onReuse,
        Action<BoardReuseTarget> onSnooze, Action<BoardReuseTarget> onDismiss,
        Action<BoardReuseTarget>? onAutoSnooze = null, bool boardOpen = false, bool preview = false)
    {
        _target = target;
        _onReuse = onReuse;
        _onSnooze = onSnooze;
        _onDismiss = onDismiss;
        _onAutoSnooze = onAutoSnooze;
        _preview = preview;
        InitializeComponent();
        if (preview) Title = "续用板书（预览）";
        MessageText.Text = boardOpen
            ? target.Text + "\n\n续用会替换当前正在写的板书。"
            : target.Text;
        if (boardOpen) ReuseButton.Content = "续用（替换当前）";

        // 不关就一直置顶会挡着上课；60 秒没动作按「稍后」处理，让老师还能再等到提示。
        // 以前只 Close，store 里已经记了「已提示」，老师不点就永远不再出现（报告 26）。
        var autoClose = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        autoClose.Tick += (_, _) =>
        {
            autoClose.Stop();
            if (!_preview)
            {
                if (_onAutoSnooze is not null) _onAutoSnooze(_target);
                else _onSnooze(_target);
            }
            Close();
        };
        Closed += (_, _) => autoClose.Stop();
        autoClose.Start();
    }

    private void OnReuse(object sender, RoutedEventArgs e)
    {
        // 预览只看样子：不打开文件、不改“已提示/稍后”状态（报告 64）。
        if (_preview) { Close(); return; }
        if (_onReuse(_target))
        {
            Close();
            return;
        }

        var file = _target.Record.PrimaryFile;
        MessageText.Text = string.IsNullOrWhiteSpace(file)
            ? "找不到这份板书文件，可能已经被移走或删除。请到「板书」页查看保存历史。"
            : $"打开失败：{file}\n请确认 ClassInX 仍能打开 .edb，或到「板书」页手动打开。";
        ReuseButton.IsEnabled = false;
    }

    private void OnSnooze(object sender, RoutedEventArgs e)
    {
        if (!_preview) _onSnooze(_target);
        Close();
    }

    private void OnDismiss(object sender, RoutedEventArgs e)
    {
        if (!_preview) _onDismiss(_target);
        Close();
    }
}