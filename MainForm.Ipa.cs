namespace IpaReleaseDesk;

internal sealed partial class MainForm
{
    private readonly IpaDropArea _ipaDropArea = new();

    private Control MakeIpaDropArea()
    {
        var browse = Command("选择 IPA…");
        browse.AccessibleName = "浏览并选择 IPA 文件";
        browse.Click += async (_, _) =>
        {
            using var dialog = new OpenFileDialog
            {
                Filter = "iOS 安装包 (*.ipa)|*.ipa", CheckFileExists = true, RestoreDirectory = true
            };
            if (File.Exists(_ipa.Text)) dialog.FileName = _ipa.Text;
            if (dialog.ShowDialog(this) == DialogResult.OK) await SelectIpaAsync(dialog.FileName);
        };

        _ipa.Margin = new Padding(0, 3, 0, 0);
        _ipa.PlaceholderText = "也可粘贴路径后按 Enter";
        _ipa.AccessibleName = "当前 IPA 文件路径";
        _ipa.TextChanged += (_, _) => _ipaDropArea.ShowPath(_ipa.Text);
        _ipa.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await SelectIpaAsync(_ipa.Text.Trim().Trim('"'));
        };
        _ipaDropArea.PathDropped += SelectIpaAsync;
        _ipaDropArea.AttachControls(_ipa, browse, _copyFiles);
        return _ipaDropArea;
    }
}
