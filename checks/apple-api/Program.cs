using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IpaReleaseDesk;

const string keyId = "ABC123DEF4";
const string issuerId = "01234567-89ab-cdef-0123-456789abcdef";
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var pem = key.ExportPkcs8PrivateKeyPem();

AppleApi.ValidatePem(pem);
using var personal = AppleApi.FromPem(pem, keyId, null);
var personalClaims = Verify(personal);
Assert(personalClaims.GetProperty("sub").GetString() == "user" && !personalClaims.TryGetProperty("iss", out _),
    "In-memory personal key uses the individual claims.");

using var team = AppleApi.FromPem("\uFEFF" + pem, keyId, issuerId);
var teamClaims = Verify(team);
Assert(teamClaims.GetProperty("iss").GetString() == issuerId && !teamClaims.TryGetProperty("sub", out _),
    "In-memory team key uses the issuer claim and accepts a UTF-8 BOM.");

var keyFile = Path.Combine(Path.GetTempPath(), $"IpaReleaseDesk-test-{Guid.NewGuid():N}.p8");
try
{
    File.WriteAllText(keyFile, pem, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    using var fileApi = new AppleApi(keyFile, keyId, issuerId);
    Assert(Verify(fileApi).GetProperty("iss").GetString() == issuerId, "The existing .p8 file path still loads.");
}
finally { File.Delete(keyFile); }

using var wrongCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
Reject(() => AppleApi.ValidatePem(wrongCurve.ExportPkcs8PrivateKeyPem()), "A private key on the wrong curve should be rejected.");
Reject(() => AppleApi.ValidatePem(key.ExportSubjectPublicKeyInfoPem()), "A public-only key should be rejected.");
Reject(() => AppleApi.ValidatePem("not a PEM"), "Malformed PEM should be rejected.");
Reject(() => AppleApi.ValidatePem(new string(' ', 4097) + pem), "Oversized PEM should be rejected.");
Reject(() => { using var _ = AppleApi.FromPem(pem, "short", null); }, "Invalid Key ID should be rejected.");
Reject(() => { using var _ = AppleApi.FromPem(pem, keyId, "not an issuer"); }, "Invalid Issuer ID should be rejected.");
Console.WriteLine("Apple API PEM import checks passed.");

JsonElement Verify(AppleApi api)
{
    var parts = api.CreateToken().Split('.');
    Assert(parts.Length == 3 && key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Decode(parts[2]),
        HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation), "JWT signature must match the imported key.");
    using var header = JsonDocument.Parse(Decode(parts[0]));
    Assert(header.RootElement.GetProperty("kid").GetString() == keyId, "JWT uses the configured Key ID.");
    using var claims = JsonDocument.Parse(Decode(parts[1]));
    return claims.RootElement.Clone();
}

static byte[] Decode(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));

static void Reject(Action action, string message)
{
    try { action(); }
    catch (ArgumentException) { return; }
    throw new InvalidOperationException(message);
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
