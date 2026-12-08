using System.Reflection;
using System.Security.Cryptography;
using IpaReleaseDesk;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        var root = Directory.CreateTempSubdirectory("ipa-profile-window-");
        try
        {
            var path = Path.Combine(root.FullName, "test.dat");
            using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var first = new AccountProfile
            {
                Id = Guid.NewGuid(), Name = "Team A", IpaPath = "alpha.ipa", KeyId = "ABCDEF1234",
                Individual = true, KeyPem = signingKey.ExportPkcs8PrivateKeyPem(),
                KeyPath = Path.Combine(root.FullName, "missing-key.p8"), BundleId = "test.alpha"
            };
            var second = new AccountProfile
            {
                Id = Guid.NewGuid(), Name = "Team B", IpaPath = "beta.ipa", PasswordMode = true,
                Email = "second@example.invalid", Password = "test-only-password", BundleId = "test.beta"
            };
            var store = new ProfileStore(path);
            store.Save(new ProfileData { Profiles = [first, second], ActiveId = first.Id });

            using (var form = new MainForm(new ProfileStore(path)))
            {
                var picker = Field<ComboBox>(form, "_profilePicker");
                Check(picker.SelectedIndex == 0 && Text(form, "_ipa") == "alpha.ipa", "load selected first account");
                Check(Text(form, "_password") == "" && Text(form, "_bundle") == "test.alpha", "account A isolation");
                Check(!File.Exists(Text(form, "_key")), "private key source is absent");
                using (var api = Invoke<AppleApi>(form, "OpenApi"))
                    Check(api.CreateToken().Split('.').Length == 3, "saved private key works without source");

                Field<TextBox>(form, "_version").Text = "3.4";
                Field<TextBox>(form, "_log").Text = "alpha-only log";
                picker.SelectedIndex = 1;
                Check(picker.SelectedIndex == 1 && Text(form, "_ipa") == "beta.ipa", "switch restores second account");
                Check(Text(form, "_password") == "test-only-password" && Text(form, "_key") == "" &&
                    Text(form, "_log") == "" && Field<TabControl>(form, "_credentials").SelectedIndex == 1, "isolate credentials, mode and log");
                Check(new ProfileStore(path).Load().Profiles[0].Version == "3.4", "switch persists unsaved outgoing edits");

                Field<TextBox>(form, "_provider").Text = "provider-two";
                Field<TabControl>(form, "_credentials").SelectedIndex = 0;
                Check(Invoke<bool>(form, "TrySaveCurrentProfile"), "persist edited second account");
            }

            using (var reopened = new MainForm(new ProfileStore(path)))
            {
                Check(Field<ComboBox>(reopened, "_profilePicker").SelectedIndex == 1, "reopen remembers active account");
                Check(Text(reopened, "_provider") == "provider-two" && Text(reopened, "_password") == "test-only-password" &&
                    Field<TabControl>(reopened, "_credentials").SelectedIndex == 0, "reopen restores edited account");
                Field<ComboBox>(reopened, "_profilePicker").SelectedIndex = 0;
                Check(Text(reopened, "_version") == "3.4" && Text(reopened, "_provider") == "", "switch back restores own edits");
            }

            var damaged = Path.Combine(root.FullName, "corrupt.dat");
            File.WriteAllText(damaged, "invalid test fixture");
            using (var form = new MainForm(new ProfileStore(damaged)))
                Check(!Field<Button>(form, "_newProfile").Enabled && Text(form, "_log").Contains("原文件不会被覆盖"), "corrupt store falls back to session-only");
            Check(File.ReadAllText(damaged) == "invalid test fixture", "corrupt configuration preserved");
            Console.WriteLine("Account profile window checks passed: switch autosave, isolation, restart, cached signing key and corrupt profile fallback.");
        }
        finally
        {
            foreach (var file in root.EnumerateFiles()) file.Delete();
            root.Delete();
        }
    }

    private static T Field<T>(MainForm form, string name) => (T)typeof(MainForm)
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;

    private static T Invoke<T>(MainForm form, string name) => (T)typeof(MainForm)
        .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, null)!;

    private static string Text(MainForm form, string name) => Field<TextBox>(form, name).Text;

    private static void Check(bool value, string scenario)
    {
        if (!value) throw new InvalidOperationException("Failed profile window scenario: " + scenario);
    }
}
