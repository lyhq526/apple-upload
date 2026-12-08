using System.Drawing.Drawing2D;
using System.Globalization;

namespace IpaReleaseDesk;

internal sealed class CatalogSidebar : UserControl
{
    private static readonly Color Ink = Color.FromArgb(30, 41, 57);
    private static readonly Color Muted = Color.FromArgb(89, 103, 122);
    private static readonly Color Border = Color.FromArgb(226, 232, 239);
    private static readonly Color Selection = Color.FromArgb(231, 242, 255);
    private static readonly Color SelectionInk = Color.FromArgb(22, 83, 158);
    private static readonly Color SelectionBar = Color.FromArgb(38, 115, 212);
    private static readonly Color SearchFill = Color.FromArgb(247, 249, 252);
    private static readonly Color[] BadgeFills =
    [
        Color.FromArgb(227, 239, 252), Color.FromArgb(224, 244, 240), Color.FromArgb(246, 235, 222),
        Color.FromArgb(236, 232, 250), Color.FromArgb(233, 242, 224)
    ];
    private static readonly Color[] BadgeInks =
    [
        Color.FromArgb(42, 92, 151), Color.FromArgb(23, 110, 97), Color.FromArgb(136, 76, 35),
        Color.FromArgb(90, 66, 152), Color.FromArgb(57, 104, 46)
    ];
    private const TextFormatFlags DrawText = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

