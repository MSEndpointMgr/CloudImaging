using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using CloudImaging.MediaBuilder.Services;
using CloudImaging.MediaBuilder.Views;

namespace CloudImaging.MediaBuilder.ViewModels;

/// <summary>
/// View model for <see cref="ShellView"/>, the persistent NavigationView-style app shell
/// shown once the user is signed in. Owns the current section and swaps the hosted
/// content (Home / Generate Boot Image / Prepare USB Device) without leaving the shell,
/// so the left navigation pane stays visible across every section.
///
/// The nav pane only lists what the signed-in role can use (FR-050b). Generate Boot Image is
/// dimmed up front, rather than only warned about after selection, when the Windows ADK or the
/// boot media certificate is missing (FR-050a).
/// </summary>
public sealed class ShellViewModel : INotifyPropertyChanged, IOperationHost
{
    private readonly EntraAuthenticationService _authService;
    private readonly OperatorApiClient _operatorApiClient;
    private readonly BootImageGenerationService _genService;
    private readonly GitHubReleasesClient _gitHubReleasesClient;
    private readonly UsbSafetyValidationService _usbValidator;
    private readonly BootImageDownloadService _downloader;
    private readonly UsbPreparationService _usbPreparation;
    private readonly BootImageCacheService _cache;
    private readonly IsoGenerationService _isoGeneration;
    private readonly UsbDeviceChangeWatcher? _deviceWatcher;
    private readonly BootMediaCertificateCheckService? _certCheckService;

    // USB devices prepared since sign-in, by hardware ID, so Home and Prepare USB Device move on to the next one.
    private readonly HashSet<string> _preparedUsbDevices = new(StringComparer.OrdinalIgnoreCase);

    private object? _currentContent;
    private ShellSection _currentSection;
    private bool _canNavigate = true;
    private INotifyPropertyChanged? _trackedContentViewModel;
    private Func<bool>? _isTrackedContentBusy;
    private Action? _cancelTrackedContent;
    private Func<(string Name, string CloseWarning)>? _trackedOperation;
    /// <summary>
    /// Whether an active boot media certificate is configured (T151, FR-050a). Starts true
    /// (optimistic) so the nav item isn't spuriously disabled before the async check below
    /// completes; refined to the real value shortly after construction.
    /// </summary>
    private BootMediaCertificateStatus _certificateStatus = BootMediaCertificateStatus.Configured;
    private DateTimeOffset? _certificateExpiresAt;

    // False while the certificate check runs, so Home says "Checking" instead of the optimistic status.
    private bool _isCertificateChecked;

    /// <summary>Builds the shell view model over the services needed by each hosted section.</summary>
    public ShellViewModel(
        EntraAuthenticationService authService,
        OperatorApiClient operatorApiClient,
        BootImageGenerationService genService,
        GitHubReleasesClient gitHubReleasesClient,
        UsbSafetyValidationService usbValidator,
        BootImageDownloadService downloader,
        UsbPreparationService usbPreparation,
        BootImageCacheService cache,
        IsoGenerationService isoGeneration,
        UsbDeviceChangeWatcher? deviceWatcher = null,
        BootMediaCertificateCheckService? certCheckService = null,
        Func<bool>? isAdkInstalled = null)
    {
        _authService = authService;
        _operatorApiClient = operatorApiClient;
        _genService = genService;
        _gitHubReleasesClient = gitHubReleasesClient;
        _usbValidator = usbValidator;
        _downloader = downloader;
        _usbPreparation = usbPreparation;
        _cache = cache;
        _isoGeneration = isoGeneration;
        _deviceWatcher = deviceWatcher;
        _certCheckService = certCheckService;

        AdkAvailable = (isAdkInstalled ?? BootImageGenerationService.IsAdkInstalled)();
        CanGenerateBootImage = _authService.CanGenerateBootImage;
        HasMediaBuilderRole = _authService.HasMediaBuilderRole;
        var checksCertificate = CanGenerateBootImage && _certCheckService is not null;
        _isCertificateChecked = !checksCertificate;

        GoHomeCommand = new RelayCommand(_ => GoHome(), _ => CanNavigate);
        GoGenerateCommand = new RelayCommand(_ => GoGenerate(), _ => IsGenerateBootImageAvailable && CanNavigate);
        GoPrepareUsbCommand = new RelayCommand(_ => GoPrepareUsb(), _ => HasMediaBuilderRole && CanNavigate);

        GoHome();

        // FR-050a: only Operator and Administrator users can ever reach Generate Boot Image,
        // so the check is skipped for other roles. It must run for every user the role gate opens
        // to, since the status starts optimistic. Runs after GoHome() so navigation is never
        // blocked waiting on a network round-trip; Home and the nav item simply refresh
        // live once the check resolves.
        if (checksCertificate)
        {
            _ = RefreshCertificateStatusAsync();
        }
    }

