using System.Text.Json;
using IpaReleaseDesk;

var fresh = new AppleApi();
Assert((await Submit(fresh)).Contains("WAITING_FOR_REVIEW"), "New submissions report Apple's response");
Assert(fresh.Writes.Select(write => write.Path).SequenceEqual(new[]
{
    "/v1/appStoreVersions/version-id/relationships/build", "/v1/reviewSubmissions",
    "/v1/reviewSubmissionItems", "/v1/reviewSubmissions/new-draft"
}), "New draft applies only the required writes");
var finalData = fresh.Writes[^1].Body.GetProperty("data");
Assert(finalData.GetProperty("id").GetString() == "new-draft" &&
    finalData.GetProperty("attributes").GetProperty("submitted").GetBoolean(), "Final patch submits the selected draft");

var existing = new AppleApi { ExistingDraft = true, LinkedBuildId = "build-id" };
await Submit(existing);
Assert(existing.Writes.Single().Path == "/v1/reviewSubmissions/existing-draft", "Existing sole-item draft and selected build are reused");

var mixed = new AppleApi { ExistingDraft = true, UnrelatedOnSecondPage = true };
await Reject(mixed, "核对草稿内容");
Assert(mixed.Writes.Count == 0, "Mixed draft on a later page stops before writes");

var concurrent = new AppleApi { UnrelatedInNewDraft = true };
await Reject(concurrent, "尚未提交");
Assert(!concurrent.Writes.Any(write => write.Path == "/v1/reviewSubmissions/new-draft"), "Final check catches additional review items");

var waiting = new AppleApi { VersionState = "WAITING_FOR_REVIEW", LinkedBuildId = "build-id" };
Assert((await Submit(waiting)).Contains("已提交") && waiting.Writes.Count == 0,
    "A matching in-flight version reports status without a duplicate submission");

var processing = new AppleApi { BuildState = "PROCESSING" };
var processingStatus = await new ReviewService(processing).FindBuildAsync("42", "1.2.3", "12", default);
Assert(!processingStatus.Ready && processingStatus.Status == "PROCESSING", "Processing build stays unavailable");
await Reject(processing, "正在处理");
Assert(processing.Writes.Count == 0, "Processing build stops before writes");

var internalOnly = new AppleApi { BuildAudience = "INTERNAL_ONLY" };
var internalStatus = await new ReviewService(internalOnly).FindBuildAsync("42", "1.2.3", "12", default);
Assert(!internalStatus.Ready && internalStatus.Status == "INTERNAL_ONLY", "Internal TestFlight build stays unavailable");
Console.WriteLine("All 7 simulated review scenarios passed.");

static Task<string> Submit(AppleApi api) => new ReviewService(api).SubmitAsync("42", "1.2.3", "12", default);
static async Task Reject(AppleApi api, string message)
{
    try { await Submit(api); }
    catch (InvalidOperationException ex) when (ex.Message.Contains(message)) { return; }
    throw new InvalidOperationException($"Expected rejection: {message}");
}
static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

namespace IpaReleaseDesk
{
    internal sealed class AppleApi
    {
        public bool ExistingDraft { get; init; }
        public bool UnrelatedOnSecondPage { get; init; }
        public bool UnrelatedInNewDraft { get; init; }
        public string VersionState { get; init; } = "PREPARE_FOR_SUBMISSION";
        public string BuildState { get; init; } = "VALID";
        public string BuildAudience { get; init; } = "APP_STORE_ELIGIBLE";
        public string? LinkedBuildId { get; set; }
        public List<(string Path, JsonElement Body)> Writes { get; } = [];

        public Task<JsonElement> GetAsync(string path, CancellationToken ct) => Task.FromResult(path switch
        {
            var p when p.StartsWith("/v1/apps/42/appStoreVersions?") => Json(new { data = new[] { Version() } }),
            var p when p.StartsWith("/v1/builds?") && p.Contains("filter[preReleaseVersion.version]=1.2.3") &&
                p.Contains("filter[version]=12") && p.Contains("filter[app]=42") =>
                Json(new { data = new[] { new { id = "build-id", attributes = new { processingState = BuildState, buildAudienceType = BuildAudience } } } }),
            var p when p.StartsWith("/v1/apps/42/reviewSubmissions?") => Json(new
            {
                data = ExistingDraft ? new[] { new { id = "existing-draft", attributes = new { state = "READY_FOR_REVIEW" } } } : []
            }),
            "/v1/reviewSubmissions/existing-draft/items?cursor=second" => Json(new { data = new[] { Item("unrelated-version") } }),
            var p when p.StartsWith("/v1/reviewSubmissions/existing-draft/items?") => Json(new
            {
                data = new[] { Item("version-id") },
                links = new { next = UnrelatedOnSecondPage ? "https://api.appstoreconnect.apple.com/v1/reviewSubmissions/existing-draft/items?cursor=second" : null }
            }),
            var p when p.StartsWith("/v1/reviewSubmissions/new-draft/items?") => Json(new
            {
                data = UnrelatedInNewDraft ? new[] { Item("version-id"), Item("unrelated-version") } : new[] { Item("version-id") }
            }),
            var p when p.StartsWith("/v1/appStoreVersions/version-id?") => Json(new { data = Version() }),
            _ => throw new InvalidOperationException($"Unexpected request: {path}")
        });

        public Task<JsonElement> PostAsync(string path, object body, CancellationToken ct)
        {
            Writes.Add((path, Json(body)));
            return Task.FromResult(Json(new { data = new { id = "new-draft" } }));
        }

        public Task<JsonElement> PatchAsync(string path, object body, CancellationToken ct)
        {
            var json = Json(body);
            Writes.Add((path, json));
            if (path.EndsWith("/relationships/build"))
                LinkedBuildId = json.GetProperty("data").GetProperty("id").GetString();
            return Task.FromResult(Json(new { data = new { attributes = new { state = "WAITING_FOR_REVIEW" } } }));
        }

        private object Version() => new
        {
            id = "version-id",
            attributes = new { appVersionState = VersionState },
            relationships = new { build = new { data = LinkedBuildId is null ? null : new { id = LinkedBuildId } } }
        };
        private static object Item(string versionId) => new
        {
            attributes = new { state = "READY_FOR_REVIEW" }, relationships = new { appStoreVersion = new { data = new { id = versionId } } }
        };
        private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    }
}
