using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IpaReleaseDesk;

internal sealed record AccountProfile
{
    [JsonRequired] public Guid Id { get; init; }
    [JsonRequired] public string Name { get; init; } = "";
    public bool PasswordMode { get; init; }
    public string IpaPath { get; init; } = "";
    public string KeyId { get; init; } = "";
    public string IssuerId { get; init; } = "";
    public bool Individual { get; init; }
    public string KeyPath { get; init; } = "";
    public string KeyPem { get; init; } = "";
    public string Email { get; init; } = "";
    public string Password { get; init; } = "";
    public string TransporterPath { get; init; } = "";
    public string DescriptionPath { get; init; } = "";
    public string Provider { get; init; } = "";
    public string BundleId { get; init; } = "";
    public string Version { get; init; } = "";
    public string BuildNumber { get; init; } = "";

    public override string ToString() => Name;
}

internal sealed record ProfileData
{
    [JsonRequired] public List<AccountProfile> Profiles { get; init; } = [];
    public Guid? ActiveId { get; init; }
}

internal sealed class ProfileStore
{
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private const int MaxProfiles = 256;
    private static ReadOnlySpan<byte> Header => "IPARELEASEDESK\u0001"u8;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    private readonly string _filePath;
    private readonly object _gate = new();
    private byte[]? _loadedFingerprint;

    internal ProfileStore(string? filePath = null)
    {
        if (filePath is null)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local))
                throw new IOException("找不到当前 Windows 用户的本机应用数据目录。");
            filePath = Path.Combine(local, "IpaReleaseDesk", "profiles.dat");
        }

        _filePath = Path.GetFullPath(filePath);
    }

    internal ProfileData Load()
    {
        lock (_gate)
        {
            var ciphertext = ReadCiphertext();
            if (ciphertext is null)
            {
                _loadedFingerprint = null;
                return new ProfileData();
            }

            var plaintext = Dpapi(ciphertext, protect: false);
            try
            {
                var data = JsonSerializer.Deserialize<ProfileData>(plaintext, JsonOptions);
                Validate(data);
                _loadedFingerprint = SHA256.HashData(ciphertext);
                return data!;
            }
            catch (JsonException)
            {
                throw new InvalidDataException("本机账号配置的数据格式无效，已保留原文件。");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    internal void Save(ProfileData data)
    {
        lock (_gate) SaveCore(data);
    }

    private void SaveCore(ProfileData data)
    {
        Validate(data);
        var directory = Path.GetDirectoryName(_filePath)!;
        Directory.CreateDirectory(directory);
        using var storeLock = OpenStoreLock();
        var current = ReadCiphertext();
        if (current is null ? _loadedFingerprint is not null : _loadedFingerprint is null ||
            !SHA256.HashData(current).AsSpan().SequenceEqual(_loadedFingerprint))
            throw new IOException("本机账号配置已被其他窗口修改。请重新打开工具，读取最新配置后再保存。");

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions);
        byte[] encrypted;
        try
        {
            if (plaintext.Length >= MaxFileBytes)
                throw new InvalidDataException("本机账号配置大小超出限制。");
            encrypted = Dpapi(plaintext, protect: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        if (encrypted.Length > MaxFileBytes - Header.Length)
            throw new InvalidDataException("本机账号配置大小超出限制。");

        var fingerprint = SHA256.HashData(encrypted);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(_filePath)}.{Guid.NewGuid():N}.tmp");
        var tempCreated = false;
        try
        {
            using (var temp = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                tempCreated = true;
                temp.Write(Header);
                temp.Write(encrypted);
                temp.Flush(flushToDisk: true);
            }

            if (current is not null)
                File.Replace(tempPath, _filePath, null);
            else
                File.Move(tempPath, _filePath);
            tempCreated = false;
            _loadedFingerprint = fingerprint;
        }
        finally
        {
            if (tempCreated)
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private FileStream OpenStoreLock()
    {
        try { return new FileStream(_filePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException("另一个窗口正在保存本机账号配置，请稍后重试。", ex);
        }
    }

    private byte[]? ReadCiphertext()
    {
        FileStream input;
        try { input = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }

        byte[] ciphertext;
        using (input)
        {
            var length = input.Length;
            if (length <= Header.Length || length > MaxFileBytes)
                throw new InvalidDataException("本机账号配置文件长度无效，已保留原文件。");

            Span<byte> header = stackalloc byte[Header.Length];
            input.ReadExactly(header);
            if (!header.SequenceEqual(Header))
                throw new InvalidDataException("本机账号配置文件格式无效或版本不兼容，已保留原文件。");
            ciphertext = new byte[(int)length - Header.Length];
            input.ReadExactly(ciphertext);
            if (input.ReadByte() != -1)
                throw new InvalidDataException("本机账号配置文件长度无效，已保留原文件。");
        }

        return ciphertext;
    }

    private static void Validate(ProfileData? data)
    {
        if (data?.Profiles is null || data.Profiles.Count > MaxProfiles)
            throw new InvalidDataException($"本机账号配置无效，最多可保存 {MaxProfiles} 个账号。");

        var ids = new HashSet<Guid>();
        foreach (var profile in data.Profiles)
        {
            if (profile is null || profile.Id == Guid.Empty || !ids.Add(profile.Id) ||
                string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 100 || profile.Name.Any(char.IsControl))
                throw new InvalidDataException("本机账号配置包含无效的名称或重复的账号标识。");

            if (new[] { profile.IpaPath, profile.KeyId, profile.IssuerId, profile.KeyPath, profile.KeyPem, profile.Email,
                       profile.Password, profile.TransporterPath, profile.DescriptionPath, profile.Provider, profile.BundleId,
                       profile.Version, profile.BuildNumber }.Any(value => value is null || value.Length > 32_767))
                throw new InvalidDataException("本机账号配置包含无效或过长的字段。");
        }

        if (data.ActiveId is Guid active && !ids.Contains(active))
            throw new InvalidDataException("本机账号配置中的当前账号不存在。");
    }

    private static byte[] Dpapi(byte[] bytes, bool protect)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("本机账号配置只能由 Windows 保存或读取。");

        const uint uiForbidden = 0x1;
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var output = new DataBlob();
        try
        {
            var input = new DataBlob { Length = bytes.Length, Data = pinned.AddrOfPinnedObject() };
            var success = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, uiForbidden, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, uiForbidden, out output);
            if (!success)
            {
                var error = new Win32Exception(Marshal.GetLastPInvokeError());
                if (protect) throw new IOException("Windows 无法加密本机账号配置。", error);
                throw new InvalidDataException("Windows 无法解密本机账号配置，已保留原文件。请使用保存时的 Windows 用户。", error);
            }

            if (output.Length <= 0 || output.Length > MaxFileBytes || output.Data == IntPtr.Zero)
                throw new InvalidDataException("本机账号配置大小超出限制。");
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
            {
                if (!protect && output.Length > 0)
                {
                    var zeros = new byte[Math.Min(output.Length, 4096)];
                    for (int offset = 0; offset < output.Length; offset += zeros.Length)
                        Marshal.Copy(zeros, 0, IntPtr.Add(output.Data, offset), Math.Min(zeros.Length, output.Length - offset));
                }

                _ = LocalFree(output.Data);
            }
            pinned.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        internal int Length;
        internal IntPtr Data;
    }

    [DllImport("Crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob dataOut);

    [DllImport("Crypt32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob dataOut);

    [DllImport("Kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr pointer);
}
