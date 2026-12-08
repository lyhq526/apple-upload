using System.Text;
using IpaReleaseDesk;

var directory = Directory.CreateTempSubdirectory("ipa-profiles-check-");
var file = Path.Combine(directory.FullName, "profiles.dat");
try
{
    const string privateKeyMarker = "TEST-ONLY-private-key-C4C6690B-F3A8-46AE-9EAA-4CFEDA619A53";
    const string passwordMarker = "TEST-ONLY-app-password-0FCB205F-38CD-4A3A-A0D7-B3B693F3AC1D";
    var api = new AccountProfile
    {
        Id = Guid.NewGuid(), Name = "API team", KeyPem = privateKeyMarker, KeyId = "KEY0ID1234",
        KeyPath = @"C:\fixture\key.p8", IssuerId = Guid.NewGuid().ToString(), IpaPath = @"C:\fixtures\Test.ipa",
        BundleId = "com.example.ipa", Version = "1.2.0", BuildNumber = "77"
    };
    var password = new AccountProfile
    {
        Id = Guid.NewGuid(), Name = "App password", PasswordMode = true, Email = "fixture@example.test", Password = passwordMarker,
        Provider = "Test Team", TransporterPath = @"C:\fixtures\iTMSTransporter.cmd", DescriptionPath = @"C:\fixtures\AppStoreInfo.plist"
    };
    var data = new ProfileData { Profiles = [api, password], ActiveId = password.Id };
    var firstWindow = new ProfileStore(file);
    var emptyWindow = new ProfileStore(file);
    Expect(firstWindow.Load().Profiles.Count == 0 && emptyWindow.Load().ActiveId is null, "first launch has no accounts");
    firstWindow.Save(data);
    var onDisk = File.ReadAllBytes(file);
    foreach (var marker in new[] { privateKeyMarker, passwordMarker, password.Email, api.BundleId, api.Name })
        Expect(onDisk.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)) < 0, "sensitive configuration not written as plaintext");
    Expect(!api.ToString().Contains(privateKeyMarker) && !password.ToString().Contains(passwordMarker), "records do not display credentials");

    ExpectThrows<IOException>(() => emptyWindow.Save(new ProfileData()), "save conflicts after another window creates file");
    var secondWindow = new ProfileStore(file);
    var restored = secondWindow.Load();
    Expect(restored.ActiveId == password.Id && restored.Profiles.SequenceEqual(data.Profiles), "reload reconstructs accounts and active selection");

    var revised = data with { Profiles = [api with { Name = "Renamed team" }, password], ActiveId = api.Id };
    firstWindow.Save(revised);
    var updatedBytes = File.ReadAllBytes(file);
    ExpectThrows<IOException>(() => secondWindow.Save(data), "save conflicts after another window replaces file");
    Expect(File.ReadAllBytes(file).SequenceEqual(updatedBytes), "conflicting save does not overwrite current accounts");
    Expect(secondWindow.Load().Profiles.SequenceEqual(revised.Profiles), "reloading gives latest accounts");

    using (var lockFile = new FileStream(file + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        ExpectThrows<IOException>(() => secondWindow.Save(data), "simultaneous writers cannot acquire the same lock");
    ExpectThrows<InvalidDataException>(() => secondWindow.Save(data with { Profiles = [api, api] }), "duplicate IDs rejected");
    ExpectThrows<InvalidDataException>(() => secondWindow.Save(data with { ActiveId = Guid.NewGuid() }), "missing active ID rejected");

    var damaged = (byte[])updatedBytes.Clone();
    damaged[^1] ^= 0x80;
    File.WriteAllBytes(file, damaged);
    ExpectThrows<InvalidDataException>(() => secondWindow.Load(), "corrupt encrypted data rejected");
    ExpectThrows<IOException>(() => secondWindow.Save(revised), "overwriting corrupt store blocked");
    Expect(File.ReadAllBytes(file).SequenceEqual(damaged), "damaged file preserved");

    File.WriteAllBytes(file, updatedBytes);
    secondWindow.Load();
    secondWindow.Save(new ProfileData());
    Expect(new ProfileStore(file).Load() is { Profiles.Count: 0, ActiveId: null }, "deleting the last profile stays deleted on restart");
    Expect(!Directory.EnumerateFiles(directory.FullName, "*.tmp").Any(), "no temporary account files remain");
    Console.WriteLine("Profile checks passed: DPAPI, reopen, concurrent saves, validation, failed-load preservation, and deleting the last account.");
}
finally
{
    File.Delete(file);
    File.Delete(file + ".lock");
    foreach (var temporary in Directory.EnumerateFiles(directory.FullName, "*.tmp")) File.Delete(temporary);
    directory.Delete();
}

static void Expect(bool condition, string behavior)
{
    if (!condition) throw new InvalidOperationException("Check failed: " + behavior);
}

static void ExpectThrows<T>(Action operation, string behavior) where T : Exception
{
    try { operation(); }
    catch (T) { return; }
    throw new InvalidOperationException("Check failed: " + behavior);
}
