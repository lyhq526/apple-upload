using System.Net;
using System.Text;
using System.Text.Json;

namespace IpaReleaseDesk;

internal sealed record ReviewNotes(string? Id, string Notes);

internal sealed class ReleaseNotesService(AppleApi api)
{
    internal const int WhatsNewMaxCharacters = 4000;
    internal const int ReviewNotesMaxBytes = 4000;

    internal async Task<ReviewNotes> GetReviewNotesAsync(string versionId, CancellationToken ct)
    {
        var versionPath = $"/v1/appStoreVersions/{PathId(versionId)}";
        JsonElement response;
        try
        {
            response = await api.GetAsync($"{versionPath}/appStoreReviewDetail?fields[appStoreReviewDetails]=notes", ct);
        }
        catch (AppleApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // A missing detail and a missing version both yield 404 on the relationship URL.
            await api.GetAsync($"{versionPath}?fields[appStoreVersions]=versionString", ct);
            return new(null, "");
        }

        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("data", out var data))
            throw new InvalidDataException("Apple API 返回的审核资料缺少数据。");
        if (data.ValueKind == JsonValueKind.Null)
            return new(null, "");
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("id", out var id) ||
            id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
            throw new InvalidDataException("Apple API 返回的审核资料缺少 ID。");
        var notes = data.TryGetProperty("attributes", out var attributes) &&
                    attributes.ValueKind == JsonValueKind.Object &&
                    attributes.TryGetProperty("notes", out var text) && text.ValueKind == JsonValueKind.String
            ? NormalizeText(text.GetString()!) : "";
        return new(id.GetString(), notes);
    }

    internal async Task SaveReviewNotesAsync(string versionId, ReviewNotes expected, string notes, CancellationToken ct)
    {
        notes = NormalizeText(notes);
        if (Encoding.UTF8.GetByteCount(notes) > ReviewNotesMaxBytes)
            throw new ArgumentException($"审核备注不能超过 {ReviewNotesMaxBytes} 字节（UTF-8）。");
        var detailId = expected.Id;
        if (string.IsNullOrWhiteSpace(detailId))
            throw new InvalidOperationException("请先在 App Store Connect 的 App 审核信息中填写并保存联系资料，再刷新后编辑审核备注。");

        var current = await GetReviewNotesAsync(versionId, ct);
        if (!string.Equals(current.Id, detailId, StringComparison.Ordinal) ||
            !string.Equals(current.Notes, NormalizeText(expected.Notes), StringComparison.Ordinal))
            throw new InvalidOperationException("Apple 上的审核备注或审核资料已变更。请先复制当前草稿，再重新读取并核对。");
        if (string.Equals(notes, current.Notes, StringComparison.Ordinal))
            return;

        await api.PatchAsync($"/v1/appStoreReviewDetails/{PathId(detailId)}", new
        {
            data = new { type = "appStoreReviewDetails", id = detailId, attributes = new { notes } }
        }, ct);
    }

    internal async Task SaveWhatsNewAsync(string localizationId, string whatsNew, CancellationToken ct)
    {
        whatsNew = NormalizeText(whatsNew);
        if (whatsNew.EnumerateRunes().Count() > WhatsNewMaxCharacters)
            throw new ArgumentException($"公开更新说明不能超过 {WhatsNewMaxCharacters} 个字符。");

        await api.PatchAsync($"/v1/appStoreVersionLocalizations/{PathId(localizationId)}", new
        {
            data = new { type = "appStoreVersionLocalizations", id = localizationId, attributes = new { whatsNew } }
        }, ct);
    }

    internal static string NormalizeText(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string PathId(string id) => string.IsNullOrWhiteSpace(id) || id is "." or ".."
        ? throw new ArgumentException("App Store Connect 资源 ID 不能为空或无效。")
        : Uri.EscapeDataString(id);
}
