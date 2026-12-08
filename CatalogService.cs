using System.Globalization;
using System.Net;
using System.Text.Json;

namespace IpaReleaseDesk;

internal sealed record CatalogApp(string Id, string Name, string BundleId, string Sku, string PrimaryLocale);

internal sealed record CatalogVersion(string Id, string Number, string State, string Platform, string ReleaseType,
    string? EarliestReleaseDate, string? CreatedDate)
{
    internal string? LegacyState { get; init; }
    internal bool? Downloadable { get; init; }
    internal bool IsLive => (State is "READY_FOR_DISTRIBUTION" or "READY_FOR_SALE") &&
        LegacyState is not ("REMOVED_FROM_SALE" or "DEVELOPER_REMOVED_FROM_SALE" or "PREORDER_READY_FOR_SALE") &&
        Downloadable is not false;
}

internal sealed record CatalogLocalization(string Id, string Locale, string WhatsNew, string Description, string Keywords,
    string PromotionalText, string SupportUrl, string MarketingUrl);

internal sealed record CatalogDetails(IReadOnlyList<CatalogVersion> Versions, IReadOnlyList<CatalogAppInfo> AppInfos)
{
    internal bool? HasAvailableTerritory { get; init; }
    internal IReadOnlyList<string> Warnings { get; init; } = [];
}

internal sealed record CatalogAppInfo(string State, string PrimaryCategory, string SecondaryCategory,
    IReadOnlyList<CatalogAppInfoLocalization> Localizations);

internal sealed record CatalogAppInfoLocalization(string Locale, string Name, string Subtitle, string PrivacyPolicyUrl);

internal sealed class CatalogService(AppleApi api)
{
    private static readonly Uri Origin = new("https://api.appstoreconnect.apple.com");
    private const int MaxPages = 50;
    private const string AppFields = "fields[apps]=name,bundleId,sku,primaryLocale";
    private const string VersionFields = "fields[appStoreVersions]=versionString,appVersionState,appStoreState,platform,releaseType,earliestReleaseDate,createdDate,downloadable";
    private const string InfoFields = "fields[appInfos]=state,appStoreState,primaryCategory,secondaryCategory&include=primaryCategory,secondaryCategory";
    private const string InfoLocalizationFields = "fields[appInfoLocalizations]=locale,name,subtitle,privacyPolicyUrl";
    private const string VersionLocalizationFields = "fields[appStoreVersionLocalizations]=locale,whatsNew,description,keywords,promotionalText,supportUrl,marketingUrl";

    internal async Task<IReadOnlyList<CatalogApp>> ListAppsAsync(CancellationToken ct)
    {
        var records = await ReadListAsync($"/v1/apps?{AppFields}&sort=name&limit=200", ct).ConfigureAwait(false);
        return records.Select(item =>
        {
            var attr = Get(item, "attributes");
            return new CatalogApp(Id(item), Field(attr, "name"), Field(attr, "bundleId"), Field(attr, "sku"), Field(attr, "primaryLocale"));
        }).ToArray();
    }

