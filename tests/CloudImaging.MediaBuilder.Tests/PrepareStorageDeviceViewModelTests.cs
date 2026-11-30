using System.IO;
using System.Net.Http;
using CloudImaging.Contracts.Models;
using CloudImaging.MediaBuilder.Services;
using CloudImaging.MediaBuilder.ViewModels;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CloudImaging.MediaBuilder.Tests;

/// <summary>
/// PrepareStorageDeviceView gating tests (FR-054, FR-055).
///
/// The destructive "Prepare USB Device" action is blocked unless a valid disk and a boot image are
/// selected, and it then asks for confirmation, naming the USB device, before anything is erased.
/// </summary>
public sealed class PrepareStorageDeviceViewModelTests
{
    [Fact]
    public void IsoManifest_CarriesTheChosenLocation_SoIsoBootedDevicesRegisterThere()
    {
        var vm = CreateViewModel();
        vm.SelectedBootImage = CreateBootImage();
        vm.BuildIsoManifestJson().Should().BeNull("an ISO without a location needs no manifest");

        var locationId = Guid.NewGuid();
        vm.SelectedLocation = new PrepareStorageDeviceViewModel.LocationChoice(locationId, "Stockholm HQ", new LocationDto { LocationId = locationId, Name = "Stockholm HQ" });

        var manifest = System.Text.Json.JsonSerializer.Deserialize<UsbPreparationManifest>(vm.BuildIsoManifestJson()!)!;
        manifest.LocationId.Should().Be(locationId);
        manifest.LocationName.Should().Be("Stockholm HQ");
        manifest.SelectedDiskId.Should().Be("iso");
    }

    [Fact]
    public void CanPrepare_IsFalse_WhenNothingSelected()
    {
        var vm = CreateViewModel();
        vm.SelectedDisk = null;
        vm.CanPrepare.Should().BeFalse("no disk or boot image has been selected");
    }

