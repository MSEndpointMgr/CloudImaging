using System.Security.Cryptography;
using System.Text;
using Azure;
using CloudImaging.Contracts.Enums;
using CloudImaging.Contracts.Models;
using CloudImaging.ImagingCoreApi.Repositories;
using Microsoft.Extensions.Logging;

namespace CloudImaging.ImagingCoreApi.Services;

/// <summary>Result of an Autopilot registration operation, used to distinguish success from the various failure modes.</summary>
public enum AutopilotOutcome
{
    /// <summary>The operation completed successfully.</summary>
    Ok,
    /// <summary>The requested registration request does not exist.</summary>
    NotFound,
    /// <summary>The request was changed concurrently (ETag mismatch) or is in the wrong state for the requested action.</summary>
    Conflict,
    /// <summary>The supplied input failed validation.</summary>
    Invalid,
    /// <summary>Autopilot self-registration is turned off in the portal configuration.</summary>
    Disabled,
    /// <summary>The call to Microsoft Graph failed.</summary>
    GraphFailed,
}

/// <summary>Outcome wrapper for an Autopilot registration operation, carrying either a value or an error message.</summary>
/// <param name="Outcome">Which outcome occurred.</param>
/// <param name="Value">The resulting value when <paramref name="Outcome"/> is <see cref="AutopilotOutcome.Ok"/>.</param>
/// <param name="Error">A human-readable error message when <paramref name="Outcome"/> is not <see cref="AutopilotOutcome.Ok"/>.</param>
public sealed record AutopilotResult<T>(AutopilotOutcome Outcome, T? Value = default, string? Error = null);

/// <summary>Factory helpers for constructing <see cref="AutopilotResult{T}"/> instances.</summary>
public static class AutopilotResult
{
    /// <summary>Creates a successful result carrying <paramref name="value"/>.</summary>
    public static AutopilotResult<T> Ok<T>(T value) => new(AutopilotOutcome.Ok, value);
    /// <summary>Creates a failed result with the given <paramref name="outcome"/> and <paramref name="error"/> message.</summary>
    public static AutopilotResult<T> Fail<T>(AutopilotOutcome outcome, string error) => new(outcome, default, error);
}

/// <summary>
/// Owns the Autopilot registration lifecycle: device submission, approver decisions, the Graph
/// import and its asynchronous completion. Every state change goes through an ETag-guarded replace
/// so two approvers, or an approver and the timer, can never act on the same request twice.
/// </summary>
public sealed partial class AutopilotRegistrationService
{
    internal static readonly TimeSpan ImportTimeout = TimeSpan.FromMinutes(60);
    internal static readonly TimeSpan ImportStartTimeout = TimeSpan.FromMinutes(10);
    internal const int MaxHashLength = 16_384;
    internal const int MaxReasonLength = 500;
    private const string ReferenceAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly AutopilotRegistrationRepository _requests;
    private readonly AutopilotGroupTagRepository _groupTags;
    private readonly LocationRepository _locations;
    private readonly RegionConfigurationRepository _regions;
    private readonly PortalConfigurationRepository _config;
    private readonly AutopilotGraphClient _graph;
    private readonly TimeProvider _time;
    private readonly ILogger<AutopilotRegistrationService> _logger;

