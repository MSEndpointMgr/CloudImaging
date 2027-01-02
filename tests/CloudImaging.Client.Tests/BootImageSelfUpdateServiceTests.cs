using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using CloudImaging.Client.Services;
using CloudImaging.Contracts.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CloudImaging.Client.Tests;

/// <summary>
/// Unit tests for <see cref="BootImageSelfUpdateService"/> (T071b, FR-059a). The BOOT volume is
/// replaced by a temporary folder through the <c>findBootDrive</c> seam, so the whole
/// check, download, verify and replace path runs without a USB drive.
/// </summary>
public sealed class BootImageSelfUpdateServiceTests
{
    private static readonly byte[] CurrentImage = [9, 9];
    private static readonly byte[] NewImage = [1, 2, 3, 4, 5, 6, 7, 8];
    private static readonly System.Security.Cryptography.X509Certificates.X509Certificate2 Certificate = CreateCertificate();

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Cloud Imaging Boot Media Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    }

    // The update check is signed with the boot media certificate, so every gateway in these tests holds one.
    private static DeviceGatewayApiClient Gateway(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://gw.example.com") }, Certificate);

    [Fact]
    public async Task CheckAndApply_CompleteWithoutThrowing_WhenNoBootVolumeIsPresent()
    {
        // On a dev/CI machine there is no BOOT-labelled volume, so this exercises the real WMI lookup.
        var gateway = new DeviceGatewayApiClient(new HttpClient { BaseAddress = new Uri("https://gw.example.com") });
        var svc = new BootImageSelfUpdateService(gateway, new HttpClient(), NullLogger<BootImageSelfUpdateService>.Instance);

        (await svc.CheckAsync()).Status.Should().Be(BootImageUpdateStatus.NotUsbMedia);
        (await svc.ApplyAsync(null)).Should().Be(BootImageApplyResult.Kept, "there is nothing to apply");
    }

    [Fact]
    public async Task Apply_WritesTheNewImageAndManifest_AndReportsEachPhase()
    {
        var payload = NewImage;
        var drive = MediaWithManifest("2026.10.1", out var manifestPath);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(drive, "sources", "boot.wim"), CurrentImage);
            var svc = ServiceOffering(drive, "2026.10.2", Convert.ToHexString(SHA256.HashData(payload)), payload);
            var phases = new List<BootImageUpdatePhase>();

            (await svc.CheckAsync()).Should().Be(new BootImageUpdateCheck(BootImageUpdateStatus.UpdateAvailable, "2026.10.2", "2026.10.1"));
            (await svc.ApplyAsync(p => phases.Add(p.Phase))).Should().Be(BootImageApplyResult.Applied);

            (await File.ReadAllBytesAsync(Path.Combine(drive, "sources", "boot.wim"))).Should().Equal(payload);
            File.Exists(Path.Combine(drive, "sources", "boot.wim.download")).Should().BeFalse();
            System.Text.Json.JsonSerializer.Deserialize<UsbPreparationManifest>(await File.ReadAllTextAsync(manifestPath))!.BootImageVersion.Should().Be("2026.10.2");
            phases.Distinct().Should().Equal(BootImageUpdatePhase.Downloading, BootImageUpdatePhase.Verifying, BootImageUpdatePhase.Applying);
            svc.HasPendingUpdate.Should().BeFalse();
        }
        finally
        {
            Directory.Delete(drive, recursive: true);
        }
    }

    [Fact]
    public async Task Apply_KeepsTheCurrentImage_WhenTheHashDoesNotMatch()
    {
        var drive = MediaWithManifest("2026.10.1", out var manifestPath);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(drive, "sources", "boot.wim"), CurrentImage);
            var svc = ServiceOffering(drive, "2026.10.2", new string('0', 64), NewImage);

            await svc.CheckAsync();
            (await svc.ApplyAsync(null)).Should().Be(BootImageApplyResult.Kept);

            (await File.ReadAllBytesAsync(Path.Combine(drive, "sources", "boot.wim"))).Should().Equal(CurrentImage);
            File.Exists(Path.Combine(drive, "sources", "boot.wim.download")).Should().BeFalse("a rejected download must not fill the media");
            System.Text.Json.JsonSerializer.Deserialize<UsbPreparationManifest>(await File.ReadAllTextAsync(manifestPath))!.BootImageVersion.Should().Be("2026.10.1");
        }
        finally
        {
            Directory.Delete(drive, recursive: true);
        }
    }

    [Fact]
    public async Task Apply_DownloadsToCache_ThenCopiesOverBootWim_AndClearsTheCache()
    {
        var drive = MediaWithManifest("2026.10.1", out var manifestPath);
        var cache = Directory.CreateTempSubdirectory("ci-selfupdate-cache-").FullName;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(drive, "sources", "boot.wim"), CurrentImage);
            var svc = ServiceOffering(drive, "2026.10.2", Sha(NewImage), NewImage, cache);
            var stagedOnCache = new List<bool>();

            await svc.CheckAsync();
            (await svc.ApplyAsync(p =>
            {
                if (p.Phase == BootImageUpdatePhase.Verifying)
                {
                    stagedOnCache.Add(File.Exists(Staged(cache)) && !File.Exists(Path.Combine(drive, "sources", "boot.wim.download")));
                }
            })).Should().Be(BootImageApplyResult.Applied);

            stagedOnCache.Should().NotBeEmpty().And.OnlyContain(onCache => onCache, "BOOT has no room for a second boot image");
            (await File.ReadAllBytesAsync(Path.Combine(drive, "sources", "boot.wim"))).Should().Equal(NewImage);
            File.Exists(Staged(cache)).Should().BeFalse("the download is cleared once the media holds it");
            File.Exists(Path.Combine(drive, "sources", "boot.wim.new")).Should().BeFalse();
            System.Text.Json.JsonSerializer.Deserialize<UsbPreparationManifest>(await File.ReadAllTextAsync(manifestPath))!.BootImageVersion.Should().Be("2026.10.2");
        }
        finally
        {
            Directory.Delete(drive, recursive: true);
            Directory.Delete(cache, recursive: true);
        }
    }

    [Theory]
    [InlineData(6, BootImageApplyResult.Applied)]
    [InlineData(5, BootImageApplyResult.NoRoom)]
    public async Task Apply_RemovesTheCurrentImageFirst_OnlyWhenThatMakesRoom(long freeAboveMargin, BootImageApplyResult expected)
    {
        // BOOT reports too little room for the 8-byte image next to the 2-byte one; 6 more bytes fit once it is gone, 5 never do.
        var drive = MediaWithManifest("2026.10.1", out _);
        var cache = Directory.CreateTempSubdirectory("ci-selfupdate-cache-").FullName;
        try
        {
            var bootWim = Path.Combine(drive, "sources", "boot.wim");
            await File.WriteAllBytesAsync(bootWim, CurrentImage);
            var svc = ServiceOffering(drive, "2026.10.2", Sha(NewImage), NewImage, cache,
                freeSpace: path => IsUnder(path, drive) ? BootImageSelfUpdateService.BootVolumeMargin + freeAboveMargin : long.MaxValue);
            var phases = new List<BootImageUpdatePhase>();

            await svc.CheckAsync();
            (await svc.ApplyAsync(p => phases.Add(p.Phase))).Should().Be(expected);

            (await File.ReadAllBytesAsync(bootWim)).Should().Equal(expected == BootImageApplyResult.Applied ? NewImage : CurrentImage);
            File.Exists(Staged(cache)).Should().BeFalse();
            phases.Contains(BootImageUpdatePhase.Downloading).Should().Be(expected == BootImageApplyResult.Applied, "an image that can never fit on BOOT is not downloaded first");
        }
        finally
        {
            Directory.Delete(drive, recursive: true);
            Directory.Delete(cache, recursive: true);
        }
    }

    [Fact]
    public async Task Apply_KeepsTheVerifiedImageOnCache_WhenItCannotBeWrittenAfterTheOldOneWasRemoved()
    {
        var drive = MediaWithManifest("2026.10.1", out var manifestPath);
        var cache = Directory.CreateTempSubdirectory("ci-selfupdate-cache-").FullName;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(drive, "sources", "boot.wim"), CurrentImage);

            // A folder where the copy goes makes the write fail; BOOT only has room once the old image is gone.
            Directory.CreateDirectory(Path.Combine(drive, "sources", "boot.wim.new"));
            var svc = ServiceOffering(drive, "2026.10.2", Sha(NewImage), NewImage, cache,
                freeSpace: path => IsUnder(path, drive) ? BootImageSelfUpdateService.BootVolumeMargin + 6 : long.MaxValue);

            await svc.CheckAsync();
            (await svc.ApplyAsync(null)).Should().Be(BootImageApplyResult.MediaWithoutBootImage);

            File.Exists(Path.Combine(drive, "sources", "boot.wim")).Should().BeFalse();
            (await File.ReadAllBytesAsync(Staged(cache))).Should().Equal(NewImage, "the verified image can still be copied into place by hand");
            System.Text.Json.JsonSerializer.Deserialize<UsbPreparationManifest>(await File.ReadAllTextAsync(manifestPath))!.BootImageVersion.Should().Be("2026.10.1");
        }
        finally
        {
            Directory.Delete(drive, recursive: true);
            Directory.Delete(cache, recursive: true);
        }
    }

    [Fact]
    public async Task Apply_TriesAgainWithTheImageKeptOnCache_UntilItIsWritten()
    {
        var drive = MediaWithManifest("2026.10.1", out var manifestPath);
        var cache = Directory.CreateTempSubdirectory("ci-selfupdate-cache-").FullName;
        try
        {
            var bootWim = Path.Combine(drive, "sources", "boot.wim");
            await File.WriteAllBytesAsync(bootWim, CurrentImage);

            // A folder where the copy goes makes the write fail. BOOT has room for the new image only once the old one is gone.
            var blocker = Path.Combine(drive, "sources", "boot.wim.new");
            Directory.CreateDirectory(blocker);
            var downloads = 0;
            var svc = ServiceOffering(drive, "2026.10.2", Sha(NewImage), NewImage, cache,
                freeSpace: path => IsUnder(path, drive) ? BootImageSelfUpdateService.BootVolumeMargin + NewImage.Length - (File.Exists(bootWim) ? CurrentImage.Length : 0) : long.MaxValue,
                onDownload: () => downloads++);

            await svc.CheckAsync();
            (await svc.ApplyAsync(null)).Should().Be(BootImageApplyResult.MediaWithoutBootImage);
            (await svc.ApplyAsync(null)).Should().Be(BootImageApplyResult.MediaWithoutBootImage, "the drive still has no boot image after a second failed write");
            (await File.ReadAllBytesAsync(Staged(cache))).Should().Equal(NewImage);

            Directory.Delete(blocker);
            (await svc.ApplyAsync(null)).Should().Be(BootImageApplyResult.Applied);

            downloads.Should().Be(1, "the verified image kept on CACHE is written again rather than downloaded again");
            (await File.ReadAllBytesAsync(bootWim)).Should().Equal(NewImage);
            File.Exists(Staged(cache)).Should().BeFalse();
            System.Text.Json.JsonSerializer.Deserialize<UsbPreparationManifest>(await File.ReadAllTextAsync(manifestPath))!.BootImageVersion.Should().Be("2026.10.2");
        }
        finally
        {
            Directory.Delete(drive, recursive: true);
            Directory.Delete(cache, recursive: true);
        }
    }

    [Fact]
    public async Task Apply_ReportsTheImageAsKept_WhenTheDriveIsPulledOutBeforeBootWasTouched()
    {
        var drive = MediaWithManifest("2026.10.1", out _);
        var cache = Directory.CreateTempSubdirectory("ci-selfupdate-cache-").FullName;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(drive, "sources", "boot.wim"), CurrentImage);
            var svc = ServiceOffering(drive, "2026.10.2", Sha(NewImage), NewImage, cache);

            await svc.CheckAsync();

            // The drive goes while the download on CACHE is verified, before anything on BOOT changed.
            var result = await svc.ApplyAsync(p =>
            {
                if (p.Phase == BootImageUpdatePhase.Verifying && Directory.Exists(drive))
                {
                    Directory.Delete(drive, recursive: true);
                }
            });

            result.Should().Be(BootImageApplyResult.Kept, "a drive that was pulled out still has its boot image, so it must not be reported as no longer starting");
        }
        finally
        {
            if (Directory.Exists(drive))
            {
                Directory.Delete(drive, recursive: true);
            }

            Directory.Delete(cache, recursive: true);
        }
    }

    [Fact]
    public async Task Apply_StillReportsTheDriveAsNotStarting_WhenItIsPulledOutAfterItsImageWasRemoved()
    {
        var drive = MediaWithManifest("2026.10.1", out _);
        var cache = Directory.CreateTempSubdirectory("ci-selfupdate-cache-").FullName;
        try
        {
            var bootWim = Path.Combine(drive, "sources", "boot.wim");
            await File.WriteAllBytesAsync(bootWim, CurrentImage);
            Directory.CreateDirectory(Path.Combine(drive, "sources", "boot.wim.new"));
            var svc = ServiceOffering(drive, "2026.10.2", Sha(NewImage), NewImage, cache,
                freeSpace: path => IsUnder(path, drive) ? BootImageSelfUpdateService.BootVolumeMargin + 6 : long.MaxValue);

            await svc.CheckAsync();
            (await svc.ApplyAsync(null)).Should().Be(BootImageApplyResult.MediaWithoutBootImage);

            Directory.Delete(drive, recursive: true);
            (await svc.ApplyAsync(null)).Should().Be(BootImageApplyResult.MediaWithoutBootImage, "its image was removed before it was pulled out, so it still does not start");
        }
        finally
        {
            if (Directory.Exists(drive))
            {
                Directory.Delete(drive, recursive: true);
            }

            Directory.Delete(cache, recursive: true);
        }
    }

    [Theory]
    [InlineData(unchecked((int)0x80070070), BootImageApplyResult.NoRoom)]
    [InlineData(unchecked((int)0x80070027), BootImageApplyResult.NoRoom)]
    [InlineData(unchecked((int)0x80070013), BootImageApplyResult.WriteProtected)]
    [InlineData(unchecked((int)0x80070005), BootImageApplyResult.Kept)]
    public void Classify_SaysWhatTheTechnicianCanDoAboutAFailure(int hresult, BootImageApplyResult expected) =>
        BootImageSelfUpdateService.Classify(new IOException("Simulated failure.", hresult)).Should().Be(expected);

    [Fact]
    public async Task Check_RefusesAnImagePublishedWithoutAHash()
    {
        var drive = MediaWithManifest("2026.10.1", out _);
        try
        {
            var svc = ServiceOffering(drive, "2026.10.2", "", NewImage);

            (await svc.CheckAsync()).Status.Should().Be(BootImageUpdateStatus.Failed);
            svc.HasPendingUpdate.Should().BeFalse("an image that cannot be verified is never downloaded");
        }
        finally
        {
            Directory.Delete(drive, recursive: true);
        }
    }

    [Fact]
    public async Task Apply_StopsBeforeDownloading_WhenCacheHasNoRoom()
    {
        var drive = MediaWithManifest("2026.10.1", out _);
        var cache = Directory.CreateTempSubdirectory("ci-selfupdate-cache-").FullName;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(drive, "sources", "boot.wim"), CurrentImage);
            var svc = ServiceOffering(drive, "2026.10.2", Sha(NewImage), NewImage, cache,
                freeSpace: path => IsUnder(path, cache) ? NewImage.Length - 1 : long.MaxValue);
            var downloading = false;

            await svc.CheckAsync();
            (await svc.ApplyAsync(p => downloading |= p.Phase == BootImageUpdatePhase.Downloading)).Should().Be(BootImageApplyResult.NoRoom);

            downloading.Should().BeFalse();
            File.Exists(Staged(cache)).Should().BeFalse();
            (await File.ReadAllBytesAsync(Path.Combine(drive, "sources", "boot.wim"))).Should().Equal(CurrentImage);
        }
        finally
        {
            Directory.Delete(drive, recursive: true);
            Directory.Delete(cache, recursive: true);
        }
    }

    private static string Sha(byte[] payload) => Convert.ToHexString(SHA256.HashData(payload));

    private static bool IsUnder(string path, string folder) => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string Staged(string cache) => Path.Combine(cache, "CloudImagingCache", "boot-image", "boot.wim.download");

    private static string MediaWithManifest(string version, out string manifestPath)
    {
        var drive = Directory.CreateTempSubdirectory("ci-selfupdate-").FullName;
        Directory.CreateDirectory(Path.Combine(drive, "sources"));
        manifestPath = Path.Combine(drive, UsbPreparationManifest.FileName);
        var manifest = new UsbPreparationManifest { ManifestVersion = "1.0", ToolVersion = "1", BootImageVersion = version, SelectedDiskId = "1" };
        File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(manifest));
        return drive;
    }

    private static BootImageSelfUpdateService ServiceOffering(string drive, string version, string sha256, byte[] payload, string? cacheDrive = null, Func<string, long>? freeSpace = null, Action? onDownload = null)
    {
        var gateway = Gateway(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"version":"{{version}}","sha256Hash":"{{sha256}}","sasTokenUrl":"https://sas.example.com/x"}""", System.Text.Encoding.UTF8, "application/json"),
        }));
        var download = new HttpClient(new FakeHttpMessageHandler(_ =>
        {
            onDownload?.Invoke();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        }));
        return new BootImageSelfUpdateService(gateway, download, NullLogger<BootImageSelfUpdateService>.Instance, findBootDrive: () => drive, readSerialNumber: () => "SN-1",
            findCacheDrive: () => cacheDrive, freeSpace: freeSpace ?? (_ => long.MaxValue));
    }

    [Theory]
    [InlineData("2026.10.1", BootImageUpdateStatus.UpToDate)]
    [InlineData(null, BootImageUpdateStatus.Unavailable)]
    public async Task Check_ReportsTheOutcome_FromTheMediaManifest(string? latestVersion, BootImageUpdateStatus expected)
    {
        var drive = Directory.CreateTempSubdirectory("ci-selfupdate-").FullName;
        try
        {
            var manifest = new UsbPreparationManifest { ManifestVersion = "1.0", ToolVersion = "1", BootImageVersion = "2026.10.1", SelectedDiskId = "1" };
            await File.WriteAllTextAsync(Path.Combine(drive, UsbPreparationManifest.FileName), System.Text.Json.JsonSerializer.Serialize(manifest));
            var gateway = Gateway(new FakeHttpMessageHandler(_ => latestVersion is null
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"version":"{{latestVersion}}","sha256Hash":"x","sasTokenUrl":"https://sas.example.com/x"}""", System.Text.Encoding.UTF8, "application/json") }));
            var svc = new BootImageSelfUpdateService(gateway, new HttpClient(), NullLogger<BootImageSelfUpdateService>.Instance, findBootDrive: () => drive, readSerialNumber: () => "SN-1");

            (await svc.CheckAsync()).Status.Should().Be(expected);
            svc.HasPendingUpdate.Should().BeFalse("nothing is downloaded unless a newer image exists");
        }
        finally
        {
            Directory.Delete(drive, recursive: true);
        }
    }

    [Fact]
    public async Task Check_ReportsNotUsbMedia_AndFailed_WithoutThrowing()
    {
        var gateway = Gateway(new FakeHttpMessageHandler(_ => throw new HttpRequestException("No such host is known.")));

        (await new BootImageSelfUpdateService(gateway, new HttpClient(), NullLogger<BootImageSelfUpdateService>.Instance, findBootDrive: () => null, readSerialNumber: () => "SN-1").CheckAsync())
            .Status.Should().Be(BootImageUpdateStatus.NotUsbMedia);

        var drive = Directory.CreateTempSubdirectory("ci-selfupdate-").FullName;
        try
        {
            var manifest = new UsbPreparationManifest { ManifestVersion = "1.0", ToolVersion = "1", BootImageVersion = "2026.10.1", SelectedDiskId = "1" };
            await File.WriteAllTextAsync(Path.Combine(drive, UsbPreparationManifest.FileName), System.Text.Json.JsonSerializer.Serialize(manifest));
            (await new BootImageSelfUpdateService(gateway, new HttpClient(), NullLogger<BootImageSelfUpdateService>.Instance, findBootDrive: () => drive, readSerialNumber: () => "SN-1").CheckAsync())
                .Status.Should().Be(BootImageUpdateStatus.Failed);
        }
        finally
        {
            Directory.Delete(drive, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadAsync_WritesResponseBytes_ToDestinationFile()
    {
        var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload),
        });
        var gateway = new DeviceGatewayApiClient(new HttpClient { BaseAddress = new Uri("https://gw.example.com") });
        var svc = new BootImageSelfUpdateService(gateway, new HttpClient(handler), NullLogger<BootImageSelfUpdateService>.Instance);
        var destPath = Path.Combine(Path.GetTempPath(), $"ci-selfupdate-test-{Guid.NewGuid():N}.wim");

        try
        {
            var method = typeof(BootImageSelfUpdateService).GetMethod(
                "DownloadAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)method.Invoke(svc, ["https://sas.example.com/x", destPath, null, null, CancellationToken.None])!;

            File.Exists(destPath).Should().BeTrue();
            (await File.ReadAllBytesAsync(destPath)).Should().BeEquivalentTo(payload,
                "the downloaded response body must be written byte-for-byte to the destination file");
        }
        finally
        {
            if (File.Exists(destPath))
            {
                File.Delete(destPath);
            }
        }
    }

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public void BuildUpdatedManifest_PreservesEveryFieldExceptTheBootImage()
    {
        // Regression guard: listing the fields by hand once dropped LocationId/LocationName, and later
        // DriverSets, the first time self-update ran on a stick. Every field is set, so none can go missing.
        var current = new UsbPreparationManifest
        {
            ManifestVersion = "1.0",
            PreparedAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
            ToolVersion = "1.2.3",
            BootImageVersion = "2026.01.01",
            BootImageId = Guid.NewGuid(),
            PreparedForTesting = true,
            SelectedDiskId = "disk-1",
            LocationId = Guid.NewGuid(),
            LocationName = "Seattle HQ",
            Architecture = MachineArchitecture.Arm64,
            BootImageBase = BootImageBase.WindowsRE,
            ManagedWifiIncluded = true,
            PartitionSchema = new Dictionary<string, object> { ["bootDriveLetter"] = "X:" },
            ValidationResults = new Dictionary<string, object> { ["busType"] = "USB" },
            AutoStartConfigured = true,
            DriverSets = [new UsbPreparationDriverSet { ModelId = Guid.NewGuid(), ModelName = "HP EliteBook 840 G11", Release = CloudImaging.Contracts.Enums.WindowsRelease.Windows11Version24H2, ReleaseName = "Windows 11, version 24H2", SetVersion = 7, Components = 26, Bytes = 4_000_000_000 }],
        };

        var newId = Guid.NewGuid();
        var method = typeof(BootImageSelfUpdateService).GetMethod(
            "BuildUpdatedManifest", BindingFlags.Static | BindingFlags.NonPublic)!;
        var updated = (UsbPreparationManifest)method.Invoke(null, [current, "2026.02.01", newId])!;

        updated.BootImageVersion.Should().Be("2026.02.01");
        updated.BootImageId.Should().Be(newId, "the next self-update check must identify the image now on the stick");
        updated.PreparedForTesting.Should().BeFalse("a stick that self-updated now carries a production image");
        updated.Should().BeEquivalentTo(current, options => options
            .Excluding(m => m.BootImageVersion)
            .Excluding(m => m.BootImageId)
            .Excluding(m => m.PreparedForTesting));
        typeof(UsbPreparationManifest).GetProperties().Where(p => p.GetValue(current) is null).Should().BeEmpty("the test sets every field of the manifest");
    }

    [Theory]
    [InlineData(MachineArchitecture.X64, MachineArchitecture.X64, true)]
    [InlineData(MachineArchitecture.Arm64, MachineArchitecture.Arm64, true)]
    [InlineData(MachineArchitecture.X64, MachineArchitecture.Arm64, false)]
    [InlineData(null, MachineArchitecture.X64, true)]
    [InlineData(null, null, true)]
    [InlineData(null, MachineArchitecture.Arm64, false)]
    public void ArchitecturesMatch_TreatsNullAsX64(MachineArchitecture? current, MachineArchitecture? latest, bool expected)
    {
        var method = typeof(BootImageSelfUpdateService).GetMethod(
            "ArchitecturesMatch", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = (bool)method.Invoke(null, [current, latest])!;

        result.Should().Be(expected);
    }
}
