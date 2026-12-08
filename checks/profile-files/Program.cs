using System.Diagnostics;
using IpaReleaseDesk;

var fixture = Directory.CreateTempSubdirectory("ipa-profile-files-").FullName;
if (!Path.GetDirectoryName(fixture)!.Equals(Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
    StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Unexpected fixture directory.");

try
{
    var source = Directory.CreateDirectory(Path.Combine(fixture, "source")).FullName;
    var storage = Path.Combine(fixture, "storage");
    var ipa = Path.Combine(source, "Original name.ipa");
    var plist = Path.Combine(source, "AppStoreInfo.plist");
    var customPlist = Path.Combine(source, "Custom.plist");
    await File.WriteAllTextAsync(ipa, "original IPA");
    await File.WriteAllTextAsync(plist, "sibling plist");
    await File.WriteAllTextAsync(customPlist, "custom plist");
    var account = Guid.NewGuid();
    var otherAccount = Guid.NewGuid();

    var first = await ProfileFiles.CopyAsync(storage, account, ipa, null, default);
    var second = await ProfileFiles.CopyAsync(storage, account, ipa, customPlist, default);
    var other = await ProfileFiles.CopyAsync(storage, otherAccount, ipa, null, default);
    Check(Path.GetFileName(first.IpaPath) == Path.GetFileName(ipa), "The original file name should be preserved.");
    Check(File.ReadAllText(first.IpaPath) == "original IPA", "Copied IPA should contain the original data.");
    Check(File.ReadAllText(first.DescriptionPath) == "sibling plist", "Default sibling plist should be copied.");
    Check(File.ReadAllText(second.DescriptionPath) == "custom plist", "Selected plist should override the sibling.");
    Check(Path.GetFileName(second.DescriptionPath) == "AppStoreInfo.plist", "The private copy uses the standard plist name.");
    Check(first.IpaPath != second.IpaPath, "A new copy should never overwrite an older copy.");

    ProfileFiles.RemoveCopies(storage, account, new StoredProfileFiles(ipa, plist));
    ProfileFiles.RemoveCopies(storage, account, other);
    ProfileFiles.RemoveCopies(storage, account, new StoredProfileFiles(
        Path.Combine(Path.GetDirectoryName(first.IpaPath)!, "unowned.ipa"), first.DescriptionPath));
    Check(File.Exists(ipa) && File.Exists(plist) && File.Exists(other.IpaPath) && File.Exists(first.IpaPath),
        "Cleanup should keep originals, other accounts and mismatched batches.");

    ProfileFiles.RemoveCopies(storage, account, first with { DescriptionPath = customPlist });
    Check(!File.Exists(first.IpaPath) && !File.Exists(first.DescriptionPath), "Cleanup should remove both owned files.");
    Check(File.Exists(customPlist), "Cleanup should never act on a caller-provided plist path.");

    var profileFolder = Path.GetDirectoryName(Path.GetDirectoryName(second.IpaPath)!)!;
    var untracked = Directory.CreateDirectory(Path.Combine(profileFolder, Guid.NewGuid().ToString("N"))).FullName;
    var untrackedIpa = Path.Combine(untracked, "Untracked.ipa");
    await File.WriteAllTextAsync(untrackedIpa, "untracked file");

    if (OperatingSystem.IsWindows())
    {
        var junction = Path.Combine(profileFolder, Guid.NewGuid().ToString("N"));
        var cmd = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $"/d /v:off /c mklink /J \"{junction}\" \"{Path.GetDirectoryName(other.IpaPath)}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        using var process = Process.Start(cmd)!;
        await process.WaitForExitAsync();
        Check(process.ExitCode == 0, "Could not create junction fixture.");
        try
        {
            ProfileFiles.RemoveCopies(storage, account, new StoredProfileFiles(
                Path.Combine(junction, Path.GetFileName(other.IpaPath)), string.Empty));
            ProfileFiles.RemoveAll(storage, account);
            Check(File.Exists(other.IpaPath) && Directory.Exists(junction), "Cleanup must skip junctions.");
        }
        finally { Directory.Delete(junction); }
    }
    else
    {
        ProfileFiles.RemoveAll(storage, account);
    }

    Check(!File.Exists(second.IpaPath) && File.Exists(other.IpaPath) && File.Exists(untrackedIpa),
        "Full cleanup should remove only batches owned by the selected account.");
    File.Delete(plist);
    var withoutPlist = await ProfileFiles.CopyAsync(storage, account, ipa, null, default);
    Check(withoutPlist.DescriptionPath.Length == 0, "A missing optional sibling should not block copying.");

    var failedAccount = Guid.NewGuid();
    await using (var locked = File.Open(customPlist, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        try
        {
            await ProfileFiles.CopyAsync(storage, failedAccount, ipa, customPlist, default);
            throw new InvalidOperationException("A locked source plist should block copying.");
        }
        catch (IOException) { }
    }
    var failedFolder = Path.Combine(storage, "files", failedAccount.ToString("N"));
    Check(!Directory.EnumerateFileSystemEntries(failedFolder).Any(), "A failed copy must remove its temporary files.");

    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    try
    {
        await ProfileFiles.CopyAsync(storage, failedAccount, ipa, null, canceled.Token);
        throw new InvalidOperationException("Cancellation should prevent copying.");
    }
    catch (OperationCanceledException) { }
    Check(!Directory.EnumerateFileSystemEntries(failedFolder).Any() && File.ReadAllText(ipa) == "original IPA",
        "Cancellation should keep originals and leave no partial copies.");
    Console.WriteLine("Profile copy, optional plist, safe cleanup, junction isolation, failure, and cancellation checks passed.");
}
finally { Directory.Delete(fixture, recursive: true); }

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