    /// <param name="requests">Autopilot registration request repository.</param>
    /// <param name="groupTags">Autopilot group tag definition repository.</param>
    /// <param name="locations">Location catalog repository, used to resolve region/country for group tag options.</param>
    /// <param name="regions">Region configuration, used to derive a location's region from its country.</param>
    /// <param name="config">Portal configuration repository, used to check whether registration is enabled and retention settings.</param>
    /// <param name="graph">Microsoft Graph client used to import approved devices into Autopilot.</param>
    /// <param name="logger">Logger for this service.</param>
    /// <param name="time">Optional time provider override for deterministic testing; defaults to <see cref="TimeProvider.System"/>.</param>
    public AutopilotRegistrationService(
        AutopilotRegistrationRepository requests,
        AutopilotGroupTagRepository groupTags,
        LocationRepository locations,
        RegionConfigurationRepository regions,
        PortalConfigurationRepository config,
        AutopilotGraphClient graph,
        ILogger<AutopilotRegistrationService> logger,
        TimeProvider? time = null)
    {
        _requests = requests;
        _groupTags = groupTags;
        _locations = locations;
        _regions = regions;
        _config = config;
        _graph = graph;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Returns whether Autopilot self-registration is currently enabled in the portal configuration.</summary>
    public async Task<bool> IsEnabledAsync(CancellationToken ct) =>
        (await _config.GetAsync(ct)).AutopilotRegistrationEnabled;

    // ── Device submission ────────────────────────────────────────────────────

    /// <summary>Submits a device hardware hash for Autopilot registration, creating or refreshing a pending request.</summary>
    public async Task<AutopilotResult<AutopilotSubmissionResponse>> SubmitAsync(AutopilotHashSubmission submission, CancellationToken ct)
    {
        var config = await _config.GetAsync(ct);
        if (!config.AutopilotRegistrationEnabled)
        {
            return AutopilotResult.Fail<AutopilotSubmissionResponse>(AutopilotOutcome.Disabled, "Autopilot registration is turned off in the portal.");
        }

        var validationError = ValidateSubmission(submission);
        if (validationError is not null)
        {
            return AutopilotResult.Fail<AutopilotSubmissionResponse>(AutopilotOutcome.Invalid, validationError);
        }

        var now = _time.GetUtcNow();
        var statusToken = NewStatusToken();
        var statusTokenHash = HashStatusToken(statusToken);
        var serial = submission.SerialNumber.Trim();
        var expiresAt = now.AddDays(config.AutopilotPendingExpiryDays);

        // Read from the hash itself, not trusted from the device, so the approver sees what Intune will get.
        var inspection = AutopilotHardwareHash.Inspect(submission.HardwareHash);
        var tpmVersion = inspection.Decoded ? inspection.TpmVersion : null;
        bool? preProvisioningReady = inspection.Decoded ? inspection.PreProvisioningReady : null;

        // A device resubmitting while its request is still open refreshes that request instead of queueing a duplicate.
        (AutopilotRegistrationRequest Request, ETag ETag)? open = null;
        await foreach (var candidate in _requests.ListBySerialAsync(serial, ct))
        {
            if (!AutopilotRegistrationRequest.IsTerminal(candidate.Request.State)
                && string.Equals(candidate.Request.Manufacturer, submission.Manufacturer.Trim(), StringComparison.OrdinalIgnoreCase)
                && (open is null || candidate.Request.SubmittedAt > open.Value.Request.SubmittedAt))
            {
                open = candidate;
            }
        }

        if (open is { } existing)
        {
            var refreshed = existing.Request.State == AutopilotRegistrationState.Importing
                ? existing.Request with { StatusTokenHash = statusTokenHash, UpdatedAt = now }
                : existing.Request with
                {
                    State = AutopilotRegistrationState.PendingApproval,
                    HardwareHash = existing.Request.ExistingDevice ? null : submission.HardwareHash.Trim(),
                    StatusTokenHash = statusTokenHash,
                    Model = submission.Model.Trim(),
                    Architecture = submission.Architecture ?? MachineArchitecture.X64,
                    LocationId = submission.LocationId,
                    LocationName = submission.LocationName,
                    ClientVersion = submission.ClientVersion,
                    TpmVersion = tpmVersion,
                    PreProvisioningReady = preProvisioningReady,
                    SubmittedAt = now,
                    UpdatedAt = now,
                    ExpiresAt = expiresAt,
                    GroupTag = null,
                    GroupTagDefinitionId = null,
                    DecidedByUpn = null,
                    DecidedByObjectId = null,
                    DecidedAt = null,
                    ImportedIdentityId = null,
                    ImportStartedAt = null,
                    ImportErrorCode = null,
                    ImportErrorName = null,
                };

            if (await _requests.TryReplaceAsync(refreshed, existing.ETag, ct) is null)
            {
                return AutopilotResult.Fail<AutopilotSubmissionResponse>(AutopilotOutcome.Conflict, "The request changed while it was being resubmitted. Try again.");
            }

            LogResubmitted(_logger, refreshed.RequestId, refreshed.ReferenceCode);
            return AutopilotResult.Ok(ToSubmissionResponse(refreshed, statusToken));
        }

        AutopilotDeviceRecord? registered = null;
        try
        {
            registered = await _graph.FindDeviceAsync(serial, ct);
        }
        catch (Exception ex) when (IsGraphFailure(ex))
        {
            // The approver can still see a failed import, so a lookup outage must not block the submission.
            LogRegisteredLookupFailed(_logger, ex, serial);
        }

        // A device already in Autopilot only needs an approver when there is a group tag to give it.
        var tagOnly = registered is not null && (await _groupTags.ListAsync(ct)).Count > 0;

        var request = new AutopilotRegistrationRequest
        {
            RequestId = Guid.NewGuid(),
            ReferenceCode = NewReferenceCode(),
            SerialNumber = serial,
            Manufacturer = submission.Manufacturer.Trim(),
            Model = submission.Model.Trim(),
            Architecture = submission.Architecture ?? MachineArchitecture.X64,
            LocationId = submission.LocationId,
            LocationName = submission.LocationName,
            HardwareHash = registered is null ? submission.HardwareHash.Trim() : null,
            StatusTokenHash = statusTokenHash,
            State = registered is null || tagOnly ? AutopilotRegistrationState.PendingApproval : AutopilotRegistrationState.AlreadyRegistered,
            ExistingDevice = registered is not null,
            PreviousGroupTag = registered?.GroupTag,
            SubmittedAt = now,
            UpdatedAt = now,
            ExpiresAt = expiresAt,
            ClientVersion = submission.ClientVersion,
            TpmVersion = tpmVersion,
            PreProvisioningReady = preProvisioningReady,
        };

        await _requests.AddAsync(request, ct);
        LogSubmitted(_logger, request.RequestId, request.ReferenceCode, request.State);
        return AutopilotResult.Ok(ToSubmissionResponse(request, statusToken));
    }

    /// <summary>Returns the device-visible status of a registration request if <paramref name="statusToken"/> matches, otherwise null.</summary>
    public async Task<AutopilotRegistrationStatus?> GetDeviceStatusAsync(Guid requestId, string statusToken, CancellationToken ct)
    {
        var found = await _requests.GetAsync(requestId, ct);
        if (found is not { } entry || !StatusTokenMatches(entry.Request.StatusTokenHash, statusToken))
        {
            return null;
        }

        var r = entry.Request;
        return new AutopilotRegistrationStatus
        {
            RequestId = r.RequestId,
            ReferenceCode = r.ReferenceCode,
            State = r.State,
            GroupTag = r.GroupTag,
            ExistingDevice = r.ExistingDevice,
            RejectionReason = r.RejectionReason,
            ImportErrorName = r.ImportErrorName,
            UpdatedAt = r.UpdatedAt,
        };
    }

    // ── Portal queries ───────────────────────────────────────────────────────

    /// <summary>The approval queue: every request that still needs an approver or is still importing, oldest first.</summary>
    public async Task<List<AutopilotRegistrationRequest>> ListOpenAsync(CancellationToken ct)
    {
        var results = new List<AutopilotRegistrationRequest>();
        await foreach (var (request, _) in _requests.ListAsync(ct))
        {
            if (!AutopilotRegistrationRequest.IsTerminal(request.State))
            {
                results.Add(request);
            }
        }

        results.Sort((a, b) => a.SubmittedAt.CompareTo(b.SubmittedAt));
        return results;
    }

    /// <summary>Handled requests closed within [<paramref name="from"/>, <paramref name="to"/>], newest first, for the audit report.</summary>
    public async Task<List<AutopilotRegistrationRequest>> ListHandledAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var results = new List<AutopilotRegistrationRequest>();
        await foreach (var (request, _) in _requests.ListAsync(ct))
        {
            // A handled request is never modified again, so UpdatedAt is when it was closed.
            if (AutopilotRegistrationRequest.IsTerminal(request.State) && request.UpdatedAt >= from && request.UpdatedAt <= to)
            {
                results.Add(request);
            }
        }

        results.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
        return results;
    }

