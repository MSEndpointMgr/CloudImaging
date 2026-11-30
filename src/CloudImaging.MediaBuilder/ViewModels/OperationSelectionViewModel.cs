using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using CloudImaging.MediaBuilder.Services;

namespace CloudImaging.MediaBuilder.ViewModels;

/// <summary>
/// View model for Home, the OperationSelectionView (T151, FR-051): a next step for the USB device, the
/// tasks the signed-in role can use, and the checks behind them. What the role can't use is hidden. A
/// prerequisite that blocks a task the role can use dims that task, and its Status row has the fix
/// (FR-050a, FR-050b).
/// </summary>
public sealed class OperationSelectionViewModel : INotifyPropertyChanged, IDisposable
{
    /// <summary>Where the Windows ADK and its WinPE add-on are downloaded.</summary>
    public const string AdkDownloadUrl = "https://learn.microsoft.com/en-us/windows-hardware/get-started/adk-install";

    // Within this many days of expiry the certificate row warns, as the portal does.
    private const int CertificateWarningDays = 30;

    private readonly Action _openGenerate;
    private readonly Action<UsbSafetyValidationService.DiskInfo?> _openPrepareUsb;
    private readonly Func<IReadOnlyList<PrepareStorageDeviceViewModel.DiskChoice>>? _scanUsbDevices;
    private readonly UsbDeviceChangeWatcher? _deviceWatcher;
    private readonly ISet<string> _preparedUsbDevices;
    private readonly BootImageCacheService.CachedBootImage? _cachedBootImage;
    private readonly Func<DateTimeOffset> _now;
    private readonly bool _adkAvailable;
    private readonly bool _isAdministrator;
    private BootMediaCertificateStatus _certificateStatus;
    private DateTimeOffset? _certificateExpiresAt;
    private bool _isCertificateChecked;
    private UsbBanner _banner;
    private IReadOnlyList<HomeTask> _tasks = [];
    private IReadOnlyList<HomeStatusRow> _statusRows = [];
    private int _scanVersion;
    private bool _disposed;

    /// <summary>Builds Home for the signed-in user's role and this workstation's state.</summary>
    public OperationSelectionViewModel(
        Action openGenerate,
        Action<UsbSafetyValidationService.DiskInfo?> openPrepareUsb,
        bool canGenerateBootImage,
        bool hasMediaBuilderRole,
        bool isAdministrator = false,
        Func<bool>? isAdkInstalled = null,
        BootMediaCertificateStatus certificateStatus = BootMediaCertificateStatus.Configured,
        DateTimeOffset? certificateExpiresAt = null,
        bool isCertificateChecked = true,
        Func<IReadOnlyList<PrepareStorageDeviceViewModel.DiskChoice>>? scanUsbDevices = null,
        UsbDeviceChangeWatcher? deviceWatcher = null,
        ISet<string>? preparedUsbDevices = null,
        BootImageCacheService.CachedBootImage? cachedBootImage = null,
        Func<DateTimeOffset>? now = null)
    {
        _openGenerate = openGenerate;
        _openPrepareUsb = openPrepareUsb;
        CanGenerateBootImage = canGenerateBootImage;
        // Operator and Administrator imply Technician.
        HasMediaBuilderRole = hasMediaBuilderRole || canGenerateBootImage;
        _isAdministrator = isAdministrator;
        _adkAvailable = (isAdkInstalled ?? BootImageGenerationService.IsAdkInstalled)();
        _certificateStatus = certificateStatus;
        _certificateExpiresAt = certificateExpiresAt;
        _isCertificateChecked = isCertificateChecked;
        _scanUsbDevices = scanUsbDevices;
        _deviceWatcher = deviceWatcher;
        _preparedUsbDevices = preparedUsbDevices ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _cachedBootImage = cachedBootImage;
        _now = now ?? (() => DateTimeOffset.Now);

        OpenGenerateCommand = new RelayCommand(_ => _openGenerate(), _ => IsGenerateBootImageAvailable);
        OpenPrepareUsbCommand = new RelayCommand(_ => _openPrepareUsb(null), _ => HasMediaBuilderRole);
        BannerActionCommand = new RelayCommand(_ => _openPrepareUsb(Banner.Disk?.Info), _ => Banner.HasAction);
        OpenAdkDownloadCommand = new RelayCommand(_ => OpenAdkDownload());

        _banner = BuildBanner(HasMediaBuilderRole ? Scan() : [], _preparedUsbDevices);
        RebuildTasks();
        RebuildStatusRows();

        // The banner follows USB devices as they are plugged in and removed.
        if (HasMediaBuilderRole && _deviceWatcher is not null)
        {
            _deviceWatcher.DeviceChanged += OnDeviceChanged;
            _deviceWatcher.Start();
        }
    }