    /// <summary>
    /// True when the Windows ADK is installed. Gates the "Generate Boot Image" nav item,
    /// bound as its <c>IsEnabled</c> and its command's CanExecute, so that section is
    /// unreachable from the shell (not just warned about) while the ADK is missing.
    /// </summary>
    public bool AdkAvailable { get; }

    /// <summary>
    /// True when the signed-in user holds the Operator or Administrator app role. Shows the
    /// "Generate Boot Image" nav item at all (FR-050b); Technician users only get Prepare USB Device.
    /// Computed once at shell construction time, which always happens after sign-in completes.
    /// </summary>
    public bool CanGenerateBootImage { get; }

    /// <summary>
    /// True when the signed-in user holds any Media Builder app role. A user with no role at
    /// all can sign in but reaches no workflow, since every one of them calls the Operator API
    /// and would fail with 403; Home then explains how to get a role.
    /// </summary>
    public bool HasMediaBuilderRole { get; }

    /// <summary>True when the "Generate Boot Image" nav item can be opened. Requires the ADK, the Operator or Administrator role, AND a configured boot media certificate.</summary>
    public bool IsGenerateBootImageAvailable =>
        AdkAvailable && CanGenerateBootImage && _certificateStatus == BootMediaCertificateStatus.Configured;

    /// <summary>Tooltip on the dimmed Generate Boot Image nav item, worded as on Home; null when it can be opened.</summary>
    public string? GenerateBootImageUnavailableReason =>
        OperationSelectionViewModel.GenerateBlockedReasonFor(CanGenerateBootImage, AdkAvailable, _certificateStatus);

    /// <summary>The view currently hosted in the shell's content area.</summary>
    public object? CurrentContent
    {
        get => _currentContent;
        private set { _currentContent = value; OnPropertyChanged(); }
    }