    internal async Task<CatalogDetails> GetDetailsAsync(string appId, CancellationToken ct)
    {
        var app = PathId(appId);
        var versionRecords = await ReadListAsync($"/v1/apps/{app}/appStoreVersions?filter[platform]=IOS&{VersionFields}&limit=200", ct)
            .ConfigureAwait(false);
        var versions = versionRecords.Select(ReadVersion)
            .Where(version => version.Platform == "IOS")
            .OrderByDescending(version => ParseDate(version.CreatedDate))
            .ThenByDescending(version => System.Version.TryParse(version.Number, out var parsed) ? parsed : null)
            .ThenByDescending(version => version.Number, StringComparer.Ordinal)
            .ToArray();

        var warnings = new List<string>();
        var infoRecords = await ReadSupplementAsync("应用信息", warnings, ct,
            () => ReadListAsync($"/v1/apps/{app}/appInfos?{InfoFields}&limit=200", ct), []).ConfigureAwait(false);
        var appInfos = new List<CatalogAppInfo>(infoRecords.Count);
        foreach (var record in infoRecords)
        {
            var info = PathId(Id(record));
            var attr = Get(record, "attributes");
            var relationships = Get(record, "relationships");
            var localizations = await ReadSupplementAsync("应用信息的本地化资料", warnings, ct,
                () => ReadListAsync($"/v1/appInfos/{info}/appInfoLocalizations?{InfoLocalizationFields}&limit=200", ct), []).ConfigureAwait(false);
            appInfos.Add(new CatalogAppInfo(
                Text(attr, "state") ?? Field(attr, "appStoreState"),
                RelationshipId(relationships, "primaryCategory"), RelationshipId(relationships, "secondaryCategory"),
                localizations.Select(item =>
                {
                    var localization = Get(item, "attributes");
                    return new CatalogAppInfoLocalization(Field(localization, "locale"), Field(localization, "name"),
                        Field(localization, "subtitle"), Field(localization, "privacyPolicyUrl"));
                }).OrderBy(item => item.Locale, StringComparer.OrdinalIgnoreCase).ToArray()));
        }

        var availability = versions.Any(version => version.IsLive)
            ? await ReadSupplementAsync("地区可用性", warnings, ct, () => ReadTerritoryAvailabilityAsync(app, ct), null).ConfigureAwait(false)
            : null;
        ct.ThrowIfCancellationRequested();
        return new CatalogDetails(versions, appInfos.ToArray())
        {
            HasAvailableTerritory = availability,
            Warnings = warnings.Distinct(StringComparer.Ordinal).ToArray()
        };
    }