    /// <summary>Returns the operator-facing detail view of a registration request, including group tag options, or null if not found.</summary>
    public async Task<AutopilotRegistrationDetail?> GetDetailAsync(Guid requestId, CancellationToken ct)
    {
        var found = await _requests.GetAsync(requestId, ct);
        if (found is not { } entry)
        {
            return null;
        }

        var config = await _config.GetAsync(ct);
        var (locationName, region, country) = await ResolveLocationAsync(entry.Request, ct);
        var definitions = await _groupTags.ListAsync(ct);

        return new AutopilotRegistrationDetail
        {
            Request = entry.Request,
            GroupTagRequired = config.AutopilotGroupTagRequired,
            LocationRegion = region,
            LocationCountryCode = country,
            GroupTagOptions = definitions.Select(d => ToOption(d, locationName, region, country)).ToList(),
        };
    }

    // ── Approver decisions ───────────────────────────────────────────────────

    /// <summary>Approves a pending registration request and starts the Autopilot Graph import.</summary>
    public async Task<AutopilotResult<AutopilotRegistrationRequest>> ApproveAsync(Guid requestId, AutopilotDecision decision, CancellationToken ct)
    {
        var found = await _requests.GetAsync(requestId, ct);
        if (found is not { } entry)
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.NotFound, "Request not found.");
        }

        if (entry.Request.State != AutopilotRegistrationState.PendingApproval)
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.Conflict, $"The request is {entry.Request.State} and can no longer be approved.");
        }

        if (string.IsNullOrWhiteSpace(entry.Request.HardwareHash) && !entry.Request.ExistingDevice)
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.Conflict, "The request has no hardware hash. Ask the technician to submit the device again.");
        }

        var config = await _config.GetAsync(ct);
        var (groupTag, tagError) = await ResolveDecisionTagAsync(entry.Request, decision, config, ct);
        if (tagError is not null)
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.Invalid, tagError);
        }

        var now = _time.GetUtcNow();
        var claimed = entry.Request with
        {
            State = AutopilotRegistrationState.Importing,
            GroupTag = groupTag,
            GroupTagDefinitionId = decision.GroupTagDefinitionId,
            DecidedByUpn = decision.DecidedByUpn,
            DecidedByObjectId = decision.DecidedByObjectId,
            DecidedAt = now,
            UpdatedAt = now,
            ImportStartedAt = now,
            ImportAttempts = entry.Request.ImportAttempts + 1,
            ImportedIdentityId = null,
            ImportErrorCode = null,
            ImportErrorName = null,
        };

        var etag = await _requests.TryReplaceAsync(claimed, entry.ETag, ct);
        if (etag is null)
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.Conflict, "Someone else acted on this request. Refresh and try again.");
        }

        LogApproved(_logger, claimed.RequestId, decision.DecidedByUpn, groupTag ?? "(none)");
        return await StartAsync(claimed, etag.Value, config, ct);
    }

    /// <summary>Retries a previously failed import or group tag change, with the group tag the approver picks now, recorded as their decision.</summary>
    public async Task<AutopilotResult<AutopilotRegistrationRequest>> RetryAsync(Guid requestId, AutopilotDecision decision, CancellationToken ct)
    {
        var found = await _requests.GetAsync(requestId, ct);
        if (found is not { } entry)
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.NotFound, "Request not found.");
        }

        if (entry.Request.State != AutopilotRegistrationState.ImportFailed || (string.IsNullOrWhiteSpace(entry.Request.HardwareHash) && !entry.Request.ExistingDevice))
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.Conflict, $"Only a failed import can be retried. The request is {entry.Request.State}.");
        }

        var config = await _config.GetAsync(ct);
        var (groupTag, tagError) = await ResolveDecisionTagAsync(entry.Request, decision, config, ct);
        if (tagError is not null)
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.Invalid, tagError);
        }

        var now = _time.GetUtcNow();

        // The retry applies the group tag picked now, so whoever retries is the one the history must name.
        var claimed = entry.Request with
        {
            State = AutopilotRegistrationState.Importing,
            GroupTag = groupTag,
            GroupTagDefinitionId = decision.GroupTagDefinitionId,
            DecidedByUpn = decision.DecidedByUpn,
            DecidedByObjectId = decision.DecidedByObjectId,
            DecidedAt = now,
            UpdatedAt = now,
            ImportStartedAt = now,
            ImportAttempts = entry.Request.ImportAttempts + 1,
            ImportedIdentityId = null,
            ImportErrorCode = null,
            ImportErrorName = null,
        };

        var etag = await _requests.TryReplaceAsync(claimed, entry.ETag, ct);
        if (etag is null)
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.Conflict, "Someone else acted on this request. Refresh and try again.");
        }

        LogRetried(_logger, claimed.RequestId, decision.DecidedByUpn);
        return await StartAsync(claimed, etag.Value, config, ct);
    }

    /// <summary>Rejects a pending or failed registration request.</summary>
    public async Task<AutopilotResult<AutopilotRegistrationRequest>> RejectAsync(Guid requestId, AutopilotDecision decision, CancellationToken ct)
    {
        var found = await _requests.GetAsync(requestId, ct);
        if (found is not { } entry)
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.NotFound, "Request not found.");
        }

        if (entry.Request.State is not (AutopilotRegistrationState.PendingApproval or AutopilotRegistrationState.ImportFailed))
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.Conflict, $"The request is {entry.Request.State} and can no longer be rejected.");
        }

        var reason = decision.Reason?.Trim();
        if (reason is { Length: > MaxReasonLength })
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.Invalid, $"The reason is limited to {MaxReasonLength} characters.");
        }

        var now = _time.GetUtcNow();
        var rejected = entry.Request with
        {
            State = AutopilotRegistrationState.Rejected,
            HardwareHash = null,
            RejectionReason = string.IsNullOrEmpty(reason) ? null : reason,
            DecidedByUpn = decision.DecidedByUpn,
            DecidedByObjectId = decision.DecidedByObjectId,
            DecidedAt = now,
            UpdatedAt = now,
        };

        if (await _requests.TryReplaceAsync(rejected, entry.ETag, ct) is null)
        {
            return AutopilotResult.Fail<AutopilotRegistrationRequest>(AutopilotOutcome.Conflict, "Someone else acted on this request. Refresh and try again.");
        }

        LogRejected(_logger, rejected.RequestId, decision.DecidedByUpn);
        return AutopilotResult.Ok(rejected);
    }

    // ── Background processing ────────────────────────────────────────────────

    /// <summary>
    /// Advances in-flight imports, expires undecided requests and deletes handled requests older
    /// than the retention period. Returns how many requests changed or were deleted.
    /// </summary>
    public async Task<int> ProcessAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var config = await _config.GetAsync(ct);
        var retentionCutoff = now.AddDays(-config.AutopilotRetentionDays);
        var changed = 0;
        var purged = 0;
        var anyImported = false;

        var open = new List<(AutopilotRegistrationRequest Request, ETag ETag)>();
        var stale = new List<(AutopilotRegistrationRequest Request, ETag ETag)>();
        await foreach (var entry in _requests.ListAsync(ct))
        {
            if (!AutopilotRegistrationRequest.IsTerminal(entry.Request.State))
            {
                open.Add(entry);
            }
            else if (entry.Request.UpdatedAt < retentionCutoff)
            {
                stale.Add(entry);
            }
        }

        foreach (var (request, etag) in stale)
        {
            if (await _requests.TryDeleteAsync(request.RequestId, etag, ct))
            {
                purged++;
            }
        }

        if (purged > 0)
        {
            LogPurged(_logger, purged, config.AutopilotRetentionDays);
        }

        foreach (var (request, etag) in open)
        {
            AutopilotRegistrationRequest? updated = request.State switch
            {
                AutopilotRegistrationState.PendingApproval or AutopilotRegistrationState.ImportFailed when request.ExpiresAt <= now =>
                    request with { State = AutopilotRegistrationState.Expired, HardwareHash = null, UpdatedAt = now },
                AutopilotRegistrationState.Importing => await AdvanceImportAsync(request, config, now, ct),
                _ => null,
            };

            if (updated is null || await _requests.TryReplaceAsync(updated, etag, ct) is null)
            {
                continue;
            }

            changed++;
            anyImported |= updated.State is AutopilotRegistrationState.Imported or AutopilotRegistrationState.GroupTagUpdated;
            LogStateAdvanced(_logger, updated.RequestId, request.State, updated.State);
        }

        if (anyImported)
        {
            try
            {
                await _graph.SyncAsync(ct);
            }
            catch (Exception ex) when (IsGraphFailure(ex))
            {
                // Intune throttles sync to roughly once per ten minutes; the device still appears on the next scheduled sync.
                LogSyncFailed(_logger, ex);
            }
        }

        return changed + purged;
    }

    private async Task<AutopilotRegistrationRequest?> AdvanceImportAsync(AutopilotRegistrationRequest request, PortalConfiguration config, DateTimeOffset now, CancellationToken ct)
    {
        var started = request.ImportStartedAt ?? request.UpdatedAt;
        if (request.ImportedIdentityId is null)
        {
            // The approval request died between claiming the request and storing the Graph import id.
            return now - started > ImportStartTimeout
                ? Failed(request, config, now, null, "The import did not start. Retry the import.")
                : null;
        }

        AutopilotImportStatus status;
        try
        {
            status = await _graph.GetImportStatusAsync(request.ImportedIdentityId, ct);
        }
        catch (Exception ex) when (IsGraphFailure(ex))
        {
            LogImportStatusFailed(_logger, ex, request.RequestId);
            return now - started > ImportTimeout
                ? Failed(request, config, now, null, "Intune did not report the import result in time.")
                : null;
        }

        if (status.IsComplete)
        {
            await TryDeleteImportAsync(request.ImportedIdentityId, ct);
            return request with
            {
                State = AutopilotRegistrationState.Imported,
                HardwareHash = null,
                ImportCompletedAt = now,
                ImportedIdentityId = null,
                UpdatedAt = now,
            };
        }

        if (status.IsError)
        {
            await TryDeleteImportAsync(request.ImportedIdentityId, ct);

            // Intune reports a device that is already registered in this tenant as an import error; it is the outcome the approver wanted.
            if (string.Equals(status.ErrorName, "ZtdDeviceAlreadyAssigned", StringComparison.OrdinalIgnoreCase))
            {
                var existing = request with { ExistingDevice = true, HardwareHash = null, ImportedIdentityId = null };

                // The approver chose a tag, so the existing record must carry it too.
                if (request.GroupTag is not null)
                {
                    return await ApplyGroupTagAsync(existing, config, now, ct);
                }

                return existing with
                {
                    State = AutopilotRegistrationState.AlreadyRegistered,
                    ImportCompletedAt = now,
                    UpdatedAt = now,
                };
            }

            return Failed(request, config, now, status.ErrorCode, status.ErrorName ?? "Intune rejected the import.");
        }

        if (now - started > ImportTimeout)
        {
            await TryDeleteImportAsync(request.ImportedIdentityId, ct);
            return Failed(request, config, now, null, "Intune did not finish processing the import in time.");
        }

        return null;
    }

    private async Task<AutopilotResult<AutopilotRegistrationRequest>> StartAsync(AutopilotRegistrationRequest claimed, ETag etag, PortalConfiguration config, CancellationToken ct)
    {
        if (!claimed.ExistingDevice)
        {
            return await StartImportAsync(claimed, etag, config, ct);
        }

        var next = await ApplyGroupTagAsync(claimed, config, _time.GetUtcNow(), ct);
        await _requests.TryReplaceAsync(next, etag, ct);
        if (next.State != AutopilotRegistrationState.GroupTagUpdated)
        {
            return new AutopilotResult<AutopilotRegistrationRequest>(AutopilotOutcome.GraphFailed, next, next.ImportErrorName);
        }

        await TrySyncAsync(ct);
        return AutopilotResult.Ok(next);
    }

    /// <summary>Sets the chosen group tag on the device's existing Autopilot record. Graph failures become a retryable failed state.</summary>
    private async Task<AutopilotRegistrationRequest> ApplyGroupTagAsync(AutopilotRegistrationRequest request, PortalConfiguration config, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            var device = await _graph.FindDeviceAsync(request.SerialNumber, ct);
            if (device is null)
            {
                return Failed(request, config, now, null, "The device is no longer registered in Windows Autopilot. Reject this request and submit the device again.");
            }

            await _graph.UpdateGroupTagAsync(device.Id, request.GroupTag!, ct);
            LogGroupTagUpdated(_logger, request.RequestId, device.GroupTag ?? "(none)", request.GroupTag!);
            return request with
            {
                State = AutopilotRegistrationState.GroupTagUpdated,
                PreviousGroupTag = device.GroupTag,
                HardwareHash = null,
                ImportCompletedAt = now,
                UpdatedAt = now,
            };
        }
        catch (Exception ex) when (IsGraphFailure(ex))
        {
            LogImportFailed(_logger, ex, request.RequestId);
            return Failed(request, config, now, null, Truncate(ex.Message, MaxReasonLength));
        }
    }

    private async Task TrySyncAsync(CancellationToken ct)
    {
        try
        {
            await _graph.SyncAsync(ct);
        }
        catch (Exception ex) when (IsGraphFailure(ex))
        {
            LogSyncFailed(_logger, ex);
        }
    }

    /// <summary>
    /// The group tag for an approve or retry decision. An existing Autopilot device always needs
    /// one, since changing it is the only thing approval does for it.
    /// </summary>
    private async Task<(string? Tag, string? Error)> ResolveDecisionTagAsync(AutopilotRegistrationRequest request, AutopilotDecision decision, PortalConfiguration config, CancellationToken ct)
    {
        if (decision.GroupTagDefinitionId is not { } definitionId)
        {
            return request.ExistingDevice ? (null, "Choose the group tag to set on this device.")
                : config.AutopilotGroupTagRequired ? (null, "A group tag is required.")
                : (null, null);
        }

        var definition = await _groupTags.GetAsync(definitionId, ct);
        if (definition is null)
        {
            return (null, "The selected group tag no longer exists.");
        }

        var (locationName, region, country) = await ResolveLocationAsync(request, ct);
        var option = ToOption(definition, locationName, region, country);
        return option.ResolvedValue is null
            ? (null, option.UnavailableReason ?? "The selected group tag cannot be used for this device.")
            : (option.ResolvedValue, null);
    }

    private async Task<AutopilotResult<AutopilotRegistrationRequest>> StartImportAsync(AutopilotRegistrationRequest claimed, ETag etag, PortalConfiguration config, CancellationToken ct)
    {
        AutopilotRegistrationRequest next;
        AutopilotResult<AutopilotRegistrationRequest> result;
        try
        {
            var importId = await _graph.ImportAsync(claimed.SerialNumber, claimed.HardwareHash!, claimed.GroupTag, ct);
            next = claimed with { ImportedIdentityId = importId };
            result = AutopilotResult.Ok(next);
        }
        catch (Exception ex) when (IsGraphFailure(ex))
        {
            LogImportFailed(_logger, ex, claimed.RequestId);
            next = Failed(claimed, config, _time.GetUtcNow(), null, Truncate(ex.Message, MaxReasonLength));
            result = new AutopilotResult<AutopilotRegistrationRequest>(AutopilotOutcome.GraphFailed, next, next.ImportErrorName);
        }

        // If this write loses a race the timer reports the start timeout, which the approver can retry.
        await _requests.TryReplaceAsync(next, etag, ct);
        return result;
    }

    private static AutopilotRegistrationRequest Failed(AutopilotRegistrationRequest request, PortalConfiguration config, DateTimeOffset now, string? code, string name) =>
        request with
        {
            State = AutopilotRegistrationState.ImportFailed,
            ImportedIdentityId = null,
            ImportErrorCode = code,
            ImportErrorName = name,
            UpdatedAt = now,
            ExpiresAt = now.AddDays(config.AutopilotPendingExpiryDays),
        };

    private async Task TryDeleteImportAsync(string importedIdentityId, CancellationToken ct)
    {
        try
        {
            await _graph.DeleteImportAsync(importedIdentityId, ct);
        }
        catch (Exception ex) when (IsGraphFailure(ex))
        {
            // A leftover import record is harmless; Intune purges processed records on its own.
            LogImportCleanupFailed(_logger, ex, importedIdentityId);
        }
    }

    private async Task<(string? Name, string? Region, string? Country)> ResolveLocationAsync(AutopilotRegistrationRequest request, CancellationToken ct)
    {
        var location = request.LocationId is { } id ? await _locations.GetByIdAsync(id, ct) : null;
        if (location is null)
        {
            return (request.LocationName, null, null);
        }

        var regions = await _regions.GetAsync(ct);
        return (location.Name, regions.EffectiveRegion(location), location.CountryCode);
    }

    internal static AutopilotGroupTagOption ToOption(AutopilotGroupTagDefinition definition, string? locationName, string? region, string? country)
    {
        string? value;
        string? reason;
        if (definition.Kind == AutopilotGroupTagKind.Static)
        {
            reason = AutopilotGroupTagTemplate.ValidateResolvedValue(definition.Value);
            value = reason is null ? definition.Value : null;
        }
        else
        {
            (value, reason) = AutopilotGroupTagTemplate.Resolve(definition.Value, locationName, region, country);
        }

        return new AutopilotGroupTagOption
        {
            DefinitionId = definition.Id,
            Name = definition.Name,
            Kind = definition.Kind,
            Value = definition.Value,
            ResolvedValue = value,
            UnavailableReason = reason,
        };
    }

    internal static string? ValidateSubmission(AutopilotHashSubmission submission)
    {
        if (string.IsNullOrWhiteSpace(submission.SerialNumber) || string.Equals(submission.SerialNumber.Trim(), "UNKNOWN", StringComparison.OrdinalIgnoreCase))
        {
            return "The device serial number could not be read. Autopilot requires a serial number.";
        }

        if (string.IsNullOrWhiteSpace(submission.Manufacturer) || string.IsNullOrWhiteSpace(submission.Model))
        {
            return "Manufacturer and model are required.";
        }

        var hash = submission.HardwareHash?.Trim();
        if (string.IsNullOrEmpty(hash) || hash.Length > MaxHashLength)
        {
            return "The hardware hash is missing or too large.";
        }

        var buffer = new byte[hash.Length];
        return Convert.TryFromBase64String(hash, buffer, out _) ? null : "The hardware hash is not valid Base64.";
    }

    internal static string HashStatusToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal static bool StatusTokenMatches(string? storedHash, string? presentedToken)
    {
        if (string.IsNullOrEmpty(storedHash) || string.IsNullOrEmpty(presentedToken))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(storedHash),
            Encoding.ASCII.GetBytes(HashStatusToken(presentedToken)));
    }

    private static string NewStatusToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string NewReferenceCode() =>
        "AP-" + RandomNumberGenerator.GetString(ReferenceAlphabet, 5);

    private static AutopilotSubmissionResponse ToSubmissionResponse(AutopilotRegistrationRequest request, string statusToken) => new()
    {
        RequestId = request.RequestId,
        ReferenceCode = request.ReferenceCode,
        State = request.State,
        StatusToken = statusToken,
        ExistingDevice = request.ExistingDevice,
        ExpiresAt = request.ExpiresAt,
    };

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static bool IsGraphFailure(Exception ex) =>
        ex is AutopilotGraphException or HttpRequestException or Azure.Identity.AuthenticationFailedException or RequestFailedException;

    [LoggerMessage(Level = LogLevel.Information, Message = "Autopilot request {RequestId} ({ReferenceCode}) submitted in state {State}.")]
    private static partial void LogSubmitted(ILogger logger, Guid requestId, string referenceCode, AutopilotRegistrationState state);

    [LoggerMessage(Level = LogLevel.Information, Message = "Autopilot request {RequestId} ({ReferenceCode}) resubmitted by the device.")]
    private static partial void LogResubmitted(ILogger logger, Guid requestId, string referenceCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not check whether serial {SerialNumber} is already registered in Autopilot.")]
    private static partial void LogRegisteredLookupFailed(ILogger logger, Exception ex, string serialNumber);

    [LoggerMessage(Level = LogLevel.Information, Message = "Autopilot request {RequestId} approved by {DecidedBy} with group tag {GroupTag}.")]
    private static partial void LogApproved(ILogger logger, Guid requestId, string decidedBy, string groupTag);

    [LoggerMessage(Level = LogLevel.Information, Message = "Autopilot request {RequestId} retried by {DecidedBy}.")]
    private static partial void LogRetried(ILogger logger, Guid requestId, string decidedBy);

    [LoggerMessage(Level = LogLevel.Information, Message = "Autopilot request {RequestId} changed the existing device's group tag from {PreviousGroupTag} to {GroupTag}.")]
    private static partial void LogGroupTagUpdated(ILogger logger, Guid requestId, string previousGroupTag, string groupTag);

    [LoggerMessage(Level = LogLevel.Information, Message = "Autopilot request {RequestId} rejected by {DecidedBy}.")]
    private static partial void LogRejected(ILogger logger, Guid requestId, string decidedBy);

    [LoggerMessage(Level = LogLevel.Error, Message = "Autopilot import for request {RequestId} failed to start.")]
    private static partial void LogImportFailed(ILogger logger, Exception ex, Guid requestId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the Autopilot import status for request {RequestId}.")]
    private static partial void LogImportStatusFailed(ILogger logger, Exception ex, Guid requestId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete Autopilot import record {ImportedIdentityId}.")]
    private static partial void LogImportCleanupFailed(ILogger logger, Exception ex, string importedIdentityId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Autopilot device sync request failed.")]
    private static partial void LogSyncFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Autopilot request {RequestId} moved from {From} to {To}.")]
    private static partial void LogStateAdvanced(ILogger logger, Guid requestId, AutopilotRegistrationState from, AutopilotRegistrationState to);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} handled Autopilot requests older than the {RetentionDays}-day retention period.")]
    private static partial void LogPurged(ILogger logger, int count, int retentionDays);
}
