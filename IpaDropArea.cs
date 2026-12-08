using System.Drawing.Drawing2D;

namespace IpaReleaseDesk;

internal sealed class IpaDropArea : Panel
{
    private static readonly Color IdleFill = Color.FromArgb(245, 249, 255);
    private static readonly Color HoverFill = Color.FromArgb(231, 241, 255);
    private static readonly Color Border = Color.FromArgb(151, 175, 208);
    private static readonly Color Accent = Color.FromArgb(29, 92, 187);
    private static readonly Color Muted = Color.FromArgb(83, 97, 118);
    private static readonly Color Ink = Color.FromArgb(24, 33, 48);
    private static readonly Color ErrorInk = Color.FromArgb(152, 57, 21);
    private readonly Font _titleFont = new("Microsoft YaHei UI", 11F, FontStyle.Bold);
    private readonly Label _title = TextLine();
    private readonly Label _hint = TextLine();
    private string _path = "";
    private string? _selectionError;
    private bool _hover;

    internal event Func<string, Task>? PathDropped;

    internal IpaDropArea()
    {
        Dock = DockStyle.Fill;
        Margin = new Padding(0, 0, 16, 0);
        Padding = new Padding(14, 12, 14, 12);
        AccessibleName = "IPA 文件拖放区";
        AccessibleDescription = "将一个 IPA 文件拖放到卡片上，或使用选择 IPA 按钮。";
        DoubleBuffered = true;
        BackColor = SystemInformation.HighContrast ? SystemColors.Window : IdleFill;
        _title.Font = _titleFont;
        UpdateDisplay();
    }

