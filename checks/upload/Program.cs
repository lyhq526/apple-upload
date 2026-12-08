using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IpaReleaseDesk;

const string xml = """
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>com.example.upload</string>
<key>CFBundleShortVersionString</key><string>1.2.3</string>
<key>CFBundleVersion</key><string>456</string>
<key>CFBundleSupportedPlatforms</key><array><string>iPhoneOS</string></array>
</dict></plist>
""";
const string binary = "YnBsaXN0MDDVAQIDBAUGBwgKC18QEkNGQnVuZGxlSWRlbnRpZmllcl8QGkNGQnVuZGxlU2hvcnRWZXJzaW9uU3RyaW5nXxAaQ0ZCdW5kbGVTdXBwb3J0ZWRQbGF0Zm9ybXNfEA9DRkJ1bmRsZVZlcnNpb25bRGlzcGxheU5hbWVfEBJjb20uZXhhbXBsZS5iaW5hcnlUMS4yM6EJVFhST1NTNDU2ZABDAGEAZgDpCBMoRWJ0gJWanKGlAAAAAAAAAQEAAAAAAAAADAAAAAAAAAAAAAAAAAAAAK4=";

var temporary = Directory.CreateTempSubdirectory("ipa-upload-check-");
var path = Path.Combine(temporary.FullName, "Check.ipa");
var binaryPath = Path.Combine(temporary.FullName, "Binary.ipa");
var keyPath = Path.Combine(temporary.FullName, "Fixture.p8");
try
{
    MakeIpa(path, Encoding.UTF8.GetBytes(xml));
    MakeIpa(binaryPath, Convert.FromBase64String(binary));
    Expect(IpaMetadata.Read(path) == new IpaMetadata("com.example.upload", "1.2.3", "456", "IOS"), "XML Info.plist");
    Expect(IpaMetadata.Read(binaryPath) == new IpaMetadata("com.example.binary", "1.23", "456", "VISION_OS"), "binary Info.plist");

    using var fixtureKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    File.WriteAllText(keyPath, fixtureKey.ExportPkcs8PrivateKeyPem());
    var ipa = File.ReadAllBytes(path);
    var halfway = ipa.Length / 2;
    var calls = new List<string>();
    var signedAttempts = 0;
    using var apiClient = new HttpClient(new MockHandler(async (request, ct) =>
    {
        var url = request.RequestUri!;
        Expect(request.Headers.Authorization is { Scheme: "Bearer", Parameter: not null } &&
            url.Host == "api.appstoreconnect.apple.com", "API requests use JWT");
        var route = request.Method + " " + url.AbsolutePath;
        calls.Add(route);
        switch (route)
        {
            case "GET /v1/apps":
                Expect(Uri.UnescapeDataString(url.Query).Contains("filter[bundleId]=com.example.upload"), "exact app filter");
                return Json(new { data = new[] { new { id = "app1", attributes = new { bundleId = "com.example.upload" } } } });
            case "POST /v1/buildUploads":
                using (var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                {
                    var data = json.RootElement.GetProperty("data");
                    var attributes = data.GetProperty("attributes");
                    Expect(attributes.GetProperty("cfBundleShortVersionString").GetString() == "1.2.3", "marketing version");
                    Expect(attributes.GetProperty("cfBundleVersion").GetString() == "456", "build number");
                    Expect(attributes.GetProperty("platform").GetString() == "IOS", "platform");
                    Expect(data.GetProperty("relationships").GetProperty("app").GetProperty("data").GetProperty("id").GetString() == "app1", "app relationship");
                }
                return Json(new { data = new { id = "upload1" } });
            case "POST /v1/buildUploadFiles":
                using (var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                {
                    var data = json.RootElement.GetProperty("data");
                    var attributes = data.GetProperty("attributes");
                    Expect(attributes.GetProperty("uti").GetString() == "com.apple.ipa", "IPA type");
                    Expect(attributes.GetProperty("assetType").GetString() == "ASSET", "asset type");
                    Expect(attributes.GetProperty("fileSize").GetInt64() == ipa.Length, "original bytes");
                }
                return Json(new { data = new { id = "file1", attributes = new
                {
                    uploadOperations = new[]
                    {
                        Operation("b", halfway, ipa.Length - halfway),
                        Operation("a", 0, halfway)
                    }
                } } });
            case "PATCH /v1/buildUploadFiles/file1":
                using (var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                {
                    var attributes = json.RootElement.GetProperty("data").GetProperty("attributes");
                    Expect(attributes.GetProperty("uploaded").GetBoolean(), "commit marker");
                }
                return Json(new { data = new { attributes = new { assetDeliveryState = new { state = "COMPLETE" } } } });
            case "GET /v1/buildUploads/upload1":
                return Json(new { data = new { attributes = new { state = new { state = "COMPLETE" } },
                    relationships = new { build = new { data = new { id = "build1" } } } } });
            default:
                throw new InvalidOperationException(route);
        }
    }));
    using var uploadTransport = new HttpClient(new MockHandler(async (request, ct) =>
    {
        var part = request.RequestUri!.AbsolutePath;
        calls.Add("PUT " + part);
        Expect(request.Method == HttpMethod.Put && request.Headers.Authorization is null, "pre-signed upload does not receive API JWT");
        Expect(request.Content!.Headers.ContentType?.MediaType == "application/octet-stream", "signed content header");
        var payload = await request.Content.ReadAsByteArrayAsync(ct);
        Expect(payload.SequenceEqual(part == "/a" ? ipa[..halfway] : ipa[halfway..]), "exact range bytes");
        Expect(payload.Length == request.Content.Headers.ContentLength, "known content length");
        return new HttpResponseMessage(++signedAttempts == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
    }));
    using var apple = new AppleApi(keyPath, "ABC123DEF4", null, apiClient);
    var progress = new List<UploadProgress>();
    var result = await new BuildUploader(apple, uploadTransport).UploadAsync(path, new InlineProgress(progress.Add), CancellationToken.None);
    Expect(result is { AppId: "app1", UploadId: "upload1", State: "COMPLETE", BuildId: "build1", Platform: "IOS" }, "final upload result");
    Expect(progress.Any(p => p.Percent == 100), "commit updates progress");
    Expect(calls.SequenceEqual(new[] { "GET /v1/apps", "POST /v1/buildUploads", "POST /v1/buildUploadFiles", "PUT /a", "PUT /a", "PUT /b",
        "PATCH /v1/buildUploadFiles/file1", "GET /v1/buildUploads/upload1" }), "full upload and retry order");
    Console.WriteLine("Upload checks passed: XML and binary IPA metadata, authenticated API, staged part retry, byte ranges, commit and status.");
}
finally
{
    File.Delete(keyPath);
    File.Delete(binaryPath);
    File.Delete(path);
    temporary.Delete();
}

static object Operation(string part, int offset, int length) => new
{
    url = "https://upload.example.test/" + part,
    method = "PUT",
    offset,
    length,
    requestHeaders = new[] { new { name = "Content-Type", value = "application/octet-stream" } }
};

static void MakeIpa(string path, byte[] plist)
{
    using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
    using var entry = archive.CreateEntry("Payload/Check.app/Info.plist").Open();
    entry.Write(plist);
}

static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
{
    Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
};

static void Expect(bool condition, string behavior)
{
    if (!condition) throw new InvalidOperationException("Check failed: " + behavior);
}

internal sealed class MockHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> action) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => action(request, cancellationToken);
}

internal sealed class InlineProgress(Action<UploadProgress> report) : IProgress<UploadProgress>
{
    public void Report(UploadProgress value) => report(value);
}
