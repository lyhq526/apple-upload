using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace IpaReleaseDesk;

internal sealed record UploadResult(string AppId, string BundleId, string Version, string BuildNumber, string UploadId, string? State)
{
    internal string Platform { get; init; } = "IOS";
    internal string? BuildId { get; init; }
}

internal sealed record UploadProgress(string Message, int? Percent = null);

internal sealed record UploadStatus(string? State, string? BuildId, IReadOnlyList<string> Messages);

internal sealed class BuildUploader(AppleApi api, HttpClient? uploadClient = null)
{
    private static readonly HttpClient DefaultUploadClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(45)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient _uploadClient = uploadClient ?? DefaultUploadClient;

    internal async Task<UploadResult> UploadAsync(string path, IProgress<UploadProgress>? progress, CancellationToken ct)
    {
        if (!string.Equals(Path.GetExtension(path), ".ipa", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 .ipa 文件。");

        ct.ThrowIfCancellationRequested();
        progress?.Report(new("读取 IPA 信息…", 0));
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        var metadata = IpaMetadata.Read(file);
        var size = file.Length;
        var appId = await api.ResolveAppAsync(metadata.BundleId, ct).ConfigureAwait(false);

        progress?.Report(new($"创建上传记录：{metadata.BundleId} · {metadata.Version} ({metadata.BuildNumber})", 0));
        var buildResponse = await api.PostAsync("/v1/buildUploads", new
        {
            data = new
            {
                type = "buildUploads",
                attributes = new
                {
                    cfBundleShortVersionString = metadata.Version,
                    cfBundleVersion = metadata.BuildNumber,
                    platform = metadata.Platform
                },
                relationships = new { app = new { data = new { type = "apps", id = appId } } }
            }
        }, ct).ConfigureAwait(false);
        var uploadId = RequiredText(buildResponse.GetProperty("data"), "id");
        progress?.Report(new($"Apple 上传记录 ID：{uploadId}"));

        var uploadFileResponse = await api.PostAsync("/v1/buildUploadFiles", new
        {
            data = new
            {
                type = "buildUploadFiles",
                attributes = new { fileName = Path.GetFileName(path), fileSize = size, uti = "com.apple.ipa", assetType = "ASSET" },
                relationships = new { buildUpload = new { data = new { type = "buildUploads", id = uploadId } } }
            }
        }, ct).ConfigureAwait(false);
        var asset = uploadFileResponse.GetProperty("data");
        var fileId = RequiredText(asset, "id");
        var operations = ReadOperations(asset.GetProperty("attributes"), size);
        progress?.Report(new($"开始上传 {operations.Length} 个分片…", 0));

        long bytesCompleted = 0;
        int lastPercent = 0;
        for (var i = 0; i < operations.Length; i++)
        {
            await SendPartAsync(file.SafeFileHandle, operations[i], i + 1, bytes =>
            {
                var percent = Math.Min(99, (int)((bytesCompleted + bytes) * 100d / size));
                if (percent <= lastPercent) return;
                lastPercent = percent;
                progress?.Report(new(string.Empty, percent));
            }, progress, ct).ConfigureAwait(false);
            bytesCompleted += operations[i].Length;
        }

        progress?.Report(new("传输完成，正在通知 Apple 开始处理…", 99));
        // Apple’s Build Upload API walkthrough commits the IPA by setting uploaded alone.
        var commit = await api.PatchAsync($"/v1/buildUploadFiles/{Uri.EscapeDataString(fileId)}", new
        {
            data = new { type = "buildUploadFiles", id = fileId, attributes = new { uploaded = true } }
        }, ct).ConfigureAwait(false);
        var fileAttributes = commit.GetProperty("data").GetProperty("attributes");
        if (fileAttributes.TryGetProperty("assetDeliveryState", out var delivery) && OptionalText(delivery, "state") == "FAILED")
            throw new InvalidOperationException("Apple 未接受该 IPA 上传。" + FormatMessages(ReadMessages(delivery)));

        progress?.Report(new("Apple 已接收 IPA，正在查询构建状态…", 100));
        UploadStatus? status;
        try
        {
            status = await GetStatusAsync(uploadId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status = null; // The upload has already been committed; only the optional status request was canceled.
        }
        catch (Exception)
        {
            progress?.Report(new("Apple 已接收 IPA，暂时无法查询处理状态。可稍后刷新。"));
            status = null;
        }

        if (status is not null)
        {
            foreach (var message in status.Messages) progress?.Report(new(message));
            if (status.State == "FAILED")
                throw new InvalidOperationException("Apple 处理 IPA 失败。" + FormatMessages(status.Messages));
        }

        return new UploadResult(appId, metadata.BundleId, metadata.Version, metadata.BuildNumber, uploadId, status?.State)
        {
            Platform = metadata.Platform,
            BuildId = status?.BuildId
        };
    }

    internal async Task<UploadStatus> GetStatusAsync(string uploadId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(uploadId)) throw new ArgumentException("请输入 Apple 上传记录 ID。", nameof(uploadId));
        var response = await api.GetAsync($"/v1/buildUploads/{Uri.EscapeDataString(uploadId)}?include=build", ct).ConfigureAwait(false);
        var resource = response.GetProperty("data");
        var attributes = resource.GetProperty("attributes");
        var state = attributes.TryGetProperty("state", out var value) ? value : default;
        string? buildId = null;
        if (resource.TryGetProperty("relationships", out var relationships) && relationships.ValueKind == JsonValueKind.Object &&
            relationships.TryGetProperty("build", out var build) && build.ValueKind == JsonValueKind.Object &&
            build.TryGetProperty("data", out var buildData))
            buildId = OptionalText(buildData, "id");
        return new UploadStatus(OptionalText(state, "state"), buildId, ReadMessages(state));
    }

    private async Task SendPartAsync(SafeFileHandle handle, UploadOperation operation, int number,
        Action<long> onBytes, IProgress<UploadProgress>? progress, CancellationToken ct)
    {
        const int attempts = 3;
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCancellation.CancelAfter(TimeSpan.FromMinutes(30));
            using var request = new HttpRequestMessage(HttpMethod.Put, operation.Url)
            {
                Content = new FileRangeContent(handle, operation.Offset, operation.Length, onBytes)
            };
            request.Content.Headers.ContentLength = operation.Length;
            foreach (var (name, value) in operation.Headers)
            {
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length != operation.Length)
                        throw new InvalidDataException("Apple 返回的传输长度与分片大小不一致。");
                    continue;
                }
                if (!request.Headers.TryAddWithoutValidation(name, value) && !request.Content.Headers.TryAddWithoutValidation(name, value))
                    throw new InvalidDataException($"无法设置 Apple 要求的上传请求头 {name}。");
            }

            string issue;
            TimeSpan? retryAfter = null;
            try
            {
                using var response = await _uploadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCancellation.Token)
                    .ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return;
                var code = (int)response.StatusCode;
                issue = $"HTTP {code}";
                if (code is not (408 or 429) && code < 500)
                    throw new HttpRequestException($"第 {number} 个 IPA 分片上传失败：{issue}。", null, response.StatusCode);
                retryAfter = response.Headers.RetryAfter?.Delta;
                if (response.Headers.RetryAfter?.Date is { } retryDate) retryAfter = retryDate - DateTimeOffset.UtcNow;
            }
            catch (HttpRequestException ex) when (!ex.StatusCode.HasValue)
            {
                issue = "网络连接中断";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                issue = "连接超时";
            }