    internal void AttachControls(TextBox path, Button browse, Button copy)
    {
        var content = new TableLayoutPanel { ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill, Margin = Padding.Empty };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));

        var intro = new TableLayoutPanel { ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill, Margin = Padding.Empty };
        intro.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        intro.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        intro.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        intro.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        intro.Controls.Add(new PackageGlyph { Dock = DockStyle.Fill, Margin = Padding.Empty, TabStop = false }, 0, 0);
        intro.Controls.Add(_title, 0, 1);
        intro.Controls.Add(_hint, 0, 2);
        content.Controls.Add(intro, 0, 0);
        content.Controls.Add(path, 0, 1);

        var buttons = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        buttons.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        foreach (var button in new[] { browse, copy })
        {
            button.Dock = DockStyle.Fill;
            button.AutoSize = false;
            button.MinimumSize = Size.Empty;
            button.Margin = button == browse ? new Padding(0, 2, 4, 2) : new Padding(4, 2, 0, 2);
            button.FlatAppearance.BorderColor = SystemInformation.HighContrast ? SystemColors.WindowText : Border;
        }
        buttons.Controls.Add(browse, 0, 0);
        buttons.Controls.Add(copy, 1, 0);
        content.Controls.Add(buttons, 0, 2);
        Controls.Add(content);
        EnableDropOnTree(this);
    }

    internal void ShowPath(string path)
    {
        _path = path;
        _selectionError = null;
        UpdateDisplay();
    }

    internal void ShowSelectionError()
    {
        _selectionError = "未能读取所选文件，请查看操作日志。";
        UpdateDisplay();
    }

    internal static bool IsIpaPath(string? path) => !string.IsNullOrWhiteSpace(path) &&
        Path.GetExtension(path).Equals(".ipa", StringComparison.OrdinalIgnoreCase);

    internal static string? GetDroppedPath(IDataObject? data)
    {
        if (data?.GetData(DataFormats.FileDrop, autoConvert: false) is not string[] { Length: 1 } paths || !IsIpaPath(paths[0]))
            return null;
        return paths[0];
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (Width < 6 || Height < 6) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var scale = DeviceDpi / 96f;
        var radius = 9 * scale;
        var bounds = new RectangleF(1.5f * scale, 1.5f * scale, Width - 3 * scale, Height - 3 * scale);
        var corner = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (corner <= 0) return;
        using var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, corner, corner, 180, 90);
        path.AddArc(bounds.Right - corner, bounds.Top, corner, corner, 270, 90);
        path.AddArc(bounds.Right - corner, bounds.Bottom - corner, corner, corner, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - corner, corner, corner, 90, 90);
        path.CloseFigure();
        var color = SystemInformation.HighContrast ? SystemColors.WindowText : _hover ? Accent : Border;
        using var pen = new Pen(color, (_hover ? 2 : 1) * scale) { DashStyle = _hover ? DashStyle.Solid : DashStyle.Dash };
        e.Graphics.DrawPath(pen, path);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        if (!Enabled) SetHover(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _titleFont.Dispose();
        base.Dispose(disposing);
    }

    private void EnableDropOnTree(Control control)
    {
        control.AllowDrop = true;
        control.DragEnter += UpdateDrag;
        control.DragOver += UpdateDrag;
        control.DragLeave += (_, _) => SetHover(false);
        control.DragDrop += async (_, e) =>
        {
            SetHover(false);
            var file = Enabled && e.AllowedEffect.HasFlag(DragDropEffects.Copy) ? GetDroppedPath(e.Data) : null;
            e.Effect = file is null ? DragDropEffects.None : DragDropEffects.Copy;
            if (file is not null && PathDropped is { } drop) await drop(file);
        };
        foreach (Control child in control.Controls) EnableDropOnTree(child);
    }

    private void UpdateDrag(object? sender, DragEventArgs e)
    {
        var accepted = Enabled && e.AllowedEffect.HasFlag(DragDropEffects.Copy) && GetDroppedPath(e.Data) is not null;
        e.Effect = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        SetHover(accepted);
    }

    private void SetHover(bool value)
    {
        if (_hover == value) return;
        _hover = value;
        BackColor = SystemInformation.HighContrast ? SystemColors.Window : value ? HoverFill : IdleFill;
        UpdateDisplay();
        Invalidate();
    }

    private void UpdateDisplay()
    {
        _title.Text = _hover ? "松开鼠标，读取 IPA" : "将 IPA 文件拖到这里";
        _title.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : _hover ? Accent : Ink;
        _hint.Text = _hover ? "读取后，点击「上传 IPA」开始上传" : _selectionError ??
            (_path.Length == 0 ? "一次选择一个 .ipa 文件" : $"当前文件：{Path.GetFileName(_path)}");
        _hint.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : !_hover && _selectionError is not null ? ErrorInk : Muted;
    }

    private static Label TextLine() => new()
    {
        Dock = DockStyle.Fill, Margin = Padding.Empty, TextAlign = ContentAlignment.MiddleCenter, AutoEllipsis = true
    };

    private sealed class PackageGlyph : Control
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var s = DeviceDpi / 96f;
            if (Width < 30 * s || Height < 34 * s) return;
            var x = Width / 2f;
            var y = Height / 2f;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var fill = new SolidBrush(SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(227, 238, 255));
            e.Graphics.FillEllipse(fill, x - 22 * s, y - 22 * s, 44 * s, 44 * s);
            using var pen = new Pen(SystemInformation.HighContrast ? SystemColors.WindowText : Accent, 1.8f * s)
            {
                StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
            };
            e.Graphics.DrawLines(pen, [new PointF(x - 9 * s, y + 3 * s), new PointF(x - 9 * s, y + 8 * s),
                new PointF(x + 9 * s, y + 8 * s), new PointF(x + 9 * s, y + 3 * s)]);
            e.Graphics.DrawLine(pen, x, y - 8 * s, x, y + 3 * s);
            e.Graphics.DrawLines(pen, [new PointF(x - 4 * s, y - 1 * s), new PointF(x, y + 3 * s), new PointF(x + 4 * s, y - 1 * s)]);
        }
    }
}
