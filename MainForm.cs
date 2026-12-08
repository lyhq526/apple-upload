using System.Drawing;

namespace IpaReleaseDesk;

internal sealed partial class MainForm : Form
{
    private static readonly Color Ink = Color.FromArgb(24, 33, 48);
    private static readonly Color Muted = Color.FromArgb(83, 97, 118);
    private static readonly Color Accent = Color.FromArgb(29, 92, 187);
    private readonly TabControl _credentials = new() { Dock = DockStyle.Fill };
    private readonly TextBox _ipa = Input("IPA 文件");
    private readonly TextBox _keyId = Input("Key ID");
    private readonly TextBox _issuer = Input("Issuer ID");
    private readonly TextBox _key = Input(".p8 私钥");
    private readonly CheckBox _individual = new() { AutoSize = true, Text = "个人 API Key", Margin = new(0, 0, 0, 7) };
    private readonly TextBox _email = Input("Apple 账户");
    private readonly TextBox _password = Input("App 专用密码");
    private readonly TextBox _transporter = Input("Transporter");
    private readonly TextBox _description = Input("AppStoreInfo.plist");
    private readonly TextBox _provider = Input("Provider Short Name");
    private readonly TextBox _bundle = Input("Bundle ID");
    private readonly TextBox _version = Input("版本号");
    private readonly TextBox _build = Input("构建号");
    private readonly Button _upload = Command("上传 IPA", true);
    private readonly Button _test = Command("验证密钥");
    private readonly Button _check = Command("刷新构建状态");
    private readonly Button _submit = Command("提交审核");
    private readonly Button _cancel = Command("取消操作");
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Fill, Margin = new(0, 8, 0, 4) };
    private readonly Label _status = Label("就绪", Muted);
    private readonly TextBox _log = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        BackColor = Color.FromArgb(246, 248, 249), ForeColor = Ink, Margin = Padding.Empty,
        AccessibleName = "操作日志"
    };
    private CancellationTokenSource? _operation;
    private bool _closeWhenIdle;
    private UploadResult? _lastUpload;
    private readonly HttpClient? _appleHttpClient;

    internal MainForm(ProfileStore? profileStore = null, HttpClient? appleHttpClient = null)
    {
        _profileStore = profileStore ?? new ProfileStore();
        _appleHttpClient = appleHttpClient;
        Text = "IPA Release Desk · App Store Connect";
        using (var stream = typeof(MainForm).Assembly.GetManifestResourceStream("IpaReleaseDesk.AppIcon"))
        {
            if (stream is not null)
            {
                using var source = new Icon(stream);
                var appIcon = (Icon)source.Clone();
                Icon = appIcon;
                Disposed += (_, _) => appIcon.Dispose();
            }
        }
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        ClientSize = new Size(1180, 790);
        MinimumSize = new Size(1015, 760);
        BackColor = Surface;
        ForeColor = Ink;

        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 8, Padding = new(26, 16, 26, 16), BackColor = Color.White };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int height in new[] { 40, 217, 44, 74, 41, 16, 28 })
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var title = WorkspaceTitle("上传与提审", 15);
        content.Controls.Add(title, 0, 0);

        _credentials.TabPages.Add(MakeKeyPage());
        _credentials.TabPages.Add(MakePasswordPage());
        _credentials.Margin = Padding.Empty;
        _credentials.SelectedIndexChanged += (_, _) => SetEnabled();
        var packageAndCredentials = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        FillRow(packageAndCredentials);
        packageAndCredentials.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
        packageAndCredentials.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
        packageAndCredentials.Controls.Add(MakeIpaDropArea(), 0, 0);
        packageAndCredentials.Controls.Add(_credentials, 1, 0);
        content.Controls.Add(packageAndCredentials, 0, 1);

        var uploadActions = Actions(_upload, _test);
        uploadActions.Padding = new(0, 8, 0, 0);
        content.Controls.Add(uploadActions, 0, 2);

        var reviewFields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        reviewFields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        reviewFields.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
        reviewFields.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        reviewFields.Controls.Add(new Label { Text = "构建与审核", Font = new Font(Font, FontStyle.Bold), AutoSize = true, Margin = Padding.Empty }, 0, 0);
        var buildInputs = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 3, Margin = Padding.Empty };
        foreach (int width in new[] { 54, 23, 23 }) buildInputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, width));
        buildInputs.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        buildInputs.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        buildInputs.Controls.Add(Label("Bundle ID", Muted), 0, 0);
        buildInputs.Controls.Add(Label("版本号", Muted), 1, 0);
        buildInputs.Controls.Add(Label("构建号", Muted), 2, 0);
        _build.Margin = new(0, 0, 0, 0);
        buildInputs.Controls.Add(_bundle, 0, 1);
        buildInputs.Controls.Add(_version, 1, 1);
        buildInputs.Controls.Add(_build, 2, 1);
        reviewFields.Controls.Add(buildInputs, 0, 1);
        content.Controls.Add(reviewFields, 0, 3);

        content.Controls.Add(Actions(_check, _submit), 0, 4);
        content.Controls.Add(_progress, 0, 5);
        var logHeading = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        FillRow(logHeading);
        logHeading.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86));
        logHeading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        logHeading.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
        logHeading.Controls.Add(Label("操作日志", Ink), 0, 0);
        _status.AutoEllipsis = true;
        logHeading.Controls.Add(_status, 1, 0);
        _cancel.MinimumSize = Size.Empty;
        _cancel.AutoSize = false;
        _cancel.Dock = DockStyle.Fill;
        _cancel.Margin = Padding.Empty;
        logHeading.Controls.Add(_cancel, 2, 0);
        content.Controls.Add(logHeading, 0, 6);
        _log.Margin = new(0, 5, 0, 0);
        content.Controls.Add(_log, 0, 7);
        Controls.Add(MakeWorkspace(content));

        _transporter.Text = TransporterUploader.Detect() ?? "";
        _upload.Click += async (_, _) => await RunAsync(UploadAsync);
        _test.Click += async (_, _) => await RunAsync(TestKeyAsync);
        _check.Click += async (_, _) => await RunAsync(CheckAsync);
        _submit.Click += async (_, _) => await StartReviewAsync();
        _cancel.Click += (_, _) => { _status.Text = "正在取消…"; _cancel.Enabled = false; _operation?.Cancel(); };
        FormClosing += (_, e) =>
        {
            if (_operation is not null)
            {
                e.Cancel = true;
                _closeWhenIdle = true;
                _operation.Cancel();
                return;
            }
            if (!CanLeaveNotes()) { e.Cancel = true; _closeWhenIdle = false; return; }
            if (!_profileStorageAvailable || TrySaveCurrentProfile()) return;
            e.Cancel = MessageBox.Show(this, "当前账号档案未能保存。仍要关闭工具吗？",
                "账号档案未保存", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes;
            _closeWhenIdle = false;
        };
        FormClosed += (_, _) => { _profileTimer.Dispose(); _profileTips.Dispose(); };
        InitializeProfiles();
        SetEnabled();
    }

    private TabPage MakeKeyPage()
    {
        var page = new TabPage("API Key") { BackColor = Color.White, Padding = new(12, 8, 12, 8) };
        var fields = Fields(5);
        fields.Controls.Add(_individual, 1, 0);
        Field(fields, 1, "Key ID", _keyId);
        Field(fields, 2, "Issuer ID", _issuer);
        _key.ReadOnly = true;
        FileField(fields, 3, ".p8 私钥", _key, PickPrivateKey, _clearKey);
        var hint = Label("提审角色：账户持有人、管理员或 App 管理员。", Muted);
        fields.Controls.Add(hint, 1, 4);
        fields.SetColumnSpan(hint, 2);
        _individual.CheckedChanged += (_, _) => _issuer.Enabled = !_individual.Checked;
        page.Controls.Add(fields);
        return page;
    }

    private TabPage MakePasswordPage()
    {
        var page = new TabPage("App 专用密码") { BackColor = Color.White, Padding = new(12, 8, 12, 8) };
        var fields = Fields(5);
        _password.UseSystemPasswordChar = true;
        _email.PlaceholderText = "name@example.com";
        _provider.PlaceholderText = "可选";
        _description.PlaceholderText = "默认使用 IPA 同目录下的 AppStoreInfo.plist";
        Field(fields, 0, "Apple 账户", _email);
        Field(fields, 1, "App 专用密码", _password);
        Field(fields, 2, "Transporter", _transporter, () => Pick(_transporter, "Apple Transporter (iTMSTransporter.cmd;*.exe)|iTMSTransporter.cmd;*.exe"));
        Field(fields, 3, "描述文件", _description, () => Pick(_description, "AppStoreInfo.plist|AppStoreInfo.plist|属性列表 (*.plist)|*.plist"));
        Field(fields, 4, "Provider", _provider);
        page.Controls.Add(fields);
        return page;
    }

    private async Task SelectIpaAsync(string path) => await RunAsync(async ct =>
    {
        var info = await Task.Run(() =>
        {
            if (!IpaDropArea.IsIpaPath(path) || !File.Exists(path)) throw new ArgumentException("请选择一个存在的 .ipa 文件。");
            return IpaMetadata.Read(path);
        }, ct);
        ct.ThrowIfCancellationRequested();
        _ipaDropArea.ShowPath(path);
        _ipa.Text = path;
        _lastUpload = null;
        FillIdentity(info.BundleId, info.Version, info.BuildNumber);
        Append($"已读取 IPA：{info.BundleId} · 版本 {info.Version} · 构建 {info.BuildNumber}");
    }, _ => _ipaDropArea.ShowSelectionError());

    private async Task UploadAsync(CancellationToken ct)
    {
        var path = _ipa.Text.Trim();
        if (!File.Exists(path) || !IpaDropArea.IsIpaPath(path))
            throw new ArgumentException("请选择 IPA 文件。");
        var info = await Task.Run(() => IpaMetadata.Read(path), ct);
        FillIdentity(info.BundleId, info.Version, info.BuildNumber);
        var progress = new Progress<UploadProgress>(item =>
        {
            if (_operation?.Token != ct || IsDisposed) return;
            if (item.Percent is int percent) _progress.Value = Math.Clamp(percent, 0, 100);
            if (!string.IsNullOrWhiteSpace(item.Message)) Append(item.Message);
        });
        if (UsingKey)
        {
            using var api = OpenApi();
            var receipt = await new BuildUploader(api).UploadAsync(path, progress, ct);
            _lastUpload = receipt;
            FillIdentity(receipt.BundleId, receipt.Version, receipt.BuildNumber);
            Append($"Apple 已接收上传请求。上传 ID：{receipt.UploadId}；状态：{receipt.State ?? "待处理"}。");
        }
        else
        {
            var password = _password.Text.Trim();
            if (password.Length == 0) throw new ArgumentException("请输入 App 专用密码。");
            await TransporterUploader.UploadAsync(_transporter.Text.Trim(), path, _description.Text.Trim(),
                _email.Text.Trim(), password, _provider.Text.Trim(), progress, ct);
            Append("Transporter 上传成功；请等待 Apple 处理构建。");
        }
        _progress.Value = 100;
    }

    private async Task TestKeyAsync(CancellationToken ct)
    {
        using var api = OpenApi();
        await api.GetAsync("/v1/apps?limit=1&fields[apps]=bundleId", ct);
        Append("API Key 验证通过。可切换到「应用工作台」读取应用。");
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        var app = ReviewIdentity();
        using var api = OpenApi();
        var appId = await api.ResolveAppAsync(app.Bundle, ct);
        var build = await new ReviewService(api).FindBuildAsync(appId, app.Version, app.Build, ct);
        Append($"构建状态：{app.Bundle} · {app.Version} ({app.Build}) · {build.Status}。{build.Detail}");
        if (build.Id is null && _lastUpload is { } receipt &&
            (receipt.AppId, receipt.Version, receipt.BuildNumber) == (appId, app.Version, app.Build))
        {
            var upload = await new BuildUploader(api).GetStatusAsync(receipt.UploadId, ct);
            Append($"上传状态：{upload.State}");
            foreach (var message in upload.Messages) Append(message);
        }
    }

    private async Task StartReviewAsync()
    {
        (string Bundle, string Version, string Build) app;
        try { app = ReviewIdentity(); }
        catch (ArgumentException ex) { Append(ex.Message); return; }
        if (CatalogCredentialMatches && _selectedCatalogApp?.BundleId == app.Bundle && _selectedCatalogVersion?.Number == app.Version &&
            (PublicNotesDirty || ReviewNotesDirty))
        {
            Append("所选版本还有未保存的版本资料，请先在「应用工作台」保存或放弃更改。");
            ShowWorkspace(true);
            _catalogTabs.SelectedTab = PublicNotesDirty ? _whatsNewTab : _reviewTab;
            return;
        }
        var confirmation = MessageBox.Show(this,
            $"账号档案：{CurrentProfile?.Name ?? "未命名"}\n应用：{app.Bundle}\n版本：{app.Version}\n构建：{app.Build}\n\n" +
            "确认后，工具会将该构建绑定到 App Store Connect 中已有的 iOS 版本，并提交 Apple 审核。已有的构建绑定可能被替换。审核通过后的发布方式以该版本的设置为准。",
            "确认提交 Apple 审核", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (confirmation != DialogResult.Yes) return;
        await RunAsync(async ct =>
        {
            using var api = OpenApi();
            var appId = await api.ResolveAppAsync(app.Bundle, ct);
            Append(await new ReviewService(api).SubmitAsync(appId, app.Version, app.Build, ct));
        });
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation, Action<string>? failed = null)
    {
        if (_operation is not null) return;
        using var source = new CancellationTokenSource();
        _operation = source;
        _progress.Value = 0;
        _status.Text = "正在处理…";
        SetEnabled();
        try
        {
            await operation(source.Token);
            _status.Text = "操作完成";
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            _status.Text = "已取消";
            Append("已停止本地操作。已发往 Apple 的操作可能已受理，请刷新状态。");
            failed?.Invoke("已取消。");
        }
        catch (Exception ex)
        {
            _status.Text = "操作失败";
            Append(ex.Message);
            failed?.Invoke(ex.Message);
        }
        finally
        {
            _operation = null;
            SetEnabled();
            if (_closeWhenIdle) Close();
        }
    }

    private void SetEnabled()
    {
        var idle = _operation is null;
        _credentials.Enabled = idle;
        _ipaDropArea.Enabled = idle;
        _bundle.Parent!.Enabled = idle;
        _upload.Enabled = idle;
        _check.Enabled = _submit.Enabled = _test.Enabled = idle && UsingKey;
        _cancel.Enabled = !idle;
        SetProfileButtons(idle);
        SetCatalogButtons(idle);
    }

    private bool UsingKey => _credentials.SelectedIndex == 0;

    private AppleApi OpenApi()
    {
        var keyId = _keyId.Text.Trim();
        var issuer = _individual.Checked ? null : _issuer.Text.Trim();
        return _keyPem.Length != 0 ? AppleApi.FromPem(_keyPem, keyId, issuer, _appleHttpClient) : new(_key.Text.Trim(), keyId, issuer, _appleHttpClient);
    }

    private (string Bundle, string Version, string Build) ReviewIdentity()
    {
        var bundle = _bundle.Text.Trim();
        var version = _version.Text.Trim();
        var build = _build.Text.Trim();
        if (bundle.Length == 0 || version.Length == 0 || build.Length == 0)
            throw new ArgumentException("请先选择 IPA，或填写 Bundle ID、版本号和构建号。");
        return (bundle, version, build);
    }

    private void FillIdentity(string bundle, string version, string build) =>
        (_bundle.Text, _version.Text, _build.Text) = (bundle, version, build);

    private void Append(string text)
    {
        if (_log.TextLength > 70_000) _log.Text = _log.Text[^35_000..];
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
    }

    private bool Pick(TextBox input, string filter)
    {
        using var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true, RestoreDirectory = true };
        if (File.Exists(input.Text)) dialog.FileName = input.Text;
        if (dialog.ShowDialog(this) != DialogResult.OK) return false;
        input.Text = dialog.FileName;
        return true;
    }

    private static TextBox Input(string name) =>
        new() { Dock = DockStyle.Top, Margin = new(0, 3, 8, 0), AccessibleName = name };

    private static Label Label(string text, Color color) => new()
    {
        Text = text, ForeColor = color, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty
    };

    private static Button Command(string text, bool primary = false)
    {
        var button = new Button { Text = text, AutoSize = true, MinimumSize = new(100, 31), Margin = new(0, 0, 9, 0),
            Padding = new(7, 0, 7, 0), FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false,
            BackColor = Color.White, ForeColor = Ink, Cursor = Cursors.Hand };
        button.FlatAppearance.BorderColor = Line;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(236, 243, 253);
        if (primary)
        {
            button.BackColor = Accent;
            button.ForeColor = Color.White;
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(24, 77, 162);
        }
        return button;
    }

    private static FlowLayoutPanel Actions(params Button[] buttons)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        row.Controls.AddRange(buttons);
        return row;
    }

    private static TableLayoutPanel Fields(int rows)
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = rows, Margin = Padding.Empty };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 106));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 87));
        for (var i = 0; i < rows; i++) grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        return grid;
    }

    private static void Field(TableLayoutPanel panel, int row, string caption, TextBox box, Action? picker = null)
    {
        panel.Controls.Add(Label(caption, Muted), 0, row);
        panel.Controls.Add(box, 1, row);
        if (picker is null)
        {
            panel.SetColumnSpan(box, 2);
            return;
        }
        var browse = Command("浏览…");
        browse.MinimumSize = new(0, 26);
        browse.Margin = Padding.Empty;
        browse.Dock = DockStyle.Top;
        browse.Click += (_, _) => picker();
        panel.Controls.Add(browse, 2, row);
    }

    private static void FileField(TableLayoutPanel panel, int row, string caption, TextBox box, Action picker, Button extra)
    {
        panel.Controls.Add(Label(caption, Muted), 0, row);
        var line = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        FillRow(line);
        line.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        line.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80));
        line.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 109));
        var browse = Command("浏览…");
        browse.Click += (_, _) => picker();
        foreach (var button in new[] { browse, extra })
        {
            button.Dock = DockStyle.Top;
            button.MinimumSize = new(0, 26);
            button.Margin = new(0, 0, button == browse ? 6 : 0, 0);
        }
        line.Controls.Add(box, 0, 0);
        line.Controls.Add(browse, 1, 0);
        line.Controls.Add(extra, 2, 0);
        panel.Controls.Add(line, 1, row);
        panel.SetColumnSpan(line, 2);
    }
}
