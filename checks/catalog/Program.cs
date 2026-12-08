using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IpaReleaseDesk;

using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var listingLink = "https://api.appstoreconnect.apple.com/v1/apps?cursor=next";
var territoryStatus = "AVAILABLE";
var territoryHttpStatus = HttpStatusCode.OK;
var versionsHttpStatus = HttpStatusCode.OK;
var appInfoHttpStatus = HttpStatusCode.OK;
var localizationHttpStatus = HttpStatusCode.OK;
Action? onAppInfoRequest = null;
using var transport = new HttpClient(new MockHandler(request =>
{
    var uri = request.RequestUri!;
    var query = Uri.UnescapeDataString(uri.Query);
    Expect(request.Method == HttpMethod.Get, "catalog uses GET only");
    Expect(request.Headers.Authorization?.Scheme == "Bearer" && uri.Host == "api.appstoreconnect.apple.com", "catalog uses Apple's authenticated API");
    if (uri.AbsolutePath == "/v1/apps/a1/appInfos") onAppInfoRequest?.Invoke();
    return uri.AbsolutePath switch
    {
        "/v1/apps" => query == "?cursor=next"
            ? Page([App("a2", "Second"), App("a1", "Duplicate")])
            : Page([App("a1", "First")], listingLink),
        "/v1/apps/a1/appStoreVersions" when versionsHttpStatus != HttpStatusCode.OK => new HttpResponseMessage(versionsHttpStatus),
        "/v1/apps/a1/appStoreVersions" when query == "?cursor=more" => Page([
            Version("old2", "1.1", "REPLACED_WITH_NEW_VERSION", null, "2025-01-02T12:00:00Z"),
            Version("old1", "1.0", null, "READY_FOR_SALE", "2025-01-01T12:00:00Z")
        ]),
        "/v1/apps/a1/appStoreVersions" when query.Contains("filter[platform]=IOS") => Page([
            Version("live", "2.0", "READY_FOR_DISTRIBUTION", "READY_FOR_SALE", "2026-10-01T12:00:00Z"),
            Version("draft", "3.0", "PREPARE_FOR_SUBMISSION", null, "2026-10-02T12:00:00Z"),
            Version("unlisted", "1.5", "READY_FOR_DISTRIBUTION", "REMOVED_FROM_SALE", "2026-08-01T12:00:00Z"),
            Version("tv", "9.0", "READY_FOR_DISTRIBUTION", null, "2026-10-03T12:00:00Z", "TV_OS")
        ], "?cursor=more"),
        "/v1/apps/a1/appInfos" when appInfoHttpStatus != HttpStatusCode.OK => new HttpResponseMessage(appInfoHttpStatus),
        "/v1/apps/a1/appInfos" => Page([new { id = "info1", attributes = new { state = "READY_FOR_DISTRIBUTION" }, relationships = new
        {
            primaryCategory = new { data = new { id = "PRODUCTIVITY" } }, secondaryCategory = new { data = new { id = "UTILITIES" } }
        } }]),
        "/v1/appInfos/info1/appInfoLocalizations" when localizationHttpStatus != HttpStatusCode.OK => new HttpResponseMessage(localizationHttpStatus),
        "/v1/appInfos/info1/appInfoLocalizations" => Page([new { id = "loc1", attributes = new { locale = "zh-Hans", name = "效率工具", subtitle = "管理日程", privacyPolicyUrl = "https://example.test/privacy" } }]),
        "/v1/apps/a1/appAvailabilityV2" when territoryHttpStatus == HttpStatusCode.OK => Json(new { data = new { id = "availability1" } }),
        "/v1/apps/a1/appAvailabilityV2" => new HttpResponseMessage(territoryHttpStatus),
        "/v2/appAvailabilities/availability1/territoryAvailabilities" => Page([new { id = "us1", attributes = new { contentStatuses = new[] { territoryStatus } } }]),
        "/v1/appStoreVersions/live/appStoreVersionLocalizations" => Page([new { id = "vloc1", attributes = new
        {
            locale = "zh-Hans", whatsNew = "更新日志", description = "描述", keywords = "效率", promotionalText = "推广文本",
            supportUrl = "https://example.test/support", marketingUrl = "https://example.test/marketing"
        } }]),
        _ => throw new InvalidOperationException("Unexpected catalog request: " + uri.AbsolutePath)
    };
}));
using var appleApi = AppleApi.FromPem(key.ExportPkcs8PrivateKeyPem(), "A123456789", null, transport);
var catalog = new CatalogService(appleApi);
var apps = await catalog.ListAppsAsync(CancellationToken.None);
Expect(apps is [{ Name: "First", BundleId: "com.example.a1", PrimaryLocale: "zh-Hans" }, { Name: "Second" }], "fetch app pages and collapse repeated IDs");

