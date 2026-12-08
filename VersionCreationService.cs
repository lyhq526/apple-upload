using System.Globalization;
using System.Text.Json;

namespace IpaReleaseDesk;

internal sealed class VersionCreationService(AppleApi api)
{
    private const string ResourceType = "appStoreVersions";
    private const string Platform = "IOS";
    private const string ReleaseType = "MANUAL";
    private const string Unconfirmed = "无法确认 Apple 是否已创建版本。请先刷新应用的版本列表，再决定是否重试。";

    internal static string ValidateVersionNumber(string versionNumber, IEnumerable<CatalogVersion>? existingVersions = null)
    {
        var number = versionNumber.Trim();
        if (!TryParseNumber(number, out var parsed))
            throw new ArgumentException("请输入由数字和点组成的版本号，例如 2.1 或 2.1.0。");

        if (existingVersions is null) return number;
        CatalogVersion? newest = null;
        Version? newestNumber = null;
        foreach (var version in existingVersions)
        {
            if (version.Platform != Platform || !TryParseNumber(version.Number, out var current)) continue;
            if (current == parsed) throw new ArgumentException($"iOS 版本 {version.Number} 已存在，请在列表中选择该版本。");
            if (IsPublicationState(version.State, version.LegacyState) && (newestNumber is null || current > newestNumber))
                (newest, newestNumber) = (version, current);
        }
        if (newest is not null && parsed < newestNumber)
            throw new ArgumentException($"新版本号必须高于已发布的 iOS 版本 {newest.Number}。");
        return number;
    }

    internal async Task<CatalogVersion> CreateAsync(string appId, string versionNumber, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(appId)) throw new ArgumentException("请先选择 App Store Connect 中的应用。");
        var number = ValidateVersionNumber(versionNumber);
        ct.ThrowIfCancellationRequested();
        JsonElement response;
        try
        {
            response = await api.PostAsync("/v1/appStoreVersions", new
            {
                data = new
                {
                    type = ResourceType,
                    attributes = new { platform = Platform, versionString = number, releaseType = ReleaseType },
                    relationships = new { app = new { data = new { type = "apps", id = appId } } }
                }
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested ||
            ex is AppleApiException { StatusCode: >= System.Net.HttpStatusCode.InternalServerError })
        {
            throw new InvalidOperationException(Unconfirmed, ex);
        }

        var data = Get(response, "data");
        var attributes = Get(data, "attributes");
        var id = Text(data, "id");
        var type = Text(data, "type");
        var returnedNumber = Text(attributes, "versionString") ?? number;
        var returnedPlatform = Text(attributes, "platform") ?? Platform;
        if (string.IsNullOrWhiteSpace(id) || (type is not null && type != ResourceType) || returnedPlatform != Platform ||
            !TryParseNumber(returnedNumber, out var returned) || !TryParseNumber(number, out var requested) || returned != requested)
            throw new InvalidDataException(Unconfirmed);

        var legacyState = Text(attributes, "appStoreState");
        return new CatalogVersion(id, returnedNumber, Text(attributes, "appVersionState") ?? legacyState ?? "PREPARE_FOR_SUBMISSION",
            Platform, Text(attributes, "releaseType") ?? ReleaseType, Text(attributes, "earliestReleaseDate"), Text(attributes, "createdDate"))
        {
            LegacyState = legacyState
        };
    }

    private static bool TryParseNumber(string value, out Version version)
    {
        version = new Version(0, 0, 0);
        var parts = value.Split('.');
        if (parts.Length > 3) return false;
        Span<int> numbers = stackalloc int[3];
        numbers.Clear();
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0 || !part.All(char.IsAsciiDigit) ||
                !int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return false;
        }
        version = new Version(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    private static JsonElement Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    private static bool IsPublicationState(string state, string? legacyState) => Published(state) || Published(legacyState);

    private static bool Published(string? state) => state is "READY_FOR_DISTRIBUTION" or "READY_FOR_SALE" or "REPLACED_WITH_NEW_VERSION";
}