    internal async Task<IReadOnlyList<CatalogLocalization>> GetVersionLocalizationsAsync(string versionId, CancellationToken ct)
    {
        var records = await ReadListAsync($"/v1/appStoreVersions/{PathId(versionId)}/appStoreVersionLocalizations?{VersionLocalizationFields}&limit=200", ct)
            .ConfigureAwait(false);
        return records.Select(item =>
        {
            var attr = Get(item, "attributes");
            return new CatalogLocalization(Id(item), Field(attr, "locale"), Field(attr, "whatsNew"), Field(attr, "description"),
                Field(attr, "keywords"), Field(attr, "promotionalText"), Field(attr, "supportUrl"), Field(attr, "marketingUrl"));
        }).OrderBy(item => item.Locale, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static CatalogVersion ReadVersion(JsonElement item)
    {
        var attr = Get(item, "attributes");
        var legacyState = Text(attr, "appStoreState");
        return new CatalogVersion(Id(item), Field(attr, "versionString"), Text(attr, "appVersionState") ?? legacyState ?? "",
            Field(attr, "platform"), Field(attr, "releaseType"), Text(attr, "earliestReleaseDate"), Text(attr, "createdDate"))
        {
            LegacyState = legacyState,
            Downloadable = Get(attr, "downloadable").ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
        };
    }

    private async Task<bool?> ReadTerritoryAvailabilityAsync(string escapedAppId, CancellationToken ct)
    {
        var availability = await api.GetAsync($"/v1/apps/{escapedAppId}/appAvailabilityV2", ct).ConfigureAwait(false);
        if (Text(Get(availability, "data"), "id") is not { Length: > 0 } availabilityId)
            return null;

        var territories = await ReadListAsync($"/v2/appAvailabilities/{PathId(availabilityId)}/territoryAvailabilities?fields[territoryAvailabilities]=contentStatuses&limit=200", ct)
            .ConfigureAwait(false);
        var unknown = false;
        foreach (var territory in territories)
        {
            var statuses = Get(Get(territory, "attributes"), "contentStatuses");
            if (statuses.ValueKind != JsonValueKind.Array || statuses.GetArrayLength() == 0)
                unknown = true;
            else if (statuses.EnumerateArray().Any(status => status.ValueKind == JsonValueKind.String && status.GetString() == "AVAILABLE"))
                return true;
        }

        return unknown || territories.Count == 0 ? null : false;
    }

    private static async Task<T> ReadSupplementAsync<T>(string section, List<string> warnings, CancellationToken ct,
        Func<Task<T>> read, T fallback)
    {
        ct.ThrowIfCancellationRequested();
        try { return await read().ConfigureAwait(false); }
        catch (Exception ex) when (DescribeSupplementFailure(ex) is not null)
        {
            ct.ThrowIfCancellationRequested();
            warnings.Add($"暂未读取{section}：{DescribeSupplementFailure(ex)}。");
            return fallback;
        }
    }

    private static string? DescribeSupplementFailure(Exception error) => error switch
    {
        AppleApiException { StatusCode: HttpStatusCode.Unauthorized } or HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => null,
        AppleApiException { StatusCode: HttpStatusCode.Forbidden } => "密钥权限不足（HTTP 403）",
        AppleApiException { StatusCode: HttpStatusCode.NotFound } => "Apple 未找到对应资料（HTTP 404）",
        AppleApiException { StatusCode: HttpStatusCode.TooManyRequests } => "请求过于频繁，请稍后刷新（HTTP 429）",
        AppleApiException apiError => $"Apple API 返回 HTTP {(int)apiError.StatusCode}",
        TimeoutException => "等待 Apple 响应超时",
        HttpRequestException or IOException => "网络或读取错误",
        JsonException or InvalidDataException => "Apple 返回的数据格式异常",
        _ => null
    };

    private async Task<List<JsonElement>> ReadListAsync(string path, CancellationToken ct)
    {
        var initial = new Uri(Origin, path);
        Uri? next = initial;
        var pages = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var records = new List<JsonElement>();
        while (next is not null)
        {
            ct.ThrowIfCancellationRequested();
            if (!pages.Add(next.PathAndQuery))
                throw new InvalidDataException("Apple API 返回了重复的分页链接。");
            if (pages.Count > MaxPages)
                throw new InvalidDataException($"Apple API 数据超过 {MaxPages} 页，未显示不完整的列表。");

            var page = await api.GetAsync(next.PathAndQuery, ct).ConfigureAwait(false);
            var items = Get(page, "data");
            if (items.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Apple API 没有返回有效的列表。");
            foreach (var item in items.EnumerateArray())
                if (ids.Add(Id(item))) records.Add(item);

            var link = Get(Get(page, "links"), "next");
            if (link.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                next = null;
            else if (link.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(link.GetString()) ||
                !Uri.TryCreate(next, link.GetString(), out var parsed) || parsed.Scheme != Uri.UriSchemeHttps ||
                !parsed.Host.Equals(Origin.Host, StringComparison.OrdinalIgnoreCase) || !parsed.IsDefaultPort ||
                parsed.UserInfo.Length != 0 || parsed.Fragment.Length != 0 || parsed.AbsolutePath != initial.AbsolutePath)
                throw new InvalidDataException("Apple API 返回了无效的分页链接。");
            else
                next = parsed;
        }
        return records;
    }

    private static DateTimeOffset? ParseDate(string? date) => DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

    private static string PathId(string id) => !string.IsNullOrWhiteSpace(id) && id is not ("." or "..")
        ? Uri.EscapeDataString(id) : throw new ArgumentException("Apple 资源 ID 无效。", nameof(id));

    private static string RelationshipId(JsonElement relationships, string name) => Field(Get(Get(relationships, name), "data"), "id");

    private static string Id(JsonElement item) => Text(item, "id") is { Length: > 0 } id ? id
        : throw new InvalidDataException("Apple API 没有返回有效的资源 ID。");

    private static JsonElement Get(JsonElement json, string name) => json.ValueKind == JsonValueKind.Object &&
        json.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement json, string name) => Get(json, name) is { ValueKind: JsonValueKind.String } item
        ? item.GetString() : null;

    private static string Field(JsonElement json, string name) => Text(json, name) ?? "";
}
