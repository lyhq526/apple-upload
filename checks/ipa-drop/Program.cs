using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using IpaReleaseDesk;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var root = Directory.CreateTempSubdirectory("ipa-drop-check-");
        try
        {
            var ipa = Path.Combine(root.FullName, "Focus_Release.IPA");
            var broken = Path.Combine(root.FullName, "Broken.ipa");
            using (var archive = ZipFile.Open(ipa, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("Payload/Focus.app/Info.plist").Open()))
                writer.Write("""
                    <plist version="1.0"><dict>
                    <key>CFBundleIdentifier</key><string>com.example.focus</string>
                    <key>CFBundleShortVersionString</key><string>3.2</string>
                    <key>CFBundleVersion</key><string>114</string>
                    </dict></plist>
                    """);
            File.WriteAllText(broken, "Not a ZIP file");
            using var http = new HttpClient(new DenyNetwork());
            using var form = new MainForm(new ProfileStore(Path.Combine(root.FullName, "profiles.dat")), http);
            Exception? failure = null;
            form.Shown += async (_, _) =>
            {
                try { await CheckWindowAsync(form, ipa, broken, args.FirstOrDefault()); }
                catch (Exception ex) { failure = ex; }
                finally { form.Close(); }
            };
            Application.Run(form);
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            Console.WriteLine("IPA drop checks passed: target area, file filtering, metadata, rejected selection, no upload, and both credential tabs fit.");
        }
        finally
        {
            foreach (var file in root.EnumerateFiles()) file.Delete();
            root.Delete();
        }
    }

    private static async Task CheckWindowAsync(MainForm form, string ipa, string broken, string? preview)
    {
        await Task.Yield();
        typeof(MainForm).GetMethod("ShowWorkspace", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, [false]);
        form.Size = form.MinimumSize;
        var target = Field<IpaDropArea>(form, "_ipaDropArea");
        var path = Field<TextBox>(form, "_ipa");
        var log = Field<TextBox>(form, "_log");
        var copy = Field<Button>(form, "_copyFiles");
        var credentials = Field<TabControl>(form, "_credentials");
        var scale = form.DeviceDpi / 96f;
        Check(target.Height >= 195 * scale && target.Width >= 300 * scale, "card is a large target at the minimum window size");
        Check(target.AllowDrop && path.AllowDrop, "card and its text field accept drag events");
        foreach (var control in new Control[] { target, path, copy, credentials, Field<TextBox>(form, "_key"), log }) CheckFits(control);
        credentials.SelectedIndex = 1;
        foreach (var name in new[] { "_email", "_password", "_transporter", "_description", "_provider" }) CheckFits(Field<Control>(form, name));
        credentials.SelectedIndex = 0;
        Check(!copy.Enabled, "no copy before selection");
        Check(log.Height >= 70 * scale, "log remains usable");
        Capture(form, preview, "ipa-drop-empty.png");

        var drag = Fire(target, "DragEnter", Data(ipa));
        Check(drag.Effect == DragDropEffects.Copy, "the card accepts one .IPA path");
        var multi = Data(ipa, broken);
        Check(Fire(target, "DragOver", multi).Effect == DragDropEffects.None, "reject multiple paths before drop");
        Check(Fire(target, "DragDrop", multi).Effect == DragDropEffects.None, "revalidate multiple paths on drop");
        Check(Fire(path, "DragEnter", Data(ipa + ".txt")).Effect == DragDropEffects.None, "reject wrong extension over child input");
        Check(Fire(target, "DragEnter", Data(ipa), DragDropEffects.Move).Effect == DragDropEffects.None, "request copy without moving source");
        Check(Fire(target, "DragEnter", new DataObject(DataFormats.Text, ipa)).Effect == DragDropEffects.None, "do not treat arbitrary plain text as an OS file drop");

        Check(Fire(path, "DragDrop", Data(ipa)).Effect == DragDropEffects.Copy, "valid file can be dropped on child input");
        await WaitForOperationAsync(form);
        Check(path.Text == ipa && copy.Enabled, "path is selected and file copy remains available");
        Check(Field<TextBox>(form, "_bundle").Text == "com.example.focus" && Field<TextBox>(form, "_version").Text == "3.2" &&
            Field<TextBox>(form, "_build").Text == "114", "metadata populated without upload");
        Capture(form, preview, "ipa-drop-selected.png");

        Fire(target, "DragDrop", Data(broken));
        await WaitForOperationAsync(form);
        Check(path.Text == ipa && Field<TextBox>(form, "_version").Text == "3.2" && Field<Label>(form, "_status").Text == "操作失败",
            "a broken replacement leaves the previous verified selection usable and reports failure");
    }

    private static DragEventArgs Fire(Control control, string kind, DataObject data, DragDropEffects effect = DragDropEffects.Copy)
    {
        var args = new DragEventArgs(data, 0, 0, 0, effect, DragDropEffects.None);
        typeof(Control).GetMethod("On" + kind, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, [args]);
        return args;
    }

    private static DataObject Data(params string[] files)
    {
        var drag = new DataObject();
        drag.SetData(DataFormats.FileDrop, autoConvert: false, files);
        return drag;
    }

    private static async Task WaitForOperationAsync(MainForm form)
    {
        for (var i = 0; i < 250 && Field<CancellationTokenSource?>(form, "_operation") is not null; i++) await Task.Delay(20);
        Check(Field<CancellationTokenSource?>(form, "_operation") is null, "IPA read finishes locally");
    }

    private static void CheckFits(Control control)
    {
        Check(control.Visible && control.Width > 0 && control.Height > 0, "visible " + control.AccessibleName);
        var bounds = control.RectangleToScreen(control.ClientRectangle);
        for (var parent = control.Parent; parent is not null; parent = parent.Parent)
            Check(parent.RectangleToScreen(parent.ClientRectangle).Contains(bounds), $"{control.AccessibleName} fits {parent.GetType().Name}");
    }

    private static T Field<T>(MainForm form, string name) =>
        (T)typeof(MainForm).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;

    private static void Capture(Form form, string? directory, string name)
    {
        if (directory is null) return;
        Directory.CreateDirectory(directory);
        form.Refresh();
        using var bitmap = new Bitmap(form.ClientSize.Width, form.ClientSize.Height);
        using var graphics = Graphics.FromImage(bitmap);
        var dc = graphics.GetHdc();
        try { Check(PrintWindow(form.Handle, dc, 3), "capture test window only"); }
        finally { graphics.ReleaseHdc(dc); }
        bitmap.Save(Path.Combine(directory, name));
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

    private static void Check(bool actual, string behavior)
    {
        if (!actual) throw new InvalidOperationException("IPA drop check failed: " + behavior);
    }

    private sealed class DenyNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A local drop must not send a network request.");
    }
}
