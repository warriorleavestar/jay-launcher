using System.Security.Cryptography;
using Amber.App.Services;
using Amber.Core.Launch;

namespace Amber.Core.Tests;

public class LauncherUpdateTests
{
    private static VerifiedUpdate Offer(string name, ReleaseVerdict verdict = ReleaseVerdict.Valid) =>
        new(new("1.0.0", null, null), new(verdict, "v1.0.0", 2),
            new Dictionary<string, string> { [name] = Convert.ToHexStringLower(SHA256.HashData("package"u8)) },
            new Dictionary<string, Uri> { [name] = new("https://updates.example.test/" + name) });

    [Theory]
    [InlineData("win-x64", "Jay-win-x64-setup.exe")]
    [InlineData("osx-x64", "Jay-osx-x64.pkg")]
    [InlineData("osx-arm64", "Jay-osx-arm64.pkg")]
    [InlineData("android", "Jay-android.apk")]
    public void OnlyOffersTheSignedInstallerForThisPlatform(string platform, string name)
    {
        Assert.Equal(name, LauncherUpdate.PackageFor(Offer(name), platform));
        Assert.Null(LauncherUpdate.PackageFor(Offer(name, ReleaseVerdict.Unsigned), platform));
        Assert.Null(LauncherUpdate.PackageFor(Offer("other.exe"), platform));
        Assert.Null(LauncherUpdate.PackageFor(Offer(name) with { Assets = new Dictionary<string, Uri>() }, platform));
        Assert.Null(LauncherUpdate.PackageFor(Offer(name), "ios-arm64"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MacChecksWhetherLaunchServicesAcceptedTheInstaller(bool fail)
    {
        if (!OperatingSystem.IsMacOS()) return;
        // -Ra probes a bundle without launching an application or changing the test host.
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
        start.ArgumentList.Add("-Ra");
        start.ArgumentList.Add(fail ? "JayUnavailableInstallerForTest" : "Installer");
        using var process = System.Diagnostics.Process.Start(start)!;
        var handoff = LauncherUpdate.CheckInstallerHandoffAsync(process, CancellationToken.None);
        if (fail) await Assert.ThrowsAsync<IOException>(() => handoff);
        else await handoff;
    }

    [Fact]
    public void ReopeningUpdatedLauncherCleansOnlyInstalledPackages()
    {
        var cache = Directory.CreateTempSubdirectory();
        try
        {
            const string apk = "Jay-android.apk";
            var digest = new string('a', 64);
            var installed = cache.CreateSubdirectory("0.8.1_" + digest);
            var future = cache.CreateSubdirectory("0.9.0_" + digest);
            var custom = cache.CreateSubdirectory("saves");
            foreach (var entry in new[] { installed, future, custom }) File.WriteAllText(Path.Combine(entry.FullName, apk), "fixture");
            File.WriteAllText(Path.Combine(installed.FullName, "level.dat"), "world");
            LauncherUpdate.CleanInstalledDownloads(cache.FullName, "0.8.1", apk);
            Assert.False(File.Exists(Path.Combine(installed.FullName, apk)));
            Assert.True(File.Exists(Path.Combine(future.FullName, apk)));
            Assert.True(File.Exists(Path.Combine(custom.FullName, apk)));
            Assert.Equal("world", File.ReadAllText(Path.Combine(installed.FullName, "level.dat")));
        }
        finally { cache.Delete(true); }
    }

    [Fact]
    public async Task FailedDownloadPreservesExistingBytesAndRetryRevalidatesCache()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            const string name = "Jay-android.apk";
            var offer = Offer(name);
            var url = offer.Assets[name].AbsoluteUri;
            var fake = new FakeHttp().On(url, "corrupt").On(url, "package");
            using var http = new HttpClient(fake);
            var check = new UpdateCheck(http, directory.FullName);
            var previous = Path.Combine(directory.FullName, name);
            await File.WriteAllTextAsync(previous, "previous");
            await Assert.ThrowsAsync<InvalidDataException>(() => check.DownloadAsync(offer, name, directory.FullName));
            Assert.Equal("previous", await File.ReadAllTextAsync(previous));
            Assert.Empty(directory.GetFiles("*.part"));
            var path = await check.DownloadAsync(offer, name, directory.FullName);
            Assert.Equal("package", await File.ReadAllTextAsync(path));
            Assert.Equal(path, await check.DownloadAsync(offer, name, directory.FullName));
            Assert.Equal(2, fake.Requests.Count);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, UpdateCheck.StateFileName), "3");
            await Assert.ThrowsAsync<InvalidOperationException>(() => check.DownloadAsync(offer, name, directory.FullName));
            Assert.Equal(2, fake.Requests.Count);
        }
        finally { directory.Delete(true); }
    }
}
