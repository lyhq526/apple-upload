using System.Text.Json;

namespace IpaReleaseDesk;

internal sealed record ReviewBuild(string? Id, string Status, string Detail, bool Ready);

internal sealed class ReviewService(AppleApi api)
{
    private const string VersionFields = "fields[appStoreVersions]=appVersionState,appStoreState,build&include=build";

    public async Task<ReviewBuild> FindBuildAsync(string appId, string version, string buildNumber, CancellationToken ct)
    {
        var path = $"/v1/builds?filter[app]={Value(appId)}&filter[version]={Value(buildNumber)}" +
            $"&filter[preReleaseVersion.version]={Value(version)}&filter[preReleaseVersion.platform]=IOS" +
            "&fields[builds]=processingState,buildAudienceType&limit=2";
        var builds = await ListAsync(path, ct);
        if (builds.Count == 0)
            return new(null, "NOT_FOUND", "App Store Connect 尚未列出这个构建。刚上传时通常需要等待处理；也可以检查 Apple 邮件中的处理结果。", false);
        if (builds.Count != 1)
            return new(null, "MULTIPLE_BUILDS", "找到多个匹配的 iOS 构建，请在 App Store Connect 中核对版本和构建号。", false);

        var build = builds[0];
        var id = RequiredId(build);
        var status = Attr(build, "processingState") ?? "UNKNOWN";
        return status switch
        {
            "VALID" when Attr(build, "buildAudienceType") == "INTERNAL_ONLY" =>
                new(id, "INTERNAL_ONLY", "此构建仅供 TestFlight 内部测试，不能提交 App Store 审核。", false),
            "VALID" => new(id, status, "构建处理完成。提审仍需通过 Apple 对元数据和出口合规信息的检查。", true),
            "PROCESSING" => new(id, status, "Apple 正在处理构建，稍后可以刷新状态。", false),
            "INVALID" or "FAILED" => new(id, status, "Apple 未能处理此构建，请查看 App Store Connect 和 Apple 发来的邮件。", false),
            _ => new(id, status, "Apple 未返回可用于提审的构建状态。", false)
        };
    }

