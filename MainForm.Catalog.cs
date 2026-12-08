using System.Drawing;
using System.Text;

namespace IpaReleaseDesk;

internal sealed partial class MainForm
{
    private static readonly Color Surface = Color.FromArgb(244, 247, 251);
    private static readonly Color Line = Color.FromArgb(219, 227, 237);
    private static readonly Color Green = Color.FromArgb(15, 111, 82);
    private static readonly Color Amber = Color.FromArgb(138, 91, 20);
    private readonly CatalogSidebar _catalogSidebar = new() { Dock = DockStyle.Fill, Margin = new(0, 0, 12, 0) };
    private readonly Panel _workspaceBody = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    private readonly Panel _catalogPage = new() { Dock = DockStyle.Fill };
    private readonly Button _catalogNav = Command("应用工作台");
    private readonly Button _uploadNav = Command("上传与提审");
    private readonly Button _useVersion = Command("使用此版本");
    private readonly Button _newVersion = Command("＋ 新增版本", true);
    private readonly Button _catalogCancel = Command("取消");
    private readonly Label _catalogStatus = Label("", Muted);
    private readonly Label _appName = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Margin = Padding.Empty };
    private readonly Label _appIdentity = SmallLabel("");
    private readonly Label _liveVersion = SmallLabel("—");
    private readonly Label _versionCount = SmallLabel("—");
    private readonly Label _latestVersion = SmallLabel("—");
    private readonly DataGridView _versionsGrid = new();
    private readonly TabControl _catalogTabs = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    private readonly TabPage _storeTab = new("商店资料");
    private readonly TabPage _whatsNewTab = new("此版本的新内容");
    private readonly TabPage _reviewTab = new("审核员备注");
    private readonly TabPage _appInfoTab = new("应用信息");
    private readonly ComboBox _localePicker = new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "商店资料语言" };
    private readonly TextBox _storeMetadata = CatalogBox("商店资料", true);
    private readonly TextBox _appMetadata = CatalogBox("应用信息", true);
    private readonly TextBox _whatsNew = CatalogBox("此版本的新内容", false);
    private readonly TextBox _reviewNotes = CatalogBox("审核员备注", false);
    private readonly Button _saveWhatsNew = Command("保存公开说明", true);
    private readonly Button _saveReviewNotes = Command("保存审核备注", true);
    private readonly Button _loadReviewNotes = Command("读取审核备注");
    private readonly Label _whatsHint = SmallLabel("未选择版本");
    private readonly Label _reviewHint = SmallLabel("未选择版本");
    private readonly Label _whatsCount = SmallLabel("");
    private readonly Label _reviewCount = SmallLabel("");
    private Control? _uploadPage;
    private IReadOnlyList<CatalogApp> _catalogApps = [];
    private CatalogApp? _selectedCatalogApp;
    private IReadOnlyList<CatalogVersion> _catalogVersions = [];
    private CatalogVersion? _selectedCatalogVersion;
    private IReadOnlyList<CatalogLocalization> _catalogLocalizations = [];
    private CatalogLocalization? _selectedLocalization;
    private ReviewNotes? _loadedReviewNotes;
    private bool _settingCatalog;
    private bool _catalogVisible = true;
    private bool _reviewReadAttempted;
    private Guid? _catalogProfileId;
    private (string KeyId, string IssuerId, bool Individual, string Pem)? _catalogCredential;

    private Control MakeWorkspace(Control uploadPage)
    {
        _uploadPage = uploadPage;
        var shell = Stack(79, 43, -1);
        shell.BackColor = Surface;

        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.White,
            Padding = new(22, 12, 22, 8), Margin = Padding.Empty };
        FillRow(header);
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56));
        var brand = Stack(33, 19);
        brand.Controls.Add(WorkspaceTitle("IPA Release Desk", 18), 0, 0);
        brand.Controls.Add(SmallLabel("APP STORE CONNECT  /  iOS 发布工作台"), 0, 1);
        var profile = MakeProfileRow();
        profile.Margin = new Padding(0, 10, 0, 0);
        header.Controls.Add(brand, 0, 0);
        header.Controls.Add(profile, 1, 0);
        shell.Controls.Add(header, 0, 0);

        var navLine = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
            Margin = Padding.Empty, BackColor = Color.White, Padding = new(22, 0, 22, 0) };
        FillRow(navLine);
        navLine.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        navLine.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        navLine.Controls.Add(Actions(_catalogNav, _uploadNav), 0, 0);
        var productStatus = SmallLabel("iOS  /  APP STORE");
        productStatus.TextAlign = ContentAlignment.MiddleRight;
        navLine.Controls.Add(productStatus, 1, 0);
        shell.Controls.Add(navLine, 0, 1);
        _workspaceBody.Padding = new Padding(14);
        shell.Controls.Add(_workspaceBody, 0, 2);
        _workspaceBody.Controls.Add(uploadPage);
        _workspaceBody.Controls.Add(_catalogPage);
        _catalogPage.Controls.Add(MakeCatalogPage());
        _catalogNav.Click += async (_, _) =>
        {
            ShowWorkspace(true);
            if (_operation is null && _catalogApps.Count == 0 && HasCatalogCredentials) await RefreshCatalogAsync();
        };
        _uploadNav.Click += (_, _) => ShowWorkspace(false);
        ShowWorkspace(true);
        Shown += async (_, _) =>
        {
            if (HasCatalogCredentials && _operation is null && _catalogApps.Count == 0) await RefreshCatalogAsync();
        };
        return shell;
    }

    private Control MakeCatalogPage()
    {
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        FillRow(content);
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 288));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        content.Controls.Add(_catalogSidebar, 0, 0);

        var right = Stack(121, 37, 133, -1, 30);
        right.BackColor = Color.White;
        right.Padding = new Padding(18, 11, 18, 7);
        right.Controls.Add(MakeAppHeader(), 0, 0);
        var versionsHead = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 7, RowCount = 1, Margin = Padding.Empty };
        FillRow(versionsHead);
        versionsHead.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        versionsHead.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 39));
        versionsHead.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 126));
        versionsHead.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 12));
        versionsHead.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 126));
        versionsHead.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 8));
        versionsHead.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 114));
        versionsHead.Controls.Add(WorkspaceTitle("iOS 版本", 11), 0, 0);
        versionsHead.Controls.Add(SmallLabel("语言"), 1, 0);
        _localePicker.Dock = DockStyle.None;
        _localePicker.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _localePicker.Margin = Padding.Empty;
        versionsHead.Controls.Add(_localePicker, 2, 0);
        MakeFillButton(_useVersion, versionsHead, 4, 0);
        MakeFillButton(_newVersion, versionsHead, 6, 0);
        right.Controls.Add(versionsHead, 0, 1);
        ConfigureVersionGrid();
        right.Controls.Add(_versionsGrid, 0, 2);
        right.Controls.Add(MakeCatalogTabs(), 0, 3);

        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new(0, 3, 0, 0) };
        FillRow(footer);
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
        _catalogStatus.AutoEllipsis = true;
        _catalogStatus.TextChanged += (_, _) => _profileTips.SetToolTip(_catalogStatus, _catalogStatus.Text);
        footer.Controls.Add(_catalogStatus, 0, 0);
        MakeFillButton(_catalogCancel, footer, 1, 0);
        right.Controls.Add(footer, 0, 4);
        content.Controls.Add(right, 1, 0);

        _catalogSidebar.RefreshRequested += async (_, _) => await RefreshCatalogAsync();
        _catalogSidebar.AppSelected += async app => await ChangeCatalogAppAsync(app);
        _catalogCancel.Click += (_, _) => _operation?.Cancel();
        _useVersion.Click += (_, _) => UseCatalogVersion();
        _newVersion.Click += async (_, _) => await PromptCreateCatalogVersionAsync();
        _profileTips.SetToolTip(_newVersion, "为当前应用创建 App Store Connect 的 iOS 版本草稿");
        return content;
    }

    private Control MakeAppHeader()
    {
        var header = Stack(37, 23, -1);
        _appName.Font = new Font(Font.FontFamily, 17, FontStyle.Bold);
        _appName.ForeColor = Ink;
        header.Controls.Add(_appName, 0, 0);
        header.Controls.Add(_appIdentity, 0, 1);
        var metrics = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1,
            BackColor = Surface, Margin = new(0, 3, 0, 4), Padding = new(10, 2, 10, 2) };
        FillRow(metrics);
        for (var i = 0; i < 3; i++) metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, i == 0 ? 43 : i == 1 ? 32 : 25));
        Metric("商店上架", _liveVersion, 0);
        Metric("最新创建的版本", _latestVersion, 1);
        Metric("iOS 版本数", _versionCount, 2);
        header.Controls.Add(metrics, 0, 2);
        return header;

        void Metric(string title, Label value, int column)
        {
            var item = Stack(18, -1);
            item.Margin = new Padding(2, 1, 6, 1);
            item.Controls.Add(SmallLabel(title), 0, 0);
            value.Font = new Font(Font.FontFamily, 9.5F, FontStyle.Bold);
            value.ForeColor = Ink;
            item.Controls.Add(value, 0, 1);
            metrics.Controls.Add(item, column, 0);
        }
    }

    private void ConfigureVersionGrid()
    {
        _versionsGrid.Dock = DockStyle.Fill;
        _versionsGrid.Margin = new(0, 0, 0, 8);
        _versionsGrid.BackgroundColor = Color.White;
        _versionsGrid.BorderStyle = BorderStyle.FixedSingle;
        _versionsGrid.GridColor = Line;
        _versionsGrid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        _versionsGrid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        _versionsGrid.EnableHeadersVisualStyles = false;
        _versionsGrid.ColumnHeadersHeight = 27;
        _versionsGrid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _versionsGrid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Surface, ForeColor = Muted, Padding = new Padding(7, 0, 0, 0) };
        _versionsGrid.DefaultCellStyle = new DataGridViewCellStyle { ForeColor = Ink, BackColor = Color.White,
            SelectionBackColor = Color.FromArgb(227, 238, 255), SelectionForeColor = Ink, Padding = new Padding(7, 0, 0, 0) };
        _versionsGrid.RowTemplate.Height = 29;
        _versionsGrid.AllowUserToAddRows = _versionsGrid.AllowUserToDeleteRows = _versionsGrid.AllowUserToResizeRows = false;
        _versionsGrid.RowHeadersVisible = _versionsGrid.MultiSelect = false;
        _versionsGrid.ReadOnly = true;
        _versionsGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _versionsGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _versionsGrid.AccessibleName = "iOS 版本";
        foreach (var (name, label, weight) in new[] { ("version", "版本", 25F), ("state", "状态", 31F), ("release", "发布方式", 22F), ("created", "创建日期（UTC）", 22F) })
            _versionsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = name, HeaderText = label, FillWeight = weight,
                SortMode = DataGridViewColumnSortMode.NotSortable, MinimumWidth = 70 });
        _versionsGrid.CurrentCellChanged += async (_, _) =>
        {
            if (!_settingCatalog && _versionsGrid.CurrentRow?.Tag is CatalogVersion version && version.Id != _selectedCatalogVersion?.Id)
            {
                await Task.Yield();
                if (IsDisposed || _versionsGrid.CurrentRow?.Tag is not CatalogVersion current || current.Id != version.Id ||
                    version.Id == _selectedCatalogVersion?.Id) return;
                await ChangeCatalogVersionAsync(version);
            }
        };
    }

    private Control MakeCatalogTabs()
    {
        foreach (var tab in new[] { _storeTab, _whatsNewTab, _reviewTab, _appInfoTab })
        {
            tab.BackColor = Color.White;
            tab.Padding = new Padding(9, 6, 9, 7);
            _catalogTabs.TabPages.Add(tab);
        }

        _storeTab.Controls.Add(_storeMetadata);
        _whatsNewTab.Controls.Add(MakeNotesTab(_whatsNew, _whatsHint, _whatsCount, _saveWhatsNew));
        _reviewTab.Controls.Add(MakeNotesTab(_reviewNotes, _reviewHint, _reviewCount, _saveReviewNotes, _loadReviewNotes));
        _appInfoTab.Controls.Add(_appMetadata);

        _localePicker.SelectedIndexChanged += (_, _) =>
        {
            if (_settingCatalog) return;
            if (!CanLeaveNotes(includeReview: false))
            {
                _settingCatalog = true;
                try { _localePicker.SelectedItem = _localePicker.Items.Cast<Language>().FirstOrDefault(i => i.Value.Id == _selectedLocalization?.Id); }
                finally { _settingCatalog = false; }
                return;
            }
            FillLocalization((_localePicker.SelectedItem as Language)?.Value);
        };
        _catalogTabs.SelectedIndexChanged += async (_, _) =>
        {
            if (!_settingCatalog && _catalogTabs.SelectedTab == _reviewTab && _selectedCatalogVersion is not null &&
                _operation is null && !_reviewReadAttempted) await LoadPrivateNotesAsync();
        };
        _loadReviewNotes.Click += async (_, _) =>
        {
            if (!ReviewNotesDirty || ConfirmDiscard("放弃尚未保存的审核备注并重新读取？")) await LoadPrivateNotesAsync();
        };
        _whatsNew.TextChanged += (_, _) => SetCatalogButtons(_operation is null);
        _reviewNotes.TextChanged += (_, _) => SetCatalogButtons(_operation is null);
        _saveWhatsNew.Click += async (_, _) => await SavePublicNotesAsync();
        _saveReviewNotes.Click += async (_, _) => await SavePrivateNotesAsync();
        return _catalogTabs;
    }

    private Control MakeNotesTab(TextBox editor, Label hint, Label count, Button save, Button? reload = null)
    {
        var layout = Stack(26, -1, 34);
        layout.Controls.Add(hint, 0, 0);
        layout.Controls.Add(editor, 0, 1);
        var actions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new(0, 4, 0, 0) };
        FillRow(actions);
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, reload is null ? 0 : 126));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 132));
        actions.Controls.Add(count, 0, 0);
        if (reload is not null)
        {
            reload.Margin = new Padding(0, 0, 6, 0);
            MakeFillButton(reload, actions, 1, 0);
        }
        MakeFillButton(save, actions, 2, 0);
        layout.Controls.Add(actions, 0, 2);
        return layout;
    }

    private void ShowWorkspace(bool catalog)
    {
        _catalogVisible = catalog;
        _catalogPage.Visible = catalog;
        if (_uploadPage is not null) _uploadPage.Visible = !catalog;
        foreach (var (button, active) in new[] { (_catalogNav, catalog), (_uploadNav, !catalog) })
        {
            button.BackColor = active ? Color.FromArgb(229, 239, 255) : Color.White;
            button.ForeColor = active ? Accent : Muted;
            button.FlatAppearance.BorderColor = button.BackColor;
            button.MinimumSize = new Size(122, 33);
        }
    }

    private static TableLayoutPanel Stack(params int[] heights)
    {
        var stack = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = heights.Length, Margin = Padding.Empty };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var height in heights) stack.RowStyles.Add(height < 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, height));
        return stack;
    }

    private static void FillRow(TableLayoutPanel table) => table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

    private static Label WorkspaceTitle(string text, float size) => new()
    {
        AutoEllipsis = true, Dock = DockStyle.Fill, Text = text, ForeColor = Ink,
        Font = new Font("Microsoft YaHei UI", size, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty
    };

    private static Label SmallLabel(string text) => new()
    {
        AutoEllipsis = true, Dock = DockStyle.Fill, Text = text, ForeColor = Muted,
        TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty
    };

    private static TextBox CatalogBox(string label, bool readOnly) => new()
    {
        Dock = DockStyle.Fill, Margin = Padding.Empty, Multiline = true, ScrollBars = ScrollBars.Vertical, WordWrap = true,
        ReadOnly = readOnly, BackColor = readOnly ? Surface : Color.White, ForeColor = Ink,
        BorderStyle = BorderStyle.FixedSingle, AccessibleName = label, MaxLength = 16000
    };

    private static void MakeFillButton(Button button, TableLayoutPanel parent, int column, int row)
    {
        button.Dock = DockStyle.Fill;
        button.AutoSize = false;
        button.MinimumSize = Size.Empty;
        button.Margin = button.Margin.Right == 6 ? new Padding(0, 0, 6, 2) : new Padding(0, 0, 0, 2);
        parent.Controls.Add(button, column, row);
    }
}