    private readonly Font _titleFont = new("Microsoft YaHei UI", 11f, FontStyle.Bold);
    private readonly Font _rowNameFont = new("Microsoft YaHei UI", 9f, FontStyle.Bold);
    private readonly Font _secondaryFont = new("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
    private readonly Font _bodyFont = new("Microsoft YaHei UI", 9f, FontStyle.Regular);
    private readonly Font _symbolFont = new("Segoe UI Symbol", 12f, FontStyle.Regular);
    private readonly ToolTip _tips = new();
    private readonly Label _count = new();
    private readonly Button _refresh = new();
    private readonly ListBox _list = new();
    private readonly Label _empty = new();
    private readonly SearchField _search = new();
    private Row[] _apps = [];
    private string? _selectedId;
    private string _emptyMessage = "没有可显示的应用";
    private bool _loading;
    private bool _updating;
    private int _hoveredRow = ListBox.NoMatches;

    public event EventHandler? RefreshRequested;
    public event Action<CatalogApp>? AppSelected;
    public string? SelectedAppId => _selectedId;

    public CatalogSidebar()
    {
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(285, 440);
        BackColor = SystemInformation.HighContrast ? SystemColors.Window : Color.White;
        AccessibleName = "应用侧栏";
        Padding = new Padding(15, 16, 12, 12);
        TabStop = false;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 61f));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var heading = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 34f));
        heading.Controls.Add(new Label
        {
            Text = "应用", Font = _titleFont, ForeColor = TextInk,
            AutoSize = true, Anchor = AnchorStyles.Left, Margin = Padding.Empty
        }, 0, 0);

        _count.Font = _secondaryFont;
        _count.ForeColor = TextMuted;
        _count.TextAlign = ContentAlignment.MiddleLeft;
        _count.Dock = DockStyle.Fill;
        _count.AutoEllipsis = true;
        _count.Margin = new Padding(8, 0, 0, 0);
        _count.AccessibleName = "应用数量";
        heading.Controls.Add(_count, 1, 0);

        _refresh.Text = "\u27f3";
        _refresh.Font = _symbolFont;
        _refresh.ForeColor = TextMuted;
        _refresh.BackColor = BackColor;
        _refresh.FlatStyle = FlatStyle.Flat;
        _refresh.FlatAppearance.BorderSize = 0;
        _refresh.FlatAppearance.MouseOverBackColor = SystemInformation.HighContrast ? SystemColors.ControlLight : SearchFill;
        _refresh.FlatAppearance.MouseDownBackColor = SystemInformation.HighContrast ? SystemColors.Control : Selection;
        _refresh.Margin = Padding.Empty;
        _refresh.Padding = Padding.Empty;
        _refresh.Dock = DockStyle.Fill;
        _refresh.AccessibleName = "刷新应用列表";
        _refresh.Click += (_, _) => RefreshRequested?.Invoke(this, EventArgs.Empty);
        _tips.SetToolTip(_refresh, "刷新应用列表");
        heading.Controls.Add(_refresh, 2, 0);
        layout.Controls.Add(heading, 0, 0);

        var searchRow = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 9),
            ColumnCount = 1, RowCount = 2 };
        searchRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        searchRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 17f));
        searchRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        searchRow.Controls.Add(new Label
        {
            Text = "搜索应用", Font = _secondaryFont, ForeColor = TextMuted,
            Margin = new Padding(1, 0, 0, 0), Dock = DockStyle.Fill
        }, 0, 0);
        _search.Font = _bodyFont;
        _search.Margin = Padding.Empty;
        _search.Dock = DockStyle.Fill;
        _search.Field.TextChanged += (_, _) => { if (!_updating) RebuildList(); };
        _search.Field.KeyDown += SearchKeyDown;
        searchRow.Controls.Add(_search, 0, 1);
        layout.Controls.Add(searchRow, 0, 1);

        var body = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        _empty.Font = _bodyFont;
        _empty.ForeColor = TextMuted;
        _empty.BackColor = BackColor;
        _empty.Padding = new Padding(12, 28, 12, 0);
        _empty.Dock = DockStyle.Fill;
        _empty.TextAlign = ContentAlignment.TopCenter;
        _empty.UseMnemonic = false;

        _list.Dock = DockStyle.Fill;
        _list.BorderStyle = BorderStyle.None;
        _list.Font = _bodyFont;
        _list.BackColor = BackColor;
        _list.ForeColor = TextInk;
        _list.DrawMode = DrawMode.OwnerDrawFixed;
        _list.IntegralHeight = false;
        _list.ItemHeight = ScalePx(57);
        _list.AccessibleName = "应用列表";
        _list.DrawItem += DrawApp;
        _list.SelectedIndexChanged += SelectCurrent;
        _list.GotFocus += (_, _) => _list.Invalidate();
        _list.LostFocus += (_, _) => _list.Invalidate();
        _list.MouseMove += ShowRowTip;
        _list.MouseLeave += (_, _) => ClearRowTip();
        body.Controls.Add(_empty);
        body.Controls.Add(_list);
        layout.Controls.Add(body, 0, 2);

        heading.TabIndex = 0;
        searchRow.TabIndex = 1;
        body.TabIndex = 2;
        Controls.Add(layout);
        RebuildList();
    }

    public void SetApps(IReadOnlyList<CatalogApp> apps, string? preferredId = null)
    {
        _apps = apps.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(app => app.BundleId, StringComparer.OrdinalIgnoreCase).Select(app => new Row(app)).ToArray();
        var keep = preferredId ?? _selectedId;
        _selectedId = _apps.FirstOrDefault(row => row.App.Id == keep)?.App.Id ?? _apps.FirstOrDefault()?.App.Id;
        _emptyMessage = "该账号下没有应用";
        RebuildList();
    }

    public void SetLoading(bool loading)
    {
        _loading = loading;
        UpdateState();
    }

    public void SetMessage(string message)
    {
        _apps = [];
        _selectedId = null;
        _emptyMessage = message;
        _updating = true;
        try { _search.Field.Clear(); }
        finally { _updating = false; }
        RebuildList();
    }

    private void RebuildList()
    {
        var query = _search.Field.Text.Trim();
        var comparer = CultureInfo.CurrentCulture.CompareInfo;
        var visible = query.Length == 0 ? _apps : _apps.Where(row =>
            comparer.IndexOf(row.App.Name, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0 ||
            row.App.BundleId.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        _updating = true;
        ClearRowTip();
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            _list.Items.AddRange(visible);
            _list.SelectedIndex = Array.FindIndex(visible, row => row.App.Id == _selectedId);
        }
        finally
        {
            _list.EndUpdate();
            _updating = false;
        }
        UpdateState();
    }

    private void UpdateState()
    {
        var total = _apps.Length;
        var visible = _list.Items.Count;
        _count.Text = _loading ? "正在加载…" : total == 0 ? string.Empty :
            visible == total ? $"{total} 个" : $"{visible} / {total}";
        _refresh.Enabled = !_loading;
        _search.Enabled = !_loading && total != 0;
        _list.Enabled = !_loading;
        _list.Visible = visible != 0;
        _empty.Text = _loading ? "正在加载应用…" : total == 0 ? _emptyMessage : "没有匹配的应用";
        _empty.Visible = visible == 0;
    }

    private void SelectCurrent(object? sender, EventArgs e)
    {
        if (_updating || _loading || _list.SelectedItem is not Row row || _selectedId == row.App.Id)
            return;
        _selectedId = row.App.Id;
        AppSelected?.Invoke(row.App);
    }

    private void ShowRowTip(object? sender, MouseEventArgs e)
    {
        var index = _list.IndexFromPoint(e.Location);
        if (index == _hoveredRow)
            return;
        _hoveredRow = index;
        if (index == ListBox.NoMatches || _list.Items[index] is not Row row)
        {
            _tips.SetToolTip(_list, null);
            return;
        }

        var width = Math.Max(1, _list.ClientSize.Width - ScalePx(62));
        var clipped = TextRenderer.MeasureText(row.App.Name, _rowNameFont).Width > width ||
            TextRenderer.MeasureText(row.App.BundleId, _secondaryFont).Width > width;
        _tips.SetToolTip(_list, clipped ? $"{row.App.Name}\n{row.App.BundleId}" : null);
    }

    private void ClearRowTip()
    {
        if (_hoveredRow == ListBox.NoMatches)
            return;
        _hoveredRow = ListBox.NoMatches;
        _tips.SetToolTip(_list, null);
    }

    private void SearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape && _search.Field.TextLength > 0)
        {
            _search.Field.Clear();
            e.SuppressKeyPress = true;
        }
        else if (e.KeyCode is Keys.Enter or Keys.Down && _list.Items.Count != 0 && !_loading)
        {
            if (_list.SelectedIndex < 0)
                _list.SelectedIndex = 0;
            _list.Focus();
            e.SuppressKeyPress = true;
        }
    }

    private void DrawApp(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _list.Items.Count || _list.Items[e.Index] is not Row row)
            return;

        var g = e.Graphics;
        using (var clear = new SolidBrush(BackColor))
            g.FillRectangle(clear, e.Bounds);
        var highContrast = SystemInformation.HighContrast;
        var selected = (e.State & DrawItemState.Selected) != 0;
        var item = Rectangle.Inflate(e.Bounds, -ScalePx(1), -ScalePx(2));
        if (selected)
        {
            using var background = new SolidBrush(highContrast ? SystemColors.Highlight : Selection);
            FillRound(g, background, item, ScalePx(6));
            if (!highContrast)
            {
                using var stripe = new SolidBrush(SelectionBar);
                FillRound(g, stripe, new Rectangle(item.Left, item.Top + ScalePx(9), ScalePx(3), item.Height - ScalePx(18)), ScalePx(1));
            }
        }

        var badgeSize = ScalePx(33);
        var badge = new Rectangle(item.Left + ScalePx(10), item.Top + (item.Height - badgeSize) / 2, badgeSize, badgeSize);
        using (var badgeBrush = new SolidBrush(highContrast ? SystemColors.Control : BadgeFills[row.Palette]))
            FillRound(g, badgeBrush, badge, ScalePx(7));
        TextRenderer.DrawText(g, row.Initial, _rowNameFont, badge,
            highContrast ? SystemColors.ControlText : BadgeInks[row.Palette], DrawText | TextFormatFlags.HorizontalCenter);

        var left = badge.Right + ScalePx(10);
        var width = Math.Max(1, item.Right - left - ScalePx(7));
        var line = ScalePx(19);
        var top = item.Top + (item.Height - line - ScalePx(16)) / 2;
        var nameColor = highContrast && selected ? SystemColors.HighlightText : selected ? SelectionInk : TextInk;
        var descriptionColor = highContrast && selected ? SystemColors.HighlightText : TextMuted;
        TextRenderer.DrawText(g, row.App.Name, _rowNameFont, new Rectangle(left, top, width, line), nameColor, DrawText);
        TextRenderer.DrawText(g, row.App.BundleId, _secondaryFont,
            new Rectangle(left, top + line, width, ScalePx(16)), descriptionColor, DrawText);

        if (_list.Focused && (e.State & DrawItemState.Focus) != 0)
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(item, -ScalePx(3), -ScalePx(3)),
                nameColor, highContrast ? SystemColors.Highlight : Selection);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        _list.ItemHeight = Math.Min(255, ScalePx(57));
        _list.Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(SystemInformation.HighContrast ? SystemColors.WindowFrame : Border);
        e.Graphics.DrawLine(pen, Width - 1, 0, Width - 1, Height);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
            return;
        _tips.Dispose();
        _titleFont.Dispose();
        _rowNameFont.Dispose();
        _secondaryFont.Dispose();
        _bodyFont.Dispose();
        _symbolFont.Dispose();
    }

    private int ScalePx(int value) => (value * DeviceDpi + 48) / 96;
    private static Color TextInk => SystemInformation.HighContrast ? SystemColors.WindowText : Ink;
    private static Color TextMuted => SystemInformation.HighContrast ? SystemColors.WindowText : Muted;

    private static void FillRound(Graphics graphics, Brush brush, Rectangle bounds, int radius)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;
        var diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (diameter < 2)
        {
            graphics.FillRectangle(brush, bounds);
            return;
        }
        using var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        var previous = graphics.SmoothingMode;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.FillPath(brush, path);
        graphics.SmoothingMode = previous;
    }

    private sealed class Row
    {
        public Row(CatalogApp app)
        {
            App = app;
            var label = app.Name.Trim();
            if (label.Length == 0)
                label = app.BundleId.Trim();
            Initial = label.Length == 0 ? "?" : StringInfo.GetNextTextElement(label).ToUpperInvariant();
            var hash = 0;
            foreach (var c in app.BundleId)
                hash = (hash * 31 + c) % BadgeFills.Length;
            Palette = hash;
        }

        public CatalogApp App { get; }
        public string Initial { get; }
        public int Palette { get; }
        public override string ToString() => $"{App.Name} ({App.BundleId})";
    }

    private sealed class SearchField : Control
    {
        public TextBox Field { get; } = new()
        {
            BorderStyle = BorderStyle.None, PlaceholderText = "名称或 Bundle ID",
            AccessibleName = "搜索应用名称或 Bundle ID"
        };

        public SearchField()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            TabStop = false;
            BackColor = SystemInformation.HighContrast ? SystemColors.Window : Color.White;
            Field.BackColor = SystemInformation.HighContrast ? SystemColors.Window : SearchFill;
            Field.ForeColor = TextInk;
            Field.GotFocus += (_, _) => Invalidate();
            Field.LostFocus += (_, _) => Invalidate();
            Controls.Add(Field);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            var inset = ScalePx(31);
            Field.SetBounds(inset, (Height - Field.PreferredHeight) / 2,
                Math.Max(1, Width - inset - ScalePx(8)), Field.PreferredHeight);
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            PerformLayout();
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Field.Focus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var bounds = ClientRectangle;
            var highContrast = SystemInformation.HighContrast;
            using var outline = new SolidBrush(highContrast ? SystemColors.WindowFrame : Field.Focused ? SelectionBar : Border);
            using var fill = new SolidBrush(highContrast ? SystemColors.Window : SearchFill);
            FillRound(e.Graphics, outline, bounds, ScalePx(6));
            FillRound(e.Graphics, fill, Rectangle.Inflate(bounds, -1, -1), ScalePx(5));
            using var icon = new Pen(highContrast ? SystemColors.WindowText : Muted, Math.Max(1f, DeviceDpi / 75f))
            { EndCap = LineCap.Round };
            var x = ScalePx(10);
            var size = ScalePx(8);
            var y = (Height - ScalePx(12)) / 2;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawEllipse(icon, x, y, size, size);
            e.Graphics.DrawLine(icon, x + size - 1, y + size - 1, x + size + ScalePx(3), y + size + ScalePx(3));
        }

        private int ScalePx(int value) => (value * DeviceDpi + 48) / 96;
    }
}
