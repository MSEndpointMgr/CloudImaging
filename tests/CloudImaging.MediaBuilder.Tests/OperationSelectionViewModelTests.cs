using System.Globalization;
using CloudImaging.Contracts.Models;
using CloudImaging.MediaBuilder.Services;
using CloudImaging.MediaBuilder.ViewModels;
using FluentAssertions;
using Xunit;

namespace CloudImaging.MediaBuilder.Tests;

/// <summary>
/// Home tests: what each role sees (FR-050b), how a missing prerequisite dims Generate Boot Image and
/// where its fix is shown (FR-050a), the Status rows, and the next step for the USB device.
/// </summary>
public sealed class OperationSelectionViewModelTests
{
    private const long Gb = 1024L * 1024 * 1024;

    // Noon local time, so whole days from it never cross midnight in the machine's time zone.
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Local));

    // ── What each role sees (FR-050b) ────────────────────────────────────────

    [Fact]
    public void Operator_SeesBothTasks_AndEveryCheck()
    {
        var vm = Create(canGenerate: true);

        vm.HasNoRole.Should().BeFalse();
        vm.Subtitle.Should().Be("Create boot images and prepare USB devices for cloud-driven Windows imaging.");
        vm.Tasks.Select(t => t.Title).Should().Equal("Generate Boot Image", "Prepare USB Device");
        vm.StatusRows.Select(r => r.Title).Should().Equal("Windows ADK", "Boot media certificate", "Latest cached boot image");
    }

    [Fact]
    public void Technician_SeesPrepareUsbAndTheCacheOnly()
    {
        var vm = Create(canGenerate: false);

        vm.Subtitle.Should().Be("Prepare USB devices for cloud-driven Windows imaging.");
        vm.Tasks.Select(t => t.Title).Should().Equal("Prepare USB Device");
        vm.StatusRows.Select(r => r.Title).Should().Equal("Latest cached boot image");
        vm.OpenGenerateCommand.CanExecute(null).Should().BeFalse("Generate Boot Image needs the Operator or Administrator role");
    }

    [Fact]
    public void NoRole_OnlyExplainsHowToGetOne()
    {
        var scanned = false;
        var vm = Create(canGenerate: false, hasRole: false, scan: () =>
        {
            scanned = true;
            return [];
        });

        vm.HasNoRole.Should().BeTrue();
        vm.HasSubtitle.Should().BeFalse();
        vm.Tasks.Should().BeEmpty();
        vm.StatusRows.Should().BeEmpty();
        vm.OpenPrepareUsbCommand.CanExecute(null).Should().BeFalse();
        vm.OpenGenerateCommand.CanExecute(null).Should().BeFalse();
        scanned.Should().BeFalse("without a role there is no USB device step to offer");
    }

    [Fact]
    public void TheOperatorRole_ImpliesTechnician()
    {
        Create(canGenerate: true, hasRole: false).HasMediaBuilderRole.Should().BeTrue();
    }

    // ── What dims Generate Boot Image (FR-050a) ────────────────────────────────

    [Fact]
    public void Generate_IsAvailable_WithTheAdkAndAConfiguredCertificate()
    {
        var vm = Create(canGenerate: true);

        vm.IsGenerateBootImageAvailable.Should().BeTrue();
        vm.GenerateBlockedReason.Should().BeNull();
        vm.Tasks[0].IsAvailable.Should().BeTrue();
        vm.Tasks[0].Description.Should().Be("Build a boot image with the Cloud Imaging Client and the boot media certificate built in.");
        vm.Tasks[0].Open.CanExecute(null).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, BootMediaCertificateStatus.Configured, "Needs the Windows ADK")]
    [InlineData(false, BootMediaCertificateStatus.NotConfigured, "Needs the Windows ADK")]
    [InlineData(true, BootMediaCertificateStatus.NotConfigured, "Needs a boot media certificate")]
    [InlineData(true, BootMediaCertificateStatus.AccessDenied, "Needs access to the Cloud Imaging Operator API")]
    [InlineData(true, BootMediaCertificateStatus.CheckFailed, "The boot media certificate could not be checked")]
    public void Generate_IsDimmed_WithWhatItNeedsAsItsDescription(bool adkInstalled, BootMediaCertificateStatus status, string reason)
    {
        var vm = Create(canGenerate: true, adkInstalled: adkInstalled, certificateStatus: status);

        vm.IsGenerateBootImageAvailable.Should().BeFalse();
        vm.GenerateBlockedReason.Should().Be(reason);
        vm.Tasks[0].IsAvailable.Should().BeFalse();
        vm.Tasks[0].Description.Should().Be(reason);
        vm.OpenGenerateCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void PrepareUsb_StaysAvailable_WhateverDimsGenerate()
    {
        var vm = Create(canGenerate: true, adkInstalled: false, certificateStatus: BootMediaCertificateStatus.NotConfigured);

        vm.Tasks[1].IsAvailable.Should().BeTrue();
        vm.OpenPrepareUsbCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void GenerateBlockedReason_IsNull_WhenTheRoleHidesGenerate()
    {
        OperationSelectionViewModel.GenerateBlockedReasonFor(false, false, BootMediaCertificateStatus.NotConfigured).Should().BeNull();
    }

    [Fact]
    public void SetCertificate_AppliesTheCheck_OnceItCompletes()
    {
        using var culture = new CultureScope("sv-SE");
        var vm = Create(canGenerate: true, isCertificateChecked: false);
        vm.StatusRows[1].Detail.Should().Be("Checking…");
        vm.StatusRows[1].IsPending.Should().BeTrue();

        vm.SetCertificate(BootMediaCertificateStatus.NotConfigured, null);
        vm.IsGenerateBootImageAvailable.Should().BeFalse();
        vm.Tasks[0].Description.Should().Be("Needs a boot media certificate");
        vm.StatusRows[1].IsWarning.Should().BeTrue();

        vm.SetCertificate(BootMediaCertificateStatus.Configured, Now.AddDays(200));
        vm.IsGenerateBootImageAvailable.Should().BeTrue();
        vm.Tasks[0].IsAvailable.Should().BeTrue();
        vm.StatusRows[1].Detail.Should().Be("Valid until 2027-06-17");
    }

    // ── Status rows ────────────────────────────────────────────────────────────

    [Fact]
    public void AdkRow_OffersTheDownload_WhenTheAdkIsMissing()
    {
        var vm = Create(canGenerate: true, adkInstalled: false);

        var row = vm.StatusRows[0];
        row.Detail.Should().Be("Not installed. Generate Boot Image needs it, with the WinPE add-on.");
        row.IsWarning.Should().BeTrue();
        row.ActionLabel.Should().Be("Download ADK");
        row.Action.Should().BeSameAs(vm.OpenAdkDownloadCommand);
    }

    [Fact]
    public void AdkRow_HasNoButton_WhenTheAdkIsInstalled()
    {
        var row = Create(canGenerate: true).StatusRows[0];

        row.Detail.Should().Be("Installed");
        row.IsOk.Should().BeTrue();
        row.HasAction.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, "Not configured. Generate one in Portal Configuration.")]
    [InlineData(false, "Not configured. Ask a Cloud Imaging administrator to generate one.")]
    public void CertificateRow_NotConfigured_GivesTheFixTheRoleCanApply(bool isAdministrator, string detail)
    {
        var row = OperationSelectionViewModel.CertificateRow(BootMediaCertificateStatus.NotConfigured, null, true, isAdministrator, Now);

        row.Detail.Should().Be(detail);
        row.IsWarning.Should().BeTrue();
    }

    [Fact]
    public void CertificateRow_AccessDenied_NamesTheAppRole_NotAMissingCertificate()
    {
        OperationSelectionViewModel.CertificateRow(BootMediaCertificateStatus.AccessDenied, null, true, false, Now)
            .Detail.Should().Be(OperatorApiErrorDescription.AccessDenied);
    }

    [Fact]
    public void CertificateRow_CheckFailed_PointsAtTheConnection()
    {
        OperationSelectionViewModel.CertificateRow(BootMediaCertificateStatus.CheckFailed, null, true, false, Now)
            .Detail.Should().Be("Could not be checked. Check your connection to the Cloud Imaging Operator API and relaunch.");
    }

    [Theory]
    [InlineData(-3, true, "Expired on 2026-11-26. Renew it in Portal Configuration.", true)]
    [InlineData(1, false, "Expires in 1 day, on 2026-11-30. Ask a Cloud Imaging administrator to renew it.", true)]
    [InlineData(12, true, "Expires in 12 days, on 2026-12-11. Renew it in Portal Configuration.", true)]
    [InlineData(30, false, "Expires in 30 days, on 2026-12-29. Ask a Cloud Imaging administrator to renew it.", true)]
    [InlineData(31, true, "Valid until 2026-12-30", false)]
    public void CertificateRow_WarnsWithinThirtyDaysOfExpiry(int days, bool isAdministrator, string detail, bool warns)
    {
        using var culture = new CultureScope("sv-SE");

        var row = OperationSelectionViewModel.CertificateRow(BootMediaCertificateStatus.Configured, Now.AddDays(days), true, isAdministrator, Now);

        row.Detail.Should().Be(detail);
        row.IsWarning.Should().Be(warns);
        row.IsOk.Should().Be(!warns);
    }

    [Fact]
    public void CertificateRow_ExpiringLaterToday_SaysToday()
    {
        OperationSelectionViewModel.CertificateRow(BootMediaCertificateStatus.Configured, Now.AddHours(2), true, true, Now)
            .Detail.Should().Be("Expires today. Renew it in Portal Configuration.");
    }

    [Fact]
    public void CertificateRow_WithoutAnExpiryDate_SaysConfigured()
    {
        var row = OperationSelectionViewModel.CertificateRow(BootMediaCertificateStatus.Configured, null, true, true, Now);

        row.Detail.Should().Be("Configured");
        row.IsOk.Should().BeTrue();
    }

    [Fact]
    public void CacheRow_DescribesTheCachedBootImage()
    {
        using var culture = new CultureScope("sv-SE");
        var cached = new BootImageCacheService.CachedBootImage("2026.11.20.1", 512L * 1024 * 1024, Now.AddDays(-2), MachineArchitecture.X64, BootImageBase.WindowsPE);

        var row = OperationSelectionViewModel.CacheRow(cached);

        row.Detail.Should().Be("v2026.11.20.1, x64, WinPE (512.0 MB). Cached 2026-11-27.");
        row.IsOk.Should().BeTrue();
    }

    [Fact]
    public void CacheRow_LeavesOutWhatAnOlderCacheEntryDidNotRecord()
    {
        using var culture = new CultureScope("sv-SE");
        var cached = new BootImageCacheService.CachedBootImage("2026.10.1.1", 512L * 1024 * 1024, Now, null, null);

        OperationSelectionViewModel.CacheRow(cached).Detail.Should().Be("v2026.10.1.1 (512.0 MB). Cached 2026-11-29.");
    }

    [Fact]
    public void CacheRow_WithAnEmptyCache_SaysNoneYet()
    {
        var row = OperationSelectionViewModel.CacheRow(null);

        row.Detail.Should().Be("None yet");
        row.IsPending.Should().BeTrue();
    }

    // ── Next step for the USB device ──────────────────────────────────────────

    [Fact]
    public void Banner_OffersTheOneUsbDeviceReadyToPrepare()
    {
        var disk = UsbDisk(2, "A", "Kingston DataTraveler", 32 * Gb);

        var banner = OperationSelectionViewModel.BuildBanner([disk], Prepared());

        banner.Kind.Should().Be(UsbBannerKind.Ready);
        banner.Title.Should().Be("Kingston DataTraveler is connected");
        banner.Detail.Should().Be("32.0 GB, ready to prepare.");
        banner.ActionLabel.Should().Be("Prepare this device");
        banner.Disk.Should().Be(disk);
        banner.IsHighlighted.Should().BeTrue();
    }

    [Fact]
    public void Banner_ListsSeveralUsbDevices_AndLeavesTheChoiceToPrepareUsb()
    {
        var banner = OperationSelectionViewModel.BuildBanner(
            [UsbDisk(2, "A", "SanDisk Ultra", 32 * Gb), UsbDisk(3, "B", "Kingston", 16 * Gb), UsbDisk(4, "C", "Samsung", 64 * Gb)], Prepared());

        banner.Kind.Should().Be(UsbBannerKind.Several);
        banner.Title.Should().Be("3 USB devices are connected");
        banner.Detail.Should().Be("SanDisk Ultra (32.0 GB), Kingston (16.0 GB) and Samsung (64.0 GB).");
        banner.ActionLabel.Should().Be("Choose a device");
        banner.Disk.Should().BeNull();
        banner.IsHighlighted.Should().BeTrue();
    }

    [Fact]
    public void Banner_AsksForTheNextUsbDevice_OnceTheConnectedOneIsPrepared()
    {
        var banner = OperationSelectionViewModel.BuildBanner([UsbDisk(2, "A", "SanDisk Ultra", 32 * Gb)], Prepared("A"));

        banner.Kind.Should().Be(UsbBannerKind.Prepared);
        banner.Title.Should().Be("SanDisk Ultra is prepared");
        banner.Detail.Should().Be("Insert the next USB device.");
        banner.HasAction.Should().BeFalse();
        banner.IsNeutral.Should().BeTrue();
    }

    [Fact]
    public void Banner_OffersTheNextUsbDevice_WhilePreparedOnesAreStillConnected()
    {
        var next = UsbDisk(3, "B", "Kingston", 16 * Gb);

        var banner = OperationSelectionViewModel.BuildBanner([UsbDisk(2, "A", "SanDisk Ultra", 32 * Gb), next], Prepared("A"));

        banner.Kind.Should().Be(UsbBannerKind.Ready);
        banner.Disk.Should().Be(next);
    }

    [Fact]
    public void Banner_SaysWhyAUsbDeviceCantBePrepared()
    {
        var tooSmall = UsbDisk(2, "A", "Old stick", 4 * Gb) with { IsValid = false, InvalidReason = "This USB device is too small." };

        var banner = OperationSelectionViewModel.BuildBanner([tooSmall], Prepared());

        banner.Kind.Should().Be(UsbBannerKind.CannotPrepare);
        banner.Title.Should().Be("Old stick can't be prepared");
        banner.Detail.Should().Be("This USB device is too small.");
        banner.HasAction.Should().BeFalse();
        banner.IsCaution.Should().BeTrue();
    }

    [Fact]
    public void Banner_AsksForAUsbDevice_WhenNoneIsConnected()
    {
        var banner = OperationSelectionViewModel.BuildBanner([], Prepared());

        banner.Kind.Should().Be(UsbBannerKind.None);
        banner.Title.Should().Be("Connect a USB device to prepare it");
        banner.Detail.Should().Be("Must be at least 8 GB, but preferably larger to better support caching.");
        banner.HasAction.Should().BeFalse();
        banner.IsNeutral.Should().BeTrue();
    }

    [Fact]
    public void BannerAction_OpensPrepareUsb_WithTheOfferedUsbDeviceSelected()
    {
        var disk = UsbDisk(2, "A", "SanDisk Ultra", 32 * Gb);
        UsbSafetyValidationService.DiskInfo? opened = null;
        var vm = Create(canGenerate: false, scan: () => [disk], openPrepareUsb: d => opened = d);

        vm.Banner.Kind.Should().Be(UsbBannerKind.Ready);
        vm.BannerActionCommand.Execute(null);

        opened.Should().Be(disk.Info);
    }

    [Fact]
    public void PrepareUsbTask_OpensPrepareUsb_WithoutChoosingAUsbDevice()
    {
        var opened = new List<UsbSafetyValidationService.DiskInfo?>();
        var vm = Create(canGenerate: false, scan: () => [UsbDisk(2, "A", "SanDisk Ultra", 32 * Gb)], openPrepareUsb: opened.Add);

        vm.Tasks.Single().Open.Execute(null);

        opened.Should().Equal([null]);
    }

    [Fact]
    public void AccessDeniedReason_NamesEveryMediaBuilderRole_AsGrantedSeparately()
    {
        OperatorApiErrorDescription.AccessDenied.Should().Contain("granted separately from your Technician, Operator or Administrator role");
    }

    private static OperationSelectionViewModel Create(
        bool canGenerate,
        bool hasRole = true,
        bool adkInstalled = true,
        BootMediaCertificateStatus certificateStatus = BootMediaCertificateStatus.Configured,
        bool isCertificateChecked = true,
        Func<IReadOnlyList<PrepareStorageDeviceViewModel.DiskChoice>>? scan = null,
        Action<UsbSafetyValidationService.DiskInfo?>? openPrepareUsb = null) =>
        new(
            openGenerate: () => { },
            openPrepareUsb: openPrepareUsb ?? (_ => { }),
            canGenerateBootImage: canGenerate,
            hasMediaBuilderRole: hasRole,
            isAdkInstalled: () => adkInstalled,
            certificateStatus: certificateStatus,
            isCertificateChecked: isCertificateChecked,
            scanUsbDevices: scan ?? (() => []),
            now: () => Now);

    private static PrepareStorageDeviceViewModel.DiskChoice UsbDisk(uint number, string hardwareId, string caption, long sizeBytes) =>
        new(number, $"Disk {number}: {caption}", new UsbSafetyValidationService.DiskInfo(number, caption, sizeBytes, "USB", true, false, hardwareId), true, null);

    private static HashSet<string> Prepared(params string[] hardwareIds) => new(hardwareIds, StringComparer.OrdinalIgnoreCase);

    // Dates follow the Windows short date format, so the expected text pins one.
    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _previous = CultureInfo.CurrentCulture;

        public CultureScope(string name) => CultureInfo.CurrentCulture = new CultureInfo(name);

        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }
}