            if (attempt == attempts)
                throw new HttpRequestException($"第 {number} 个 IPA 分片上传失败：{issue}。已重试 {attempts - 1} 次。");
            progress?.Report(new($"第 {number} 个 IPA 分片出现{issue}，正在重试…"));
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(retryAfter?.TotalSeconds ?? Math.Pow(2, attempt - 1), 1, 60)), ct)
                .ConfigureAwait(false);
        }
    }

    private static UploadOperation[] ReadOperations(JsonElement attributes, long size)
    {
        if (!attributes.TryGetProperty("uploadOperations", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Apple 没有返回 IPA 上传分片。");
        var operations = items.EnumerateArray().Select(item =>
        {
            var endpoint = RequiredText(item, "url");
            if (RequiredText(item, "method") != "PUT" || !Uri.TryCreate(endpoint, UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length > 0 || url.Fragment.Length > 0)
                throw new InvalidDataException("Apple 返回了无效的 IPA 分片上传地址或请求方法。");

            (string, string)[] headers = [];
            if (item.TryGetProperty("requestHeaders", out var rawHeaders) && rawHeaders.ValueKind == JsonValueKind.Array)
            {
                headers = rawHeaders.EnumerateArray().Select(header =>
                    (RequiredText(header, "name"), RequiredText(header, "value"))).ToArray();
                if (headers.Any(pair => pair.Item1.Contains('\r') || pair.Item1.Contains('\n') ||
                    pair.Item2.Contains('\r') || pair.Item2.Contains('\n')))
                    throw new InvalidDataException("Apple 返回了无效的 IPA 上传请求头。");
            }
            return new UploadOperation(url, item.GetProperty("offset").GetInt64(), item.GetProperty("length").GetInt64(), headers);
        }).OrderBy(operation => operation.Offset).ToArray();

        long next = 0;
        foreach (var operation in operations)
        {
            if (operation.Offset != next || operation.Length <= 0 || operation.Length > size - next)
                throw new InvalidDataException("Apple 返回的 IPA 分片范围无效。");
            next += operation.Length;
        }
        if (operations.Length == 0 || next != size)
            throw new InvalidDataException("Apple 返回的分片没有覆盖完整的 IPA 文件。");
        return operations;
    }

    private static List<string> ReadMessages(JsonElement state)
    {
        var messages = new List<string>();
        if (state.ValueKind != JsonValueKind.Object) return messages;
        foreach (var (name, label) in new[] { ("errors", "错误"), ("warnings", "警告"), ("infos", "信息") })
        {
            if (!state.TryGetProperty(name, out var entries) || entries.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in entries.EnumerateArray())
            {
                var code = OptionalText(item, "code");
                var description = OptionalText(item, "description");
                if (code is null && description is null) continue;
                messages.Add($"{label}：{string.Join(" · ", new[] { code, description }.OfType<string>())}");
            }
        }
        return messages;
    }

    private static string FormatMessages(IReadOnlyList<string> messages) => messages.Count == 0 ? string.Empty
        : Environment.NewLine + string.Join(Environment.NewLine, messages);

    private static string RequiredText(JsonElement owner, string prop) => OptionalText(owner, prop)
        ?? throw new InvalidDataException($"Apple 的响应缺少 {prop}。");

    private static string? OptionalText(JsonElement owner, string prop) => owner.ValueKind == JsonValueKind.Object &&
        owner.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed record UploadOperation(Uri Url, long Offset, long Length, (string Name, string Value)[] Headers);

    private sealed class FileRangeContent(SafeFileHandle handle, long offset, long length, Action<long> onBytes) : HttpContent
    {
        protected override bool TryComputeLength(out long contentLength)
        {
            contentLength = length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => CopyAsync(stream, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            CopyAsync(stream, cancellationToken);

        private async Task CopyAsync(Stream output, CancellationToken ct)
        {
            const int bufferLength = 256 * 1024;
            var buffer = ArrayPool<byte>.Shared.Rent(bufferLength);
            try
            {
                long sent = 0;
                while (sent < length)
                {
                    var count = await RandomAccess.ReadAsync(handle,
                        buffer.AsMemory(0, (int)Math.Min(bufferLength, length - sent)), offset + sent, ct).ConfigureAwait(false);
                    if (count == 0) throw new EndOfStreamException("读取 IPA 分片时文件提前结束。");
                    await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    sent += count;
                    onBytes(sent);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
