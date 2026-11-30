using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using CloudImaging.Contracts.Models;
using CloudImaging.Contracts.Models.Drivers;
using CloudImaging.MediaBuilder.Services;

namespace CloudImaging.MediaBuilder.ViewModels;

/// <summary>
/// View model for the PrepareStorageDeviceView (FR-053, FR-054, FR-055, FR-056, FR-057).
///
/// Orchestrates the "Prepare USB Storage Device" workflow over the existing services:
///   1. Refresh: list published boot images (Operator API) and enumerate local disks (WMI).
///   2. Validate: block non-USB / non-removable / system disks (FR-054).
///   3. Prepare: request SAS, download + hash-verify the WIM (FR-056), provision the two
///      partitions (FR-055, DESTRUCTIVE), then deploy the boot image and configure
///      WinPE auto-start (FR-057).
///
/// The destructive step asks first, in a confirmation that names the USB device
/// (<see cref="IsConfirmingErase"/>).
/// </summary>
public sealed class PrepareStorageDeviceViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly OperatorApiClient _operatorApi;
    private readonly EntraAuthenticationService _authService;
    private readonly UsbSafetyValidationService _validator;
    private readonly BootImageDownloadService _downloader;
    private readonly UsbPreparationService _preparation;
    private readonly BootImageCacheService _cache;
    private readonly IsoGenerationService? _isoGeneration;
    private readonly UsbDeviceChangeWatcher? _deviceWatcher;
    private readonly Action _navigateBack;

    private BootImageChoice? _selectedBootImage;
    private DiskChoice? _selectedDisk;
    private LocationChoice? _selectedLocation;
    private bool _isConfirmingErase;
    // Hardware IDs of USB devices prepared this session, shared with Home, so a prepared device is not selected for you again.
    private readonly ISet<string> _preparedUsbDevices;
    private UsbSafetyValidationService.DiskInfo? _preferredDisk;
    private bool _diskPickedByUser;
    private bool _choosingDisk;
    private bool _prepareAsIso;
    private string? _isoOutputPath = Path.Combine(GetDefaultIsoOutputFolder(), "cloud-imaging-boot.iso");
    // True once the technician has explicitly chosen an ISO path via BrowseIsoOutputCommand;
    // from that point on their choice of folder/filename is respected as-is, even if they later
    // pick a different boot image. Until then, IsoOutputPath is a suggested default that stays
    // in sync with SelectedBootImage so it is already version-specific without requiring a
    // Browse click (matching the name Browse itself would suggest).
    private bool _isoOutputPathCustomized;
    private bool _isBusy;
    private bool _isRefreshingBootImages;
    private bool _bootImagesLoaded;
    private bool _isComplete;
    private int _progressPercent;
    private string _progressMessage = string.Empty;
    private string? _progressDetail;
    private string? _progressAmount;
    private IReadOnlyList<DriverSetProgressRow> _driverSetRows = [];
    private DriverSetProgress? _driverProgress;
    private (int Start, int End) _bootImageBand;
    private string _statusMessage = "Select a boot image and a USB device to begin.";
    private string? _resultFilePath;
    private string? _errorMessage;
    private string? _errorReference;
    private string _errorTitle = "Preparation failed";
    private bool _wasCancelled;
    private CancellationTokenSource? _cts;
    /// <summary>
    /// Which stage of the destructive workflow is currently executing, so a failure can be
    /// attributed to the right support-reference stage code (T160/FR-058): DVI (disk
    /// validation), BID (boot image download), PRT (partitioning), BCF (boot config/deploy),
    /// ISO (ISO packaging).
    /// </summary>
    private string _currentStage = "DVI";
    private IReadOnlyList<WifiNetworkRow> _wifiNetworks = [];
    private bool _isLoadingWifi;
    private string? _wifiLoadError;
    private int _wifiLoadVersion;
    private int _driverLoadVersion;
    private readonly DriverSetDownloadService _driverDownloads;

    // BOOT takes the first 2 GB; the rest of the drive is the CACHE partition.
    private const long BootPartitionBytes = 2048L * 1024 * 1024;

    // Where the bar starts the downloads, and where the elevated part (partitioning and writing to
    // the drive) or the ISO packaging takes over.
    private const int DownloadsStart = 2;
    private const int WorkerStart = 58;
    private const int IsoStart = 30;

    /// <summary>Builds the view model over the Operator API, Entra auth, USB validation/preparation, and boot image download/cache services.</summary>
    public PrepareStorageDeviceViewModel(
        OperatorApiClient operatorApi,
        EntraAuthenticationService authService,
        UsbSafetyValidationService validator,
        BootImageDownloadService downloader,
        UsbPreparationService preparation,
        BootImageCacheService cache,
        Action navigateBack,
        UsbDeviceChangeWatcher? deviceWatcher = null,
        IsoGenerationService? isoGeneration = null,
        Func<bool>? isAdkInstalled = null,
        DriverSetDownloadService? driverDownloads = null,
        ISet<string>? preparedUsbDevices = null,
        UsbSafetyValidationService.DiskInfo? preferredDisk = null)
    {
        _operatorApi = operatorApi;
        _preparedUsbDevices = preparedUsbDevices ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _preferredDisk = preferredDisk;
        _driverDownloads = driverDownloads ?? new DriverSetDownloadService(new System.Net.Http.HttpClient(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        DriverSets.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DriverSetSelection.DoesNotFit) or nameof(DriverSetSelection.IsLoading))
            {
                OnPropertyChanged(nameof(CanPrepare));
                OnPropertyChanged(nameof(DriverSetsDoNotFitMessage));
                CommandManager.InvalidateRequerySuggested();
            }
        };
        _authService = authService;
        _validator = validator;
        _downloader = downloader;
        _preparation = preparation;
        _cache = cache;
        _isoGeneration = isoGeneration;
        _navigateBack = navigateBack;
        _deviceWatcher = deviceWatcher;

        // Generating an ISO needs the same Windows ADK (WinPE add-on) as Generate Boot Image,
        // gated the same way (Func<bool> injection point for tests), and additionally requires
        // an IsoGenerationService instance to actually be wired up by the caller.
        IsIsoGenerationAvailable = _isoGeneration is not null && (isAdkInstalled ?? IsoGenerationService.IsAdkInstalled)();

        _downloader.ProgressChanged += OnDownloadProgress;
        _preparation.ProgressChanged += OnPreparationProgress;

        // T071/FR-054: auto-refresh the disk list when a USB device is plugged/unplugged,
        // instead of relying solely on the manual Refresh button. Never disrupts an
        // in-progress destructive operation (guarded by IsBusy in OnDeviceChanged).
        if (_deviceWatcher is not null)
        {
            _deviceWatcher.DeviceChanged += OnDeviceChanged;
            _deviceWatcher.Start();
        }

        RefreshCommand = new RelayCommand(async _ => await RefreshBootImagesAsync(), _ => !IsBusy && !IsRefreshingBootImages);
        PrepareCommand = new RelayCommand(async _ => await StartAsync(), _ => CanPrepare);
        EraseAndPrepareCommand = new RelayCommand(async _ => await EraseAndPrepareAsync(), _ => IsConfirmingErase && CanPrepare);
        CancelEraseCommand = new RelayCommand(_ => IsConfirmingErase = false);
        CancelCommand = new RelayCommand(_ => Cancel(), _ => IsBusy);
        BackCommand = new RelayCommand(_ => _navigateBack());
        DismissResultCommand = new RelayCommand(_ => CloseResultDialog());
        BrowseIsoOutputCommand = new RelayCommand(_ => BrowseIsoOutput());
        OpenResultFolderCommand = new RelayCommand(_ => OpenResultFolder(), _ => ResultFilePath is not null);
        CopyResultPathCommand = new RelayCommand(_ => OperationResultText.TryCopyToClipboard(ResultFilePath), _ => ResultFilePath is not null);
        CopyErrorDetailsCommand = new RelayCommand(_ => OperationResultText.TryCopyToClipboard(ErrorDetails), _ => HasError);
        ClearLocationCommand = new RelayCommand(_ => SelectedLocation = null, _ => IsFormEnabled && HasSelectedLocation);

        // Load the eligible USB disk list (fast, local WMI) and kick off the published boot
        // image list from the portal as soon as this view is reached, instead of requiring a
        // manual Refresh click first. The Refresh button next to the boot image dropdown only
        // re-fetches boot images (FR-053); disks already refresh automatically on USB
        // plug/unplug via _deviceWatcher (OnDeviceChanged), so re-scanning them here too would
        // just be redundant work that briefly toggles IsBusy and flickers the whole page.
        try { LoadDisks(); } catch { /* best-effort; the disk list stays empty, no fallback needed */ }
        _ = RefreshBootImagesAsync();
    }

    /// <summary>Published boot images available to prepare onto the target.</summary>
    public ObservableCollection<BootImageChoice> BootImages { get; } = [];
    /// <summary>Eligible USB disks the target can be written to.</summary>
    public ObservableCollection<DiskChoice> Disks { get; } = [];
    /// <summary>Site labels available to tag the prepared boot media with.</summary>
    public ObservableCollection<LocationChoice> Locations { get; } = [];

    /// <summary>True when <see cref="BootImages"/> has at least one entry.</summary>
    public bool HasBootImages => BootImages.Count > 0;
    /// <summary>True when <see cref="Disks"/> has at least one entry.</summary>
    public bool HasDisks => Disks.Count > 0;

    /// <summary>The boot image to prepare onto the target.</summary>
    public BootImageChoice? SelectedBootImage
    {
        get => _selectedBootImage;
        set
        {
            _selectedBootImage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanPrepare));
            RaiseFooterChanged();
            _ = RefreshWifiNetworksAsync();
            _ = RefreshDriverSetsAsync();

            // Keep the suggested ISO filename version-specific by default (FR: technicians who
            // never click Browse should still get "cloud-imaging-boot-v{version}.iso" instead of
            // the generic "cloud-imaging-boot.iso"), unless they've already picked a path
            // themselves via the Browse dialog.
            if (!_isoOutputPathCustomized)
            {
                var directory = !string.IsNullOrWhiteSpace(_isoOutputPath)
                    ? Path.GetDirectoryName(_isoOutputPath)
                    : null;
                if (string.IsNullOrWhiteSpace(directory))
                {
                    directory = GetDefaultIsoOutputFolder();
                }

                IsoOutputPath = Path.Combine(directory, GetDefaultIsoFileName());
            }
        }
    }

    /// <summary>The USB disk to erase and prepare (ignored when <see cref="PrepareAsIso"/> is true).</summary>
    public DiskChoice? SelectedDisk
    {
        get => _selectedDisk;
        set
        {
            var previous = _selectedDisk;
            _selectedDisk = value;
            if (!_choosingDisk)
            {
                _diskPickedByUser = value is not null;
            }

            // The confirmation names the device it erases, so another device has to be confirmed afresh.
            if (!SameDisk(previous?.Info, value?.Info))
            {
                IsConfirmingErase = false;
            }

            DriverSets.CacheBytes = value is null ? null : Math.Max(0, value.Info.SizeBytes - BootPartitionBytes);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ValidationMessage));
            OnPropertyChanged(nameof(HasValidationMessage));
            OnPropertyChanged(nameof(DiskWarning));
            OnPropertyChanged(nameof(HasDiskWarning));
            OnPropertyChanged(nameof(CanPrepare));
            RaiseFooterChanged();
        }
    }

    /// <summary>
    /// The site label (Location Labels feature) the technician has optionally tagged this USB
    /// boot media with, threaded through the prepared manifest and, eventually, the device's
    /// registration payload so operators can filter/group devices by location in the portal.
    /// Entirely optional: leaving it unset does not block <see cref="CanPrepare"/>.
    /// </summary>
    public LocationChoice? SelectedLocation
    {
        get => _selectedLocation;
        set
        {
            _selectedLocation = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedLocation));
            _ = RefreshWifiNetworksAsync();
        }
    }

    /// <summary>True when the selected boot image is built on Windows RE and can join Wi-Fi.</summary>
    public bool IsWifiImageSelected => SelectedBootImage?.Dto.Base == BootImageBase.WindowsRE;

    /// <summary>The Wi-Fi Networks card applies only to USB media of a Windows RE image; an ISO is read-only.</summary>
    public bool ShowWifiCard => IsWifiImageSelected && !PrepareAsIso;

    /// <summary>The networks written to the USB media for the selected location. Display only; no passwords.</summary>
    public IReadOnlyList<WifiNetworkRow> WifiNetworks
    {
        get => _wifiNetworks;
        private set { _wifiNetworks = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasWifiNetworks)); OnPropertyChanged(nameof(WifiCardDescription)); }
    }

    /// <summary>True when at least one network will be written to the USB media.</summary>
    public bool HasWifiNetworks => _wifiNetworks.Count > 0;

    /// <summary>True while the networks for the selected location are loading.</summary>
    public bool IsLoadingWifi
    {
        get => _isLoadingWifi;
        private set { _isLoadingWifi = value; OnPropertyChanged(); OnPropertyChanged(nameof(WifiCardDescription)); }
    }

    /// <summary>Why the networks could not be loaded, or null.</summary>
    public string? WifiLoadError
    {
        get => _wifiLoadError;
        private set { _wifiLoadError = value; OnPropertyChanged(); OnPropertyChanged(nameof(WifiCardDescription)); }
    }

    /// <summary>Caption of the Wi-Fi Networks card for the current state.</summary>
    public string WifiCardDescription
    {
        get
        {
            var where = SelectedLocation is null ? "this media" : SelectedLocation.Name;
            if (IsLoadingWifi)
            {
                return "Loading the Wi-Fi networks for " + where + "…";
            }

            if (WifiLoadError is not null)
            {
                return "The Wi-Fi networks could not be loaded. " + WifiLoadError;
            }

            if (HasWifiNetworks)
            {
                return SelectedLocation is null
                    ? "Saved on the USB media so devices can get online without Ethernet. Encrypted with the boot media certificate."
                    : $"Saved on the USB media so devices at {where} can get online without Ethernet. Encrypted with the boot media certificate.";
            }

            return SelectedLocation is null
                ? "No networks are saved for all locations. Choose a location, or add networks in the portal under Wi-Fi Networks. Devices need Ethernet, or a technician types the password on the device."
                : $"No networks are saved for {where}. Devices need Ethernet, or a technician types the password on the device. Add networks in the portal under Wi-Fi Networks.";
        }
    }

    /// <summary>Whether a location is currently selected, so the Clear button next to the picker can be disabled when there is nothing to clear.</summary>
    public bool HasSelectedLocation => SelectedLocation is not null;

    /// <summary>True while the confirmation that names the USB device is open; Erase and prepare starts the run.</summary>
    public bool IsConfirmingErase
    {
        get => _isConfirmingErase;
        private set
        {
            if (_isConfirmingErase == value)
            {
                return;
            }

            _isConfirmingErase = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EraseTitle));
            OnPropertyChanged(nameof(EraseMessage));
            OnPropertyChanged(nameof(EraseBootImage));
            OnPropertyChanged(nameof(EraseDriverSets));
            OnPropertyChanged(nameof(EraseLocation));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>Title of the erase confirmation, naming the USB device.</summary>
    public string EraseTitle => $"Erase {SelectedDisk?.Info.Caption}?";

    /// <summary>What Erase and prepare costs.</summary>
    public string EraseMessage => SelectedDisk is { } disk
        ? $"All data on this {FormatBytes(disk.Info.SizeBytes)} USB device is permanently erased."
        : string.Empty;

    /// <summary>The boot image written to the USB device after the erase.</summary>
    public string EraseBootImage => SelectedBootImage is { } image
        ? $"v{image.Dto.Version}, {DisplayArchitecture(image.Dto.Architecture)}, {DisplaySource(image.Dto.Base)}"
        : string.Empty;

    /// <summary>The driver sets written to the USB device after the erase.</summary>
    public string EraseDriverSets => DriverSets.Selected.Count is var count and > 0
        ? $"{count} ({DriverSetSelection.FormatSize(DriverSets.SelectedBytes)})"
        : "None";

    /// <summary>The location written to the USB device after the erase.</summary>
    public string EraseLocation => SelectedLocation?.Name ?? "None";

    /// <summary>
    /// True when the Windows ADK (WinPE add-on) needed to package an ISO is installed AND an
    /// <see cref="IsoGenerationService"/> was supplied. Gates the "Generate ISO File" target
    /// option (disabled, not hidden, so it's discoverable with a reason) the same way
    /// <c>ShellViewModel.AdkAvailable</c> gates Generate Boot Image (FR-050a).
    /// </summary>
    public bool IsIsoGenerationAvailable { get; }

    /// <summary>Selects the "prepare a USB device" target. Mutually exclusive with <see cref="PrepareAsIso"/>.</summary>
    public bool PrepareAsUsb
    {
        get => !_prepareAsIso;
        set
        {
            if (!value || !_prepareAsIso)
            {
                return;
            }

            _prepareAsIso = false;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PrepareAsIso));
            OnPropertyChanged(nameof(ShowWifiCard));
            OnPropertyChanged(nameof(ShowDriverSetsCard));
            OnPropertyChanged(nameof(CanPrepare));
            OnPropertyChanged(nameof(PrepareButtonLabel));
            RaiseFooterChanged();
            OnPropertyChanged(nameof(SuccessTitle));
            OnPropertyChanged(nameof(CancelledTitle));
            OnPropertyChanged(nameof(CancelledMessage));
        }
    }

    /// <summary>Selects the "generate a bootable ISO file" target (for Hyper-V VMs or physical media). Mutually exclusive with <see cref="PrepareAsUsb"/>.</summary>
    public bool PrepareAsIso
    {
        get => _prepareAsIso;
        set
        {
            if (!value || _prepareAsIso)
            {
                return;
            }

            _prepareAsIso = true;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PrepareAsUsb));
            OnPropertyChanged(nameof(ShowWifiCard));
            OnPropertyChanged(nameof(ShowDriverSetsCard));
            OnPropertyChanged(nameof(CanPrepare));
            OnPropertyChanged(nameof(PrepareButtonLabel));
            RaiseFooterChanged();
            OnPropertyChanged(nameof(SuccessTitle));
            OnPropertyChanged(nameof(CancelledTitle));
            OnPropertyChanged(nameof(CancelledMessage));
        }
    }

    /// <summary>Destination path for the generated ISO file, chosen via <see cref="BrowseIsoOutputCommand"/>.</summary>
    public string? IsoOutputPath
    {
        get => _isoOutputPath;
        set { _isoOutputPath = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanPrepare)); RaiseFooterChanged(); }
    }

    /// <summary>Footer action button label; changes with the selected target.</summary>
    public string PrepareButtonLabel => PrepareAsIso ? "Generate ISO File" : "Prepare USB Device";

    /// <summary>Footer caption up to the target's name.</summary>
    public string FooterLead => FooterText().Lead;

    /// <summary>The target's name in the footer caption, shown in bold; empty when the caption names none.</summary>
    public string FooterTarget => FooterText().Target;

    /// <summary>Footer caption after the target's name.</summary>
    public string FooterTail => FooterText().Tail;

    /// <summary>
    /// What Prepare does and to which target, or why it can't run yet. Split around the target's name so the
    /// footer can show it in bold, and the selected USB device never has to be checked further up the page.
    /// </summary>
    internal (string Lead, string Target, string Tail) FooterText()
    {
        if (_bootImagesLoaded && !HasBootImages)
        {
            return (BootImageListStatus(0), string.Empty, string.Empty);
        }

        if (PrepareAsIso)
        {
            return string.IsNullOrWhiteSpace(IsoOutputPath)
                ? ("Choose where to save the ISO file.", string.Empty, string.Empty)
                : ("Saves ", Path.GetFileName(IsoOutputPath), $" in {Path.GetDirectoryName(IsoOutputPath)}.");
        }

        if (SelectedDisk is { } disk)
        {
            var bootImage = SelectedBootImage is { } image ? $" and writes boot image v{image.Dto.Version} to it" : string.Empty;
            return disk.IsValid
                ? ("Erases ", disk.Info.Caption, $" ({FormatBytes(disk.Info.SizeBytes)}){bootImage}.")
                : (string.Empty, disk.Info.Caption, " can't be prepared.");
        }

        return Disks.FirstOrDefault(d => IsPrepared(d.Info, _preparedUsbDevices)) is { } prepared
            ? (string.Empty, prepared.Info.Caption, " is prepared. Insert the next USB device.")
            : ("Insert a USB device to prepare it.", string.Empty, string.Empty);
    }

    private void RaiseFooterChanged()
    {
        OnPropertyChanged(nameof(FooterLead));
        OnPropertyChanged(nameof(FooterTarget));
        OnPropertyChanged(nameof(FooterTail));
    }

    /// <summary>Success modal title; changes with the selected target.</summary>
    public string SuccessTitle => PrepareAsIso ? "ISO file generated" : "USB device prepared";

    /// <summary>Cancelled modal title, for the selected target.</summary>
    public string CancelledTitle => PrepareAsIso ? "ISO generation cancelled" : "Preparation cancelled";

    /// <summary>Cancelled modal message, for the selected target.</summary>
    public string CancelledMessage => PrepareAsIso
        ? "No ISO file was saved. Temporary files were cleaned up."
        : "Temporary files were cleaned up. If partitioning had started, prepare the USB device again before using it.";

    /// <summary>True while the destructive download/partition/deploy (or ISO generation) workflow is in flight.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanPrepare));
            OnPropertyChanged(nameof(IsFormEnabled));
            OnPropertyChanged(nameof(IsBootImageSelectionEnabled));
            OnPropertyChanged(nameof(IsDiskSelectionEnabled));
            // RelayCommand.CanExecuteChanged is wired to CommandManager.RequerySuggested, which
            // WPF only re-raises automatically on certain UI input events (click, keypress,
            // focus change), not when a bound property changes from a background/async
            // continuation. Without this, the Refresh/Prepare/Cancel buttons' enabled state can
            // visually lag behind their real CanExecute value until the user happens to
            // interact with the window.
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// False while a Prepare operation is in flight (<see cref="IsBusy"/>). Disables the
    /// destructive-confirmation checkbox (and, via the more specific properties below, the boot
    /// image/disk pickers) so nothing about the target selection can change mid-operation.
    /// Re-enabled the instant the workflow reaches ANY terminal outcome (success, failure, or
    /// cancellation), not gated on the result modal being dismissed.
    /// </summary>
    public bool IsFormEnabled => !IsBusy;

    /// <summary>True when the boot image picker should be enabled.</summary>
    public bool IsBootImageSelectionEnabled => HasBootImages && !IsBusy;

    /// <summary>True when the disk picker should be enabled.</summary>
    public bool IsDiskSelectionEnabled => HasDisks && !IsBusy;

    /// <summary>
    /// True only while the Refresh button's boot-image re-fetch is in flight. Deliberately
    /// separate from <see cref="IsBusy"/> (the destructive Prepare workflow's busy flag), so a
    /// quick boot-image refresh never shows/hides the Progress card and reflows the whole page.
    /// </summary>
    public bool IsRefreshingBootImages
    {
        get => _isRefreshingBootImages;
        private set { _isRefreshingBootImages = value; OnPropertyChanged(); CommandManager.InvalidateRequerySuggested(); }
    }

    /// <summary>True once the Prepare workflow has finished successfully.</summary>
    public bool IsComplete
    {
        get => _isComplete;
        private set { _isComplete = value; OnPropertyChanged(); OnPropertyChanged(nameof(ShowResultDialog)); }
    }

    /// <summary>Overall progress of the Prepare workflow, 0-100.</summary>
    public int ProgressPercent
    {
        get => _progressPercent;
        private set { _progressPercent = value; OnPropertyChanged(); }
    }

    /// <summary>The step in progress, shown in bold above the progress bar.</summary>
    public string ProgressMessage
    {
        get => _progressMessage;
        private set { _progressMessage = value; OnPropertyChanged(); }
    }

    /// <summary>The part of the step in progress, shown under it; null when there is none.</summary>
    public string? ProgressDetail
    {
        get => _progressDetail;
        private set { _progressDetail = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasProgressDetail)); }
    }

    /// <summary>True when <see cref="ProgressDetail"/> has a value.</summary>
    public bool HasProgressDetail => !string.IsNullOrEmpty(_progressDetail);

    /// <summary>How much of the step is done, for example "1.6 of 7.1 GB"; null for a step without a size.</summary>
    public string? ProgressAmount
    {
        get => _progressAmount;
        private set { _progressAmount = value; OnPropertyChanged(); }
    }

    /// <summary>The chosen driver sets and where each one is; empty without driver sets.</summary>
    public IReadOnlyList<DriverSetProgressRow> DriverSetRows
    {
        get => _driverSetRows;
        private set { _driverSetRows = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasDriverSetRows)); }
    }

    /// <summary>True when <see cref="DriverSetRows"/> has rows.</summary>
    public bool HasDriverSetRows => _driverSetRows.Count > 0;

    /// <summary>General status caption shown on the page outside of an active Prepare workflow.</summary>
    public string StatusMessage
    {
        get => _statusMessage;
        private set { _statusMessage = value; OnPropertyChanged(); }
    }

    /// <summary>
    /// Path to the generated ISO file, shown as its own compact, selectable/openable row in the
    /// result modal instead of being embedded in <see cref="StatusMessage"/>'s prose (Fluent
    /// dialog guidance: keep the content message simple; surface actionable details, like a file
    /// location, as their own row with a supporting action rather than a wall of text). Null for
    /// the USB target (there's no output file; the disk info fits in one short summary line).
    /// </summary>
    public string? ResultFilePath
    {
        get => _resultFilePath;
        private set
        {
            _resultFilePath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasResultFilePath));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>True when <see cref="ResultFilePath"/> has a value.</summary>
    public bool HasResultFilePath => ResultFilePath is not null;

    /// <summary>Icon for the output file row in the result dialog.</summary>
    public Wpf.Ui.Controls.SymbolRegular ResultFileSymbol { get; } = Wpf.Ui.Controls.SymbolRegular.Cd16;

    /// <summary>User-facing error message when the workflow fails; <c>null</c> otherwise.</summary>
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set { _errorMessage = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasError)); OnPropertyChanged(nameof(ShowResultDialog)); CommandManager.InvalidateRequerySuggested(); }
    }

    /// <summary>True once the workflow has ended in failure.</summary>
    public bool HasError => ErrorMessage is not null;

    /// <summary>Support reference code for the failure, shown on its own line; <c>null</c> for failures that have none.</summary>
    public string? ErrorReference
    {
        get => _errorReference;
        private set { _errorReference = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasErrorReference)); }
    }

    /// <summary>True when <see cref="ErrorReference"/> has a value.</summary>
    public bool HasErrorReference => ErrorReference is not null;

    /// <summary>Title, message and reference as one block, for pasting into a support ticket.</summary>
    public string ErrorDetails => OperationResultText.ErrorDetails(ErrorTitle, ErrorMessage, ErrorReference);

    /// <summary>
    /// Heading shown alongside <see cref="ErrorMessage"/>. Distinguishes a failure while merely
    /// listing boot images/disks ("Refresh failed") from a failure during the destructive
    /// download/partition/deploy workflow ("Preparation failed"), so a refresh error can never be
    /// mistaken for the USB device having been touched.
    /// </summary>
    public string ErrorTitle
    {
        get => _errorTitle;
        private set { _errorTitle = value; OnPropertyChanged(); }
    }

    /// <summary>True once the user has cancelled an in-progress Prepare workflow.</summary>
    public bool WasCancelled
    {
        get => _wasCancelled;
        private set { _wasCancelled = value; OnPropertyChanged(); OnPropertyChanged(nameof(ShowResultDialog)); }
    }

    /// <summary>
    /// True once the Prepare workflow has reached a terminal outcome (success, error, or
    /// cancellation) that hasn't yet been dismissed. Drives a modal overlay (instead of inline
    /// InfoBars competing for space with the still-visible form) so the result is impossible to
    /// miss and the next action (<see cref="DismissResultCommand"/>) is unambiguous.
    /// </summary>
    public bool ShowResultDialog => IsComplete || HasError || WasCancelled;

    /// <summary>Reason the selected disk is not eligible, or null when it is valid.</summary>
    public string? ValidationMessage => SelectedDisk is { IsValid: false } d ? d.InvalidReason : null;

    /// <summary>True when <see cref="ValidationMessage"/> has a value.</summary>
    public bool HasValidationMessage => ValidationMessage is not null;

    /// <summary>Caution for an eligible disk that is smaller than recommended; preparation can still continue.</summary>
    public string? DiskWarning => SelectedDisk is { IsValid: true } d ? d.Warning : null;

    /// <summary>True when <see cref="DiskWarning"/> has a value.</summary>
    public bool HasDiskWarning => DiskWarning is not null;

    /// <summary>True when the current configuration is valid enough to start the Prepare workflow.</summary>
    public bool CanPrepare =>
        !IsBusy
        && SelectedBootImage is not null
        && (PrepareAsIso
            ? !string.IsNullOrWhiteSpace(IsoOutputPath)
            : SelectedDisk is { IsValid: true } && !DriverSets.DoesNotFit && !DriverSets.IsLoading);

    /// <summary>Driver sets that can be copied to the USB drive.</summary>
    public DriverSetSelection DriverSets { get; } = new();

    /// <summary>The Driver sets card applies to USB drives only, once a boot image is chosen.</summary>
    public bool ShowDriverSetsCard => SelectedBootImage is not null && !PrepareAsIso;

    /// <summary>The does-not-fit error with its support reference, or null when the selection fits.</summary>
    public string? DriverSetsDoNotFitMessage => DriverSets.DoesNotFit
        ? $"{DriverSetSelection.DoesNotFitMessage} Reference: {SupportReferenceCode.ForMediaBuilder("PREPUSB", "DRV")}"
        : null;

    /// <summary>Re-fetches the published boot image list.</summary>
    public ICommand RefreshCommand { get; }
    /// <summary>Generates the ISO, or for a USB device opens the confirmation that names it.</summary>
    public ICommand PrepareCommand { get; }
    /// <summary>Erases the confirmed USB device and prepares it.</summary>
    public ICommand EraseAndPrepareCommand { get; }
    /// <summary>Closes the erase confirmation without touching the USB device.</summary>
    public ICommand CancelEraseCommand { get; }
    /// <summary>Cancels an in-progress Prepare workflow.</summary>
    public ICommand CancelCommand { get; }
    /// <summary>Navigates back without starting a workflow.</summary>
    public ICommand BackCommand { get; }
    /// <summary>Dismisses the result modal.</summary>
    public ICommand DismissResultCommand { get; }
    /// <summary>Browses for the ISO output file path.</summary>
    public ICommand BrowseIsoOutputCommand { get; }
    /// <summary>Opens File Explorer with the generated ISO (or prepared disk) pre-selected.</summary>
    public ICommand OpenResultFolderCommand { get; }
    /// <summary>Copies the generated ISO's full path to the clipboard.</summary>
    public ICommand CopyResultPathCommand { get; }
    /// <summary>Copies the failure title, message and reference to the clipboard.</summary>
    public ICommand CopyErrorDetailsCommand { get; }
    /// <summary>Clears the selected site label.</summary>
    public ICommand ClearLocationCommand { get; }

    // ── Refresh ───────────────────────────────────────────────────────────────

    private async Task RefreshBootImagesAsync()
    {
        IsRefreshingBootImages = true;
        IsComplete = false;
        ErrorMessage = null;
        ErrorReference = null;

        try
        {
            await LoadBootImagesAsync();
            await LoadLocationsAsync();
        }
        catch (Exception ex)
        {
            ErrorTitle = OperatorApiErrorDescription.IsAccessDenied(ex) ? "Access denied" : "Refresh failed";
            ErrorMessage = OperatorApiErrorDescription.Describe(ex);
        }
        finally
        {
            IsRefreshingBootImages = false;
        }
    }

    private void LoadDisks()
    {
        var previousKeys = Disks.Select(d => DiskKey(d.Info)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var current = SelectedDisk;
        _choosingDisk = true;
        try
        {
            Disks.Clear();
            foreach (var disk in ScanDisks(_validator))
            {
                Disks.Add(disk);
            }

            SelectedDisk = ChooseDisk(Disks, current, _diskPickedByUser, previousKeys, _preparedUsbDevices, _preferredDisk);
        }
        finally
        {
            _choosingDisk = false;
        }

        _diskPickedByUser = SelectedDisk is not null && _diskPickedByUser && SameDisk(current?.Info, SelectedDisk.Info);
        _preferredDisk = null;
        OnPropertyChanged(nameof(HasDisks));
        OnPropertyChanged(nameof(IsDiskSelectionEnabled));
        RaiseFooterChanged();
    }

    /// <summary>
    /// The USB disks to offer, each validated (FR-054). Internal, fixed and virtual (for example Hyper-V SCSI)
    /// disks are left out entirely rather than greyed out; validation still catches a USB removable disk
    /// that is also the host's system disk (booting from a USB stick).
    /// </summary>
    internal static IReadOnlyList<DiskChoice> ScanDisks(UsbSafetyValidationService validator) =>
    [
        .. validator.EnumerateDisks()
            .Where(disk => disk.BusType.Equals("USB", StringComparison.OrdinalIgnoreCase) && disk.IsRemovable)
            .Select(disk =>
            {
                var result = validator.Validate(disk);
                var label = string.Create(CultureInfo.InvariantCulture,
                    $"Disk {disk.DiskNumber}: {disk.Caption} ({FormatBytes(disk.SizeBytes)}, {disk.BusType})");
                return new DiskChoice(disk.DiskNumber, label, disk, result.Valid, result.FailureReason, result.Warning);
            }),
    ];

    /// <summary>
    /// The disk to select after a scan: the one asked for, else the current one if it's still there (unless
    /// it has just been prepared and wasn't picked by hand), else a newly inserted one, else any usable one.
    /// A disk prepared this session is never selected for you, so the next USB device is picked up even
    /// while the prepared one is still plugged in.
    /// </summary>
    internal static DiskChoice? ChooseDisk(
        IReadOnlyList<DiskChoice> disks,
        DiskChoice? current,
        bool currentPickedByUser,
        IReadOnlySet<string> previousKeys,
        ISet<string> prepared,
        UsbSafetyValidationService.DiskInfo? preferred)
    {
        bool Usable(DiskChoice disk) => disk.IsValid && !IsPrepared(disk.Info, prepared);

        if (preferred is not null && disks.FirstOrDefault(d => SameDisk(d.Info, preferred)) is { } asked)
        {
            return asked;
        }

        if (current is not null && disks.FirstOrDefault(d => SameDisk(d.Info, current.Info)) is { } kept
            && (Usable(kept) || (currentPickedByUser && kept.IsValid)))
        {
            return kept;
        }

        return disks.FirstOrDefault(d => Usable(d) && !previousKeys.Contains(DiskKey(d.Info)))
            ?? disks.FirstOrDefault(Usable);
    }

    /// <summary>True when the disk was prepared this session, recognised by its hardware ID.</summary>
    internal static bool IsPrepared(UsbSafetyValidationService.DiskInfo disk, ISet<string> prepared) =>
        disk.HardwareId is { } id && prepared.Contains(id);

    /// <summary>True when both describe the same device: by hardware ID when known, else by disk number.</summary>
    internal static bool SameDisk(UsbSafetyValidationService.DiskInfo? a, UsbSafetyValidationService.DiskInfo? b) =>
        a is not null && b is not null && (a.HardwareId is not null && b.HardwareId is not null
            ? string.Equals(a.HardwareId, b.HardwareId, StringComparison.OrdinalIgnoreCase)
            : a.DiskNumber == b.DiskNumber);

    private static string DiskKey(UsbSafetyValidationService.DiskInfo disk) =>
        disk.HardwareId ?? string.Create(CultureInfo.InvariantCulture, $"#{disk.DiskNumber}");

    private async Task LoadBootImagesAsync()
    {
        var token = await _authService.GetAccessTokenAsync();
        if (token is null)
        {
            StatusMessage = "Sign in to load published boot images from the portal.";
            return;
        }

        _operatorApi.SetAccessToken(token);
        var images = await _operatorApi.GetBootImagesAsync();

        BootImages.Clear();
        foreach (var image in VisibleBootImages(images, _authService.CanSeePreProductionBootImages)
            .OrderByDescending(i => i.Version, Comparer<string>.Create(CompareVersions)))
        {
            var stage = image.IsLatestPublished ? " (latest)" : image.IsProduction ? string.Empty : " (pre-production)";
            var label = string.Create(CultureInfo.InvariantCulture,
                $"v{image.Version}, {DisplayArchitecture(image.Architecture)}, {DisplaySource(image.Base)} ({FormatBytes(image.SizeBytes)}){stage}");
            BootImages.Add(new BootImageChoice(image.BootImageId, label, image));
        }

        // FR-053: pre-select the latest published boot image. Latest is per architecture, so
        // prefer x64 (the default media type) when both architectures have one.
        SelectedBootImage = BootImages.FirstOrDefault(b => b.Dto.IsLatestPublished && b.Dto.Architecture == MachineArchitecture.X64)
                            ?? BootImages.FirstOrDefault(b => b.Dto.IsLatestPublished)
                            ?? BootImages.FirstOrDefault();
        OnPropertyChanged(nameof(HasBootImages));
        OnPropertyChanged(nameof(IsBootImageSelectionEnabled));
        StatusMessage = BootImageListStatus(BootImages.Count);
        _bootImagesLoaded = true;
        RaiseFooterChanged();
    }

    /// <summary>Status once the boot image list has loaded with <paramref name="visibleCount"/> entries; the footer shows it when there are none.</summary>
    internal static string BootImageListStatus(int visibleCount) => visibleCount > 0
        ? "Select a boot image and a USB device to begin."
        : "No production boot images are available yet. An Operator or Administrator user must promote one in the portal.";

    /// <summary>
    /// Pre-production images are only offered to Operator and Administrator users, who test them
    /// before promoting. The Operator API cannot tell the roles apart (all use MediaBuilderAccess),
    /// so this is a workflow filter rather than an access control.
    /// </summary>
    public static IEnumerable<BootImageDto> VisibleBootImages(IEnumerable<BootImageDto> images, bool canSeePreProduction) =>
        images.Where(i => i.IsActive && (i.IsProduction || canSeePreProduction));

    /// <summary>
    /// Loads the admin-managed location catalog (Location Labels feature) so the technician can
    /// optionally tag this USB boot media with a site label. Best-effort: an empty catalog (or a
    /// failed fetch) just leaves <see cref="SelectedLocation"/> unset; location is never required
    /// to prepare a device.
    /// </summary>
    private async Task LoadLocationsAsync()
    {
        try
        {
            var token = await _authService.GetAccessTokenAsync();
            if (token is null)
            {
                return;
            }

            _operatorApi.SetAccessToken(token);
            var locations = await _operatorApi.GetLocationsAsync();

            var previouslySelectedId = SelectedLocation?.Id;
            Locations.Clear();
            foreach (var location in locations.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase))
            {
                Locations.Add(new LocationChoice(location.LocationId, location.Name, location));
            }

            SelectedLocation = previouslySelectedId is Guid id
                ? Locations.FirstOrDefault(l => l.Id == id)
                : null;
        }
        catch
        {
            // Best-effort: location tagging is optional, so a failed fetch here should never
            // block the rest of the Prepare workflow.
        }
    }

    // ── Prepare (destructive) ──────────────────────────────────────────────────

    // An ISO erases nothing, so only a USB device asks first (FR-055).
    private Task StartAsync()
    {
        if (PrepareAsIso)
        {
            return GenerateIsoAsync();
        }

        IsConfirmingErase = true;
        return Task.CompletedTask;
    }

    private Task EraseAndPrepareAsync()
    {
        IsConfirmingErase = false;
        return PrepareAsync();
    }

    private async Task PrepareAsync()
    {
        if (SelectedBootImage is null)
        {
            return;
        }

        if (PrepareAsIso)
        {
            await GenerateIsoAsync();
            return;
        }

        if (SelectedDisk is null)
        {
            return;
        }

        IsBusy = true;
        IsComplete = false;
        WasCancelled = false;
        ErrorMessage = null;
        SetProgress("Checking USB device", SelectedDisk.Info.Caption, 0);

        // The chosen sets keep the order they are listed in while they download and copy.
        var chosenSets = DriverSets.Selected;
        _driverProgress = chosenSets.Count > 0 ? new DriverSetProgress(chosenSets) : null;
        DriverSetRows = _driverProgress?.Rows ?? [];

        // The downloads share the bar before the elevated part in proportion to their size.
        var bootImageBytes = SelectedBootImage.Dto.SizeBytes;
        var driverBytes = DriverSets.SelectedBytes;
        var bootImageEnd = driverBytes > 0
            ? DownloadsStart + (int)((WorkerStart - DownloadsStart) * (bootImageBytes / (double)(bootImageBytes + driverBytes)))
            : WorkerStart;

        var wimPath = Path.Combine(Path.GetTempPath(), $"ci-boot-{Guid.NewGuid():N}.wim");
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            // Re-validate defensively right before the destructive operation (FR-054).
            _currentStage = "DVI";
            var validation = _validator.Validate(SelectedDisk.Info);
            if (!validation.Valid)
            {
                throw new InvalidOperationException(validation.FailureReason ?? "Selected disk is not eligible.");
            }

            var token = await _authService.GetAccessTokenAsync()
                ?? throw new InvalidOperationException("Sign in to the Operator API before preparing USB media.");
            _operatorApi.SetAccessToken(token);

            DiskSpaceGuard.EnsureFreeSpace(wimPath, SelectedBootImage.Dto.SizeBytes, "download the boot image");

            _currentStage = "BID";
            await GetBootImageAsync(SelectedBootImage, wimPath, DownloadsStart, bootImageEnd, ct);

            // Resolved and encrypted here, before elevation: the elevated worker has no Operator
            // API client, and the IPC file must never hold a plain-text password.
            string? wifiEnvelope = null;
            if (IsWifiImageSelected)
            {
                _currentStage = "WFI";
                var networks = WifiNetworks.Count == 1 ? "1 network" : $"{WifiNetworks.Count} networks";
                SetProgress("Encrypting Wi-Fi networks", SelectedLocation is { } location ? $"{networks} for {location.Name}" : networks, bootImageEnd);
                wifiEnvelope = await BuildWifiEnvelopeAsync(SelectedLocation?.Id, ct);
            }

            // Driver files are downloaded and verified here: the elevated worker has no network
            // access, and a failed download must stop before the drive is erased.
            var (driverFiles, driverSets) = await DownloadDriverSetsAsync(chosenSets, bootImageEnd, WorkerStart, ct);

            _currentStage = "PRT";

            // Partitioning (diskpart.exe) and boot-partition activation (bootsect.exe) both
            // require Administrator privileges. PrepareElevatedAsync transparently relaunches
            // this executable elevated (one UAC prompt) for just that work when the current
            // process isn't already Administrator. Mirrors
            // BootImageGenerationService.GenerateElevatedAsync for DISM image mounting. The
            // boot image has already been downloaded to wimPath above (in this, non-elevated,
            // process) so no Operator API/network calls are needed from the elevated worker.
            // Partitioning, deployment, and the manifest write all happen as one atomic
            // elevated step (see UsbPreparationService.PrepareAsync), so any failure here is
            // attributed to the "PRT" stage rather than distinguishing partition vs. deploy.
            var toolVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString()
                ?? "unknown";
            var preparationParams = new UsbPreparationService.PreparationParams(
                SelectedDisk.DiskNumber,
                SelectedDisk.Info.SizeBytes,
                wimPath,
                SelectedBootImage.Dto.Version,
                SelectedDisk.DiskNumber.ToString(CultureInfo.InvariantCulture),
                SelectedDisk.Info.BusType,
                validation.Valid,
                toolVersion,
                SelectedDisk.Info.Caption,
                SelectedLocation?.Id,
                SelectedLocation?.Name,
                SelectedBootImage.Dto.Architecture,
                SelectedBootImage.Dto.BootImageId,
                !SelectedBootImage.Dto.IsProduction,
                SelectedBootImage.Dto.Base,
                wifiEnvelope,
                driverFiles,
                driverSets);
            await _preparation.PrepareElevatedAsync(preparationParams, ct);

            SetProgress("USB device prepared", null, 100);
            StatusMessage = string.Create(CultureInfo.InvariantCulture,
                $"Boot image v{SelectedBootImage.Dto.Version} was written to disk {SelectedDisk.DiskNumber} ({SelectedDisk.Info.Caption}, {FormatBytes(SelectedDisk.Info.SizeBytes)}). Boot the target machine from it to start imaging.");
            if (SelectedDisk.Info.HardwareId is { } preparedId)
            {
                _preparedUsbDevices.Add(preparedId);
            }

            _diskPickedByUser = false;
            IsComplete = true;
        }
        catch (OperationCanceledException)
        {
            WasCancelled = true;
            StatusMessage = "Preparation cancelled.";
            SetProgress("Preparation cancelled", "Cleaning up temporary files", ProgressPercent);
        }
        catch (Exception ex)
        {
            // T160/FR-058: every failure surfaces a support reference code; reuse one a service already embedded.
            ShowFailure("Preparation failed", ex.Message, () => SupportReferenceCode.ForMediaBuilder("PREPUSB", _currentStage).ToString());
        }
        finally
        {
            try { if (File.Exists(wimPath)) { File.Delete(wimPath); } } catch { /* best-effort cleanup */ }
            _cts.Dispose();
            _cts = null;
            IsBusy = false;
        }
    }

    // ── Generate ISO (non-destructive) ─────────────────────────────────────────

    /// <summary>
    /// Downloads (or reuses a cached copy of) the selected boot image and packages it into a
    /// bootable ISO file at <see cref="IsoOutputPath"/>, an alternative to
    /// <see cref="PrepareAsync"/>'s USB partitioning path for booting a Hyper-V VM (or burning
    /// physical media) without needing a physical USB device at all. Never touches a disk, so
    /// there is no destructive-confirmation gate for this path.
    /// </summary>
    private async Task GenerateIsoAsync()
    {
        if (SelectedBootImage is null || string.IsNullOrWhiteSpace(IsoOutputPath) || _isoGeneration is null)
        {
            return;
        }

        IsBusy = true;
        IsComplete = false;
        WasCancelled = false;
        ErrorMessage = null;
        SetProgress("Getting boot image", null, 0);
        _driverProgress = null;
        DriverSetRows = [];

        var wimPath = Path.Combine(Path.GetTempPath(), $"ci-boot-{Guid.NewGuid():N}.wim");
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            _currentStage = "BID";
            var token = await _authService.GetAccessTokenAsync()
                ?? throw new InvalidOperationException("Sign in to the Operator API before generating an ISO.");
            _operatorApi.SetAccessToken(token);

            DiskSpaceGuard.EnsureFreeSpace(wimPath, SelectedBootImage.Dto.SizeBytes, "download the boot image");
            await GetBootImageAsync(SelectedBootImage, wimPath, DownloadsStart, IsoStart, ct);

            _currentStage = "ISO";
            ct.ThrowIfCancellationRequested();
            const string isoStep = "Building bootable ISO";
            SetProgress(isoStep, null, IsoStart);

            // ISO packaging (copype.cmd/MakeWinPEMedia.cmd) reports its own 0-100, placed after the download.
            void OnIsoProgress(string detail, int percent) =>
                SetProgress(isoStep, detail, IsoStart + (100 - IsoStart) * percent / 100);
            await _isoGeneration.GenerateElevatedAsync(wimPath, IsoOutputPath, SelectedBootImage.Dto.Architecture, OnIsoProgress, BuildIsoManifestJson(), ct);

            var isoSizeBytes = new FileInfo(IsoOutputPath).Length;
            StatusMessage = string.Create(CultureInfo.InvariantCulture,
                $"Boot image v{SelectedBootImage.Dto.Version}, {DisplayArchitecture(SelectedBootImage.Dto.Architecture)}, {FormatBytes(isoSizeBytes)}");
            ResultFilePath = IsoOutputPath;
            IsComplete = true;
        }
        catch (OperationCanceledException)
        {
            WasCancelled = true;
            StatusMessage = "ISO generation cancelled.";
            SetProgress("ISO generation cancelled", "Cleaning up temporary files", ProgressPercent);
        }
        catch (Exception ex)
        {
            ShowFailure("ISO generation failed", ex.Message, () => SupportReferenceCode.ForMediaBuilder("GENISO", _currentStage).ToString());
        }
        finally
        {
            try { if (File.Exists(wimPath)) { File.Delete(wimPath); } } catch { /* best-effort cleanup */ }
            _cts.Dispose();
            _cts = null;
            IsBusy = false;
        }
    }

    /// <summary>
    /// The manifest an ISO carries when a location is chosen, so devices booted from it register at
    /// that location just like a USB device would. Null when there is no location to carry.
    /// </summary>
    internal string? BuildIsoManifestJson()
    {
        if (SelectedLocation is null || SelectedBootImage is null)
        {
            return null;
        }

        var manifest = new UsbPreparationManifest
        {
            ManifestVersion = UsbPreparationManifest.ManifestSchemaVersion,
            PreparedAt = DateTimeOffset.UtcNow,
            ToolVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown",
            BootImageVersion = SelectedBootImage.Dto.Version,
            BootImageId = SelectedBootImage.Dto.BootImageId,
            SelectedDiskId = "iso",
            Architecture = SelectedBootImage.Dto.Architecture,
            BootImageBase = SelectedBootImage.Dto.Base,
            LocationId = SelectedLocation.Id,
            LocationName = SelectedLocation.Name,
        };
        return System.Text.Json.JsonSerializer.Serialize(manifest, IsoManifestJsonOptions);
    }

    private static readonly System.Text.Json.JsonSerializerOptions IsoManifestJsonOptions = new() { WriteIndented = true };

    /// <summary>Prompts for the ISO output file path via the standard Windows Save dialog.</summary>
    private void BrowseIsoOutput()
    {
        var defaultName = GetDefaultIsoFileName();

        // Defaults to the same folder as the currently-configured output path (initially the
        // "Cloud Imaging Media Builder\ISO Files" folder under Documents; see
        // GetDefaultIsoOutputFolder), so re-opening Browse after a prior choice starts from
        // wherever the technician last saved an ISO rather than jumping back to Documents.
        var initialDirectory = !string.IsNullOrWhiteSpace(IsoOutputPath)
            ? Path.GetDirectoryName(IsoOutputPath)
            : null;
        if (string.IsNullOrWhiteSpace(initialDirectory))
        {
            initialDirectory = GetDefaultIsoOutputFolder();
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save ISO file as",
            Filter = "ISO image (*.iso)|*.iso",
            DefaultExt = ".iso",
            FileName = defaultName,
            InitialDirectory = initialDirectory,
            AddExtension = true,
        };
        if (dialog.ShowDialog() == true)
        {
            IsoOutputPath = dialog.FileName;
            _isoOutputPathCustomized = true;
        }
    }

    /// <summary>
    /// The default/suggested ISO filename for the currently selected boot image, e.g.
    /// "cloud-imaging-boot-arm64-v{version}.iso", otherwise the generic "cloud-imaging-boot.iso".
    /// Shared by the auto-updated <see cref="IsoOutputPath"/> default and the Browse dialog.
    /// </summary>
    private string GetDefaultIsoFileName() =>
        SelectedBootImage is not null
            ? $"cloud-imaging-boot-{MachineArchitecturePlatform.Slug(SelectedBootImage.Dto.Architecture)}-v{SelectedBootImage.Dto.Version}.iso"
            : "cloud-imaging-boot.iso";

    /// <summary>Operator-facing architecture label, matching the Portal's Boot Images badge.</summary>
    internal static string DisplayArchitecture(MachineArchitecture architecture) =>
        architecture == MachineArchitecture.Arm64 ? "ARM64" : "x64";

    /// <summary>Operator-facing source label, matching the Portal's Boot Images Source column.</summary>
    internal static string DisplaySource(BootImageBase imageBase) =>
        imageBase == BootImageBase.WindowsRE ? "WinRE" : "WinPE";

    /// <summary>
    /// Rejects a WIM whose own metadata contradicts the catalog's architecture label. Skipped when
    /// the WIM carries no readable architecture (the catalog label is then all there is).
    /// </summary>
    public static async Task EnsureWimMatchesCatalogArchitectureAsync(string wimPath, BootImageDto image, CancellationToken ct)
    {
        var raw = await WimMetadataReader.ReadProcessorArchitectureAsync(wimPath, ct);
        if (raw is null)
        {
            return;
        }

        if (WimMetadataReader.ToMachineArchitecture(raw.Value) != image.Architecture)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"Boot image v{image.Version} is labeled {DisplayArchitecture(image.Architecture)} in the portal, but the image itself targets {WimMetadataReader.DescribeProcessorArchitecture(raw.Value)}. Nothing was written. Delete it in the portal and upload it again."));
        }
    }

    /// <summary>
    /// Default ISO output location: a "Cloud Imaging Media Builder\ISO Files" subfolder under
    /// the current user's Documents folder, the same base folder (and fallback chain) as
    /// <c>GenerateBootImageViewModel.GetDefaultOutputFolder</c> uses for generated boot images,
    /// just under a distinct "ISO Files" subfolder rather than "Boot Images". Writable without
    /// elevation.
    /// </summary>
    private static string GetDefaultIsoOutputFolder()
    {
        var basePath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrEmpty(basePath))
        {
            basePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (string.IsNullOrEmpty(basePath))
        {
            basePath = Path.GetTempPath();
        }

        return Path.Combine(basePath, "Cloud Imaging Media Builder", "ISO Files");
    }

    private void Cancel()
    {
        if (_cts is null)
        {
            return;
        }

        SetProgress("Cancelling", "Waiting for cleanup to finish", ProgressPercent);
        _cts.Cancel();
    }

    /// <summary>
    /// Dismisses the success/error/cancelled result modal and resets the workflow so the next
    /// USB device can be prepared immediately, without leaving the app or re-navigating.
    /// Re-scans the disk list (the just-prepared device may have been removed and a new one
    /// inserted while the modal was open); a device prepared this session is not selected again,
    /// and every run still asks for its own erase confirmation. The boot image selection is left
    /// as-is since it's almost always the same for consecutive devices.
    /// </summary>
    private void CloseResultDialog()
    {
        IsComplete = false;
        ErrorMessage = null;
        ErrorReference = null;
        WasCancelled = false;
        SetProgress(string.Empty, null, 0);
        _driverProgress = null;
        DriverSetRows = [];
        ResultFilePath = null;
        StatusMessage = PrepareAsIso
            ? "Select an output path to generate another ISO."
            : "Select a USB device to begin.";

        try { LoadDisks(); } catch { /* best-effort; manual Refresh remains available */ }
    }

    /// <summary>
    /// Opens File Explorer with the generated ISO pre-selected (FR-057-adjacent UX: the Fluent
    /// dialog guidance favors an actionable button over asking the technician to manually copy
    /// a path and navigate there themselves). Best-effort: the path remains visible/selectable
    /// in the modal regardless, so a failure here is never fatal to the workflow.
    /// </summary>
    private void OpenResultFolder()
    {
        if (ResultFilePath is null)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{ResultFilePath}\"")
            {
                UseShellExecute = true,
            });
        }
        catch { /* best-effort */ }
    }

    private void ShowFailure(string title, string message, Func<string> createReference)
    {
        var (reason, reference) = OperationResultText.SplitSupportReference(message, createReference);
        ErrorTitle = title;
        ErrorReference = reference;
        ErrorMessage = reason;
    }

    // ── Progress plumbing ──────────────────────────────────────────────────────

    private void OnDownloadProgress(object? sender, (long Downloaded, long Total) e)
    {
        if (e.Total <= 0)
        {
            return;
        }

        var (start, end) = _bootImageBand;
        ProgressPercent = start + (int)((end - start) * (e.Downloaded / (double)e.Total));
        ProgressAmount = DriverSetSelection.FormatAmount(e.Downloaded, e.Total);
    }

    private void OnPreparationProgress(object? sender, UsbPreparationProgress e) => OnUi(() =>
    {
        // The elevated part reports its own 0-100 and fills the bar from WorkerStart.
        var percent = WorkerStart + (100 - WorkerStart) * e.Percent / 100;
        if (e.DriverBytesCopied is { } copied && _driverProgress is { } drivers)
        {
            drivers.ShowCopy(copied);
            SetProgress(e.Step, drivers.Detail, percent, drivers.Amount);
        }
        else
        {
            SetProgress(e.Step, e.Detail, percent);
        }
    });

    /// <summary>
    /// Puts the boot image at <paramref name="wimPath"/>, from the local cache or downloaded, moving
    /// the bar from <paramref name="start"/> to <paramref name="end"/>.
    /// </summary>
    private async Task GetBootImageAsync(BootImageChoice image, string wimPath, int start, int end, CancellationToken ct)
    {
        const string step = "Getting boot image";
        var version = $"v{image.Dto.Version}";
        SetProgress(step, "Checking the local cache", start);
        var cachedWimPath = await _cache.TryGetCachedWimAsync(image.Dto.Sha256Hash, ct);
        if (cachedWimPath is not null)
        {
            SetProgress(step, $"Copying {version} from the local cache", start);
            File.Copy(cachedWimPath, wimPath, overwrite: true);
        }
        else
        {
            SetProgress(step, "Requesting a download link", start);
            var sas = await _operatorApi.GetBootImageSasAsync(image.Id, ct);

            _bootImageBand = (start, end);
            SetProgress(step, $"Downloading {version}", start);
            await _downloader.DownloadAsync(sas.SasTokenUrl, sas.Sha256Hash, wimPath, ct);

            SetProgress(step, $"Saving {version} in the local cache", end);
            await _cache.SaveAsync(wimPath, image.Id, image.Dto.Version, sas.Sha256Hash, image.Dto.Architecture, image.Dto.Base, ct);
        }

        // Must run before partitioning so a mislabeled image never erases the USB device.
        SetProgress(step, $"Checking {version} is an {DisplayArchitecture(image.Dto.Architecture)} image", end);
        await EnsureWimMatchesCatalogArchitectureAsync(wimPath, image.Dto, ct);
    }

    /// <summary>
    /// Handles a debounced USB plug/unplug notification from <see cref="UsbDeviceChangeWatcher"/>
    /// (T071, FR-054). Fires on a background thread, so refresh work is marshaled onto the UI
    /// thread. Never runs while a destructive Prepare operation is in progress, because re-enumerating
    /// disks mid-operation could otherwise change <see cref="SelectedDisk"/> out from under it.
    /// The manual Refresh button remains available as a fallback regardless of this.
    /// </summary>
    private void OnDeviceChanged(object? sender, EventArgs e) => OnUi(() =>
    {
        if (IsBusy)
        {
            return;
        }

        try { LoadDisks(); } catch { /* best-effort; manual Refresh remains available */ }
    });

    /// <summary>Marshals an action onto the UI thread (WMI events arrive on a worker thread).</summary>
    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.Invoke(action);
        }
    }

    private void SetProgress(string step, string? detail, int percent, string? amount = null)
    {
        ProgressMessage = step;
        ProgressDetail = detail;
        ProgressAmount = amount;
        ProgressPercent = percent;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{size:0.0} {units[unit]}");
    }

    /// <summary>
    /// Compares boot image versions ("YYYY.MM.DD.N", see versionSuggestion.ts) segment-by-segment
    /// as integers, so e.g. "2026.08.10.1" correctly sorts after "2026.08.9.1"; plain ordinal
    /// string comparison would rank them the other way round. Falls back to ordinal comparison
    /// if either version doesn't parse cleanly as dotted integers.
    /// </summary>
    private static int CompareVersions(string a, string b)
    {
        var partsA = a.Split('.');
        var partsB = b.Split('.');
        var length = Math.Max(partsA.Length, partsB.Length);
        for (var i = 0; i < length; i++)
        {
            if (i >= partsA.Length || i >= partsB.Length ||
                !int.TryParse(partsA[i], out var numA) || !int.TryParse(partsB[i], out var numB))
            {
                return string.CompareOrdinal(a, b);
            }
            if (numA != numB)
            {
                return numA.CompareTo(numB);
            }
        }
        return 0;
    }

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Disposes the in-flight cancellation token source, if any, and stops listening to the services this view model shares with the rest of the app.</summary>
    public void Dispose()
    {
        _cts?.Dispose();
        _downloader.ProgressChanged -= OnDownloadProgress;
        _preparation.ProgressChanged -= OnPreparationProgress;
        if (_deviceWatcher is not null)
        {
            _deviceWatcher.DeviceChanged -= OnDeviceChanged;
        }
    }

    /// <summary>A selectable disk plus its pre-computed eligibility (FR-054).</summary>
    public sealed record DiskChoice(
        uint DiskNumber,
        string Label,
        UsbSafetyValidationService.DiskInfo Info,
        bool IsValid,
        string? InvalidReason,
        string? Warning = null);

    /// <summary>A selectable published boot image.</summary>
    public sealed record BootImageChoice(Guid Id, string Label, BootImageDto Dto);

    /// <summary>A selectable entry from the admin-managed location catalog (Location Labels feature).</summary>
    public sealed record LocationChoice(Guid Id, string Name, LocationDto Dto);

    /// <summary>A Wi-Fi network as the card lists it: its name only, never the password.</summary>
    public sealed record WifiNetworkRow(string Ssid);

    /// <summary>
    /// Loads the driver sets for the selected boot image's architecture. A later selection
    /// supersedes an earlier one still in flight. Nothing is selected by default.
    /// </summary>
    private async Task RefreshDriverSetsAsync()
    {
        OnPropertyChanged(nameof(ShowDriverSetsCard));
        var version = ++_driverLoadVersion;
        if (SelectedBootImage is not { } image)
        {
            DriverSets.Clear();
            return;
        }

        var architecture = image.Dto.Architecture;

        // The previous image's sets and selection never carry over to another architecture.
        DriverSets.Load(architecture, []);
        DriverSets.IsLoading = true;
        DriverSets.LoadError = null;
        try
        {
            var token = await _authService.GetAccessTokenAsync();
            if (token is null)
            {
                return;
            }

            _operatorApi.SetAccessToken(token);
            var sets = await _operatorApi.GetDriverSetsAsync(architecture);
            if (version == _driverLoadVersion)
            {
                DriverSets.Load(architecture, sets);
            }
        }
        catch (Exception ex)
        {
            if (version == _driverLoadVersion)
            {
                DriverSets.Load(architecture, []);
                DriverSets.LoadError = OperatorApiErrorDescription.Describe(ex);
            }
        }
        finally
        {
            if (version == _driverLoadVersion)
            {
                DriverSets.IsLoading = false;
            }
        }
    }

    private async Task<(IReadOnlyList<PreloadDriverFile> Files, IReadOnlyList<UsbPreparationDriverSet> Sets)> DownloadDriverSetsAsync(IReadOnlyList<MediaBuilderDriverSet> chosen, int start, int end, CancellationToken ct)
    {
        if (_driverProgress is not { } progress)
        {
            return ([], []);
        }

        _currentStage = "DRV";
        const string step = "Downloading driver sets";
        SetProgress(step, "Requesting download links", start);
        var refs = chosen.Select(s => new MediaBuilderDriverSetRef { ModelId = s.ModelId, Release = s.Release }).ToList();
        var links = await _operatorApi.GetDriverSetLinksAsync(refs, ct);

        // The sets may have changed since the list was loaded, so the files actually linked are checked against the drive.
        if (DriverSets.CacheBytes is { } cacheBytes && links.Files.Sum(f => f.SizeBytes) > cacheBytes)
        {
            throw new InvalidOperationException(DriverSetSelection.DoesNotFitMessage);
        }

        void Show(DriverDownloadProgress downloaded) => OnUi(() =>
        {
            progress.ShowDownload(downloaded.Bytes);
            var share = downloaded.TotalBytes > 0 ? downloaded.Bytes / (double)downloaded.TotalBytes : 1;
            SetProgress(step, progress.Detail, start + (int)((end - start) * share), progress.Amount);
        });
        var files = await _driverDownloads.DownloadAsync(progress.Plan(links.Files), Show, async refreshCt => (await _operatorApi.GetDriverSetLinksAsync(refs, refreshCt)).Files, ct);
        var sets = chosen.Select(s => new UsbPreparationDriverSet
        {
            ModelId = s.ModelId,
            ModelName = s.ModelName,
            Release = s.Release,
            ReleaseName = s.ReleaseName,
            SetVersion = links.Sets.FirstOrDefault(v => v.ModelId == s.ModelId && v.Release == s.Release)?.SetVersion ?? s.SetVersion,
            Components = s.Components,
            Bytes = s.Bytes,
        }).ToList();
        return (files, sets);
    }

    /// <summary>
    /// Loads the networks for the selected location for display. A later selection supersedes an
    /// earlier one still in flight, so the card never shows another location's networks.
    /// </summary>
    private async Task RefreshWifiNetworksAsync()
    {
        OnPropertyChanged(nameof(IsWifiImageSelected));
        OnPropertyChanged(nameof(ShowWifiCard));
        var version = ++_wifiLoadVersion;
        if (!IsWifiImageSelected)
        {
            WifiNetworks = [];
            WifiLoadError = null;
            IsLoadingWifi = false;
            return;
        }

        IsLoadingWifi = true;
        WifiLoadError = null;
        try
        {
            var token = await _authService.GetAccessTokenAsync();
            if (token is null)
            {
                return;
            }

            _operatorApi.SetAccessToken(token);
            var set = await _operatorApi.GetManagedWifiNetworksAsync(SelectedLocation?.Id);
            if (version == _wifiLoadVersion)
            {
                WifiNetworks = [.. set.Networks.Select(n => new WifiNetworkRow(n.Ssid))];
            }
        }
        catch (Exception ex)
        {
            if (version == _wifiLoadVersion)
            {
                WifiNetworks = [];
                WifiLoadError = OperatorApiErrorDescription.Describe(ex);
            }
        }
        finally
        {
            if (version == _wifiLoadVersion)
            {
                IsLoadingWifi = false;
            }
        }
    }

    /// <summary>
    /// Fetches the location's networks fresh and encrypts them to the active boot media certificate,
    /// the one devices present to the Device Gateway. Returns null when there are none, so no file is written.
    /// </summary>
    private async Task<string?> BuildWifiEnvelopeAsync(Guid? locationId, CancellationToken ct)
    {
        var set = await _operatorApi.GetManagedWifiNetworksAsync(locationId, ct);
        if (set.Networks.Count == 0)
        {
            return null;
        }

        var pfx = await _operatorApi.GetBootMediaCertPfxAsync(ct);
        using var withKey = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            pfx, password: null, System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.EphemeralKeySet);
        using var publicOnly = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(withKey.RawData);
        return Convert.ToBase64String(ManagedWifiEnvelope.Encrypt(set, publicOnly));
    }
}
