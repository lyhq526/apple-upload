using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using IpaReleaseDesk;

using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var handler = new FakeApple();
using var client = new HttpClient(handler);
using var api = AppleApi.FromPem(key.ExportPkcs8PrivateKeyPem(), "ABC123DEF4", null, client);
var service = new ReleaseNotesService(api);

var notes = await service.GetReviewNotesAsync("version-a", default);
Assert(notes.Id == "detail-a" && notes.Notes == "Reviewer-only\nExisting notes", "Reviewer notes load separately and normalize line endings.");
Assert(handler.LastRead == "/v1/appStoreVersions/version-a/appStoreReviewDetail?fields[appStoreReviewDetails]=notes",
    "Private read explicitly asks for notes alone.");

await service.SaveReviewNotesAsync("version-a", notes, "Reviewer-only\r\nExisting notes", default);
Assert(handler.Writes.Count == 0, "Unchanged reviewer notes are not sent.");

handler.RemoteNotes = "Reviewer notes changed by someone else";
await Reject<InvalidOperationException>(() => service.SaveReviewNotesAsync("version-a", notes, "My local draft", default), "已变更");
Assert(handler.Writes.Count == 0, "A same-ID remote note change stops the save before a PATCH.");
handler.RemoteNotes = "Reviewer-only\r\nExisting notes";
var readsBeforeSave = handler.ReviewReads;
var exactPrivateLimit = new string('\u4e2d', 1333) + "x";
await service.SaveReviewNotesAsync("version-a", notes with { Notes = "Reviewer-only\r\nExisting notes" }, exactPrivateLimit, default);
Assert(handler.ReviewReads == readsBeforeSave + 1, "Exactly one review detail read compares the baseline before saving.");
AssertWrite(handler.Writes.Single(), "/v1/appStoreReviewDetails/detail-a", "appStoreReviewDetails", "detail-a", "notes", exactPrivateLimit);
await Reject<ArgumentException>(() => service.SaveReviewNotesAsync("version-a", notes, exactPrivateLimit + "x", default));
await Reject<InvalidOperationException>(() => service.SaveReviewNotesAsync("version-a", notes with { Id = "different-detail" }, "Changed", default), "已变更");
Assert(handler.Writes.Count == 1, "Oversized private copy and mismatched contact record stop before writes.");

await service.SaveWhatsNewAsync("localization-a", "Public release notes\r\nNew line", default);
AssertWrite(handler.Writes[1], "/v1/appStoreVersionLocalizations/localization-a", "appStoreVersionLocalizations", "localization-a",
    "whatsNew", "Public release notes\nNew line");
var exactPublicLimit = new string('\u4e2d', 3999) + char.ConvertFromUtf32(0x1F680);
await service.SaveWhatsNewAsync("localization-a", exactPublicLimit, default);
Assert(handler.Writes.Count == 3, "4,000 public characters can exceed 4,000 bytes.");
await Reject<ArgumentException>(() => service.SaveWhatsNewAsync("localization-a", exactPublicLimit + "x", default));
Assert(handler.Writes.Count == 3, "Oversized public copy stops before writing.");

handler.DetailMissing = true;
notes = await service.GetReviewNotesAsync("version-a", default);
Assert(notes.Id is null && notes.Notes == "" && handler.LastRead == "/v1/appStoreVersions/version-a?fields[appStoreVersions]=versionString",
    "Missing detail is distinguishable from a missing version.");
await Reject<InvalidOperationException>(() => service.SaveReviewNotesAsync("version-a", notes, "Changed", default));
handler.VersionMissing = true;
await Reject<AppleApiException>(() => service.GetReviewNotesAsync("version-a", default));
Assert(handler.Writes.Count == 3, "Missing review information is never created or overwritten by notes alone.");

Console.WriteLine("Release note checks passed: separate field writes, stale private notes, record ownership, text limits, and missing records.");

static void AssertWrite((string Path, string Body) write, string path, string type, string id, string field, string text)
{
    using var doc = JsonDocument.Parse(write.Body);
    var data = doc.RootElement.GetProperty("data");
    var attribute = data.GetProperty("attributes").EnumerateObject().Single();
    Assert(write.Path == path && data.GetProperty("type").GetString() == type && data.GetProperty("id").GetString() == id &&
        attribute.Name == field && attribute.Value.GetString() == text, "The write must change exactly the selected field and record.");
}

static async Task Reject<TException>(Func<Task> action, string? message = null) where TException : Exception
{
    try { await action(); }
    catch (TException ex) when (message is null || ex.Message.Contains(message, StringComparison.Ordinal)) { return; }
    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

internal sealed class FakeApple : HttpMessageHandler
{
    internal string? LastRead { get; private set; }
    internal List<(string Path, string Body)> Writes { get; } = [];
    internal int ReviewReads { get; private set; }
    internal string RemoteNotes { get; set; } = "Reviewer-only\r\nExisting notes";
    internal bool DetailMissing { get; set; }
    internal bool VersionMissing { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.PathAndQuery;
        if (request.Method == HttpMethod.Patch)
        {
            Writes.Add((path, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return Json("{}");
        }
        if (request.Method != HttpMethod.Get) throw new InvalidOperationException("Unexpected method: " + request.Method);
        LastRead = path;
        if (path == "/v1/appStoreVersions/version-a/appStoreReviewDetail?fields[appStoreReviewDetails]=notes") ReviewReads++;
        return path switch
        {
            "/v1/appStoreVersions/version-a/appStoreReviewDetail?fields[appStoreReviewDetails]=notes" when !DetailMissing =>
                Json(JsonSerializer.Serialize(new { data = new { id = "detail-a", attributes = new { notes = RemoteNotes } } })),
            "/v1/appStoreVersions/version-a?fields[appStoreVersions]=versionString" when !VersionMissing =>
                Json("""{"data":{"id":"version-a","attributes":{"versionString":"1.0"}}}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
        };
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
}