    /// <summary>Which section of the shell is currently hosted in <see cref="CurrentContent"/>.</summary>
    public ShellSection CurrentSection
    {
        get => _currentSection;
        private set
        {
            _currentSection = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsHomeActive));
            OnPropertyChanged(nameof(IsGenerateActive));
            OnPropertyChanged(nameof(IsPrepareUsbActive));
        }
    }

    /// <summary>True when the Home section is active, for nav pane item highlighting.</summary>
    public bool IsHomeActive => CurrentSection == ShellSection.Home;
    /// <summary>True when the Generate Boot Image section is active, for nav pane item highlighting.</summary>
    public bool IsGenerateActive => CurrentSection == ShellSection.Generate;
    /// <summary>True when the Prepare USB Device section is active, for nav pane item highlighting.</summary>
    public bool IsPrepareUsbActive => CurrentSection == ShellSection.PrepareUsb;

    /// <summary>
    /// True while the nav pane (Home / Generate Boot Image / Prepare USB Device) should be
    /// selectable. False while the currently hosted section has a long-running operation in
    /// flight (WinPE generation, or a USB write). There's no way to resume an abandoned
    /// operation after navigating away and back, so the nav pane is locked to prevent that
    /// data loss outright rather than warning about it afterwards.
    /// </summary>
    public bool CanNavigate
    {
        get => _canNavigate;
        private set
        {
            if (_canNavigate == value)
            {
                return;
            }

            _canNavigate = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsOperationRunning));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>True while the hosted section runs a generation, USB write or ISO build; closing the window must ask first.</summary>
    public bool IsOperationRunning => !CanNavigate;

    /// <summary>Name of the running operation for the close confirmation, e.g. "Boot image generation".</summary>
    public string RunningOperationName => _trackedOperation?.Invoke().Name ?? "An operation";

    /// <summary>What cancelling the running operation leaves behind, shown in the close confirmation.</summary>
    public string RunningOperationCloseWarning => _trackedOperation?.Invoke().CloseWarning ?? "Closing cancels it.";

    /// <summary>Requests cancellation of the running operation; its own cleanup runs before it stops.</summary>
    public void CancelRunningOperation() => _cancelTrackedContent?.Invoke();

    /// <summary>Signed-in user's display name, shown in the shell's footer. Falls back to the UPN, then a generic label.</summary>
    public string SignedInUserDisplay => _authService.SignedInDisplayName ?? "Signed in";

    /// <summary>The signed-in user's highest Media Builder role, shown under the name in the footer; null without one.</summary>
    public string? SignedInRole =>
        _authService.IsAdministrator ? "Administrator"
        : CanGenerateBootImage ? "Operator"
        : HasMediaBuilderRole ? "Technician"
        : null;

    /// <summary>True when <see cref="SignedInRole"/> has a value.</summary>
    public bool HasSignedInRole => SignedInRole is not null;

    /// <summary>Up to two initials derived from the display name (or UPN's local part as a fallback), for the footer avatar badge.</summary>
    public string SignedInInitials
    {
        get
        {
            var name = _authService.SignedInDisplayName;
            if (string.IsNullOrWhiteSpace(name))
            {
                return "?";
            }

            // A display name splits on spaces ("Jamie Doe"); a UPN fallback splits on the
            // separators typically used in its local part ("jamie.doe@contoso.com").
            var parts = name.Contains('@')
                ? name.Split('@')[0].Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries)
                : name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var initials = string.Concat(parts.Take(2).Select(p => char.ToUpperInvariant(p[0])));
            return initials.Length > 0 ? initials : "?";
        }
    }

    /// <summary>Navigates to the Home section.</summary>
    public ICommand GoHomeCommand { get; }
    /// <summary>Navigates to the Generate Boot Image section.</summary>
    public ICommand GoGenerateCommand { get; }
    /// <summary>Navigates to the Prepare USB Device section.</summary>
    public ICommand GoPrepareUsbCommand { get; }

    /// <summary>Navigates to Home. Public (not just via the command) so dev-mode tooling can jump here directly.</summary>
    public void GoHome()
    {
        var viewModel = new OperationSelectionViewModel(
            openGenerate: GoGenerate,
            openPrepareUsb: GoPrepareUsb,
            canGenerateBootImage: CanGenerateBootImage,
            hasMediaBuilderRole: HasMediaBuilderRole,
            isAdministrator: _authService.IsAdministrator,
            isAdkInstalled: () => AdkAvailable,
            certificateStatus: _certificateStatus,
            certificateExpiresAt: _certificateExpiresAt,
            isCertificateChecked: _isCertificateChecked,
            scanUsbDevices: () => PrepareStorageDeviceViewModel.ScanDisks(_usbValidator),
            deviceWatcher: _deviceWatcher,
            preparedUsbDevices: _preparedUsbDevices,
            cachedBootImage: _cache.ReadCached());
        SetContent(new OperationSelectionView { DataContext = viewModel });
        CurrentSection = ShellSection.Home;
        StopTrackingBusyState();
    }

    /// <summary>
    /// Navigates to Generate Boot Image unconditionally. Public so dev-mode tooling can preview
    /// the section even without the ADK installed; the nav pane itself is what's gated (via
    /// <see cref="GoGenerateCommand"/>'s CanExecute), not this method.
    /// </summary>
    public void GoGenerate()
    {
        var viewModel = new GenerateBootImageViewModel(_genService, _authService, _gitHubReleasesClient, GoHome);
        SetContent(new GenerateBootImageView { DataContext = viewModel });
        CurrentSection = ShellSection.Generate;
        TrackBusyState(viewModel, () => viewModel.IsGenerating, () => Execute(viewModel.CancelCommand),
            () => ("Boot image generation", "Closing cancels it. The mounted image and temporary files are cleaned up first."));
    }

    /// <summary>Navigates to Prepare USB Device. Public so dev-mode tooling can jump here directly.</summary>
    /// <param name="preferredDisk">The USB device Home offered, selected when it is still connected; null leaves the choice to the page.</param>
    public void GoPrepareUsb(UsbSafetyValidationService.DiskInfo? preferredDisk = null)
    {
        var viewModel = new PrepareStorageDeviceViewModel(
            _operatorApiClient, _authService, _usbValidator, _downloader, _usbPreparation, _cache, GoHome, _deviceWatcher,
            _isoGeneration, isAdkInstalled: () => AdkAvailable, preparedUsbDevices: _preparedUsbDevices, preferredDisk: preferredDisk);
        SetContent(new PrepareStorageDeviceView { DataContext = viewModel });
        CurrentSection = ShellSection.PrepareUsb;
        TrackBusyState(viewModel, () => viewModel.IsBusy, () => Execute(viewModel.CancelCommand),
            () => viewModel.PrepareAsIso
                ? ("ISO generation", "Closing cancels it. No ISO file is saved and temporary files are cleaned up first.")
                : ("USB preparation", "Closing cancels it. The USB device may be left partly written and need preparing again."));
    }

    // Each visit builds a fresh view model, so the one it replaces must stop listening to the shared
    // services and the USB watcher, or it keeps rescanning devices for a page nobody sees.
    private void SetContent(FrameworkElement view)
    {
        var previous = (CurrentContent as FrameworkElement)?.DataContext as IDisposable;
        CurrentContent = view;
        previous?.Dispose();
    }

    /// <summary>
    /// Checks whether an active boot media certificate is configured (T151, FR-050a) and
    /// refreshes both the shell-level nav-item gate and, if Home is still the currently
    /// displayed section, the live <see cref="OperationSelectionViewModel"/> so its status
    /// updates without requiring a re-navigation.
    /// </summary>
    private async Task RefreshCertificateStatusAsync()
    {
        var result = new BootMediaCertificateCheckResult(BootMediaCertificateStatus.CheckFailed);
        try
        {
            var token = await _authService.GetAccessTokenAsync();
            if (token is not null)
            {
                _operatorApiClient.SetAccessToken(token);
                result = await _certCheckService!.CheckAsync();
            }
        }
        catch
        {
            result = new BootMediaCertificateCheckResult(BootMediaCertificateStatus.CheckFailed);
        }

        // Applied even when the status is unchanged: Home also shows the expiry date and stops saying "Checking".
        _certificateStatus = result.Status;
        _certificateExpiresAt = result.ExpiresAt;
        _isCertificateChecked = true;
        OnPropertyChanged(nameof(IsGenerateBootImageAvailable));
        OnPropertyChanged(nameof(GenerateBootImageUnavailableReason));
        CommandManager.InvalidateRequerySuggested();

        if (CurrentContent is OperationSelectionView { DataContext: OperationSelectionViewModel vm })
        {
            vm.SetCertificate(result.Status, result.ExpiresAt);
        }
    }

    /// <summary>
    /// Starts watching <paramref name="viewModel"/> for changes to its busy state (via
    /// <paramref name="isBusy"/>, re-evaluated on every <see cref="INotifyPropertyChanged.PropertyChanged"/>
    /// from it) so <see cref="CanNavigate"/> tracks whether the just-navigated-to section is
    /// mid-operation. Replaces any previously tracked view model.
    /// </summary>
    private void TrackBusyState(INotifyPropertyChanged viewModel, Func<bool> isBusy, Action cancel, Func<(string Name, string CloseWarning)> operation)
    {
        StopTrackingBusyState();
        _trackedContentViewModel = viewModel;
        _isTrackedContentBusy = isBusy;
        _cancelTrackedContent = cancel;
        _trackedOperation = operation;
        viewModel.PropertyChanged += OnTrackedContentPropertyChanged;
        CanNavigate = !isBusy();
    }

    private static void Execute(ICommand command)
    {
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    /// <summary>Unsubscribes from the currently tracked content view model, if any, and unlocks the nav pane.</summary>
    private void StopTrackingBusyState()
    {
        if (_trackedContentViewModel is not null)
        {
            _trackedContentViewModel.PropertyChanged -= OnTrackedContentPropertyChanged;
        }

        _trackedContentViewModel = null;
        _isTrackedContentBusy = null;
        _cancelTrackedContent = null;
        _trackedOperation = null;
        CanNavigate = true;
    }

    private void OnTrackedContentPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        CanNavigate = !(_isTrackedContentBusy?.Invoke() ?? false);

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>The section currently hosted in the shell's content area.</summary>
public enum ShellSection
{
    /// <summary>Home: the next step for the USB device, the tasks the role can use and their checks.</summary>
    Home,

    /// <summary>The Generate Boot Image workflow.</summary>
    Generate,

    /// <summary>The Prepare USB Device (or ISO) workflow.</summary>
    PrepareUsb,
}
