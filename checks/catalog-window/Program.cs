using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IpaReleaseDesk;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var root = Directory.CreateTempSubdirectory("ipa-catalog-window-");
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var path = Path.Combine(root.FullName, "profiles.dat");
            var identity = new AccountProfile { Id = Guid.NewGuid(), Name = "产品发布团队", Individual = true, KeyId = "ABCDEF1234",
                KeyPem = key.ExportPkcs8PrivateKeyPem() };
            var empty = new AccountProfile { Id = Guid.NewGuid(), Name = "另一账号" };
            new ProfileStore(path).Save(new ProfileData { Profiles = [identity, empty], ActiveId = identity.Id });
            var apple = new FakeApple();
            using var client = new HttpClient(apple);
            using var form = new MainForm(new ProfileStore(path), client);
            Exception? failure = null;
            form.Shown += async (_, _) =>
            {
                try { await RunChecksAsync(form, apple, args); }
                catch (Exception ex) { failure = ex; }
                finally { form.Close(); }
            };
            Application.Run(form);
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        finally
        {
            foreach (var file in root.EnumerateFiles()) file.Delete();
            root.Delete();
        }
    }

    private static async Task RunChecksAsync(MainForm form, FakeApple apple, string[] args)
    {
        await Task.Yield();
        if (Field<CatalogApp?>(form, "_selectedCatalogApp") is null)
            await InvokeTask(form, "RefreshCatalogAsync");
        {
            Check((Field<Label>(form, "_liveVersion").Text).StartsWith("2.0"), "show currently available version: " +
                Field<Label>(form, "_catalogStatus").Text);
            var sidebar = Field<CatalogSidebar>(form, "_catalogSidebar");
            var primaryApp = Field<CatalogApp>(form, "_selectedCatalogApp");
            Check(sidebar.SelectedAppId == "a1" && primaryApp.BundleId == "com.example.focus", "select first loaded app");
            Check(Field<TextBox>(form, "_appMetadata").Text.Contains("隐私政策"), "render application information");
            CheckFits(form, "_profilePicker", "_liveVersion", "_latestVersion", "_newVersion", "_useVersion", "_catalogStatus");
            Check(Field<Button>(form, "_newVersion").Enabled, "selected app can request a new iOS version");
            Capture(form, args, "catalog-preview.png");
            var grid = Field<DataGridView>(form, "_versionsGrid");
            var draft = (CatalogVersion)grid.Rows[0].Tag!;
            grid.CurrentCell = grid.Rows[0].Cells[0];
            await Task.Yield();
            if (Field<CatalogVersion>(form, "_selectedCatalogVersion").Id != draft.Id)
                await InvokeTask(form, "ChangeCatalogVersionAsync", draft);
            Check(Field<CatalogVersion>(form, "_selectedCatalogVersion").Id == draft.Id, "select draft version");
            var languages = Field<ComboBox>(form, "_localePicker");
            Check(languages.Items.Count == 2, "both locale rows loaded");
            languages.SelectedIndex = 0;
            var updates = Field<TextBox>(form, "_whatsNew");
            Check(!updates.ReadOnly && Field<TextBox>(form, "_storeMetadata").Text.Contains("Concise"), "localization and draft editability");
            updates.Text = "Improved sharing and search.";
            await InvokeTask(form, "SavePublicNotesAsync");
            Check(apple.LastPublic == updates.Text && !Field<Button>(form, "_saveWhatsNew").Enabled, "save public field then clear dirty state");
            await InvokeTask(form, "LoadPrivateNotesAsync");
            var notes = Field<TextBox>(form, "_reviewNotes");
            Check(!notes.ReadOnly && notes.Text == "原有审核说明", "load private review detail");
            notes.Text = "进入设置后选择测试工作区。";
            await InvokeTask(form, "SavePrivateNotesAsync");
            Check(apple.LastPrivate == notes.Text && apple.PublicWrites == 1 && apple.PrivateWrites == 1, "save independent note fields");
            var tabs = Field<TabControl>(form, "_catalogTabs");
            tabs.SelectedTab = Field<TabPage>(form, "_whatsNewTab");
            form.Size = form.MinimumSize;
            CheckFits(form, "_liveVersion", "_localePicker", "_whatsNew", "_whatsCount", "_saveWhatsNew");
            Capture(form, args, "catalog-compact.png");
            tabs.SelectedTab = Field<TabPage>(form, "_reviewTab");
            CheckFits(form, "_reviewNotes", "_reviewCount", "_saveReviewNotes");
            Capture(form, args, "review-compact.png");
            await InvokeTask(form, "CreateCatalogVersionAsync", "2.0");
            Check(apple.CreationRequests == 0 && grid.Rows.Count == 3, "duplicate version is rejected before POST");
            await InvokeTask(form, "CreateCatalogVersionAsync", "3.1");
            Check(apple.CreationRequests == 1 && Field<CatalogVersion>(form, "_selectedCatalogVersion").Id == draft.Id &&
                Field<Label>(form, "_catalogStatus").Text.Contains("已有待处理版本"), "Apple conflict leaves current draft intact and explains why");
            await InvokeTask(form, "CreateCatalogVersionAsync", "4.0");
            Check(apple.CreationRequests == 2 && grid.Rows.Count == 4 && grid.CurrentRow?.Tag is CatalogVersion { Id: "created" } &&
                Field<CatalogVersion>(form, "_selectedCatalogVersion").Id == "created" && tabs.SelectedTab == Field<TabPage>(form, "_whatsNewTab") &&
                languages.Items.Count == 1 && Field<Label>(form, "_liveVersion").Text.StartsWith("2.0"), "create and select the version while keeping live state and loading draft language");
            Invoke(form, "UseCatalogVersion");
            Check(Field<TextBox>(form, "_bundle").Text == "com.example.focus" &&
                Field<TextBox>(form, "_version").Text == "4.0" && !Field<bool>(form, "_catalogVisible"), "handoff newly created version to upload workspace");
            CheckFits(form, "_ipa", "_key", "_build", "_cancel", "_log");
            Check(Field<TextBox>(form, "_log").Height >= 35, "log shows several lines at minimum window size");
            Capture(form, args, "upload-preview.png");
            var credentials = Field<TabControl>(form, "_credentials");
            credentials.SelectedIndex = 1;
            CheckFits(form, "_email", "_transporter", "_description", "_provider", "_log");
            credentials.SelectedIndex = 0;
            Field<ComboBox>(form, "_profilePicker").SelectedIndex = 1;
            Check(sidebar.SelectedAppId is null && Field<TextBox>(form, "_reviewNotes").Text == "" && !Field<Button>(form, "_newVersion").Enabled, "account change drops previous data and creation access");
            Console.WriteLine("Catalog window checks passed: app overview, draft creation and conflicts, locales, note saves, upload handoff and account isolation.");
        }
    }

    private static void Capture(Form form, string[] args, string name)
    {
        if (args.Length == 0) return;
        Directory.CreateDirectory(args[0]);
        form.Refresh();
        using var bitmap = new Bitmap(form.ClientSize.Width, form.ClientSize.Height);
        using var graphics = Graphics.FromImage(bitmap);
        var dc = graphics.GetHdc();
        try { Check(PrintWindow(form.Handle, dc, 3), "render only the test window"); }
        finally { graphics.ReleaseHdc(dc); }
        bitmap.Save(Path.Combine(args[0], name));
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

    private static void CheckFits(MainForm form, params string[] names)
    {
        foreach (var name in names)
        {
            var control = Field<Control>(form, name);
            Check(control.Visible && control.Height > 0 && control.Width > 0, $"{name} is visible");
            var bounds = control.RectangleToScreen(control.ClientRectangle);
            for (var parent = control.Parent; parent is not null; parent = parent.Parent)
                Check(parent.RectangleToScreen(parent.ClientRectangle).Contains(bounds), $"{name} fits inside {parent.GetType().Name}");
        }
    }

    private static T Field<T>(MainForm form, string name) => (T)typeof(MainForm)
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
    private static object? Invoke(MainForm form, string name, params object[] arguments) => typeof(MainForm)
        .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, arguments);
    private static Task InvokeTask(MainForm form, string name, params object[] arguments) => (Task)Invoke(form, name, arguments)!;
    private static void Check(bool actual, string behavior)
    {
        if (!actual) throw new InvalidOperationException("Catalog window check failed: " + behavior);
    }

    private sealed class FakeApple : HttpMessageHandler
    {
        internal int PublicWrites { get; private set; }
        internal int PrivateWrites { get; private set; }
        internal int CreationRequests { get; private set; }
        internal string LastPublic { get; private set; } = "Initial update";
        internal string LastPrivate { get; private set; } = "原有审核说明";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                Check(path == "/v1/appStoreVersions", "create sends no submission or upload request");
                CreationRequests++;
                using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
                var payload = json.RootElement.GetProperty("data");
                var target = payload.GetProperty("relationships").GetProperty("app").GetProperty("data").GetProperty("id").GetString();
                var number = payload.GetProperty("attributes").GetProperty("versionString").GetString();
                Check(target == "a1", "POST targets selected application");
                if (number == "3.1") return Task.FromResult(Response(new { errors = new[] { new { detail = "已有待处理版本" } } }, HttpStatusCode.Conflict));
                Check(number == "4.0", "expected version number");
                return Task.FromResult(Response(new { data = Version("created", "4.0", "PREPARE_FOR_SUBMISSION", "2026-11-26") }, HttpStatusCode.Created));
            }
            var patch = request.Method == HttpMethod.Patch;
            if (patch)
            {
                using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
                var fields = json.RootElement.GetProperty("data").GetProperty("attributes").EnumerateObject().ToArray();
                Check(fields.Length == 1, "patch only the selected field");
                if (path == "/v1/appStoreVersionLocalizations/draft-en" && fields[0].Name == "whatsNew")
                {
                    PublicWrites++;
                    LastPublic = fields[0].Value.GetString()!;
                }
                else if (path == "/v1/appStoreReviewDetails/review1" && fields[0].Name == "notes")
                {
                    PrivateWrites++;
                    LastPrivate = fields[0].Value.GetString()!;
                }
                else throw new InvalidOperationException("Unexpected write to " + path);
                return Task.FromResult(Response(new { data = new { } }));
            }

            object data = path switch
            {
                "/v1/apps" => new[] { App("a1", "Focus 专注清单", "focus"), App("a2", "Trail Notes", "trail"),
                    App("a3", "Reader 阅读空间", "reader"), App("a4", "Mileage Log", "mileage") },
                "/v1/apps/a1/appStoreVersions" => new[] {
                    Version("draft", "3.0", "PREPARE_FOR_SUBMISSION", "2026-11-05"),
                    Version("live", "2.0", "READY_FOR_DISTRIBUTION", "2026-10-21"),
                    Version("old", "1.0", "REPLACED_WITH_NEW_VERSION", "2026-09-10") },
                "/v1/apps/a1/appInfos" => new[] { new { id = "appinfo", attributes = new { state = "READY_FOR_DISTRIBUTION" } } },
                "/v1/appInfos/appinfo/appInfoLocalizations" => new[] { new { id = "appinfo-zh", attributes = new {
                    locale = "zh-Hans", name = "专注清单", subtitle = "安排今天，专注此刻", privacyPolicyUrl = "https://example.invalid/privacy" } } },
                "/v1/apps/a1/appAvailabilityV2" => new { id = "availability" },
                "/v2/appAvailabilities/availability/territoryAvailabilities" => new[] { new { id = "territory1", attributes = new { contentStatuses = new[] { "AVAILABLE" } } } },
                "/v1/appStoreVersions/live/appStoreVersionLocalizations" => new[] {
                    Locale("live-zh", "zh-Hans", "支持工作区快速搜索。", "用清单把今天安排好。按项目整理工作，随时从上次结束的地方继续。"),
                    Locale("live-en", "en-US", "Workspace search", "Concise task lists") },
                "/v1/appStoreVersions/draft/appStoreVersionLocalizations" => new[] {
                    Locale("draft-zh", "zh-Hans", "修复清单排序问题。", "清单和项目管理。"), Locale("draft-en", "en-US", LastPublic, "Concise task lists") },
                "/v1/appStoreVersions/draft/appStoreReviewDetail" => new { id = "review1", attributes = new { notes = LastPrivate } },
                "/v1/appStoreVersions/created/appStoreVersionLocalizations" => new[] { Locale("created-zh", "zh-Hans", "", "新版本草稿") },
                _ => throw new InvalidOperationException("Unexpected request to " + path)
            };
            return Task.FromResult(Response(new { data }));
        }

        private static HttpResponseMessage Response(object data, HttpStatusCode status = HttpStatusCode.OK) => new(status) {
            Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json")
        };
        private static object App(string id, string name, string suffix) => new { id, attributes = new {
            name, bundleId = "com.example." + suffix, sku = "IOS-" + suffix.ToUpperInvariant(), primaryLocale = "zh-Hans" } };
        private static object Version(string id, string number, string state, string date) => new { id, attributes = new {
            versionString = number, appVersionState = state, platform = "IOS", releaseType = "MANUAL", createdDate = date + "T12:00:00Z" } };
        private static object Locale(string id, string locale, string whatsNew, string description) => new { id, attributes = new {
            locale, whatsNew, description, keywords = "计划,任务,效率", promotionalText = "让项目进度一目了然。",
            supportUrl = "https://example.invalid/support" } };
    }
}