    public async Task<string> SubmitAsync(string appId, string version, string buildNumber, CancellationToken ct)
    {
        var appPath = $"/v1/apps/{Value(appId)}";
        var versions = await ListAsync($"{appPath}/appStoreVersions?filter[platform]=IOS" +
            $"&filter[versionString]={Value(version)}&{VersionFields}&limit=2", ct);
        if (versions.Count == 0)
            throw new InvalidOperationException($"请先在 App Store Connect 中创建 iOS 版本 {version}，并完成提审所需的信息。");
        if (versions.Count != 1)
            throw new InvalidOperationException($"找到多个 iOS App Store 版本 {version}，请在 App Store Connect 中核对。");

        var appVersion = versions[0];
        var versionId = RequiredId(appVersion);
        var versionState = Attr(appVersion, "appVersionState") ?? Attr(appVersion, "appStoreState") ?? "UNKNOWN";
        var build = await FindBuildAsync(appId, version, buildNumber, ct);
        if (!build.Ready || build.Id is not string buildId)
            throw new InvalidOperationException(build.Detail);

        var linkedBuildId = RelationshipId(appVersion, "build");
        if (versionState is "WAITING_FOR_REVIEW" or "IN_REVIEW")
        {
            if (linkedBuildId == buildId)
                return $"该构建已提交，当前版本状态：{versionState}。";
            throw new InvalidOperationException("此版本已提交审核，当前关联的构建与所选构建不同。");
        }
        if (versionState is not ("PREPARE_FOR_SUBMISSION" or "READY_FOR_REVIEW" or "DEVELOPER_REJECTED" or
            "REJECTED" or "METADATA_REJECTED" or "INVALID_BINARY"))
            throw new InvalidOperationException($"版本 {version} 当前状态为 {versionState}。请在 App Store Connect 检查该版本后再提交。");

        var submissions = await ListAsync($"{appPath}/reviewSubmissions?filter[platform]=IOS" +
            "&filter[state]=READY_FOR_REVIEW,WAITING_FOR_REVIEW,IN_REVIEW,UNRESOLVED_ISSUES,CANCELING,COMPLETING" +
            "&fields[reviewSubmissions]=state,appStoreVersionForReview&include=appStoreVersionForReview&limit=100", ct);
        string? matchingDraft = null;
        foreach (var submission in submissions)
        {
            var submissionId = RequiredId(submission);
            var state = Attr(submission, "state");
            var listedVersion = RelationshipId(submission, "appStoreVersionForReview");
            if (listedVersion is not null && listedVersion != versionId)
                continue;
            if (state != "READY_FOR_REVIEW")
            {
                if (listedVersion != versionId && !(await ItemsAsync(submissionId, ct)).Any(item => IsVersion(item, versionId)))
                    continue;
                if ((state is "WAITING_FOR_REVIEW" or "IN_REVIEW") && linkedBuildId == buildId)
                    return $"该构建已提交，提交编号：{submissionId}；状态：{state}。";
                throw new InvalidOperationException($"此版本已在审核提交 {submissionId} 中，当前状态为 {state ?? "UNKNOWN"}。请先在 App Store Connect 中处理该提交。");
            }

            var items = await ItemsAsync(submissionId, ct);
            if (listedVersion != versionId && !items.Any(item => IsVersion(item, versionId)))
                continue;
            EnsureSingleVersion(items, versionId);
            if (matchingDraft is not null)
                throw new InvalidOperationException("找到多个包含该版本的提审草稿，请先在 App Store Connect 中核对。");
            matchingDraft = submissionId;
        }

        if (linkedBuildId != buildId)
        {
            await api.PatchAsync($"/v1/appStoreVersions/{Value(versionId)}/relationships/build",
                new { data = Link("builds", buildId) }, ct);
        }

        var draftId = matchingDraft;
        if (draftId is null)
        {
            var created = await api.PostAsync("/v1/reviewSubmissions", new
            {
                data = new
                {
                    type = "reviewSubmissions",
                    attributes = new { platform = "IOS" },
                    relationships = new { app = new { data = Link("apps", appId) } }
                }
            }, ct);
            draftId = RequiredId(Property(created, "data"));
        }

        try
        {
            if (matchingDraft is null)
            {
                await api.PostAsync("/v1/reviewSubmissionItems", new
                {
                    data = new
                    {
                        type = "reviewSubmissionItems",
                        relationships = new
                        {
                            reviewSubmission = new { data = Link("reviewSubmissions", draftId) },
                            appStoreVersion = new { data = Link("appStoreVersions", versionId) }
                        }
                    }
                }, ct);
            }

            var latestVersion = await api.GetAsync($"/v1/appStoreVersions/{Value(versionId)}?{VersionFields}", ct);
            if (RelationshipId(Property(latestVersion, "data"), "build") != buildId)
                throw new InvalidOperationException("Apple 返回的构建关联与所选构建不同，请刷新后重试。");

            EnsureSingleVersion(await ItemsAsync(draftId, ct), versionId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"审核草稿 {draftId} 尚未提交。请在 App Store Connect 中核对草稿和版本资料。{Environment.NewLine}{ex.Message}", ex);
        }

        JsonElement submitted;
        try
        {
            submitted = await api.PatchAsync($"/v1/reviewSubmissions/{Value(draftId)}", new
            {
                data = new { type = "reviewSubmissions", id = draftId, attributes = new { submitted = true } }
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"无法确认提交 {draftId} 的结果。请在 App Store Connect 中检查审核状态、版本资料和出口合规信息。{Environment.NewLine}{ex.Message}", ex);
        }

        var resultState = Attr(Property(submitted, "data"), "state");
        return resultState switch
        {
            "WAITING_FOR_REVIEW" or "IN_REVIEW" => $"已提交审核，提交编号：{draftId}；状态：{resultState}。",
            _ => $"Apple 已收到提审请求，提交编号：{draftId}；返回状态：{resultState ?? "未提供"}。请在 App Store Connect 中查看最新状态。"
        };
    }

    private Task<List<JsonElement>> ItemsAsync(string submissionId, CancellationToken ct) => ListAsync(
        $"/v1/reviewSubmissions/{Value(submissionId)}/items?fields[reviewSubmissionItems]=state,appStoreVersion" +
        "&include=appStoreVersion&limit=100", ct);

    private static bool IsVersion(JsonElement item, string versionId) =>
        Attr(item, "state") != "REMOVED" && RelationshipId(item, "appStoreVersion") == versionId;

    private static void EnsureSingleVersion(List<JsonElement> items, string versionId)
    {
        var activeItems = items.Where(item => Attr(item, "state") != "REMOVED").ToArray();
        if (activeItems.Length != 1 || !IsVersion(activeItems[0], versionId) || Attr(activeItems[0], "state") != "READY_FOR_REVIEW")
            throw new InvalidOperationException("审核草稿需要且只能包含所选版本，且该版本须处于待提交状态。请在 App Store Connect 中核对草稿内容。");
    }

    private async Task<List<JsonElement>> ListAsync(string path, CancellationToken ct)
    {
        List<JsonElement> items = [];
        HashSet<string> visited = new(StringComparer.Ordinal);
        string? next = path;
        while (next is not null)
        {
            if (!visited.Add(next) || visited.Count > 50)
                throw new InvalidOperationException("App Store Connect 返回了异常的分页链接。");
            var page = await api.GetAsync(next, ct);
            var data = Property(page, "data");
            if (data.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("App Store Connect 返回的列表格式异常。");
            items.AddRange(data.EnumerateArray());
            var link = String(Property(Property(page, "links"), "next"));
            next = link is null ? null : ApiPath(link);
        }
        return items;
    }

    private static string ApiPath(string link)
    {
        if (link.StartsWith("/v1/", StringComparison.Ordinal))
            return link;
        if (Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort && uri.Host.Equals("api.appstoreconnect.apple.com", StringComparison.OrdinalIgnoreCase) &&
            uri.UserInfo.Length == 0 && uri.AbsolutePath.StartsWith("/v1/", StringComparison.Ordinal))
            return uri.PathAndQuery;
        throw new InvalidOperationException("App Store Connect 返回了异常的分页链接。");
    }

    private static string Value(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains(','))
            throw new ArgumentException("应用 ID、版本或构建号格式不正确。");
        return Uri.EscapeDataString(value);
    }

    private static object Link(string type, string id) => new { type, id };

    private static string RequiredId(JsonElement value) => String(Property(value, "id")) ??
        throw new InvalidOperationException("Apple API 响应缺少资源 ID。");

    private static string? Attr(JsonElement value, string name) => String(Property(Property(value, "attributes"), name));

    private static string? RelationshipId(JsonElement value, string name) =>
        String(Property(Property(Property(Property(value, "relationships"), name), "data"), "id"));

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? String(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
