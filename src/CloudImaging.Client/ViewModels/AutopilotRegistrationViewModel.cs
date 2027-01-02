using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using CloudImaging.Client.Logging;
using CloudImaging.Client.Services;
using CloudImaging.Contracts.Enums;
using CloudImaging.Contracts.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CloudImaging.Client.ViewModels;

/// <summary>Identity fields read from WMI and the USB preparation manifest.</summary>
internal sealed record DeviceIdentity(string SerialNumber, string Manufacturer, string Model, Guid? LocationId, string? LocationName);

/// <summary>Whether Autopilot registration should be offered to the operator.</summary>
public enum AutopilotAvailabilityState
{
    /// <summary>Still asking the Device Gateway whether registration is enabled.</summary>
    Checking,

    /// <summary>Registration is enabled for this tenant.</summary>
    Enabled,

    /// <summary>An administrator has turned registration off in the portal.</summary>
    Disabled,

    /// <summary>The imaging service could not be reached to check; offered optimistically.</summary>
    Unreachable,
}

/// <summary>Stage of the Autopilot registration flow.</summary>
public enum AutopilotFlowStage
{
    /// <summary>Reading the device's hardware hash.</summary>
    Capturing,

    /// <summary>Sending the hardware hash to the Device Gateway API.</summary>
    Submitting,

    /// <summary>Submitted; the operator can image the device now or wait for a decision.</summary>
    Submitted,

    /// <summary>Polling for the approver's decision.</summary>
    Waiting,

    /// <summary>Reached an outcome: imported, rejected, expired, already registered, or a failed import an approver can still retry.</summary>
    Finished,

    /// <summary>Capture or submission failed before reaching the service.</summary>
    Failed,
}

/// <summary>
/// Drives "Register with Autopilot": capture the hardware hash, submit it, and optionally wait
/// for the approver's decision. Never creates an imaging session, so Back to start always leaves
/// the device free to image.
/// </summary>
public sealed partial class AutopilotRegistrationViewModel : INotifyPropertyChanged, IDisposable
{
    internal static readonly TimeSpan StatusPollInterval = TimeSpan.FromSeconds(30);

    private readonly DeviceGatewayApiClient _gateway;
    private readonly AutopilotHashCaptureService _capture;
    private readonly SystemClockSynchronizationService _clockSync;
    private readonly Func<DeviceIdentity> _readIdentity;
    private readonly Action _navigateBack;
    private readonly TimeSpan _pollInterval;
    private readonly ILogger _logger;
    private CancellationTokenSource _cts = new();
    private AutopilotFlowStage _stage = AutopilotFlowStage.Capturing;
    private AutopilotRegistrationState? _requestState;
    private string? _referenceCode;
    private string? _serialNumber;
    private string? _deviceDescription;
    private string? _locationName;
    private string? _groupTag;
    private bool _existingDevice;
    private string? _detail;
    private string? _errorMessage;
    private string? _tpmWarning;
    private Guid _requestId;
    private string? _statusToken;
    private DateTimeOffset? _lastCheckedAt;
    private bool _lastPollFailed;
    private Task? _pollTask;
    private CancellationToken _pollToken;
    private bool _disposed;

    internal AutopilotRegistrationViewModel(
        DeviceGatewayApiClient gateway,
        AutopilotHashCaptureService capture,
        Action navigateBack,
        SystemClockSynchronizationService? clockSync = null,
        Func<DeviceIdentity>? readIdentity = null,
        ILogger<AutopilotRegistrationViewModel>? logger = null,
        TimeSpan? pollInterval = null)
    {
        _gateway = gateway;
        _capture = capture;
        _navigateBack = navigateBack;
        _clockSync = clockSync ?? new SystemClockSynchronizationService();
        _readIdentity = readIdentity ?? OperationSelectionViewModel.ReadDeviceIdentity;
        _logger = logger ?? NullLogger<AutopilotRegistrationViewModel>.Instance;
        _pollInterval = pollInterval ?? StatusPollInterval;

        BackCommand = new RelayCommand(_ => GoBack());
        RetryCommand = new RelayCommand(_ => Start(), _ => Stage == AutopilotFlowStage.Failed);
        WaitForDecisionCommand = new RelayCommand(_ => StartWaiting(), _ => Stage == AutopilotFlowStage.Submitted);
    }

    /// <summary>Cancels the flow and returns to operation selection.</summary>
    public ICommand BackCommand { get; }