    /// <summary>True when the signed-in user holds Operator or Administrator, so Generate Boot Image and its checks are shown.</summary>
    public bool CanGenerateBootImage { get; }

    /// <summary>True when the signed-in user holds any Media Builder role.</summary>
    public bool HasMediaBuilderRole { get; }

    /// <summary>True when the signed-in user holds no Media Builder role; Home then only explains how to get one.</summary>
    public bool HasNoRole => !HasMediaBuilderRole;

    /// <summary>Line under the heading, naming only what the role can do; null without a role.</summary>
    public string? Subtitle => CanGenerateBootImage
        ? "Create boot images and prepare USB devices for cloud-driven Windows imaging."
        : HasMediaBuilderRole ? "Prepare USB devices for cloud-driven Windows imaging." : null;

    /// <summary>True when <see cref="Subtitle"/> has a value.</summary>
    public bool HasSubtitle => Subtitle is not null;

    /// <summary>True when Generate Boot Image can be opened: the role, the Windows ADK and a configured boot media certificate.</summary>
    public bool IsGenerateBootImageAvailable =>
        CanGenerateBootImage && _adkAvailable && _certificateStatus == BootMediaCertificateStatus.Configured;

    /// <summary>
    /// Why Generate Boot Image is dimmed, shown in place of its description; null when it is available.
    /// The matching Status row carries the fix.
    /// </summary>
    public string? GenerateBlockedReason => GenerateBlockedReasonFor(CanGenerateBootImage, _adkAvailable, _certificateStatus);

    /// <summary>
    /// Why Generate Boot Image can't be opened, for Home and the nav tooltip alike; null when it can, or when
    /// the role hides it anyway.
    /// </summary>
    internal static string? GenerateBlockedReasonFor(bool canGenerateBootImage, bool adkAvailable, BootMediaCertificateStatus certificateStatus) =>
        !canGenerateBootImage ? null
        : !adkAvailable ? "Needs the Windows ADK"
        : certificateStatus switch
        {
            BootMediaCertificateStatus.Configured => null,
            BootMediaCertificateStatus.NotConfigured => "Needs a boot media certificate",
            BootMediaCertificateStatus.AccessDenied => "Needs access to the Cloud Imaging Operator API",
            _ => "The boot media certificate could not be checked",
        };

    /// <summary>The next step for the USB device.</summary>
    public UsbBanner Banner
    {
        get => _banner;
        private set { _banner = value; OnPropertyChanged(); CommandManager.InvalidateRequerySuggested(); }
    }

    /// <summary>The tasks the role can use, in nav order.</summary>
    public IReadOnlyList<HomeTask> Tasks
    {
        get => _tasks;
        private set { _tasks = value; OnPropertyChanged(); }
    }

    /// <summary>The checks behind the tasks the role can use.</summary>
    public IReadOnlyList<HomeStatusRow> StatusRows
    {
        get => _statusRows;
        private set { _statusRows = value; OnPropertyChanged(); }
    }

    /// <summary>Opens Generate Boot Image.</summary>
    public ICommand OpenGenerateCommand { get; }

    /// <summary>Opens Prepare USB Device with nothing chosen for you.</summary>
    public ICommand OpenPrepareUsbCommand { get; }

    /// <summary>The banner's button: Prepare USB Device with its USB device selected, or with the choice left to you.</summary>
    public ICommand BannerActionCommand { get; }

    /// <summary>Opens the Windows ADK download page in the browser.</summary>
    public ICommand OpenAdkDownloadCommand { get; }

