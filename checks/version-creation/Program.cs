using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using IpaReleaseDesk;

using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var handler = new StubApple();
using var http = new HttpClient(handler);
using var api = AppleApi.FromPem(key.ExportPkcs8PrivateKeyPem(), "ABCDEF1234", null, http);
var service = new VersionCreationService(api);

var history = new[] {
    new CatalogVersion("live", "2.9", "READY_FOR_DISTRIBUTION", "IOS", "MANUAL", null, null),
    new CatalogVersion("rejected", "5.0", "REJECTED", "IOS", "MANUAL", null, null),
    new CatalogVersion("tv", "9.9", "READY_FOR_SALE", "TV_OS", "MANUAL", null, null)
};
Expect(VersionCreationService.ValidateVersionNumber(" 2.10.0 ", history) == "2.10.0", "compare numerically and don't block on a later rejected version");
await Throws<ArgumentException>(() => Task.FromResult(VersionCreationService.ValidateVersionNumber("2.9.0", history)), "已存在");
await Throws<ArgumentException>(() => Task.FromResult(VersionCreationService.ValidateVersionNumber("2.8.9", history)), "必须高于");
foreach (var number in new[] { "", "v1.0", "1..0", "1.0.0.1", "1.0-beta", "２.０", "1.-2", "1.2147483648" })
    await Throws<ArgumentException>(() => service.CreateAsync("app1", number, default), "版本号");
await Throws<ArgumentException>(() => service.CreateAsync("  ", "2.10", default), "选择");
await Throws<OperationCanceledException>(() => service.CreateAsync("app1", "2.10", new CancellationToken(true)), "canceled", false);
Expect(handler.Calls == 0, "validation and preflight cancellation do not contact Apple");

handler.Body = """{"data":{"type":"appStoreVersions","id":"new1","attributes":{"versionString":"2.10","appStoreState":"PREPARE_FOR_SUBMISSION","platform":"IOS","createdDate":"2026-11-26T00:00:00Z","releaseType":"MANUAL"}}}""";
var created = await service.CreateAsync("app1", " 2.10 ", default);
Expect(created.Id == "new1" && created.Number == "2.10" && created.State == "PREPARE_FOR_SUBMISSION" &&
    created.CreatedDate == "2026-11-26T00:00:00Z" && handler.Calls == 1, "return the created draft after one POST");

handler.Body = """{"data":{"type":"appStoreVersions","id":"new2"}}""";
created = await service.CreateAsync("app1", "2.10", default);
Expect(created.Id == "new2" && created.Platform == "IOS" && created.Number == "2.10" &&
    created.ReleaseType == "MANUAL" && created.State == "PREPARE_FOR_SUBMISSION", "keep safe fallbacks for omitted attributes");

foreach (var body in new[] { "{}", "bad json", """{"data":{"id":"new3","attributes":{"platform":"MAC_OS"}}}""",
    """{"data":{"id":"new3","attributes":{"versionString":"2.11"}}}""" })
{
    var before = handler.Calls;
    handler.Body = body;
    await Throws<Exception>(() => service.CreateAsync("app1", "2.10", default), "先刷新");
    Expect(handler.Calls == before + 1, "ambiguous responses are never retried");
}

handler.Status = HttpStatusCode.Conflict;
handler.Body = """{"errors":[{"detail":"An editable version already exists."}]}""";
await Throws<AppleApiException>(() => service.CreateAsync("app1", "2.10", default), "An editable version already exists.");
handler.Status = HttpStatusCode.BadGateway;
await Throws<InvalidOperationException>(() => service.CreateAsync("app1", "2.10", default), "先刷新");
Console.WriteLine("iOS version creation checks passed: request contract, validation, draft response, conflicts, and ambiguous responses.");

static async Task Throws<T>(Func<Task> action, string message, bool checkMessage = true) where T : Exception
{
    try { await action(); }
    catch (T error)
    {
        Expect(!checkMessage || error.Message.Contains(message, StringComparison.Ordinal), $"error includes {message}");
        return;
    }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static void Expect(bool result, string name)
{
    if (!result) throw new InvalidOperationException("Version creation check failed: " + name);
}

file sealed class StubApple : HttpMessageHandler
{
    internal int Calls { get; private set; }
    internal HttpStatusCode Status { get; set; } = HttpStatusCode.Created;
    internal string Body { get; set; } = "";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsolutePath != "/v1/appStoreVersions")
            throw new InvalidOperationException("Only the Apple version creation POST is allowed.");
        using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var data = payload.RootElement.GetProperty("data");
        var attributes = data.GetProperty("attributes");
        var relationships = data.GetProperty("relationships");
        var app = relationships.GetProperty("app").GetProperty("data");
        if (data.GetProperty("type").GetString() != "appStoreVersions" || attributes.GetProperty("platform").GetString() != "IOS" ||
            attributes.GetProperty("versionString").GetString() != "2.10" || attributes.GetProperty("releaseType").GetString() != "MANUAL" ||
            app.GetProperty("id").GetString() != "app1" || app.GetProperty("type").GetString() != "apps" || relationships.EnumerateObject().Count() != 1)
            throw new InvalidOperationException("Expected an unsubmitted manual-release iOS draft for app1.");
        return new HttpResponseMessage(Status) { Content = new StringContent(Body) };
    }
}
