using System.Drawing;
using System.Globalization;

namespace IpaReleaseDesk;

internal sealed partial class MainForm
{
    private async Task PromptCreateCatalogVersionAsync()
    {
        if (_operation is not null || !CatalogCredentialMatches || _selectedCatalogApp is not { } app) return;
        using var dialog = MakeCreateVersionDialog(app, out var input);
        if (dialog.ShowDialog(this) != DialogResult.OK || !CanLeaveNotes()) return;
        await CreateCatalogVersionAsync(input.Text);
    }

    private Form MakeCreateVersionDialog(CatalogApp app, out TextBox versionInput)
    {
        var dialog = new Form
        {
            Text = "新增 iOS 版本", StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            ClientSize = new Size(500, 263), BackColor = Color.White, ForeColor = Ink, Font = Font,
            ShowInTaskbar = false, MaximizeBox = false, MinimizeBox = false, AutoScaleMode = AutoScaleMode.Dpi,
            AutoScaleDimensions = new SizeF(96, 96)
        };
        var body = Stack(36, 23, 23, 22, 30, 26, 36, -1, 36);
        body.Padding = new Padding(21, 14, 21, 14);
        body.Controls.Add(WorkspaceTitle("新增 iOS 版本", 15), 0, 0);
        body.Controls.Add(SmallLabel($"{app.Name} · {app.BundleId}"), 0, 1);
        body.Controls.Add(SmallLabel($"账号档案：{CurrentProfile?.Name ?? "未命名"}"), 0, 2);
        body.Controls.Add(Label("版本号", Ink), 0, 3);
        var input = Input("新 iOS 版本号");
        input.Margin = Padding.Empty;
        input.MaxLength = 64;
        input.PlaceholderText = "例如 3.1.0";
        versionInput = input;
        body.Controls.Add(input, 0, 4);
        var hint = SmallLabel("例如 3.1.0，须与将来上传的 IPA 中的版本号一致。");
        body.Controls.Add(hint, 0, 5);
        body.Controls.Add(Label("将在 App Store Connect 创建草稿，默认手动发布。\r\n创建草稿不会上传 IPA、送审或发布。", Muted), 0, 6);
        var create = Command("创建版本", true);
        var cancel = Command("取消");
        var buttons = Actions(create, cancel);
        buttons.FlowDirection = FlowDirection.RightToLeft;
        create.Margin = Padding.Empty;
        body.Controls.Add(buttons, 0, 8);
        void ValidateInput()
        {
            try
            {
                VersionCreationService.ValidateVersionNumber(input.Text, _catalogVersions);
                create.Enabled = true;
                hint.ForeColor = Muted;
                hint.Text = "版本号须与将来上传的 IPA 一致。";
            }
            catch (ArgumentException ex)
            {
                create.Enabled = false;
                hint.ForeColor = input.TextLength == 0 ? Muted : Amber;
                hint.Text = input.TextLength == 0 ? "例如 3.1.0，须与将来上传的 IPA 中的版本号一致。" : ex.Message;
            }
        }

        input.TextChanged += (_, _) => ValidateInput();
        create.Click += (_, _) => { if (create.Enabled) dialog.DialogResult = DialogResult.OK; };
        cancel.DialogResult = DialogResult.Cancel;
        dialog.Controls.Add(body);
        dialog.AcceptButton = create;
        dialog.CancelButton = cancel;
        dialog.ActiveControl = input;
        ValidateInput();
        return dialog;
    }

    private async Task CreateCatalogVersionAsync(string versionNumber)
    {
        if (_operation is not null || !CatalogCredentialMatches || _selectedCatalogApp is not { } app) return;
        _catalogStatus.Text = "正在请求 Apple 创建 iOS 版本…";
        await RunAsync(async ct =>
        {
            var number = VersionCreationService.ValidateVersionNumber(versionNumber, _catalogVersions);
            using var api = OpenApi();
            var created = await new VersionCreationService(api).CreateAsync(app.Id, number, ct);
            var preferredLanguage = _selectedLocalization?.Locale;
            _catalogVersions = [created, .. _catalogVersions.Where(version => version.Id != created.Id)];
            _latestVersion.Text = created.Number;
            _versionCount.Text = _catalogVersions.Count.ToString(CultureInfo.CurrentCulture);
            _settingCatalog = true;
            try
            {
                for (var index = _versionsGrid.Rows.Count - 1; index >= 0; index--)
                    if ((_versionsGrid.Rows[index].Tag as CatalogVersion)?.Id == created.Id) _versionsGrid.Rows.RemoveAt(index);
                AddVersionRow(created, first: true);
                SelectVersionRow(created.Id);
                _catalogTabs.SelectedTab = HasPriorPublishedVersion(created) ? _whatsNewTab : _storeTab;
            }
            finally { _settingCatalog = false; }

            Append($"已在 {app.Name}（{app.BundleId}）创建 iOS {created.Number} 草稿。版本 ID：{created.Id}。");
            try
            {
                await LoadVersionAsync(new CatalogService(api), new ReleaseNotesService(api), created, preferredLanguage, ct);
                _catalogStatus.Text = _catalogLocalizations.Count > 0
                    ? $"已创建 iOS {created.Number} 草稿 · 可继续填写版本资料或使用此版本"
                    : $"已创建 iOS {created.Number} 草稿 · 暂未读取到语言资料，可稍后刷新";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _catalogStatus.Text = $"已创建 iOS {created.Number} 草稿，已停止读取资料。可刷新列表。";
                throw;
            }
            catch (Exception ex)
            {
                _catalogStatus.Text = $"已创建 iOS {created.Number} 草稿，版本资料未读取。请刷新列表。";
                Append(ex.Message);
            }
        }, error =>
        {
            if (!_catalogStatus.Text.StartsWith("已创建 iOS ", StringComparison.Ordinal))
                _catalogStatus.Text = error == "已取消。" ? "已取消。若请求已发出，请刷新列表确认结果。" : error;
        });
    }
}
