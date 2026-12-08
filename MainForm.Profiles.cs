using System.Drawing;

namespace IpaReleaseDesk;

internal sealed partial class MainForm
{
    private readonly ProfileStore _profileStore;
    private readonly ComboBox _profilePicker = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top,
        Margin = new(0, 3, 6, 0), AccessibleName = "账号档案", MaxDropDownItems = 15 };
    private readonly Button _newProfile = Command("新建");
    private readonly Button _renameProfile = Command("重命名");
    private readonly Button _deleteProfile = Command("删除");
    private readonly Button _copyFiles = Command("保留文件副本");
    private readonly Button _clearKey = Command("移除密钥");
    private readonly ToolTip _profileTips = new();
    private readonly System.Windows.Forms.Timer _profileTimer = new() { Interval = 550 };
    private ProfileData _profiles = new();
    private bool _profileStorageAvailable;
    private bool _applyingProfile;
    private string? _profileSaveError;
    private string _keyPem = "";

    private AccountProfile? CurrentProfile => _profiles.Profiles.FirstOrDefault(p => p.Id == _profiles.ActiveId);

    private TableLayoutPanel MakeProfileRow()
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, Margin = Padding.Empty };
        FillRow(row);
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _profilePicker.Dock = DockStyle.None;
        _profilePicker.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _profilePicker.Margin = new Padding(0, 0, 6, 0);
        row.Controls.Add(Label("账号档案", Muted), 0, 0);
        row.Controls.Add(_profilePicker, 1, 0);
        var buttons = new[] { _newProfile, _renameProfile, _deleteProfile };
        for (var i = 0; i < buttons.Length; i++)
        {
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 82));
            buttons[i].Anchor = AnchorStyles.Left | AnchorStyles.Right;
            buttons[i].MinimumSize = new(0, 28);
            buttons[i].Margin = new(0, 0, i == buttons.Length - 1 ? 0 : 6, 0);
            row.Controls.Add(buttons[i], i + 2, 0);
        }

        _profileTips.SetToolTip(_profilePicker, "切换 App Store Connect 账号档案");
        _profileTips.SetToolTip(_copyFiles, "保留当前 IPA 和可用的 AppStoreInfo.plist 副本");
        _profileTips.SetToolTip(_clearKey, "从当前档案移除已保存的私钥");
        return row;
    }

    private void InitializeProfiles()
    {
        string? loadError = null;
        try
        {
            _profiles = _profileStore.Load();
            _profileStorageAvailable = true;
        }
        catch (Exception ex) when (IsProfileError(ex))
        {
            loadError = ex.Message;
        }

        if (_profiles.Profiles.Count > 0)
            _profiles = _profiles with { ActiveId = _profiles.ActiveId ?? _profiles.Profiles[0].Id };
        else
        {
            var initial = new AccountProfile { Id = Guid.NewGuid(), Name = "默认账号" };
            _profiles = new ProfileData { Profiles = [initial], ActiveId = initial.Id };
        }

        ReloadProfiles();
        if (loadError is not null) Append("本机账号档案未加载，原文件不会被覆盖。当前输入仅在本窗口有效。" + Environment.NewLine + loadError);

        _profilePicker.SelectedIndexChanged += (_, _) => SwitchProfile();
        _newProfile.Click += (_, _) => CreateProfile();
        _renameProfile.Click += (_, _) => RenameProfile();
        _deleteProfile.Click += (_, _) => DeleteProfile();
        _copyFiles.Click += async (_, _) => await RunAsync(CopyProfileFilesAsync);
        _clearKey.Click += (_, _) => RemovePrivateKey();
        _profileTimer.Tick += (_, _) => TrySaveCurrentProfile();
        foreach (var field in new[] { _ipa, _keyId, _issuer, _email, _password, _transporter, _description, _provider, _bundle, _version, _build })
            field.TextChanged += (_, _) => ScheduleProfileSave();
        _individual.CheckedChanged += (_, _) => ScheduleProfileSave();
        _credentials.SelectedIndexChanged += (_, _) => ScheduleProfileSave();
        foreach (var field in new[] { _keyId, _issuer })
            field.TextChanged += (_, _) => CatalogCredentialsEdited();
        _individual.CheckedChanged += (_, _) => CatalogCredentialsEdited();
        _ipa.TextChanged += (_, _) =>
        {
            if (_applyingProfile) return;
            _lastUpload = null;
            FillIdentity("", "", "");
            SetProfileButtons(_operation is null);
        };
    }

    private void SetProfileButtons(bool idle)
    {
        var manage = idle && _profileStorageAvailable;
        var hasProfile = CurrentProfile is not null;
        _profilePicker.Enabled = manage && _profiles.Profiles.Count > 1;
        _newProfile.Enabled = manage && _profiles.Profiles.Count < 256;
        _renameProfile.Enabled = _deleteProfile.Enabled = manage && hasProfile;
        _copyFiles.Enabled = manage && hasProfile && !string.IsNullOrWhiteSpace(_ipa.Text);
        _clearKey.Enabled = idle && _keyPem.Length != 0;
    }

    private void ScheduleProfileSave()
    {
        if (_applyingProfile || !_profileStorageAvailable) return;
        _profileTimer.Stop();
        _profileTimer.Start();
    }

    private AccountProfile CaptureProfile(AccountProfile profile) => profile with
    {
        PasswordMode = !UsingKey,
        IpaPath = _ipa.Text,
        KeyId = _keyId.Text,
        IssuerId = _issuer.Text,
        Individual = _individual.Checked,
        KeyPath = _key.Text,
        KeyPem = _keyPem,
        Email = _email.Text,
        Password = _password.Text,
        TransporterPath = _transporter.Text,
        DescriptionPath = _description.Text,
        Provider = _provider.Text,
        BundleId = _bundle.Text,
        Version = _version.Text,
        BuildNumber = _build.Text
    };

    private ProfileData WithCurrent(AccountProfile profile) => _profiles with
    {
        Profiles = _profiles.Profiles.Select(p => p.Id == profile.Id ? profile : p).ToList()
    };

    private bool TrySaveCurrentProfile()
    {
        _profileTimer.Stop();
        if (!_profileStorageAvailable || CurrentProfile is not { } profile) return false;
        var edited = CaptureProfile(profile);
        return edited == profile || CommitProfiles(WithCurrent(edited));
    }

    private bool CommitProfiles(ProfileData data)
    {
        try
        {
            _profileStore.Save(data);
            _profiles = data;
            if (_profileSaveError is not null) _status.Text = "账号档案已保存";
            _profileSaveError = null;
            return true;
        }
        catch (Exception ex) when (IsProfileError(ex))
        {
            if (_profileSaveError != ex.Message) Append("未能保存账号档案：" + ex.Message);
            _profileSaveError = ex.Message;
            _status.Text = "账号档案未保存";
            return false;
        }
    }

    private void SwitchProfile()
    {
        if (_applyingProfile || _profilePicker.SelectedItem is not AccountProfile selected || selected.Id == _profiles.ActiveId)
            return;
        if (!CanLeaveNotes() || !TrySaveCurrentProfile() || !CommitProfiles(_profiles with { ActiveId = selected.Id }))
        {
            _applyingProfile = true;
            try { _profilePicker.SelectedItem = _profilePicker.Items.Cast<AccountProfile>().FirstOrDefault(p => p.Id == _profiles.ActiveId); }
            finally { _applyingProfile = false; }
            return;
        }
        ReloadProfiles(clearLog: true);
    }

    private void CreateProfile()
    {
        if (!CanLeaveNotes() || !TrySaveCurrentProfile() || AskProfileName("新建账号档案", "", null) is not { } name) return;
        var profile = new AccountProfile { Id = Guid.NewGuid(), Name = name };
        if (CommitProfiles(new ProfileData { Profiles = [.. _profiles.Profiles, profile], ActiveId = profile.Id }))
            ReloadProfiles(clearLog: true);
    }

    private void RenameProfile()
    {
        if (!TrySaveCurrentProfile() || CurrentProfile is not { } current ||
            AskProfileName("重命名账号档案", current.Name, current.Id) is not { } name || name == current.Name) return;
        if (CommitProfiles(WithCurrent(current with { Name = name }))) ReloadProfiles();
    }

    private void DeleteProfile()
    {
        if (CurrentProfile is not { } current || !CanLeaveNotes()) return;
        if (MessageBox.Show(this, $"删除「{current.Name}」？这会移除该档案保存的密钥、密码和本机文件副本。原始 IPA 和原始 .p8 文件不受影响。",
            "删除账号档案", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var remaining = _profiles.Profiles.Where(p => p.Id != current.Id).ToList();
        if (remaining.Count == 0) remaining.Add(new AccountProfile { Id = Guid.NewGuid(), Name = "默认账号" });
        if (!CommitProfiles(new ProfileData { Profiles = remaining, ActiveId = remaining[0].Id })) return;
        _profileTimer.Stop();
        ReloadProfiles(clearLog: true);
        CleanupCopies(() => ProfileFiles.RemoveAll(current.Id));
    }

    private void ReloadProfiles(bool clearLog = false)
    {
        _profileTimer.Stop();
        if (clearLog)
        {
            _log.Clear();
            _lastUpload = null;
            _progress.Value = 0;
            _status.Text = "就绪";
        }
        _applyingProfile = true;
        try
        {
            _profilePicker.BeginUpdate();
            try
            {
                _profilePicker.Items.Clear();
                _profilePicker.Items.AddRange(_profiles.Profiles.Cast<object>().ToArray());
                _profilePicker.SelectedItem = CurrentProfile;
            }
            finally { _profilePicker.EndUpdate(); }

            if (CurrentProfile is not { } profile) return;
            _credentials.SelectedIndex = profile.PasswordMode ? 1 : 0;
            _ipa.Text = profile.IpaPath;
            _keyId.Text = profile.KeyId;
            _issuer.Text = profile.IssuerId;
            _individual.Checked = profile.Individual;
            _key.Text = profile.KeyPath;
            _keyPem = profile.KeyPem;
            _email.Text = profile.Email;
            _password.Text = profile.Password;
            _transporter.Text = profile.TransporterPath.Length == 0 ? TransporterUploader.Detect() ?? "" : profile.TransporterPath;
            _description.Text = profile.DescriptionPath;
            _provider.Text = profile.Provider;
            FillIdentity(profile.BundleId, profile.Version, profile.BuildNumber);
        }
        finally
        {
            _applyingProfile = false;
            SetEnabled();
        }
        if (_catalogProfileId != CurrentProfile?.Id)
        {
            ResetCatalogAccount();
            if (_catalogVisible && HasCatalogCredentials && Visible && IsHandleCreated) BeginInvoke(async () => await RefreshCatalogAsync());
        }
    }

    private string? AskProfileName(string title, string value, Guid? editing)
    {
        using var dialog = new Form { Text = title, ClientSize = new Size(420, 112), AutoScaleMode = AutoScaleMode.Font,
            StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, ShowInTaskbar = false,
            MaximizeBox = false, MinimizeBox = false, Font = Font };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), ColumnCount = 1, RowCount = 3 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var input = Input("档案名称");
        input.Text = value;
        input.MaxLength = 100;
        input.Margin = Padding.Empty;
        var confirm = Command("确定");
        var cancel = Command("取消");
        cancel.DialogResult = DialogResult.Cancel;
        confirm.Click += (_, _) =>
        {
            var name = input.Text.Trim();
            if (name.Length == 0 || name.Any(char.IsControl) || _profiles.Profiles.Any(p => p.Id != editing &&
                    string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(dialog, "请输入一个有效且不重复的档案名称。", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            dialog.DialogResult = DialogResult.OK;
        };
        var actions = Actions(confirm, cancel);
        foreach (var b in new[] { confirm, cancel }) b.MinimumSize = new(80, 25);
        layout.Controls.Add(Label("档案名称", Muted), 0, 0);
        layout.Controls.Add(input, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        dialog.Controls.Add(layout);
        dialog.AcceptButton = confirm;
        dialog.CancelButton = cancel;
        dialog.Shown += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog(this) == DialogResult.OK ? input.Text.Trim() : null;
    }

    private void PickPrivateKey()
    {
        using var dialog = new OpenFileDialog { Filter = "App Store Connect 私钥 (*.p8)|*.p8", CheckFileExists = true, RestoreDirectory = true };
        if (File.Exists(_key.Text)) dialog.FileName = _key.Text;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (!CanLeaveNotes()) return;
        try
        {
            using var file = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > 4096) throw new ArgumentException("所选 .p8 文件过大，请检查文件。");
            using var reader = new StreamReader(file);
            var pem = reader.ReadToEnd();
            AppleApi.ValidatePem(pem);
            var previous = _key.Text;
            _key.Text = dialog.FileName;
            _keyPem = pem;
            var name = Path.GetFileNameWithoutExtension(dialog.FileName);
            if (name.StartsWith("AuthKey_", StringComparison.OrdinalIgnoreCase) && name.Length == 18 && name[8..].All(char.IsAsciiLetterOrDigit))
                _keyId.Text = name[8..];
            else if (previous.Length > 0 && !string.Equals(previous, _key.Text, StringComparison.OrdinalIgnoreCase))
                _keyId.Clear();
            _lastUpload = null;
            ResetCatalogAccount();
            if (_profileStorageAvailable && TrySaveCurrentProfile()) Append("已将私钥加密保存到当前账号档案。");
        }
        catch (Exception ex) when (IsProfileError(ex))
        {
            Append("未能载入私钥：" + ex.Message);
        }
        SetProfileButtons(_operation is null);
    }

    private void RemovePrivateKey()
    {
        if (!CanLeaveNotes()) return;
        var path = _key.Text;
        var pem = _keyPem;
        _key.Clear();
        _keyPem = "";
        if (_profileStorageAvailable && !TrySaveCurrentProfile())
        {
            _key.Text = path;
            _keyPem = pem;
        }
        else
        {
            ResetCatalogAccount();
            Append("已移除当前档案中的私钥。");
        }
        SetProfileButtons(_operation is null);
    }

    private async Task CopyProfileFilesAsync(CancellationToken ct)
    {
        if (CurrentProfile is not { } profile || !TrySaveCurrentProfile())
            throw new InvalidOperationException("请先保存当前账号档案。");
        var oldIpa = _ipa.Text;
        var oldDescription = _description.Text;
        var identity = (_bundle.Text, _version.Text, _build.Text);
        var receipt = _lastUpload;
        Append("正在复制当前 IPA 到账号档案…");
        var copies = await ProfileFiles.CopyAsync(profile.Id, oldIpa, oldDescription, ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            ApplyFilePaths(copies.IpaPath, copies.DescriptionPath);
            if (!TrySaveCurrentProfile()) throw new IOException("文件副本未能保存到账号档案。");
        }
        catch
        {
            ApplyFilePaths(oldIpa, oldDescription);
            CleanupCopies(() => ProfileFiles.RemoveCopies(profile.Id, copies));
            throw;
        }

        CleanupCopies(() => ProfileFiles.RemoveCopies(profile.Id, new StoredProfileFiles(oldIpa, oldDescription)));
        Append("已保留文件副本，当前档案将使用副本。");
        return;

        void ApplyFilePaths(string ipa, string description)
        {
            _applyingProfile = true;
            try
            {
                _ipa.Text = ipa;
                _description.Text = description;
                FillIdentity(identity.Item1, identity.Item2, identity.Item3);
                _lastUpload = receipt;
            }
            finally { _applyingProfile = false; }
        }
    }

    private void CleanupCopies(Action cleanup)
    {
        try { cleanup(); }
        catch (Exception ex) when (IsProfileError(ex)) { Append("部分本机文件副本未能清理：" + ex.Message); }
    }

    private static bool IsProfileError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException;
}
