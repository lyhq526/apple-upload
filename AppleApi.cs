using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IpaReleaseDesk;

internal sealed class AppleApi : IDisposable
{
    private const int MaxPemSize = 4096;
    private static readonly Uri Origin = new("https://api.appstoreconnect.apple.com");
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(90) };

    private readonly ECDsa _key;
    private readonly HttpClient _httpClient;
    private readonly string _keyId;
    private readonly string? _issuerId;

    internal AppleApi(string keyPath, string keyId, string? issuerId, HttpClient? httpClient = null)
        : this(LoadKeyFile(keyPath, keyId, issuerId), keyId, issuerId, httpClient)
    {
    }

    private AppleApi(ECDsa key, string keyId, string? issuerId, HttpClient? httpClient)
    {
        _key = key;
        _keyId = keyId;
        _issuerId = issuerId;
        _httpClient = httpClient ?? Client;
    }

    internal static AppleApi FromPem(string pem, string keyId, string? issuerId, HttpClient? httpClient = null)
    {
        ValidateIdentifiers(keyId, issuerId);
        return new AppleApi(ImportKey(pem.AsSpan()), keyId, issuerId, httpClient);
    }

    internal static void ValidatePem(string pem)
    {
        using var key = ImportKey(pem.AsSpan());
    }

    private static void ValidateIdentifiers(string keyId, string? issuerId)
    {
        if (keyId.Length != 10 || !keyId.All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException("请输入 App Store Connect 显示的 10 位 Key ID。");
        if (issuerId is not null && !Guid.TryParseExact(issuerId, "D", out _))
            throw new ArgumentException("请输入团队密钥的 Issuer ID（UUID 格式）。");
    }

    private static ECDsa LoadKeyFile(string keyPath, string keyId, string? issuerId)
    {
        ValidateIdentifiers(keyId, issuerId);
        if (!File.Exists(keyPath) || !string.Equals(Path.GetExtension(keyPath), ".p8", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择从 App Store Connect 下载的 .p8 密钥。");
        using var stream = File.OpenRead(keyPath);
        if (stream.Length > MaxPemSize)
            throw new ArgumentException("所选 .p8 文件过大，请检查文件。");
        using var reader = new StreamReader(stream);
        Span<char> pem = stackalloc char[MaxPemSize + 1];
        try
        {
            return ImportKey(pem[..reader.ReadBlock(pem)]);
        }
        finally
        {
            pem.Clear();
        }
    }

    private static ECDsa ImportKey(ReadOnlySpan<char> pem)
    {
        if (pem.Length > MaxPemSize)
            throw new ArgumentException("所选 .p8 密钥过大，请检查文件。");
        if (!pem.IsEmpty && pem[0] == '\uFEFF')
            pem = pem[1..];
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(pem);
            if (key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
                throw new CryptographicException();
            key.SignData(Array.Empty<byte>(), HashAlgorithmName.SHA256);
            return key;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            key.Dispose();
            throw new ArgumentException("无法读取 .p8 私钥。请使用 App Store Connect 下载的原始 API 私钥。");
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    internal Task<JsonElement> GetAsync(string path, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, path, null, ct);

    internal Task<JsonElement> PostAsync(string path, object body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, path, body, ct);

    internal Task<JsonElement> PatchAsync(string path, object body, CancellationToken ct) =>
        SendAsync(HttpMethod.Patch, path, body, ct);

    internal async Task<string> ResolveAppAsync(string bundleId, CancellationToken ct)
    {
        var response = await GetAsync($"/v1/apps?filter[bundleId]={Uri.EscapeDataString(bundleId)}&fields[apps]=bundleId&limit=2", ct);
        var apps = response.GetProperty("data").EnumerateArray()
            .Where(x => x.GetProperty("attributes").GetProperty("bundleId").GetString() == bundleId)
            .ToArray();
        if (apps.Length != 1)
            throw new InvalidOperationException($"找不到唯一的应用：{bundleId}。请确认 App Store Connect 已创建该应用，且密钥有访问权限。");
        return apps[0].GetProperty("id").GetString() ?? throw new InvalidDataException("Apple 未返回应用 ID。");
    }

    internal string CreateToken()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "ES256", kid = _keyId, typ = "JWT" }));
        var claims = new Dictionary<string, object>
        {
            ["iat"] = now,
            ["exp"] = now + 600,
            ["aud"] = "appstoreconnect-v1"
        };
        if (_issuerId is null) claims["sub"] = "user";
        else claims["iss"] = _issuerId;
        var unsigned = header + "." + Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        var signature = _key.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return unsigned + "." + Base64Url(signature);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        if (!Uri.TryCreate(Origin, path, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals(Origin.Host, StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Apple API 返回了无法使用的请求地址。");

        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = JsonContent.Create(body);
        HttpResponseMessage response;
        try { response = await _httpClient.SendAsync(request, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("等待 Apple API 响应超时。请先刷新状态，再决定是否重试。");
        }
        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new AppleApiException(response.StatusCode, ErrorDetails(content));
            if (string.IsNullOrWhiteSpace(content)) return default;
            using var json = JsonDocument.Parse(content);
            return json.RootElement.Clone();
        }
    }

    private static string ErrorDetails(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (!json.RootElement.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array)
                return "";
            return string.Join(Environment.NewLine, errors.EnumerateArray().Take(8).Select(error =>
                string.Join(" | ", new[] { "code", "title", "detail" }
                    .Select(k => error.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .Select(v => v!.Length > 600 ? v[..600] : v))));
        }
        catch (JsonException) { return ""; }
    }

    public void Dispose() => _key.Dispose();
}

internal sealed class AppleApiException(HttpStatusCode statusCode, string detail)
    : Exception($"Apple API 返回 HTTP {(int)statusCode}。{Hint(statusCode)}" +
                (detail.Length == 0 ? "" : Environment.NewLine + detail))
{
    internal HttpStatusCode StatusCode { get; } = statusCode;

    private static string Hint(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => "请检查 Key ID、密钥类型、Issuer ID、私钥和系统时间。",
        HttpStatusCode.Forbidden => "请检查密钥的角色和应用访问权限。",
        HttpStatusCode.TooManyRequests => "请求过于频繁，请稍后刷新。",
        _ => ""
    };
}