    /// <summary>Applies the boot media certificate check once it completes after Home is already showing.</summary>
    public void SetCertificate(BootMediaCertificateStatus status, DateTimeOffset? expiresAt)
    {
        _certificateStatus = status;
        _certificateExpiresAt = expiresAt;
        _isCertificateChecked = true;
        OnPropertyChanged(nameof(IsGenerateBootImageAvailable));
        OnPropertyChanged(nameof(GenerateBlockedReason));
        RebuildTasks();
        RebuildStatusRows();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// The next step for the USB device: prepare the one ready device, choose between several, insert the
    /// next one after a device prepared this session, why a device can't be prepared, or connect one.
    /// </summary>
    internal static UsbBanner BuildBanner(IReadOnlyList<PrepareStorageDeviceViewModel.DiskChoice> disks, ISet<string> prepared)
    {
        var ready = disks.Where(d => d.IsValid && !PrepareStorageDeviceViewModel.IsPrepared(d.Info, prepared)).ToList();
        if (ready.Count == 1)
        {
            var disk = ready[0];
            return new UsbBanner(UsbBannerKind.Ready, $"{disk.Info.Caption} is connected",
                $"{DriverSetSelection.FormatSize(disk.Info.SizeBytes)}, ready to prepare.", "Prepare this device", disk);
        }

        if (ready.Count > 1)
        {
            var names = ready.Select(d => $"{d.Info.Caption} ({DriverSetSelection.FormatSize(d.Info.SizeBytes)})").ToList();
            return new UsbBanner(UsbBannerKind.Several, $"{ready.Count} USB devices are connected",
                $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}.", "Choose a device");
        }

        if (disks.FirstOrDefault(d => d.IsValid) is { } done)
        {
            return new UsbBanner(UsbBannerKind.Prepared, $"{done.Info.Caption} is prepared", "Insert the next USB device.");
        }

        return disks.Count > 0
            ? new UsbBanner(UsbBannerKind.CannotPrepare, $"{disks[0].Info.Caption} can't be prepared", disks[0].InvalidReason ?? string.Empty)
            : new UsbBanner(UsbBannerKind.None, "Connect a USB device to prepare it",
                $"Must be at least {UsbPartitionProvisioningService.MinimumDiskLabel}, but preferably larger to better support caching.");
    }

    /// <summary>Status of the Windows ADK, with the download when it is missing.</summary>
    internal static HomeStatusRow AdkRow(bool installed, ICommand download) => installed
        ? new HomeStatusRow("Windows ADK", "Installed", HomeStatusKind.Ok)
        : new HomeStatusRow("Windows ADK", "Not installed. Generate Boot Image needs it, with the WinPE add-on.", HomeStatusKind.Warning, "Download ADK", download);

    /// <summary>
    /// Status of the boot media certificate. The fix depends on the role: only Administrators can renew or
    /// generate it in Portal Configuration.
    /// </summary>
    internal static HomeStatusRow CertificateRow(
        BootMediaCertificateStatus status, DateTimeOffset? expiresAt, bool isChecked, bool isAdministrator, DateTimeOffset now)
    {
        const string title = "Boot media certificate";
        if (!isChecked)
        {
            return new HomeStatusRow(title, "Checking…", HomeStatusKind.Pending);
        }

        switch (status)
        {
            case BootMediaCertificateStatus.NotConfigured:
                return new HomeStatusRow(title, isAdministrator
                    ? "Not configured. Generate one in Portal Configuration."
                    : "Not configured. Ask a Cloud Imaging administrator to generate one.", HomeStatusKind.Warning);
            case BootMediaCertificateStatus.AccessDenied:
                return new HomeStatusRow(title, OperatorApiErrorDescription.AccessDenied, HomeStatusKind.Warning);
            case BootMediaCertificateStatus.CheckFailed:
                return new HomeStatusRow(title, "Could not be checked. Check your connection to the Cloud Imaging Operator API and relaunch.", HomeStatusKind.Warning);
        }

        if (expiresAt is not { } expiry)
        {
            return new HomeStatusRow(title, "Configured", HomeStatusKind.Ok);
        }

        var date = FormatDate(expiry);
        var renew = isAdministrator ? "Renew it in Portal Configuration." : "Ask a Cloud Imaging administrator to renew it.";
        if (expiry <= now)
        {
            return new HomeStatusRow(title, $"Expired on {date}. {renew}", HomeStatusKind.Warning);
        }

        var days = (expiry.ToLocalTime().Date - now.ToLocalTime().Date).Days;
        return days switch
        {
            0 => new HomeStatusRow(title, $"Expires today. {renew}", HomeStatusKind.Warning),
            1 => new HomeStatusRow(title, $"Expires in 1 day, on {date}. {renew}", HomeStatusKind.Warning),
            <= CertificateWarningDays => new HomeStatusRow(title, $"Expires in {days} days, on {date}. {renew}", HomeStatusKind.Warning),
            _ => new HomeStatusRow(title, $"Valid until {date}", HomeStatusKind.Ok),
        };
    }

    /// <summary>The one boot image in the local cache, or that there is none yet.</summary>
    internal static HomeStatusRow CacheRow(BootImageCacheService.CachedBootImage? cached)
    {
        const string title = "Latest cached boot image";
        if (cached is null)
        {
            return new HomeStatusRow(title, "None yet", HomeStatusKind.Pending);
        }

        var parts = new List<string> { $"v{cached.Version}" };
        if (cached.Architecture is { } architecture)
        {
            parts.Add(PrepareStorageDeviceViewModel.DisplayArchitecture(architecture));
        }

        if (cached.Base is { } imageBase)
        {
            parts.Add(PrepareStorageDeviceViewModel.DisplaySource(imageBase));
        }

        return new HomeStatusRow(title,
            $"{string.Join(", ", parts)} ({DriverSetSelection.FormatSize(cached.SizeBytes)}). Cached {FormatDate(cached.CachedAt)}.",
            HomeStatusKind.Ok);
    }

    // The short date set in Windows Region settings; WPF's own formatting would ignore it.
    private static string FormatDate(DateTimeOffset value) => value.ToLocalTime().ToString("d", CultureInfo.CurrentCulture);

    private void RebuildTasks()
    {
        var tasks = new List<HomeTask>();
        if (CanGenerateBootImage)
        {
            tasks.Add(new HomeTask("Generate Boot Image",
                GenerateBlockedReason ?? "Build a boot image with the Cloud Imaging Client and the boot media certificate built in.",
                Wpf.Ui.Controls.SymbolRegular.WindowWrench24, IsGenerateBootImageAvailable, OpenGenerateCommand));
        }

        if (HasMediaBuilderRole)
        {
            tasks.Add(new HomeTask("Prepare USB Device",
                "Write a published boot image and driver sets to a USB device, or save it as an ISO file.",
                Wpf.Ui.Controls.SymbolRegular.UsbStick24, true, OpenPrepareUsbCommand));
        }

        Tasks = tasks;
    }

    private void RebuildStatusRows()
    {
        var rows = new List<HomeStatusRow>();
        if (CanGenerateBootImage)
        {
            rows.Add(AdkRow(_adkAvailable, OpenAdkDownloadCommand));
            rows.Add(CertificateRow(_certificateStatus, _certificateExpiresAt, _isCertificateChecked, _isAdministrator, _now()));
        }

        if (HasMediaBuilderRole)
        {
            rows.Add(CacheRow(_cachedBootImage));
        }

        StatusRows = rows;
    }

    private IReadOnlyList<PrepareStorageDeviceViewModel.DiskChoice> Scan()
    {
        try
        {
            return _scanUsbDevices?.Invoke() ?? [];
        }
        catch (Exception ex) when (ex is System.Management.ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // Raised on a timer thread: scan there, since WMI is slow, then update the banner on the UI thread.
    private void OnDeviceChanged(object? sender, EventArgs e)
    {
        var version = Interlocked.Increment(ref _scanVersion);
        var disks = Scan();
        void Apply()
        {
            if (!_disposed && version == Volatile.Read(ref _scanVersion))
            {
                Banner = BuildBanner(disks, _preparedUsbDevices);
            }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            dispatcher.BeginInvoke(Apply);
        }
    }

    private static void OpenAdkDownload()
    {
        try
        {
            Process.Start(new ProcessStartInfo(AdkDownloadUrl) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            // No browser is registered for https links; the page stays one search away.
        }
    }

    /// <summary>Stops following USB devices; Home is being replaced by another section.</summary>
    public void Dispose()
    {
        _disposed = true;
        if (_deviceWatcher is not null)
        {
            _deviceWatcher.DeviceChanged -= OnDeviceChanged;
        }
    }

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A task on Home: one row per workflow the role can use.</summary>
/// <param name="Title">Workflow name, as in the nav.</param>
/// <param name="Description">What it does, or why it is dimmed.</param>
/// <param name="Symbol">Icon, as in the nav.</param>
/// <param name="IsAvailable">False dims the row and ignores clicks.</param>
/// <param name="Open">Opens the workflow.</param>
public sealed record HomeTask(string Title, string Description, Wpf.Ui.Controls.SymbolRegular Symbol, bool IsAvailable, ICommand Open);

/// <summary>How a Status row on Home reads at a glance.</summary>
public enum HomeStatusKind
{
    /// <summary>In place.</summary>
    Ok,

    /// <summary>Needs attention; the row says what to do.</summary>
    Warning,

    /// <summary>Not known yet, or nothing there yet.</summary>
    Pending,
}

/// <summary>A check on Home with its state and, when something is wrong, the fix.</summary>
/// <param name="Title">What is checked.</param>
/// <param name="Detail">Its state and the fix.</param>
/// <param name="Kind">How the row reads at a glance.</param>
/// <param name="ActionLabel">Label of the row's button; null without one.</param>
/// <param name="Action">The row's button; null without one.</param>
public sealed record HomeStatusRow(string Title, string Detail, HomeStatusKind Kind, string? ActionLabel = null, ICommand? Action = null)
{
    /// <summary>True when the row has a button.</summary>
    public bool HasAction => Action is not null;

    /// <summary>True for a check that is in place.</summary>
    public bool IsOk => Kind == HomeStatusKind.Ok;

    /// <summary>True for a check that needs attention.</summary>
    public bool IsWarning => Kind == HomeStatusKind.Warning;

    /// <summary>True for a check not known yet, or with nothing there yet.</summary>
    public bool IsPending => Kind == HomeStatusKind.Pending;
}

/// <summary>Which next step the Home banner suggests for the USB device.</summary>
public enum UsbBannerKind
{
    /// <summary>One USB device is ready to prepare.</summary>
    Ready,

    /// <summary>Several USB devices are ready; Prepare USB Device lets you choose.</summary>
    Several,

    /// <summary>Only USB devices prepared this session are connected.</summary>
    Prepared,

    /// <summary>A connected USB device can't be prepared; the detail says why.</summary>
    CannotPrepare,

    /// <summary>No USB device is connected.</summary>
    None,
}

/// <summary>The next step Home suggests for the USB device.</summary>
/// <param name="Kind">Which next step.</param>
/// <param name="Title">The banner's heading.</param>
/// <param name="Detail">The line under it.</param>
/// <param name="ActionLabel">Label of the banner's button; null without one.</param>
/// <param name="Disk">The USB device the button prepares; null when it leaves the choice to Prepare USB Device.</param>
public sealed record UsbBanner(UsbBannerKind Kind, string Title, string Detail, string? ActionLabel = null, PrepareStorageDeviceViewModel.DiskChoice? Disk = null)
{
    /// <summary>True when the banner has a button.</summary>
    public bool HasAction => ActionLabel is not null;

    /// <summary>True when a USB device is ready to prepare: the banner uses the accent colour.</summary>
    public bool IsHighlighted => Kind is UsbBannerKind.Ready or UsbBannerKind.Several;

    /// <summary>True when a connected USB device can't be prepared: the banner uses the caution colour.</summary>
    public bool IsCaution => Kind == UsbBannerKind.CannotPrepare;

    /// <summary>True when there is nothing to prepare yet: the banner stays neutral.</summary>
    public bool IsNeutral => Kind is UsbBannerKind.Prepared or UsbBannerKind.None;
}