var details = await catalog.GetDetailsAsync("a1", CancellationToken.None);
Expect(details.Versions.Select(v => v.Id).SequenceEqual(new[] { "draft", "live", "unlisted", "old2", "old1" }), "list only iOS versions in newest-first order across pages");
Expect(details.Versions[1] is { IsLive: true, ReleaseType: "MANUAL", EarliestReleaseDate: null }, "released modern state");
Expect(!details.Versions[2].IsLive && !details.Versions[3].IsLive && details.Versions[4].IsLive, "honor removal, replacement and legacy readiness");
Expect(details.AppInfos is [{ State: "READY_FOR_DISTRIBUTION", PrimaryCategory: "PRODUCTIVITY", SecondaryCategory: "UTILITIES",
    Localizations: [{ Locale: "zh-Hans", Name: "效率工具", Subtitle: "管理日程", PrivacyPolicyUrl: "https://example.test/privacy" }] }], "read app info categories and per-language fields");
Expect(details.HasAvailableTerritory == true && details.Warnings.Count == 0, "available territory confirms storefront availability");

territoryStatus = "AVAILABLE_FOR_PREORDER";
details = await catalog.GetDetailsAsync("a1", CancellationToken.None);
Expect(details.HasAvailableTerritory == false, "preorder is not storefront availability");
territoryHttpStatus = HttpStatusCode.Forbidden;
details = await catalog.GetDetailsAsync("a1", CancellationToken.None);
Expect(details.HasAvailableTerritory is null && details.Versions.Count == 5 &&
    details.Warnings is [var permission] && permission.Contains("HTTP 403"), "missing availability permission can still show history and explain why");

appInfoHttpStatus = HttpStatusCode.Forbidden;
territoryHttpStatus = HttpStatusCode.OK;
territoryStatus = "AVAILABLE";
details = await catalog.GetDetailsAsync("a1", CancellationToken.None);
Expect(details.Versions.Count == 5 && details.AppInfos.Count == 0 && details.HasAvailableTerritory == true &&
    details.Warnings is [var missingInfo] && missingInfo.Contains("应用信息"), "unavailable app info does not discard history or block territory lookup");

appInfoHttpStatus = HttpStatusCode.OK;
localizationHttpStatus = HttpStatusCode.NotFound;
territoryHttpStatus = HttpStatusCode.TooManyRequests;
details = await catalog.GetDetailsAsync("a1", CancellationToken.None);
Expect(details.Versions.Count == 5 && details.AppInfos is [{ PrimaryCategory: "PRODUCTIVITY", Localizations.Count: 0 }] &&
    details.HasAvailableTerritory is null && details.Warnings is [var localization, var territory] &&
    localization.Contains("HTTP 404") && territory.Contains("HTTP 429"), "failed supplement calls retain already loaded fields and explain each omission");

appInfoHttpStatus = HttpStatusCode.Unauthorized;
await ExpectThrows<AppleApiException>(() => catalog.GetDetailsAsync("a1", CancellationToken.None), "credentials rejected by optional endpoint must surface");
appInfoHttpStatus = HttpStatusCode.OK;
using (var cancellation = new CancellationTokenSource())
{
    onAppInfoRequest = cancellation.Cancel;
    await ExpectThrows<OperationCanceledException>(() => catalog.GetDetailsAsync("a1", cancellation.Token), "cancel during supplement is not returned as partial success");
    onAppInfoRequest = null;
}

versionsHttpStatus = HttpStatusCode.ServiceUnavailable;
await ExpectThrows<AppleApiException>(() => catalog.GetDetailsAsync("a1", CancellationToken.None), "failed required history is not returned as an empty catalog");

var translations = await catalog.GetVersionLocalizationsAsync("live", CancellationToken.None);
Expect(translations is [{ Locale: "zh-Hans", WhatsNew: "更新日志", Description: "描述", Keywords: "效率", PromotionalText: "推广文本",
    SupportUrl: "https://example.test/support", MarketingUrl: "https://example.test/marketing" }], "version localization fields");

listingLink = "https://wrong.example.test/v1/apps?cursor=next";
await ExpectThrows<InvalidDataException>(() => catalog.ListAppsAsync(CancellationToken.None), "reject cross-origin pagination URL");
listingLink = "https://api.appstoreconnect.apple.com/v1/apps?fields[apps]=name,bundleId,sku,primaryLocale&sort=name&limit=200";
await ExpectThrows<InvalidDataException>(() => catalog.ListAppsAsync(CancellationToken.None), "reject repeated pagination URL");
Console.WriteLine("Catalog checks passed: app pages, iOS version history, availability, metadata, partial outages, cancellation and pagination guards.");

static object App(string id, string name) => new { id, attributes = new { name, bundleId = "com.example." + id, sku = id, primaryLocale = "zh-Hans" } };

static object Version(string id, string number, string? state, string? legacyState, string createdDate, string platform = "IOS") => new
{
    id,
    attributes = new { versionString = number, appVersionState = state, appStoreState = legacyState, platform, releaseType = "MANUAL", createdDate, downloadable = true }
};

static HttpResponseMessage Page(object[] data, string? next = null) => Json(new { data, links = new { next } });

static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
{
    Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
};

static void Expect(bool condition, string behavior)
{
    if (!condition) throw new InvalidOperationException("Check failed: " + behavior);
}

static async Task ExpectThrows<T>(Func<Task> operation, string behavior) where T : Exception
{
    try { await operation(); }
    catch (T) { return; }
    throw new InvalidOperationException("Check failed: " + behavior);
}

internal sealed class MockHandler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(handle(request));
}
