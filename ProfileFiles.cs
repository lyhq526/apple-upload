namespace IpaReleaseDesk;

internal sealed record StoredProfileFiles(string IpaPath, string DescriptionPath);

internal static class ProfileFiles
{
    private const string DescriptionName = "AppStoreInfo.plist";
    private const string ManifestName = ".ipa-release-desk-copy";
    private const string StagingPrefix = ".partial-";

    public static Task<StoredProfileFiles> CopyAsync(Guid profileId, string ipaPath,
        string? descriptionPath, CancellationToken ct) => CopyAsync(AppDirectory(), profileId, ipaPath, descriptionPath, ct);

    public static void RemoveCopies(Guid profileId, StoredProfileFiles copies) => RemoveCopies(AppDirectory(), profileId, copies);

    public static void RemoveAll(Guid profileId) => RemoveAll(AppDirectory(), profileId);

    internal static async Task<StoredProfileFiles> CopyAsync(string appDirectory, Guid profileId, string ipaPath,
        string? descriptionPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(ipaPath))
            throw new ArgumentException("请先选择要保留副本的 IPA 文件。");

        var ipa = Path.GetFullPath(ipaPath.Trim());
        var ipaName = Path.GetFileName(ipa);
        if (!IsIpaName(ipaName) || !File.Exists(ipa))
            throw new ArgumentException("找不到所选 .ipa 文件。");