    [Fact]
    public void Prepare_AsksFirst_NamingTheUsbDeviceAndWhatItGets()
    {
        var vm = CreateViewModel();
        vm.SelectedBootImage = CreateBootImage();
        vm.SelectedDisk = CreateValidDisk();
        vm.EraseAndPrepareCommand.CanExecute(null).Should().BeFalse("nothing is erased before the confirmation is shown");

        vm.PrepareCommand.Execute(null);

        vm.IsConfirmingErase.Should().BeTrue("the destructive action requires explicit confirmation (FR-055)");
        vm.IsBusy.Should().BeFalse();
        vm.EraseTitle.Should().Be("Erase SanDisk USB?");
        vm.EraseMessage.Should().Be("All data on this 14.9 GB USB device is permanently erased.");
        vm.EraseBootImage.Should().Be("v1.0.0, x64, WinPE");
        vm.EraseDriverSets.Should().Be("None");
        vm.EraseLocation.Should().Be("None");
        vm.EraseAndPrepareCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void EraseLocation_NamesTheChosenLocation()
    {
        var vm = CreateViewModel();
        var locationId = Guid.NewGuid();
        vm.SelectedLocation = new PrepareStorageDeviceViewModel.LocationChoice(locationId, "Stockholm HQ", new LocationDto { LocationId = locationId, Name = "Stockholm HQ" });

        vm.EraseLocation.Should().Be("Stockholm HQ");
    }

    [Fact]
    public void CancellingTheConfirmation_LeavesTheUsbDeviceAlone()
    {
        var vm = CreateViewModel();
        vm.SelectedBootImage = CreateBootImage();
        vm.SelectedDisk = CreateValidDisk();
        vm.PrepareCommand.Execute(null);

        vm.CancelEraseCommand.Execute(null);

        vm.IsConfirmingErase.Should().BeFalse();
        vm.IsBusy.Should().BeFalse();
        vm.EraseAndPrepareCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void ChoosingAnotherUsbDevice_ClosesTheConfirmation()
    {
        var vm = CreateViewModel();
        vm.SelectedBootImage = CreateBootImage();
        vm.SelectedDisk = CreateValidDisk();
        vm.PrepareCommand.Execute(null);

        vm.SelectedDisk = new(2, "Disk 2: Kingston", new UsbSafetyValidationService.DiskInfo(2, "Kingston", 32_000_000_000, "USB", true, false), true, null);

        vm.IsConfirmingErase.Should().BeFalse("the confirmation names the device it erases, so another device is confirmed afresh");
    }

    [Fact]
    public void CanPrepare_IsFalse_WhenSelectedDiskIsIneligible()
    {
        var vm = CreateViewModel();
        vm.SelectedBootImage = CreateBootImage();
        vm.SelectedDisk = CreateInvalidDisk();

        vm.CanPrepare.Should().BeFalse("system / non-removable disks must never be selectable targets (FR-054)");
    }

    [Fact]
    public void CanPrepare_IsFalse_WhenBootImageMissing()
    {
        var vm = CreateViewModel();
        vm.SelectedDisk = CreateValidDisk();

        vm.CanPrepare.Should().BeFalse("a boot image must be selected before preparing media");
    }

    [Fact]
    public void CanPrepare_IsTrue_WhenAllRequirementsMet()
    {
        var vm = CreateViewModel();
        vm.SelectedBootImage = CreateBootImage();
        vm.SelectedDisk = CreateValidDisk();

        vm.CanPrepare.Should().BeTrue("a valid disk and a boot image satisfy all gates; the erase is confirmed in the next step");
    }

    [Fact]
    public void ValidationMessage_SurfacesReason_ForIneligibleDisk()
    {
        var vm = CreateViewModel();
        vm.SelectedDisk = CreateInvalidDisk();

        vm.HasValidationMessage.Should().BeTrue();
        vm.ValidationMessage.Should().Be("System disk cannot be used.");
    }

    // ── ISO generation target (dual USB/ISO Prepare workflow) ─────────────────

    [Fact]
    public void IsIsoGenerationAvailable_IsFalse_WhenAdkNotInstalled()
    {
        var vm = CreateViewModel(isAdkInstalled: () => false);
        vm.IsIsoGenerationAvailable.Should().BeFalse("ISO generation requires the Windows ADK with the WinPE add-on");
    }

    [Fact]
    public void IsIsoGenerationAvailable_IsTrue_WhenAdkInstalled()
    {
        var vm = CreateViewModel(isAdkInstalled: () => true);
        vm.IsIsoGenerationAvailable.Should().BeTrue();
    }

    [Fact]
    public void IsoOutputPath_DefaultsToCloudImagingMediaBuilderFolder_UnderDocuments()
    {
        var vm = CreateViewModel(isAdkInstalled: () => true);

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        vm.IsoOutputPath.Should().NotBeNullOrWhiteSpace();
        vm.IsoOutputPath.Should().StartWith(Path.Combine(documents, "Cloud Imaging Media Builder", "ISO Files"),
            "the default ISO output location should mirror GenerateBootImageViewModel's default Boot Images folder under Documents");
    }

    [Fact]
    public void IsoOutputPath_BecomesVersionSpecific_WhenBootImageSelected_WithoutClickingBrowse()
    {
        var vm = CreateViewModel(isAdkInstalled: () => true);
        var folderBeforeSelection = Path.GetDirectoryName(vm.IsoOutputPath);

        vm.SelectedBootImage = CreateBootImage();

        vm.IsoOutputPath.Should().Be(Path.Combine(folderBeforeSelection!, "cloud-imaging-boot-x64-v1.0.0.iso"),
            "the suggested ISO filename should already be version-specific by default, matching what Browse would suggest, without requiring a Browse click");
    }

    [Fact]
    public void IsoOutputPath_UpdatesFilename_WhenSelectedBootImageChangesAgain()
    {
        var vm = CreateViewModel(isAdkInstalled: () => true);
        vm.SelectedBootImage = CreateBootImage();

        var otherImage = new PrepareStorageDeviceViewModel.BootImageChoice(Guid.NewGuid(), "v2.0.0", new BootImageDto
        {
            BootImageId = Guid.NewGuid(),
            Version = "2.0.0",
            SizeBytes = 500_000_000,
            Sha256Hash = "def",
            IsLatestPublished = true,
            IsActive = true,
            Architecture = MachineArchitecture.Arm64,
        });
        vm.SelectedBootImage = otherImage;

        vm.IsoOutputPath.Should().EndWith("cloud-imaging-boot-arm64-v2.0.0.iso",
            "the suggested filename keeps tracking the selected boot image (including its architecture) until the technician explicitly picks a path via Browse");
    }

    [Fact]
    public void VisibleBootImages_CanSeePreProduction_ListsActiveProductionAndPreProductionImages()
    {
        PrepareStorageDeviceViewModel.VisibleBootImages(CreateCatalog(), canSeePreProduction: true)
            .Select(i => i.Version).Should().BeEquivalentTo(["1.0", "2.0"]);
    }

    [Fact]
    public void VisibleBootImages_CannotSeePreProduction_ListsActiveProductionImagesOnly()
    {
        PrepareStorageDeviceViewModel.VisibleBootImages(CreateCatalog(), canSeePreProduction: false)
            .Select(i => i.Version).Should().BeEquivalentTo(["1.0"]);
    }

    [Fact]
    public void BootImageListStatus_NoVisibleImages_TellsTheUserOperatorOrAdministratorMustPromoteOne()
    {
        PrepareStorageDeviceViewModel.BootImageListStatus(0)
            .Should().Be("No production boot images are available yet. An Operator or Administrator user must promote one in the portal.");
    }

    [Fact]
    public void BootImageListStatus_VisibleImages_AsksForABootImageAndAUsbDevice()
    {
        PrepareStorageDeviceViewModel.BootImageListStatus(1)
            .Should().Be("Select a boot image and a USB device to begin.");
    }

    private static BootImageDto[] CreateCatalog() =>
    [
        new BootImageDto { Version = "1.0", IsActive = true, IsProduction = true, IsLatestPublished = true },
        new BootImageDto { Version = "2.0", IsActive = true, IsProduction = false },
        new BootImageDto { Version = "0.9", IsActive = false, IsProduction = true },
        new BootImageDto { Version = "0.8", IsActive = false, IsProduction = false },
    ];

    [Fact]
    public async Task EnsureWimMatchesCatalogArchitecture_Throws_WhenWimContradictsCatalogLabel()
    {
        var wimPath = SyntheticWim.Write(SyntheticWim.Arm64);
        try
        {
            var image = CreateBootImage().Dto; // cataloged as x64

            var act = () => PrepareStorageDeviceViewModel.EnsureWimMatchesCatalogArchitectureAsync(wimPath, image, CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*labeled x64*targets arm64*Nothing was written*");
        }
        finally { File.Delete(wimPath); }
    }

    [Theory]
    [InlineData(SyntheticWim.Amd64, MachineArchitecture.X64)]
    [InlineData(SyntheticWim.Arm64, MachineArchitecture.Arm64)]
    public async Task EnsureWimMatchesCatalogArchitecture_Passes_WhenWimMatchesCatalogLabel(int wimArch, MachineArchitecture catalogArch)
    {
        var wimPath = SyntheticWim.Write(wimArch);
        try
        {
            var image = new BootImageDto { Version = "1.0.0", Architecture = catalogArch };

            var act = () => PrepareStorageDeviceViewModel.EnsureWimMatchesCatalogArchitectureAsync(wimPath, image, CancellationToken.None);

            await act.Should().NotThrowAsync();
        }
        finally { File.Delete(wimPath); }
    }

    [Fact]
    public void CanPrepare_IsFalse_ForIsoTarget_WhenOutputPathMissing()
    {
        var vm = CreateViewModel(isAdkInstalled: () => true);
        vm.SelectedBootImage = CreateBootImage();
        vm.PrepareAsIso = true;
        vm.IsoOutputPath = null; // IsoOutputPath otherwise defaults to a real path

        vm.CanPrepare.Should().BeFalse("an ISO output path must be chosen before generating an ISO");
    }

    [Fact]
    public void CanPrepare_IsTrue_ForIsoTarget_WhenOutputPathChosen()
    {
        var vm = CreateViewModel(isAdkInstalled: () => true);
        vm.SelectedBootImage = CreateBootImage();
        vm.PrepareAsIso = true;
        vm.IsoOutputPath = Path.Combine(Path.GetTempPath(), "boot.iso");

        vm.CanPrepare.Should().BeTrue("a boot image and an ISO output path satisfy all gates for the ISO target");
    }

    [Fact]
    public void CanPrepare_IsIndependentOfDiskAndConfirmation_ForIsoTarget()
    {
        var vm = CreateViewModel(isAdkInstalled: () => true);
        vm.SelectedBootImage = CreateBootImage();
        vm.PrepareAsIso = true;
        vm.IsoOutputPath = Path.Combine(Path.GetTempPath(), "boot.iso");
        vm.SelectedDisk = null;

        vm.CanPrepare.Should().BeTrue("the ISO target never touches a disk, so no disk selection or erase confirmation is required");
    }

    [Fact]
    public void PrepareAsUsb_And_PrepareAsIso_AreMutuallyExclusive()
    {
        var vm = CreateViewModel(isAdkInstalled: () => true);

        vm.PrepareAsUsb.Should().BeTrue("USB is the default target");
        vm.PrepareAsIso.Should().BeFalse();

        vm.PrepareAsIso = true;
        vm.PrepareAsUsb.Should().BeFalse();

        vm.PrepareAsUsb = true;
        vm.PrepareAsIso.Should().BeFalse();
    }

    // ── Support reference codes on failure (T160, FR-058) ─────────────────────

    [Fact]
    public async Task PrepareAsync_SurfacesSupportReferenceCode_OnFailure()
    {
        // No Entra sign-in is performed in this test, so GetAccessTokenAsync returns null
        // and the workflow fails right after disk (re-)validation, i.e. during the DVI stage.
        var vm = CreateViewModel();
        vm.SelectedBootImage = CreateBootImage();
        vm.SelectedDisk = CreateValidDisk();

        vm.PrepareCommand.Execute(null);
        vm.EraseAndPrepareCommand.Execute(null);
        await WaitUntilIdleAsync(vm);

        vm.HasError.Should().BeTrue("preparation must fail without a signed-in Operator API session");
        vm.ErrorReference.Should().MatchRegex(@"^CMB-PREPUSB-DVI-\d+$",
            "every Media Builder failure path must surface a support reference code (T160, FR-058)");
        vm.ErrorMessage.Should().NotContain("CMB-", "the reference is shown on its own line");
        vm.ErrorDetails.Should().Contain(vm.ErrorReference!);
    }

    [Fact]
    public void SplitSupportReference_ExtractsAnEmbeddedReference()
    {
        var (message, reference) = OperationResultText.SplitSupportReference(
            "Failed to download and verify the boot image after 3 attempts. Error reference: CMB-PREPUSB-BID-1792140733.",
            () => "unused");

        message.Should().Be("Failed to download and verify the boot image after 3 attempts.");
        reference.Should().Be("CMB-PREPUSB-BID-1792140733");
    }

    [Fact]
    public void SplitSupportReference_CreatesAReferenceWhenNoneIsEmbedded()
    {
        var (message, reference) = OperationResultText.SplitSupportReference("Disk 2 is no longer present.", () => "CMB-PREPUSB-DVI-1");

        message.Should().Be("Disk 2 is no longer present.");
        reference.Should().Be("CMB-PREPUSB-DVI-1");
    }

    private static async Task WaitUntilIdleAsync(PrepareStorageDeviceViewModel vm)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (vm.IsBusy && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    // ── Footer: what Prepare does, to which target ────────────────────────────

    [Fact]
    public void Footer_NamesTheUsbDeviceItErases_AndTheBootImageItWrites()
    {
        var vm = CreateViewModel();
        vm.SelectedDisk = CreateValidDisk();
        vm.FooterText().Should().Be(("Erases ", "SanDisk USB", " (14.9 GB)."));

        vm.SelectedBootImage = CreateBootImage();
        vm.FooterText().Should().Be(("Erases ", "SanDisk USB", " (14.9 GB) and writes boot image v1.0.0 to it."));
    }

    [Fact]
    public void Footer_SaysWhenTheUsbDeviceCantBePrepared()
    {
        var vm = CreateViewModel();
        vm.SelectedDisk = CreateInvalidDisk();

        vm.FooterText().Should().Be((string.Empty, "System", " can't be prepared."));
    }

    [Fact]
    public void Footer_AsksForAUsbDevice_WhenNoneIsSelected()
    {
        var vm = CreateViewModel();
        vm.SelectedDisk = null;

        vm.FooterText().Should().Be(("Insert a USB device to prepare it.", string.Empty, string.Empty));
    }

    [Fact]
    public void Footer_NamesTheIsoFile_AndWhereItIsSaved()
    {
        var vm = CreateViewModel(isAdkInstalled: () => true);
        vm.PrepareAsIso = true;
        var path = Path.Combine(Path.GetTempPath(), "boot.iso");
        vm.IsoOutputPath = path;
        vm.FooterText().Should().Be(("Saves ", "boot.iso", $" in {Path.GetDirectoryName(path)}."));

        vm.IsoOutputPath = null;
        vm.FooterText().Should().Be(("Choose where to save the ISO file.", string.Empty, string.Empty));
    }

    // ── Which USB device is selected after a scan ─────────────────────────────

    [Fact]
    public void ChooseDisk_SelectsTheUsbDeviceHomeOffered()
    {
        var a = UsbDisk(1, "A");
        var b = UsbDisk(2, "B");

        PrepareStorageDeviceViewModel.ChooseDisk([a, b], null, false, Keys(), Prepared(), b.Info).Should().Be(b);
    }

    [Fact]
    public void ChooseDisk_KeepsTheCurrentUsbDevice_WhileItCanStillBePrepared()
    {
        var a = UsbDisk(1, "A");
        var b = UsbDisk(2, "B");

        PrepareStorageDeviceViewModel.ChooseDisk([a, b], b, false, Keys(a, b), Prepared(), null).Should().Be(b);
    }

    [Fact]
    public void ChooseDisk_MovesOnToTheNextUsbDevice_OnceTheCurrentOneIsPrepared()
    {
        var prepared = UsbDisk(1, "A");
        var inserted = UsbDisk(2, "B");

        PrepareStorageDeviceViewModel.ChooseDisk([prepared, inserted], prepared, false, Keys(prepared), Prepared("A"), null)
            .Should().Be(inserted, "the prepared device can stay plugged in while the next one is inserted");
    }

    [Fact]
    public void ChooseDisk_KeepsAPreparedUsbDevice_PickedByHand()
    {
        var prepared = UsbDisk(1, "A");

        PrepareStorageDeviceViewModel.ChooseDisk([prepared, UsbDisk(2, "B")], prepared, true, Keys(prepared), Prepared("A"), null)
            .Should().Be(prepared, "preparing the same device again must stay possible");
    }

    [Fact]
    public void ChooseDisk_NeverSelectsAPreparedUsbDevice_ForYou()
    {
        PrepareStorageDeviceViewModel.ChooseDisk([UsbDisk(1, "A")], null, false, Keys(), Prepared("A"), null).Should().BeNull();
    }

    [Fact]
    public void ChooseDisk_PrefersANewlyInsertedUsbDevice()
    {
        var listed = UsbDisk(1, "A");
        var inserted = UsbDisk(2, "B");

        PrepareStorageDeviceViewModel.ChooseDisk([listed, inserted], null, false, Keys(listed), Prepared(), null).Should().Be(inserted);
    }

    [Fact]
    public void ChooseDisk_SkipsUsbDevicesThatCantBePrepared()
    {
        var tooSmall = UsbDisk(1, "A") with { IsValid = false, InvalidReason = "Too small." };
        var usable = UsbDisk(2, "B");

        PrepareStorageDeviceViewModel.ChooseDisk([tooSmall, usable], null, false, Keys(), Prepared(), null).Should().Be(usable);
    }

    [Fact]
    public void SameDisk_GoesByHardwareId_BecauseWindowsReusesDiskNumbers()
    {
        var disk = UsbDisk(2, "A").Info;

        PrepareStorageDeviceViewModel.SameDisk(disk, disk with { HardwareId = @"USBSTOR\B" }).Should().BeFalse();
        PrepareStorageDeviceViewModel.SameDisk(disk, disk with { DiskNumber = 3 }).Should().BeTrue();
        PrepareStorageDeviceViewModel.SameDisk(disk with { HardwareId = null }, disk with { HardwareId = null, Caption = "Other" })
            .Should().BeTrue("without hardware IDs the disk number is all there is");
        PrepareStorageDeviceViewModel.SameDisk(disk, null).Should().BeFalse();
    }

    [Fact]
    public void IsPrepared_NeedsAHardwareId()
    {
        var disk = UsbDisk(2, "A").Info;

        PrepareStorageDeviceViewModel.IsPrepared(disk, Prepared("A")).Should().BeTrue();
        PrepareStorageDeviceViewModel.IsPrepared(disk with { HardwareId = null }, Prepared("A")).Should().BeFalse();
    }

    private static PrepareStorageDeviceViewModel.DiskChoice UsbDisk(uint number, string hardwareId) =>
        new(number, $"Disk {number}", new UsbSafetyValidationService.DiskInfo(
            number, $"USB {hardwareId}", 16_000_000_000, "USB", true, false, hardwareId), true, null);

    private static HashSet<string> Keys(params PrepareStorageDeviceViewModel.DiskChoice[] disks) =>
        new(disks.Select(d => d.Info.HardwareId!), StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> Prepared(params string[] hardwareIds) => new(hardwareIds, StringComparer.OrdinalIgnoreCase);

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static PrepareStorageDeviceViewModel.BootImageChoice CreateBootImage() =>
        new(Guid.NewGuid(), "v1.0.0", new BootImageDto
        {
            BootImageId = Guid.NewGuid(),
            Version = "1.0.0",
            SizeBytes = 500_000_000,
            Sha256Hash = "abc",
            IsLatestPublished = true,
            IsActive = true,
        });

    private static PrepareStorageDeviceViewModel.DiskChoice CreateValidDisk() =>
        new(1, "Disk 1: SanDisk USB", new UsbSafetyValidationService.DiskInfo(
            1, "SanDisk USB", 16_000_000_000, "USB", true, false), true, null);

    private static PrepareStorageDeviceViewModel.DiskChoice CreateInvalidDisk() =>
        new(0, "Disk 0: System", new UsbSafetyValidationService.DiskInfo(
            0, "System", 512_000_000_000, "NVMe", false, true), false, "System disk cannot be used.");

    private static PrepareStorageDeviceViewModel CreateViewModel(Func<bool>? isAdkInstalled = null)
    {
        var http = new HttpClient();
        var operatorApi = new OperatorApiClient(http, NullLogger<OperatorApiClient>.Instance);
        var authService = new EntraAuthenticationService(
            "test-client", "test-tenant", "api://test-client/.default",
            NullLogger<EntraAuthenticationService>.Instance);
        var validator = new UsbSafetyValidationService(NullLogger<UsbSafetyValidationService>.Instance);
        var downloader = new BootImageDownloadService(http, NullLogger<BootImageDownloadService>.Instance);
        var provisioner = new UsbPartitionProvisioningService(NullLogger<UsbPartitionProvisioningService>.Instance);
        var deployer = new BootImageDeploymentService(NullLogger<BootImageDeploymentService>.Instance);
        var preparation = new UsbPreparationService(
            NullLogger<UsbPreparationService>.Instance, provisioner, deployer);
        var cache = new BootImageCacheService(
            Path.Combine(Path.GetTempPath(), $"ci-cache-tests-{Guid.NewGuid():N}"),
            NullLogger<BootImageCacheService>.Instance);
        var isoGeneration = new IsoGenerationService(NullLogger<IsoGenerationService>.Instance);

        return new PrepareStorageDeviceViewModel(
            operatorApi, authService, validator, downloader, preparation, cache,
            navigateBack: () => { },
            deviceWatcher: null,
            isoGeneration: isoGeneration,
            isAdkInstalled: isAdkInstalled);
    }
}
