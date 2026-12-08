using System.Globalization;
using System.Text;

namespace IpaReleaseDesk;

internal sealed partial class MainForm
{
    private bool HasCatalogCredentials => _keyId.Text.Trim().Length > 0 && (_keyPem.Length > 0 || _key.Text.Length > 0) &&
        (_individual.Checked || _issuer.Text.Trim().Length > 0);
    private (string KeyId, string IssuerId, bool Individual, string Pem) CurrentCatalogCredential =>
        (_keyId.Text.Trim(), _individual.Checked ? "" : _issuer.Text.Trim(), _individual.Checked, _keyPem);
    private bool CatalogCredentialMatches => _catalogCredential == CurrentCatalogCredential;

    private bool PublicNotesDirty => _selectedLocalization is { } locale && !string.Equals(
        ReleaseNotesService.NormalizeText(_whatsNew.Text), ReleaseNotesService.NormalizeText(locale.WhatsNew), StringComparison.Ordinal);

    private bool ReviewNotesDirty => _loadedReviewNotes is { Id: not null } notes && !string.Equals(
        ReleaseNotesService.NormalizeText(_reviewNotes.Text), notes.Notes, StringComparison.Ordinal);

    private bool ConfirmDiscard(string text) => MessageBox.Show(this, text, "未保存的版本资料",
        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private bool CanLeaveNotes(bool includeReview = true) => !(PublicNotesDirty || (includeReview && ReviewNotesDirty)) ||
        ConfirmDiscard("当前有尚未保存的版本资料。放弃更改？");

    private void ResetCatalogAccount()
    {
        _catalogProfileId = CurrentProfile?.Id;
        _catalogCredential = null;
        _catalogApps = [];
        ResetCatalogDetails(null);
        var message = HasCatalogCredentials ? "尚未读取应用" : "未配置 App Store Connect API Key";
        _catalogSidebar.SetMessage(message);
        _catalogStatus.Text = message;
        SetCatalogButtons(_operation is null);
    }

    private void CatalogCredentialsEdited()
    {
        if (_applyingProfile) return;
        if (_catalogCredential is null || CatalogCredentialMatches)
            _catalogStatus.Text = HasCatalogCredentials ? "可刷新应用列表" : "未配置 App Store Connect API Key";
        else _catalogStatus.Text = "API Key 已更改，请刷新应用列表。";
        SetCatalogButtons(_operation is null);
    }

    private async Task RefreshCatalogAsync()
    {
        if (_operation is not null || !CanLeaveNotes()) return;
        if (!HasCatalogCredentials)
        {
            ResetCatalogAccount();
            ShowWorkspace(false);
            _credentials.SelectedIndex = 0;
            Append("读取应用列表需要 App Store Connect API Key。");
            return;
        }

        var previousApp = _catalogSidebar.SelectedAppId;
        var previousVersion = _selectedCatalogVersion?.Id;
        var previousLanguage = _selectedLocalization?.Locale;
        var listLoaded = false;
        _catalogStatus.Text = "正在读取应用列表…";
        await RunAsync(async ct =>
        {
            using var api = OpenApi();
            var catalog = new CatalogService(api);
            var apps = await catalog.ListAppsAsync(ct);
            _catalogApps = apps;
            _catalogCredential = CurrentCatalogCredential;
            _catalogSidebar.SetApps(apps, previousApp);
            listLoaded = true;
            var selected = apps.FirstOrDefault(a => a.Id == _catalogSidebar.SelectedAppId);
            if (selected is null)
            {
                ResetCatalogDetails(null);
                _catalogStatus.Text = "此密钥未返回可访问的应用。";
                return;
            }
            await LoadAppAsync(catalog, new ReleaseNotesService(api), selected, selected.Id == previousApp ? previousVersion : null,
                selected.Id == previousApp ? previousLanguage : null, ct);
        }, error =>
        {
            if (!listLoaded)
            {
                _catalogApps = [];
                _catalogCredential = null;
                ResetCatalogDetails(null);
                _catalogSidebar.SetMessage("读取失败，可重新刷新");
            }
            _catalogStatus.Text = error;
        });
    }

    private async Task ChangeCatalogAppAsync(CatalogApp app)
    {
        if (_operation is not null || !CatalogCredentialMatches || app.Id == _selectedCatalogApp?.Id && _catalogVersions.Count != 0) return;
        if (!CanLeaveNotes())
        {
            _catalogSidebar.SetApps(_catalogApps, _selectedCatalogApp?.Id);
            return;
        }
        await RunAsync(async ct =>
        {
            using var api = OpenApi();
            await LoadAppAsync(new CatalogService(api), new ReleaseNotesService(api), app, null, null, ct);
        }, error => _catalogStatus.Text = error);
    }

    private async Task LoadAppAsync(CatalogService catalog, ReleaseNotesService notes, CatalogApp app,
        string? preferredVersion, string? preferredLanguage, CancellationToken ct)
    {
        ResetCatalogDetails(app);
        _catalogStatus.Text = $"正在读取 {app.Name} 的资料…";
        var details = await catalog.GetDetailsAsync(app.Id, ct);
        _catalogVersions = details.Versions;
        var live = details.Versions.FirstOrDefault(v => v.IsLive);
        _liveVersion.ForeColor = live is not null && details.HasAvailableTerritory is true ? Green : Ink;
        _liveVersion.Text = live is null ? "没有可确认的上架版本" : details.HasAvailableTerritory switch
        {
            true => live.Number + " · 至少一个地区可用",
            false => live.Number + " · 未发现可用地区",
            null => live.Number + " · 地区未确认"
        };
        _latestVersion.Text = details.Versions.FirstOrDefault()?.Number ?? "—";
        _versionCount.Text = details.Versions.Count.ToString(CultureInfo.CurrentCulture);
        _appMetadata.Text = FormatAppInfo(app, details.AppInfos);
        if (details.Warnings.Count > 0)
            _appMetadata.AppendText(Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, details.Warnings));
        var version = details.Versions.FirstOrDefault(v => v.Id == preferredVersion) ?? live ?? details.Versions.FirstOrDefault();
        _settingCatalog = true;
        try
        {
            foreach (var item in details.Versions) AddVersionRow(item);
            SelectVersionRow(version?.Id);
        }
        finally { _settingCatalog = false; }
        if (version is not null) await LoadVersionAsync(catalog, notes, version, preferredLanguage, ct);
        else _catalogStatus.Text = "此应用没有 iOS 商店版本。";
        if (details.Warnings.Count > 0) _catalogStatus.Text += " · 部分资料未读取，见「应用信息」";
    }