        string? description;
        if (string.IsNullOrWhiteSpace(descriptionPath))
        {
            var sibling = Path.Combine(Path.GetDirectoryName(ipa)!, DescriptionName);
            description = File.Exists(sibling) ? sibling : null;
        }
        else
        {
            description = Path.GetFullPath(descriptionPath.Trim());
            if (!Path.GetExtension(description).Equals(".plist", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(description))
                throw new ArgumentException("找不到所选 AppStoreInfo.plist 文件。");
        }

        var paths = new ManagedPaths(appDirectory, profileId);
        EnsurePlainDirectory(paths.App);
        EnsurePlainDirectory(paths.Root);
        EnsurePlainDirectory(paths.Profile);
        var batchId = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(paths.Profile, StagingPrefix + batchId);
        var final = Path.Combine(paths.Profile, batchId);
        EnsurePlainDirectory(staging);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(staging, ManifestName), ipaName, ct).ConfigureAwait(false);
            await CopyFileAsync(ipa, Path.Combine(staging, ipaName), ct).ConfigureAwait(false);
            if (description is not null)
                await CopyFileAsync(description, Path.Combine(staging, DescriptionName), ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, final);
        }
        catch
        {
            try { DeleteBatch(paths, staging, ipaName); }
            catch (IOException) { /* Preserve the original copy error. */ }
            catch (UnauthorizedAccessException) { /* Preserve the original copy error. */ }
            throw;
        }

        return new StoredProfileFiles(Path.Combine(final, ipaName),
            description is null ? string.Empty : Path.Combine(final, DescriptionName));
    }

    internal static void RemoveCopies(string appDirectory, Guid profileId, StoredProfileFiles copies)
    {
        if (string.IsNullOrWhiteSpace(copies.IpaPath) || !Path.IsPathFullyQualified(copies.IpaPath))
            return;

        var paths = new ManagedPaths(appDirectory, profileId);
        var ipa = Path.GetFullPath(copies.IpaPath);
        var batch = Path.GetDirectoryName(ipa);
        if (batch is null || !IsDirectBatch(paths, batch, allowStaging: false) ||
            !paths.DirectoriesArePlain || !IsPlainDirectory(batch))
            return;

        var ownedIpa = ReadManifest(batch);
        if (ownedIpa is not null && string.Equals(ownedIpa, Path.GetFileName(ipa), StringComparison.OrdinalIgnoreCase))
            DeleteBatch(paths, batch, ownedIpa);
    }

    internal static void RemoveAll(string appDirectory, Guid profileId)
    {
        var paths = new ManagedPaths(appDirectory, profileId);
        if (!paths.DirectoriesArePlain)
            return;

        foreach (var batch in Directory.GetDirectories(paths.Profile))
        {
            if (!IsDirectBatch(paths, batch, allowStaging: true) || !IsPlainDirectory(batch))
                continue;

            if (ReadManifest(batch) is { } ipaName)
                DeleteBatch(paths, batch, ipaName);
        }

        if (paths.DirectoriesArePlain && !Directory.EnumerateFileSystemEntries(paths.Profile).Any())
            Directory.Delete(paths.Profile);
    }

    private static string AppDirectory()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local))
            throw new IOException("无法定位当前 Windows 用户的本地应用数据目录。");
        return Path.Combine(local, "IpaReleaseDesk");
    }

    private static async Task CopyFileAsync(string source, string target, CancellationToken ct)
    {
        const int bufferSize = 128 * 1024;
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await input.CopyToAsync(output, bufferSize, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string? ReadManifest(string batch)
    {
        var path = Path.Combine(batch, ManifestName);
        if (Attributes(path) is not { } attributes ||
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            new FileInfo(path).Length > 1024)
            return null;

        var name = File.ReadAllText(path);
        return IsIpaName(name) ? name : null;
    }

    private static void DeleteBatch(ManagedPaths paths, string batch, string ipaName)
    {
        if (!IsDirectBatch(paths, batch, allowStaging: true) || !paths.DirectoriesArePlain || !IsPlainDirectory(batch))
            return;

        var entries = Directory.GetFileSystemEntries(batch);
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (!name.Equals(ipaName, StringComparison.OrdinalIgnoreCase) &&
                !name.Equals(DescriptionName, StringComparison.OrdinalIgnoreCase) &&
                !name.Equals(ManifestName, StringComparison.OrdinalIgnoreCase))
                return;

            if (Attributes(entry) is { } attributes &&
                (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return;
        }

        File.Delete(Path.Combine(batch, ipaName));
        File.Delete(Path.Combine(batch, DescriptionName));
        File.Delete(Path.Combine(batch, ManifestName));
        Directory.Delete(batch);
    }

    private static bool IsDirectBatch(ManagedPaths paths, string batch, bool allowStaging)
    {
        if (!string.Equals(Path.GetDirectoryName(batch), paths.Profile, StringComparison.OrdinalIgnoreCase))
            return false;

        var name = Path.GetFileName(batch);
        return Guid.TryParseExact(name, "N", out _) || (allowStaging &&
            name.StartsWith(StagingPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name[StagingPrefix.Length..], "N", out _));
    }

    private static bool IsIpaName(string name) => name.Length is > 4 and <= 255 &&
        name.IndexOfAny(['/', '\\', ':', '"', '<', '>', '|', '?', '*']) < 0 && !name.Any(char.IsControl) &&
        Path.GetExtension(name).Equals(".ipa", StringComparison.OrdinalIgnoreCase);

    private static void EnsurePlainDirectory(string path)
    {
        if (Attributes(path) is null)
            Directory.CreateDirectory(path);
        if (!IsPlainDirectory(path))
            throw new IOException("应用的本地副本目录无效。请检查目录是否被替换成链接或文件。");
    }

    private static bool IsPlainDirectory(string path) => Attributes(path) is { } attributes &&
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private sealed class ManagedPaths
    {
        public ManagedPaths(string appDirectory, Guid profileId)
        {
            if (profileId == Guid.Empty)
                throw new ArgumentException("账号标识无效。", nameof(profileId));
            App = Path.GetFullPath(appDirectory);
            Root = Path.Combine(App, "files");
            Profile = Path.Combine(Root, profileId.ToString("N"));
        }

        public string App { get; }
        public string Root { get; }
        public string Profile { get; }
        public bool DirectoriesArePlain => IsPlainDirectory(App) && IsPlainDirectory(Root) && IsPlainDirectory(Profile);
    }
}