    /// <summary>Restarts the flow from capture, enabled only after a failure.</summary>
    public ICommand RetryCommand { get; }

    /// <summary>Starts polling for the approver's decision, enabled only once submitted.</summary>
    public ICommand WaitForDecisionCommand { get; }

    /// <summary>Current stage of the flow.</summary>
    public AutopilotFlowStage Stage
    {
        get => _stage;
        private set
        {
            _stage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(IsSubmitted));
            OnPropertyChanged(nameof(IsWaiting));
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(IsPositiveOutcome));
            OnPropertyChanged(nameof(IsNegativeOutcome));
            OnPropertyChanged(nameof(ShowDetails));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Subtitle));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>True while capturing or submitting.</summary>
    public bool IsBusy => Stage is AutopilotFlowStage.Capturing or AutopilotFlowStage.Submitting;

    /// <summary>True once the request was submitted and is awaiting a decision.</summary>
    public bool IsSubmitted => Stage == AutopilotFlowStage.Submitted;

    /// <summary>True while actively polling for a decision.</summary>
    public bool IsWaiting => Stage == AutopilotFlowStage.Waiting;

    /// <summary>True when capture or submission failed.</summary>
    public bool IsFailed => Stage == AutopilotFlowStage.Failed;

    /// <summary>True once device identity has been read, so the detail panel can be shown.</summary>
    public bool ShowDetails => _referenceCode is not null;

    /// <summary>Request state reported by the service, null before submission.</summary>
    public AutopilotRegistrationState? RequestState
    {
        get => _requestState;
        private set
        {
            _requestState = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsPositiveOutcome));
            OnPropertyChanged(nameof(IsNegativeOutcome));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Subtitle));
        }
    }

    /// <summary>True once finished with an outcome that counts as a successful registration.</summary>
    public bool IsPositiveOutcome => Stage == AutopilotFlowStage.Finished
        && RequestState is AutopilotRegistrationState.Imported or AutopilotRegistrationState.AlreadyRegistered or AutopilotRegistrationState.GroupTagUpdated;

    /// <summary>True once finished with an outcome that is not <see cref="IsPositiveOutcome"/>.</summary>
    public bool IsNegativeOutcome => Stage == AutopilotFlowStage.Finished && !IsPositiveOutcome;

    /// <summary>Short code shown so a technician can find this request in the portal.</summary>
    public string? ReferenceCode { get => _referenceCode; private set { _referenceCode = value; OnPropertyChanged(); OnPropertyChanged(nameof(ShowDetails)); } }

    /// <summary>Device serial number.</summary>
    public string? SerialNumber { get => _serialNumber; private set { _serialNumber = value; OnPropertyChanged(); } }

    /// <summary>Manufacturer and model, formatted for display.</summary>
    public string? DeviceDescription { get => _deviceDescription; private set { _deviceDescription = value; OnPropertyChanged(); } }

    /// <summary>
    /// The location this boot media was prepared for, or "None". Group tag templates are built from
    /// it, so the technician must be able to see it before the approver does.
    /// </summary>
    public string LocationLabel => string.IsNullOrWhiteSpace(_locationName) ? "None" : _locationName;

    /// <summary>Group tag the device was, or will be, imported with; null until the service reports one.</summary>
    public string? GroupTag { get => _groupTag; private set { _groupTag = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasGroupTag)); } }

    /// <summary>True when <see cref="GroupTag"/> is set.</summary>
    public bool HasGroupTag => !string.IsNullOrWhiteSpace(_groupTag);

    /// <summary>Extra line under the details: rejection reason or import error.</summary>
    public string? Detail { get => _detail; private set { _detail = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasDetail)); } }

    /// <summary>True when <see cref="Detail"/> is set.</summary>
    public bool HasDetail => !string.IsNullOrWhiteSpace(_detail);

    /// <summary>Error message shown when <see cref="IsFailed"/>.</summary>
    public string? ErrorMessage { get => _errorMessage; private set { _errorMessage = value; OnPropertyChanged(); } }

    /// <summary>Set when the captured hash lacks the TPM 2.0 data pre-provisioning and self-deploying need.</summary>
    public string? TpmWarning { get => _tpmWarning; private set { _tpmWarning = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTpmWarning)); } }

    /// <summary>True when <see cref="TpmWarning"/> is set.</summary>
    public bool HasTpmWarning => !string.IsNullOrWhiteSpace(_tpmWarning);

    /// <summary>Heading text for the current <see cref="Stage"/>/<see cref="RequestState"/>.</summary>
    public string Title => Stage switch
    {
        AutopilotFlowStage.Capturing => "Reading hardware hash",
        AutopilotFlowStage.Submitting => "Submitting for approval",
        AutopilotFlowStage.Submitted => "Submitted for approval",
        // Approval and the Intune import that follows read as one wait; the outcome screens follow either way.
        AutopilotFlowStage.Waiting => "Waiting for approval",
        AutopilotFlowStage.Failed => "Registration not sent",
        _ => RequestState switch
        {
            AutopilotRegistrationState.Imported => "Registered with Autopilot",
            AutopilotRegistrationState.AlreadyRegistered => "Already registered",
            AutopilotRegistrationState.GroupTagUpdated => "Group tag updated",
            AutopilotRegistrationState.Rejected => "Request rejected",
            AutopilotRegistrationState.Expired => "Request expired",
            AutopilotRegistrationState.ImportFailed => "Import failed",
            _ => "Registration finished",
        },
    };

    /// <summary>Explanatory text under <see cref="Title"/> for the current <see cref="Stage"/>/<see cref="RequestState"/>.</summary>
    public string Subtitle => Stage switch
    {
        AutopilotFlowStage.Capturing => "Collecting the device's Windows Autopilot hardware hash.\nThis might take some time.",
        AutopilotFlowStage.Submitting => "Sending the hardware hash to the Cloud Imaging service.",
        AutopilotFlowStage.Submitted => _existingDevice
            ? "This device is already in Windows Autopilot, so an approver can only change its group tag. You can image this device in the meantime."
            : "Approval is required. You can image this device in the meantime.",
        AutopilotFlowStage.Waiting => WaitingSubtitle(),
        AutopilotFlowStage.Failed => "Nothing was submitted. Check the network connection and try again.",
        _ => RequestState switch
        {
            AutopilotRegistrationState.Imported => "The device has been imported into Windows Autopilot.",
            AutopilotRegistrationState.AlreadyRegistered => "This device is already a Windows Autopilot device. Nothing else to do.",
            AutopilotRegistrationState.GroupTagUpdated => "This device was already a Windows Autopilot device. Only its group tag was changed.",
            AutopilotRegistrationState.Rejected => "The approver did not import this device.",
            AutopilotRegistrationState.Expired => "Nobody decided in time. Submit the device again to create a new request.",
            AutopilotRegistrationState.ImportFailed => "An approver can retry the import from the portal. This screen shows the result if they do.",
            _ => string.Empty,
        },
    };

    /// <summary>Captures and submits. Safe to call again after a failure.</summary>
    public void Start() => _ = RunAsync();

    private string WaitingSubtitle()
    {
        var seconds = _pollInterval.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        if (_lastPollFailed)
            return $"Could not reach the imaging service. Retrying every {seconds} seconds.";

        return _lastCheckedAt is null
            ? $"Updates automatically every {seconds} seconds."
            : $"Updates automatically every {seconds} seconds. Last checked {_lastCheckedAt:HH:mm:ss}.";
    }

    private async Task RunAsync()
    {
        ResetCancellation();
        var ct = _cts.Token;
        ErrorMessage = null;
        Detail = null;
        GroupTag = null;
        TpmWarning = null;
        _existingDevice = false;
        try
        {
            Stage = AutopilotFlowStage.Capturing;
            var identity = await Task.Run(_readIdentity, ct);
            SerialNumber = identity.SerialNumber;
            DeviceDescription = $"{identity.Manufacturer} {identity.Model}".Trim();
            _locationName = identity.LocationName;
            OnPropertyChanged(nameof(LocationLabel));

            var hash = await _capture.CaptureAsync(ct);

            // An unreadable layout stays silent; only a hash known to lack TPM 2.0 data warns.
            var inspection = AutopilotHardwareHash.Inspect(hash);
            if (inspection.Decoded && !inspection.PreProvisioningReady)
            {
                LogNoTpmData(_logger, inspection.TpmVersion ?? "none", inspection.HasTpmEkPub);
                TpmWarning = "No TPM 2.0 data was captured, so pre-provisioning and self-deploying will not work for this device. Turn on TPM 2.0 in the firmware, then submit again; the new hash replaces this one.";
            }

            // The proof-of-possession timestamp is checked against server time; WinPE clocks are often wrong.
            Stage = AutopilotFlowStage.Submitting;
            await _clockSync.TrySynchronizeAsync(ct);
            var response = await _gateway.SubmitAutopilotHashAsync(new AutopilotHashSubmission
            {
                SerialNumber = identity.SerialNumber,
                Manufacturer = identity.Manufacturer,
                Model = identity.Model,
                HardwareHash = hash,
                Architecture = MachineArchitecturePlatform.HostArchitecture(),
                LocationId = identity.LocationId,
                LocationName = identity.LocationName,
                ClientVersion = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            }, ct);

            _requestId = response.RequestId;
            _statusToken = response.StatusToken;
            _existingDevice = response.ExistingDevice;
            ReferenceCode = response.ReferenceCode;
            RequestState = response.State;
            var finished = AutopilotRegistrationRequest.IsTerminal(response.State);
            Stage = finished ? AutopilotFlowStage.Finished : AutopilotFlowStage.Submitted;

            // Keep checking quietly, so the decision and its group tag still show if the technician stays on this screen.
            if (!finished)
                StartPolling(delayFirst: true, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Back to start was pressed.
        }
        catch (Exception ex)
        {
            LogFailed(_logger, LoggedFailure.Reason(ex), LoggedFailure.StackTrace(ex));
            ErrorMessage = ex.Message;
            Stage = AutopilotFlowStage.Failed;
        }
    }

    private void StartWaiting()
    {
        if (_statusToken is null)
            return;
        Stage = AutopilotFlowStage.Waiting;
        StartPolling(delayFirst: false, _cts.Token);
    }

    private void StartPolling(bool delayFirst, CancellationToken ct)
    {
        if (_pollTask is { IsCompleted: false } && _pollToken == ct)
            return;
        _pollToken = ct;
        _pollTask = PollAsync(delayFirst, ct);
    }

    private async Task PollAsync(bool delayFirst, CancellationToken ct)
    {
        if (delayFirst && !await DelayAsync(ct))
            return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var status = await _gateway.GetAutopilotStatusAsync(_requestId, _statusToken!, ct);
                _lastCheckedAt = DateTimeOffset.Now;
                _lastPollFailed = false;
                _existingDevice = status.ExistingDevice;
                GroupTag = status.GroupTag;
                RequestState = status.State;
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(Subtitle));

                // An approver can still retry a failed import, so the failure is shown but the checks go on.
                var importFailed = status.State == AutopilotRegistrationState.ImportFailed;
                if (AutopilotRegistrationRequest.IsTerminal(status.State) || importFailed)
                {
                    Detail = status.State switch
                    {
                        AutopilotRegistrationState.Rejected when !string.IsNullOrWhiteSpace(status.RejectionReason) => $"Reason: {status.RejectionReason}",
                        AutopilotRegistrationState.ImportFailed when !string.IsNullOrWhiteSpace(status.ImportErrorName) => $"Intune reported: {status.ImportErrorName}",
                        _ => null,
                    };
                    Stage = AutopilotFlowStage.Finished;
                    OnPropertyChanged(nameof(IsPositiveOutcome));
                    OnPropertyChanged(nameof(IsNegativeOutcome));
                    if (!importFailed)
                        return;
                }
                else if (Stage == AutopilotFlowStage.Finished)
                {
                    // The approver retried the failed import; follow it like the first wait.
                    Detail = null;
                    Stage = AutopilotFlowStage.Waiting;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Keep waiting through transient outages; the operator can always go back.
                LogPollFailed(_logger, LoggedFailure.Reason(ex), LoggedFailure.StackTrace(ex));
                _lastPollFailed = true;
                OnPropertyChanged(nameof(Subtitle));
            }

            if (!await DelayAsync(ct))
                return;
        }
    }

    private async Task<bool> DelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(_pollInterval, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void GoBack()
    {
        _cts.Cancel();
        _navigateBack();
    }

    private void ResetCancellation()
    {
        _cts.Cancel();
        _cts.Dispose();
        _cts = new CancellationTokenSource();
    }

    /// <summary>Cancels any in-flight capture, submission, or polling.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Autopilot registration failed before the request was submitted: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason, Exception? ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Autopilot hardware hash has no usable TPM 2.0 data (TPM version {TpmVersion}, endorsement key present {HasEkPub}).")]
    private static partial void LogNoTpmData(ILogger logger, string tpmVersion, bool hasEkPub);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Autopilot status check failed, retrying: {Reason}")]
    private static partial void LogPollFailed(ILogger logger, string reason, Exception? ex);

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