    private void AddVersionRow(CatalogVersion item, bool first = false)
    {
        object[] values = [item.Number, VersionState(item.State), ReleaseType(item.ReleaseType), UtcDate(item.CreatedDate)];
        if (first) _versionsGrid.Rows.Insert(0, values);
        var index = first ? 0 : _versionsGrid.Rows.Add(values);
        var row = _versionsGrid.Rows[index];
        row.Tag = item;
        row.Cells[1].ToolTipText = item.State;
        if (item.IsLive) row.Cells[1].Style.ForeColor = Green;
    }

    private async Task ChangeCatalogVersionAsync(CatalogVersion version)
    {
        if (_operation is not null || !CatalogCredentialMatches) return;
        var previous = _selectedCatalogVersion?.Id;
        if (!CanLeaveNotes())
        {
            _settingCatalog = true;
            try { SelectVersionRow(previous); }
            finally { _settingCatalog = false; }
            return;
        }
        await RunAsync(async ct =>
        {
            using var api = OpenApi();
            await LoadVersionAsync(new CatalogService(api), new ReleaseNotesService(api), version, _selectedLocalization?.Locale, ct);
        }, error => _catalogStatus.Text = error);
    }

    private void SelectVersionRow(string? id)
    {
        var row = _versionsGrid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => (r.Tag as CatalogVersion)?.Id == id);
        _versionsGrid.ClearSelection();
        if (row is null) return;
        _versionsGrid.CurrentCell = row.Cells[0];
        row.Selected = true;
    }

    private async Task LoadVersionAsync(CatalogService catalog, ReleaseNotesService notes, CatalogVersion version,
        string? preferredLanguage, CancellationToken ct)
    {
        ResetVersionDetails(version);
        _catalogStatus.Text = $"正在读取版本 {version.Number}…";
        _catalogLocalizations = await catalog.GetVersionLocalizationsAsync(version.Id, ct);
        var preferred = _catalogLocalizations.FirstOrDefault(l => l.Locale == preferredLanguage) ??
            _catalogLocalizations.FirstOrDefault(l => l.Locale == _selectedCatalogApp?.PrimaryLocale) ?? _catalogLocalizations.FirstOrDefault();
        _settingCatalog = true;
        try
        {
            _localePicker.Items.AddRange(_catalogLocalizations.Select(l => new Language(l)).Cast<object>().ToArray());
            if (preferred is not null)
                _localePicker.SelectedItem = _localePicker.Items.Cast<Language>().First(i => i.Value.Id == preferred.Id);
            FillLocalization(preferred);
        }
        finally { _settingCatalog = false; }

        _catalogStatus.Text = $"版本 {version.Number} · {_catalogLocalizations.Count} 项语言资料";
        if (_catalogTabs.SelectedTab == _reviewTab)
        {
            try { await ReadPrivateNotesAsync(notes, version, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _reviewHint.Text = "审核备注未读取，可重试";
                _catalogStatus.Text = ex.Message;
            }
        }
    }

    private void ResetCatalogDetails(CatalogApp? app)
    {
        _selectedCatalogApp = app;
        _catalogVersions = [];
        _appName.Text = app?.Name ?? "应用概览";
        _appIdentity.Text = app is null ? "" : $"{app.BundleId}  ·  Apple ID {app.Id}  ·  SKU {ShownText(app.Sku)}";
        _liveVersion.Text = _versionCount.Text = _latestVersion.Text = "—";
        _liveVersion.ForeColor = Ink;
        _appMetadata.Clear();
        _settingCatalog = true;
        try { _versionsGrid.Rows.Clear(); }
        finally { _settingCatalog = false; }
        ResetVersionDetails(null);
    }

    private void ResetVersionDetails(CatalogVersion? version)
    {
        _selectedCatalogVersion = version;
        _catalogLocalizations = [];
        _loadedReviewNotes = null;
        _reviewReadAttempted = false;
        _reviewNotes.Clear();
        _reviewHint.Text = version is null ? "未选择版本" : "仅 Apple 审核团队可见";
        _settingCatalog = true;
        try
        {
            _localePicker.Items.Clear();
            FillLocalization(null);
        }
        finally { _settingCatalog = false; }
    }

    private void FillLocalization(CatalogLocalization? localization)
    {
        _selectedLocalization = localization;
        _whatsNew.Text = ToWindowsLines(localization?.WhatsNew ?? "");
        if (_selectedCatalogVersion is not { } version)
        {
            _storeMetadata.Clear();
            _whatsHint.Text = "未选择版本";
        }
        else
        {
            _storeMetadata.Text = localization is null ? "没有读取到此版本的商店语言资料。" : FormatVersionInfo(version, localization);
            _whatsHint.Text = localization is null ? "没有可用的商店语言资料" : !EditableVersion(version)
                ? $"{version.Number} · {localization.Locale} · 版本资料只读"
                : HasPriorPublishedVersion(version)
                    ? $"{version.Number} · {localization.Locale} · 公开 · 更新版本必填"
                    : $"{version.Number} · {localization.Locale} · 未找到先前发布的版本";
        }
        SetCatalogButtons(_operation is null);
    }

    private async Task LoadPrivateNotesAsync()
    {
        if (!CatalogCredentialMatches || _selectedCatalogVersion is not { } version) return;
        _reviewHint.Text = "正在读取审核备注…";
        await RunAsync(async ct =>
        {
            using var api = OpenApi();
            await ReadPrivateNotesAsync(new ReleaseNotesService(api), version, ct);
            _catalogStatus.Text = $"已读取版本 {version.Number} 的审核备注。";
        }, error =>
        {
            _reviewHint.Text = "审核备注未读取，可重试";
            _catalogStatus.Text = error;
        });
    }

    private async Task ReadPrivateNotesAsync(ReleaseNotesService notes, CatalogVersion version, CancellationToken ct)
    {
        _reviewReadAttempted = true;
        _loadedReviewNotes = await notes.GetReviewNotesAsync(version.Id, ct);
        _reviewNotes.Text = ToWindowsLines(_loadedReviewNotes.Notes);
        _reviewHint.Text = _loadedReviewNotes.Id is null ? "请先在 App Store Connect 填写审核联系资料" : $"{version.Number} · 仅 Apple 审核团队可见 · 新功能或改动请写明测试步骤";
    }

    private async Task SavePublicNotesAsync()
    {
        if (!CatalogCredentialMatches || _selectedCatalogVersion is not { } version || _selectedLocalization is not { } locale ||
            !EditableVersion(version) || !HasPriorPublishedVersion(version) || !PublicNotesDirty) return;
        var text = ReleaseNotesService.NormalizeText(_whatsNew.Text);
        if (string.IsNullOrWhiteSpace(text))
        {
            _catalogStatus.Text = "请输入公开更新说明。";
            return;
        }
        await RunAsync(async ct =>
        {
            using var api = OpenApi();
            var latest = (await new CatalogService(api).GetVersionLocalizationsAsync(version.Id, ct)).FirstOrDefault(l => l.Id == locale.Id);
            if (latest is null || ReleaseNotesService.NormalizeText(latest.WhatsNew) != ReleaseNotesService.NormalizeText(locale.WhatsNew))
                throw new InvalidOperationException("Apple 上的公开更新说明已变更。请先复制当前草稿，再刷新并核对。");
            await new ReleaseNotesService(api).SaveWhatsNewAsync(locale.Id, text, ct);
            var revised = latest with { WhatsNew = text };
            _catalogLocalizations = _catalogLocalizations.Select(l => l.Id == revised.Id ? revised : l).ToArray();
            _settingCatalog = true;
            try
            {
                var index = _localePicker.SelectedIndex;
                if (index >= 0)
                {
                    _localePicker.Items.RemoveAt(index);
                    _localePicker.Items.Insert(index, new Language(revised));
                    _localePicker.SelectedIndex = index;
                }
                FillLocalization(revised);
            }
            finally { _settingCatalog = false; }
            _catalogStatus.Text = $"已将 {version.Number} · {locale.Locale} 的公开更新说明保存到 Apple。";
        }, error => _catalogStatus.Text = error);
    }

    private async Task SavePrivateNotesAsync()
    {
        if (!CatalogCredentialMatches || _selectedCatalogVersion is not { } version || _loadedReviewNotes is not { Id: not null } notes || !ReviewNotesDirty) return;
        var text = ReleaseNotesService.NormalizeText(_reviewNotes.Text);
        await RunAsync(async ct =>
        {
            using var api = OpenApi();
            var service = new ReleaseNotesService(api);
            await service.SaveReviewNotesAsync(version.Id, notes, text, ct);
            _loadedReviewNotes = notes with { Notes = text };
            _catalogStatus.Text = $"已将 {version.Number} 的审核备注保存到 Apple。";
        }, error => _catalogStatus.Text = error);
    }

    private void UseCatalogVersion()
    {
        if (!CatalogCredentialMatches || _selectedCatalogApp is not { } app || _selectedCatalogVersion is not { } version) return;
        var keepBuild = _bundle.Text.Trim() == app.BundleId && _version.Text.Trim() == version.Number;
        FillIdentity(app.BundleId, version.Number, keepBuild ? _build.Text : "");
        ShowWorkspace(false);
        if (!keepBuild) _build.Focus();
    }

    private void SetCatalogButtons(bool idle)
    {
        _catalogSidebar.SetLoading(!idle);
        var active = idle && CatalogCredentialMatches;
        _versionsGrid.Enabled = active;
        _localePicker.Enabled = idle && _localePicker.Items.Count > 0;
        _catalogTabs.Enabled = idle;
        _newVersion.Enabled = active && _selectedCatalogApp is not null;
        _useVersion.Enabled = active && _selectedCatalogVersion is not null;
        _catalogCancel.Enabled = !idle;
        var version = _selectedCatalogVersion;
        var publicEditable = version is not null && _selectedLocalization is not null && EditableVersion(version) && HasPriorPublishedVersion(version);
        var reviewEditable = _loadedReviewNotes?.Id is not null;
        _whatsNew.ReadOnly = !active || !publicEditable;
        _reviewNotes.ReadOnly = !active || !reviewEditable;
        var publicCount = ReleaseNotesService.NormalizeText(_whatsNew.Text).EnumerateRunes().Count();
        var reviewCount = Encoding.UTF8.GetByteCount(ReleaseNotesService.NormalizeText(_reviewNotes.Text));
        _whatsCount.Text = _selectedLocalization is null ? "" : $"{publicCount:N0} / {ReleaseNotesService.WhatsNewMaxCharacters:N0} 字符";
        _whatsCount.ForeColor = publicCount > ReleaseNotesService.WhatsNewMaxCharacters ? Amber : Muted;
        _reviewCount.Text = _loadedReviewNotes is null ? "" : $"{reviewCount:N0} / {ReleaseNotesService.ReviewNotesMaxBytes:N0} 字节";
        _reviewCount.ForeColor = reviewCount > ReleaseNotesService.ReviewNotesMaxBytes ? Amber : Muted;
        _saveWhatsNew.Enabled = active && publicEditable && PublicNotesDirty && publicCount <= ReleaseNotesService.WhatsNewMaxCharacters;
        _saveReviewNotes.Enabled = active && reviewEditable && ReviewNotesDirty && reviewCount <= ReleaseNotesService.ReviewNotesMaxBytes;
        _loadReviewNotes.Enabled = active && version is not null;
    }

    private bool HasPriorPublishedVersion(CatalogVersion selected) => _catalogVersions.Any(v => v.Id != selected.Id &&
        (PublishedState(v.State) || PublishedState(v.LegacyState)) &&
        (!Version.TryParse(v.Number, out var historic) || !Version.TryParse(selected.Number, out var target) || historic < target));

    private static bool PublishedState(string? state) => state is "READY_FOR_DISTRIBUTION" or "READY_FOR_SALE" or
        "REPLACED_WITH_NEW_VERSION" or "REMOVED_FROM_SALE" or "DEVELOPER_REMOVED_FROM_SALE";

    private static bool EditableVersion(CatalogVersion version) =>
        version.State is "PREPARE_FOR_SUBMISSION" or "READY_FOR_REVIEW" or "DEVELOPER_REJECTED" or "REJECTED" or
            "METADATA_REJECTED" or "INVALID_BINARY";

    private static string FormatVersionInfo(CatalogVersion version, CatalogLocalization locale) => string.Join(Environment.NewLine,
        $"版本 {version.Number} · {locale.Locale}",
        $"状态：{VersionState(version.State)}    发布方式：{ReleaseType(version.ReleaseType)}",
        $"创建日期（UTC）：{UtcDate(version.CreatedDate)}",
        $"最早可发布日期（UTC）：{UtcDate(version.EarliestReleaseDate)}",
        "", "描述", ToWindowsLines(ShownText(locale.Description)), "", "宣传文本", ToWindowsLines(ShownText(locale.PromotionalText)),
        "", $"关键词：{ShownText(locale.Keywords)}", $"支持 URL：{ShownText(locale.SupportUrl)}", $"营销 URL：{ShownText(locale.MarketingUrl)}");

    private static string FormatAppInfo(CatalogApp app, IReadOnlyList<CatalogAppInfo> infos)
    {
        var lines = new List<string> { $"Apple ID：{app.Id}", $"Bundle ID：{app.BundleId}", $"SKU：{ShownText(app.Sku)}", $"主要语言：{ShownText(app.PrimaryLocale)}" };
        foreach (var info in infos)
        {
            lines.AddRange(["", $"资料状态：{VersionState(info.State)}", $"主分类：{ShownText(info.PrimaryCategory)}",
                $"次分类：{ShownText(info.SecondaryCategory)}"]);
            foreach (var locale in info.Localizations)
                lines.AddRange(["", $"[{locale.Locale}] {ShownText(locale.Name)}", $"副标题：{ShownText(locale.Subtitle)}",
                    $"隐私政策 URL：{ShownText(locale.PrivacyPolicyUrl)}"]);
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string VersionState(string state) => state switch
    {
        "PREPARE_FOR_SUBMISSION" => "准备提交", "READY_FOR_REVIEW" => "待提交审核",
        "WAITING_FOR_REVIEW" => "等待审核", "IN_REVIEW" => "正在审核", "ACCEPTED" => "已接受",
        "PENDING_DEVELOPER_RELEASE" => "待开发者发布", "PENDING_APPLE_RELEASE" => "待 Apple 发布",
        "PROCESSING_FOR_DISTRIBUTION" or "PROCESSING_FOR_APP_STORE" => "正在处理以供分发",
        "READY_FOR_DISTRIBUTION" or "READY_FOR_SALE" => "可分发",
        "PREORDER_READY_FOR_SALE" => "可预订", "REPLACED_WITH_NEW_VERSION" => "已被新版替换",
        "REMOVED_FROM_SALE" or "DEVELOPER_REMOVED_FROM_SALE" => "已下架",
        "DEVELOPER_REJECTED" => "开发者已撤回", "REJECTED" => "审核被拒",
        "METADATA_REJECTED" => "资料被拒", "INVALID_BINARY" => "构建无效",
        "WAITING_FOR_EXPORT_COMPLIANCE" => "等待出口合规", _ => ShownText(state)
    };

    private static string ReleaseType(string type) => type switch
    {
        "MANUAL" => "手动发布", "AFTER_APPROVAL" => "批准后自动发布", "SCHEDULED" => "定时发布", _ => ShownText(type)
    };

    private static string UtcDate(string? date) => DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
        ? value.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "—";
    private static string ShownText(string value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
    private static string ToWindowsLines(string text) => ReleaseNotesService.NormalizeText(text).Replace("\n", Environment.NewLine, StringComparison.Ordinal);

    private sealed record Language(CatalogLocalization Value)
    {
        public override string ToString() => Value.Locale;
    }
}
