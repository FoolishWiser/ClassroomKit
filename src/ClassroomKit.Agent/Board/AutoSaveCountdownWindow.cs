using System.Drawing.Drawing2D;
using ClassroomKit.Core.Lesson;
using Microsoft.Win32;

namespace ClassroomKit.Agent.Board;

/// <summary>
/// 课后自动保存倒计时自绘置顶小窗（Agent 进程自有，不依赖 ClassIsland 通知或主窗口）。
/// 非模态、无按钮、不激活、不抢键盘焦点；只显示状态机给的标题/剩余秒/进度。
/// </summary>
internal sealed class AutoSaveCountdownWindow : Form
{
    private const int BaseWidth = 360;
    private const int BaseHeight = 108;
    private const int WmMouseActivate = 0x0021;
    private AutoSaveOverlayModel _model = AutoSaveOverlayModel.Hidden;
    private Palette _palette = Palette.Resolve();
    private float _scale = 1f;
    private Font? _titleFont;
    private Font? _numberFont;
    private Font? _unitFont;
    private Font? _hintFont;
    private Font? _footerFont;

    public AutoSaveCountdownWindow()
    {
        Text = "ClassroomKit 自动保存倒计时";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = false;
        BackColor = _palette.Back;
        DoubleBuffered = true;
        TabStop = false;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT：不抢焦点、不占任务栏、不拦截点击
            cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmMouseActivate) { m.Result = (IntPtr)3; return; } // MA_NOACTIVATE：点击也不激活
        base.WndProc(ref m);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _palette = Palette.Resolve();
        BackColor = _palette.Back;
        _scale = Math.Clamp(DeviceDpi / 96f, 0.75f, 3f);
        DisposeFonts();
        _titleFont = new Font("Microsoft YaHei UI", S(15f), FontStyle.Bold, GraphicsUnit.Pixel);
        _numberFont = new Font("Microsoft YaHei UI", S(26f), FontStyle.Bold, GraphicsUnit.Pixel);
        _unitFont = new Font("Microsoft YaHei UI", S(11f), FontStyle.Regular, GraphicsUnit.Pixel);
        _hintFont = new Font("Microsoft YaHei UI", S(11.5f), FontStyle.Regular, GraphicsUnit.Pixel);
        _footerFont = new Font("Microsoft YaHei UI", S(10f), FontStyle.Regular, GraphicsUnit.Pixel);
        ClientSize = new Size((int)S(BaseWidth), (int)S(BaseHeight));
        try
        {
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            var margin = (int)S(20f);
            Location = new Point(Math.Max(area.Left, area.Right - Width - margin), Math.Max(area.Top, area.Bottom - Height - margin));
        }
        catch { /* 无交互桌面时留给外层捕获 */ }
        UpdateRegion();
    }

    private float S(float value) => value * _scale;

    public void ApplyModel(AutoSaveOverlayModel model)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<AutoSaveOverlayModel>(ApplyModel), model); } catch { }
            return;
        }
        if (Equals(_model, model)) return;
        _model = model;
        if (!IsHandleCreated) return;
        try
        {
            var next = Palette.Resolve();
            if (next != _palette) { _palette = next; BackColor = next.Back; UpdateRegion(); }
            Invalidate();
        }
        catch { /* 主题/重绘失败不影响倒计时显示 */ }
    }

    private void UpdateRegion()
    {
        if (!IsHandleCreated || Width <= 0 || Height <= 0) return;
        try
        {
            using var path = RoundedPath(new RectangleF(0, 0, Width, Height), S(14f));
            var old = Region;
            Region = new Region(path);
            old?.Dispose();
        }
        catch { }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var model = _model;
        if (!model.Visible) return;
        try
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var w = ClientSize.Width;
            var h = ClientSize.Height;
            using (var card = RoundedPath(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), S(14f)))
            {
                using var bg = new SolidBrush(_palette.Back);
                using var border = new Pen(_palette.Border, Math.Max(1f, S(1f)));
                g.FillPath(bg, card);
                g.DrawPath(border, card);
            }

            var pad = S(18f);
            using (var accent = RoundedPath(new RectangleF(pad, S(20f), S(4f), S(24f)), S(2f)))
            {
                using var accentBrush = new SolidBrush(model.IsPreview ? _palette.Warn : _palette.Accent);
                g.FillPath(accentBrush, accent);
            }

            var numberFont = _numberFont ?? Font;
            var unitFont = _unitFont ?? Font;
            var numText = model.RemainingSeconds.ToString();
            var unitText = " 秒";
            var unitWidth = TextRenderer.MeasureText(g, unitText, unitFont).Width;
            var numWidth = TextRenderer.MeasureText(g, numText, numberFont).Width;
            var right = w - pad;
            var numRect = new Rectangle((int)(right - unitWidth - numWidth), (int)S(6f), numWidth, (int)S(38f));
            TextRenderer.DrawText(g, numText, numberFont, numRect, _palette.Accent, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            var unitRect = new Rectangle((int)(right - unitWidth), (int)S(24f), unitWidth, (int)S(18f));
            TextRenderer.DrawText(g, unitText, unitFont, unitRect, _palette.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            var titleLeft = (int)(pad + S(14f));
            var titleRect = new Rectangle(titleLeft, (int)S(17f), Math.Max(10, numRect.Left - titleLeft - (int)S(8f)), (int)S(30f));
            TextRenderer.DrawText(g, model.Title, _titleFont ?? Font, titleRect, _palette.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            var trackRect = new RectangleF(pad + S(14f), S(54f), w - pad * 2 - S(14f), S(6f));
            using var trackPath = RoundedPath(trackRect, S(3f));
            using (var trackBrush = new SolidBrush(_palette.Track)) g.FillPath(trackBrush, trackPath);
            var progress = (float)Math.Clamp(model.Progress, 0d, 1d);
            if (progress > 0.001f)
            {
                var fillWidth = Math.Min(trackRect.Width, Math.Max(S(6f), trackRect.Width * progress));
                g.SetClip(trackPath);
                using var fillPath = RoundedPath(new RectangleF(trackRect.X, trackRect.Y, fillWidth, trackRect.Height), S(3f));
                using var fillBrush = new SolidBrush(model.IsPreview ? _palette.Warn : _palette.Accent);
                g.FillPath(fillBrush, fillPath);
                g.ResetClip();
            }

            var textLeft = (int)(pad + S(14f));
            var textWidth = Math.Max(20, w - textLeft - (int)pad);
            var hintRect = new Rectangle(textLeft, (int)S(65f), textWidth, (int)S(20f));
            TextRenderer.DrawText(g, model.Hint, _hintFont ?? Font, hintRect, _palette.Secondary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            var footer = model.IsPreview ? "ClassroomKit · 预览演示，不会保存或抢占输入焦点" : "ClassroomKit · 仅作提醒；键鼠操作会自动顺延倒计时";
            var footerRect = new Rectangle(textLeft, (int)S(86f), textWidth, (int)S(16f));
            TextRenderer.DrawText(g, footer, _footerFont ?? Font, footerRect, _palette.Faint, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
        catch
        {
            // 绘制失败不能把异常抛进消息循环
        }
    }

    private static GraphicsPath RoundedPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Max(0f, radius * 2f);
        if (d <= 0.1f || rect.Width <= d || rect.Height <= d) { path.AddRectangle(rect); return path; }
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private void DisposeFonts()
    {
        _titleFont?.Dispose(); _titleFont = null;
        _numberFont?.Dispose(); _numberFont = null;
        _unitFont?.Dispose(); _unitFont = null;
        _hintFont?.Dispose(); _hintFont = null;
        _footerFont?.Dispose(); _footerFont = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeFonts();
        base.Dispose(disposing);
    }

    private sealed record Palette(Color Back, Color Border, Color Track, Color Accent, Color Text, Color Secondary, Color Muted, Color Faint, Color Warn)
    {
        public static Palette Resolve()
        {
            var light = false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                light = key?.GetValue("AppsUseLightTheme") is int value && value == 1;
            }
            catch { }
            return light
                ? new Palette(Color.FromArgb(250, 250, 252), Color.FromArgb(226, 229, 235), Color.FromArgb(232, 235, 241),
                    Color.FromArgb(37, 99, 235), Color.FromArgb(24, 26, 32), Color.FromArgb(96, 102, 112), Color.FromArgb(140, 146, 156),
                    Color.FromArgb(160, 166, 176), Color.FromArgb(180, 120, 10))
                : new Palette(Color.FromArgb(26, 28, 33), Color.FromArgb(56, 60, 68), Color.FromArgb(44, 48, 56),
                    Color.FromArgb(96, 165, 250), Color.FromArgb(233, 236, 240), Color.FromArgb(180, 186, 196), Color.FromArgb(160, 166, 176),
                    Color.FromArgb(120, 126, 136), Color.FromArgb(245, 180, 60));
        }
    }
}
