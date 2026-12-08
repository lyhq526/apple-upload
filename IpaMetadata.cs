using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace IpaReleaseDesk;

internal sealed record IpaMetadata(string BundleId, string Version, string BuildNumber, string Platform)
{
    private const int MaxPlistBytes = 4 * 1024 * 1024;

    internal static IpaMetadata Read(string path)
    {
        using var file = File.OpenRead(path);
        return Read(file);
    }

    internal static IpaMetadata Read(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var candidates = archive.Entries.Where(entry =>
        {
            var parts = entry.FullName.Split('/');
            return parts.Length == 3 && parts[0] == "Payload" &&
                parts[1].EndsWith(".app", StringComparison.OrdinalIgnoreCase) && parts[2] == "Info.plist";
        }).Take(2).ToArray();

        if (candidates.Length != 1)
            throw new InvalidDataException("IPA 中应有一个 Payload/*.app/Info.plist，请选择导出用于 App Store 分发的 IPA。");

        var entry = candidates[0];
        if (entry.Length is <= 0 or > MaxPlistBytes)
            throw new InvalidDataException("主应用的 Info.plist 大小无效。");

        using var info = entry.Open();
        var bytes = new byte[(int)entry.Length];
        info.ReadExactly(bytes);
        if (info.ReadByte() != -1)
            throw new InvalidDataException("主应用的 Info.plist 长度无效。");

        Func<string, string?> scalar;
        Func<string, IEnumerable<string>> list;
        if (bytes.AsSpan().StartsWith("bplist00"u8))
        {
            var plist = new BinaryPlist(bytes);
            scalar = plist.StringValue;
            list = plist.StringList;
        }
        else
        {
            var plist = ReadXmlDictionary(bytes);
            scalar = key => plist.TryGetValue(key, out var item) && item.Name.LocalName is "string" or "integer"
                ? item.Value : null;
            list = key => plist.TryGetValue(key, out var item) && item.Name.LocalName == "array"
                ? item.Elements("string").Select(node => node.Value) : [];
        }

        string Required(string key)
        {
            var value = scalar(key)?.Trim();
            if (string.IsNullOrEmpty(value) || value.Length > 255 || value.Any(char.IsControl))
                throw new InvalidDataException($"主应用的 Info.plist 缺少有效的 {key}。");
            return value;
        }

        var bundleId = Required("CFBundleIdentifier");
        if (bundleId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.' && c != '-'))
            throw new InvalidDataException("IPA 的 Bundle ID 包含无效字符。");

        var supported = list("CFBundleSupportedPlatforms").ToArray();
        var nativePlatform = (supported.FirstOrDefault() ?? scalar("DTPlatformName") ?? "iPhoneOS").ToUpperInvariant();
        var platform = nativePlatform switch
        {
            "IPHONEOS" => "IOS",
            "APPLETVOS" => "TV_OS",
            "XROS" => "VISION_OS",
            _ => throw new InvalidDataException($"IPA 的平台 {nativePlatform} 不受支持，请使用真实设备的 App Store 构建。")
        };

        return new IpaMetadata(bundleId, Required("CFBundleShortVersionString"), Required("CFBundleVersion"), platform);
    }

    private static Dictionary<string, XElement> ReadXmlDictionary(byte[] bytes)
    {
        using var source = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = MaxPlistBytes
        });
        try
        {
            var document = XDocument.Load(reader);
            var elements = document.Root?.Element("dict")?.Elements().ToArray();
            if (elements is null || elements.Length % 2 != 0)
                throw new InvalidDataException("主应用的 Info.plist 不是有效的字典。");
            var values = new Dictionary<string, XElement>(StringComparer.Ordinal);
            for (int i = 0; i < elements.Length; i += 2)
            {
                if (elements[i].Name != "key" || !values.TryAdd(elements[i].Value, elements[i + 1]))
                    throw new InvalidDataException("主应用的 Info.plist 含有无效或重复的键。");
            }
            return values;
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException("无法读取主应用的 XML Info.plist。", ex);
        }
    }

    private sealed class BinaryPlist
    {
        private readonly byte[] _bytes;
        private readonly int _referenceLength;
        private readonly int _objectCount;
        private readonly int _offsetTable;
        private readonly int _offsetLength;
        private readonly Dictionary<string, int> _values = new(StringComparer.Ordinal);

        internal BinaryPlist(byte[] bytes)
        {
            _bytes = bytes;
            var trailer = bytes.Length - 32;
            if (trailer <= 8)
                throw Invalid();

            _offsetLength = bytes[trailer + 6];
            _referenceLength = bytes[trailer + 7];
            _objectCount = ReadInt(trailer + 8, 8, bytes.Length);
            var rootId = ReadInt(trailer + 16, 8, bytes.Length);
            _offsetTable = ReadInt(trailer + 24, 8, bytes.Length);
            if (_offsetLength is < 1 or > 8 || _referenceLength is < 1 or > 8 || _objectCount <= 0 ||
                _offsetTable is < 9 || _offsetTable > trailer || (long)_objectCount * _offsetLength > trailer - _offsetTable)
                throw Invalid();

            var root = ObjectOffset(rootId);
            var marker = bytes[root];
            if (marker >> 4 != 0xD)
                throw Invalid();

            // A binary plist dictionary stores an array of key references followed by its values.
            var (count, start) = CountAndStart(root);
            var spanLength = CheckedLength(count, 2 * _referenceLength);
            VerifyRange(start, spanLength, _offsetTable);
            var valueStart = start + count * _referenceLength;
            for (int i = 0; i < count; i++)
            {
                var key = ReadString(ReadInt(start + i * _referenceLength, _referenceLength, _offsetTable));
                var value = ReadInt(valueStart + i * _referenceLength, _referenceLength, _offsetTable);
                if (key is null || value >= _objectCount || !_values.TryAdd(key, value))
                    throw Invalid();
            }
        }

        internal string? StringValue(string key)
        {
            if (!_values.TryGetValue(key, out var value)) return null;
            var offset = ObjectOffset(value);
            var marker = _bytes[offset];
            if (marker >> 4 == 1 && (marker & 0x0F) <= 3)
                return ReadNumber(offset + 1, 1 << (marker & 0x0F), _offsetTable).ToString(CultureInfo.InvariantCulture);
            return ReadString(value);
        }

        internal IEnumerable<string> StringList(string key)
        {
            if (!_values.TryGetValue(key, out var value)) yield break;
            var offset = ObjectOffset(value);
            if (_bytes[offset] >> 4 != 0xA) yield break;
            var (count, start) = CountAndStart(offset);
            VerifyRange(start, CheckedLength(count, _referenceLength), _offsetTable);
            for (int i = 0; i < count; i++)
                if (ReadString(ReadInt(start + i * _referenceLength, _referenceLength, _offsetTable)) is { } item)
                    yield return item;
        }

        private string? ReadString(int id)
        {
            var offset = ObjectOffset(id);
            var type = _bytes[offset] >> 4;
            if (type is not (5 or 6 or 7)) return null;
            var (count, start) = CountAndStart(offset);
            var length = CheckedLength(count, type == 6 ? 2 : 1);
            VerifyRange(start, length, _offsetTable);
            return (type switch { 5 => Encoding.ASCII, 6 => Encoding.BigEndianUnicode, _ => Encoding.UTF8 })
                .GetString(_bytes, start, length);
        }

        private int ObjectOffset(int id)
        {
            if (id < 0 || id >= _objectCount) throw Invalid();
            var offset = ReadInt(_offsetTable + id * _offsetLength, _offsetLength, _bytes.Length - 32);
            if (offset < 8 || offset >= _offsetTable) throw Invalid();
            return offset;
        }

        private (int Count, int Start) CountAndStart(int offset)
        {
            var count = _bytes[offset] & 0x0F;
            if (count != 15) return (count, offset + 1);

            VerifyRange(offset + 1, 1, _offsetTable);
            var lengthMarker = _bytes[offset + 1];
            if (lengthMarker >> 4 != 1 || (lengthMarker & 0x0F) > 3) throw Invalid();
            var size = 1 << (lengthMarker & 0x0F);
            return (ReadInt(offset + 2, size, _offsetTable), offset + 2 + size);
        }

        private int ReadInt(int offset, int size, int end)
        {
            var value = ReadNumber(offset, size, end);
            return value <= int.MaxValue ? (int)value : throw Invalid();
        }

        private ulong ReadNumber(int offset, int size, int end)
        {
            VerifyRange(offset, size, end);
            if (size == 8) return BinaryPrimitives.ReadUInt64BigEndian(_bytes.AsSpan(offset, size));
            ulong number = 0;
            for (int i = 0; i < size; i++) number = (number << 8) | _bytes[offset + i];
            return number;
        }

        private static int CheckedLength(int count, int multiplier) =>
            (long)count * multiplier <= int.MaxValue ? count * multiplier : throw Invalid();

        private static void VerifyRange(int offset, int length, int end)
        {
            if (offset < 0 || length < 0 || offset > end || length > end - offset) throw Invalid();
        }

        private static InvalidDataException Invalid() => new("主应用的二进制 Info.plist 格式无效。");
    }
}
