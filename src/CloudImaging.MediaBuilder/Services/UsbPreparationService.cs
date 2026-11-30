using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CloudImaging.Contracts.Models;
using Microsoft.Extensions.Logging;

namespace CloudImaging.MediaBuilder.Services;

/// <summary>One step of USB preparation as the progress card shows it.</summary>
/// <param name="Step">The step, for example "Partitioning USB device".</param>
/// <param name="Detail">The part of the step in progress, or null.</param>
/// <param name="Percent">Progress of the work <see cref="UsbPreparationService"/> does, 0-100; the caller places it in its own bar.</param>
/// <param name="DriverBytesCopied">Driver bytes copied so far while driver sets are copied, in the order the files were given.</param>
public sealed record UsbPreparationProgress(string Step, string? Detail, int Percent, long? DriverBytesCopied = null);

/// <summary>
/// Orchestrates the destructive half of the "Prepare USB Storage Device" workflow (T070, T071,
/// FR-055, FR-057) — partitioning the disk (<see cref="UsbPartitionProvisioningService"/>,
/// diskpart.exe) and deploying/activating the boot image
/// (<see cref="BootImageDeploymentService"/>, bootsect.exe) — transparently elevating when
/// required, exactly like <see cref="BootImageGenerationService.GenerateElevatedAsync"/> does
/// for DISM image mounting.
///
/// diskpart.exe (clean/convert/format/assign) and bootsect.exe (MBR write) both require
/// Administrator privileges. The main Media Builder process must stay non-elevated because
/// Entra ID sign-in relies on MSAL's Windows broker (WAM), which does not work reliably from an
/// elevated process. To reconcile this, when the current process is NOT elevated,
/// <see cref="PrepareElevatedAsync"/> relaunches this same executable elevated (one UAC prompt)
/// as a short-lived worker that performs only the partition/deploy/manifest work, streaming
/// progress back via small IPC files — the same file-based handshake used by
/// <see cref="BootImageGenerationService.RunElevatedChildProcessAsync"/>. The boot image itself
/// must already be downloaded to a local path before calling this (network/Operator API calls
/// must happen in the non-elevated parent, same reasoning as the WAM broker constraint above).
///
/// UI code should call <see cref="PrepareElevatedAsync"/> instead of <see cref="PrepareAsync"/>.
/// </summary>
public sealed partial class UsbPreparationService
{
    /// <summary>
    /// Prefix for the per-run IPC directory created under <c>%TEMP%</c> by
    /// <see cref="RunElevatedChildProcessAsync"/>. Shared with <see cref="CleanupOrphanedIpcDirs"/>
    /// so both stay in sync — mirrors <c>BootImageGenerationService.ElevatedIpcDirPrefix</c>.
    /// </summary>
    private const string ElevatedIpcDirPrefix = "ci-usbprep-elevated-";

    /// <summary>Hidden CLI switch used to relaunch this same executable elevated (see <see cref="PrepareElevatedAsync"/>).</summary>
    public const string ElevatedWorkerArg = "--elevated-prepare-usb";

    private readonly ILogger<UsbPreparationService> _logger;
    private readonly UsbPartitionProvisioningService _provisioner;
    private readonly BootImageDeploymentService _deployer;
    private readonly Func<bool> _isElevated;
    private readonly Func<string, string, Process> _startElevatedProcess;

    /// <summary>Raised as preparation progresses, in this process or relayed from the elevated worker.</summary>
    public event EventHandler<UsbPreparationProgress>? ProgressChanged;

    // Shares of this service's 0-100: partitioning is quick and its time does not depend on size.
    private const int PartitionEnd = 10;
    private const int CopyEnd = 98;

    // Mounting the image and writing its boot files take about as long as copying this much more.
    private const long BootFilesWeightBytes = 256L * 1024 * 1024;

    /// <param name="logger">Logger for this service's diagnostic output.</param>
    /// <param name="provisioner">Partitions the target USB disk.</param>
    /// <param name="deployer">Deploys the boot image WIM onto the partitioned disk.</param>
    /// <param name="isElevatedOverride">Test seam. Defaults to a real check of the current process token.</param>
    /// <param name="startElevatedProcessOverride">Test seam. Defaults to a real "runas"-elevated <see cref="Process"/> launch.</param>
    public UsbPreparationService(
        ILogger<UsbPreparationService> logger,
        UsbPartitionProvisioningService provisioner,
        BootImageDeploymentService deployer,
        Func<bool>? isElevatedOverride = null,
        Func<string, string, Process>? startElevatedProcessOverride = null)
    {
        _logger                = logger;
        _provisioner           = provisioner;
        _deployer              = deployer;
        _isElevated            = isElevatedOverride ?? ElevationHelper.IsElevated;
        _startElevatedProcess  = startElevatedProcessOverride ?? ElevationHelper.StartElevatedProcess;
    }

    /// <summary>Everything the (possibly elevated, separate-process) worker needs — no Operator API/network calls of its own.</summary>
    public sealed record PreparationParams(
        uint DiskNumber,
        long DiskSizeBytes,
        string WimPath,
        string BootImageVersion,
        string SelectedDiskId,
        string BusType,
        bool DiskValidated,
        string ToolVersion,
        string? DiskLabel = null,
        // Location Labels feature (FR): optional site label the technician tagged this USB boot
        // media with in the picker — written into the manifest below so the Client can surface it
        // during device registration. Trailing/optional so this round-trips through the elevated
        // worker's JSON IPC file with no changes needed there.
        Guid? SelectedLocationId = null,
        string? SelectedLocationName = null,
        // Defaults to x64 for callers/tests that predate architecture tracking (todo/arm64-support.md).
        MachineArchitecture Architecture = MachineArchitecture.X64,
        Guid? BootImageId = null,
        bool PreparedForTesting = false,
        BootImageBase BootImageBase = BootImageBase.WindowsPE,
        // Already encrypted to the boot media certificate before elevation, so the IPC file never
        // holds a plain-text Wi-Fi password. Null for Windows PE images.
        string? ManagedWifiEnvelopeBase64 = null,
        // Downloaded and verified before elevation; the worker only copies them to the CACHE partition.
        IReadOnlyList<PreloadDriverFile>? DriverFiles = null,
        IReadOnlyList<UsbPreparationDriverSet>? DriverSets = null);

    /// <summary>Outcome of a successful USB preparation.</summary>
    /// <param name="BootDriveLetter">Drive letter of the deployed WinPE boot partition.</param>
    /// <param name="CacheDriveLetter">Drive letter of the OS image cache partition, if created.</param>
    public sealed record PreparationResult(string BootDriveLetter, string? CacheDriveLetter);

    private sealed record ElevatedPreparationResult(bool Success, string? BootDriveLetter, string? CacheDriveLetter, string? Error);

    /// <summary>
    /// Partitions the USB disk, deploys the boot image, and writes the preparation manifest —
    /// transparently elevating (one UAC prompt) when the current process isn't already
    /// Administrator. When already elevated, calls <see cref="PrepareAsync"/> directly with no
    /// relaunch.
    /// </summary>
    public async Task<PreparationResult> PrepareElevatedAsync(PreparationParams p, CancellationToken ct = default)
    {
        if (_isElevated())
            return await PrepareAsync(p, ct);

        return await RunElevatedChildProcessAsync(p, ct);
    }

    /// <summary>
    /// Performs the actual partition + deploy + manifest work. Always runs elevated (either the
    /// whole process is already elevated, or this IS the elevated worker relaunched by
    /// <see cref="PrepareElevatedAsync"/>).
    /// </summary>
    public async Task<PreparationResult> PrepareAsync(PreparationParams p, CancellationToken ct)
    {
        // Undo mounts an interrupted run left behind before touching the disk; this runs elevated.
        if (MountCleanup.FindOrphanedWorkDirs().Count > 0)
            Report("Cleaning up after an interrupted run", "Discarding what an earlier run left mounted", 0);
        await MountCleanup.SweepAsync();

        await _provisioner.ProvisionAsync(
            p.DiskNumber, p.DiskSizeBytes, (detail, percent) => Report("Partitioning USB device", detail, percent * PartitionEnd / 100), p.DiskLabel, ct);

        // Only the disk just partitioned: any other prepared USB device plugged in has BOOT and CACHE volumes too.
        var bootDrive = _provisioner.FindBootVolumeDriveLetter(p.DiskNumber)
            ?? throw new InvalidOperationException(
                "Could not locate the BOOT partition after provisioning the USB device.");
        var cacheDrive = _provisioner.FindCacheVolumeDriveLetter(p.DiskNumber);

        // Writing the image and copying the drivers both take time in proportion to their size.
        var driverFiles = p.DriverFiles ?? [];
        var driverBytes = driverFiles.Sum(f => f.SizeBytes);
        var deployWeight = new FileInfo(p.WimPath).Length + BootFilesWeightBytes;
        var deployEnd = PartitionEnd + (int)((CopyEnd - PartitionEnd) * (deployWeight / (double)(deployWeight + driverBytes)));

        void OnDeployProgress(object? _, (string Message, int Percent) e) =>
            Report("Writing boot image to USB", e.Message, PartitionEnd + (deployEnd - PartitionEnd) * e.Percent / 100);
        _deployer.ProgressChanged += OnDeployProgress;
        try
        {
            await _deployer.DeployAsync(p.WimPath, bootDrive, p.Architecture, ct);
        }
        finally
        {
            _deployer.ProgressChanged -= OnDeployProgress;
        }

        // Driver files go to the CACHE partition, where the Client looks for them before downloading.
        if (driverFiles.Count > 0)
        {
            if (cacheDrive is null)
            {
                throw new InvalidOperationException("The USB drive has no CACHE partition for the driver sets. Prepare the drive again.");
            }

            const string copyStep = "Copying driver sets to USB";
            Report(copyStep, null, deployEnd, 0);
            await DriverSetPreloadCopier.CopyAsync(Path.Combine(cacheDrive.TrimEnd('\\') + "\\", "CloudImagingCache"), driverFiles, copied =>
                Report(copyStep, null, deployEnd + (int)((CopyEnd - deployEnd) * (driverBytes > 0 ? copied / (double)driverBytes : 1)), copied), ct);
        }

        // T071a/FR-059: persist the preparation manifest to the BOOT partition so the Client
        // can later detect a newer published boot image (T071b/FR-059a).
        const string finishStep = "Finishing USB device";
        var wifiIncluded = p.ManagedWifiEnvelopeBase64 is not null;
        if (wifiIncluded)
        {
            Report(finishStep, "Saving Wi-Fi networks", CopyEnd);
            await BootImageDeploymentService.WriteManagedWifiAsync(bootDrive, Convert.FromBase64String(p.ManagedWifiEnvelopeBase64!), ct);
        }

        Report(finishStep, "Writing the preparation manifest", 99);
        var manifest = new UsbPreparationManifest
        {
            ManifestVersion  = UsbPreparationManifest.ManifestSchemaVersion,
            PreparedAt       = DateTimeOffset.UtcNow,
            ToolVersion      = p.ToolVersion,
            BootImageVersion = p.BootImageVersion,
            BootImageId      = p.BootImageId,
            PreparedForTesting = p.PreparedForTesting,
            SelectedDiskId   = p.SelectedDiskId,
            LocationId       = p.SelectedLocationId,
            LocationName     = p.SelectedLocationName,
            Architecture     = p.Architecture,
            BootImageBase    = p.BootImageBase,
            ManagedWifiIncluded = wifiIncluded,
            PartitionSchema  = new Dictionary<string, object>
            {
                ["bootDriveLetter"]  = bootDrive,
                ["cacheDriveLetter"] = cacheDrive ?? string.Empty,
                ["diskSizeBytes"]    = p.DiskSizeBytes,
            },
            ValidationResults = new Dictionary<string, object>
            {
                ["busType"]        = p.BusType,
                ["diskValidated"]  = p.DiskValidated,
            },
            AutoStartConfigured = true,
            DriverSets = driverFiles.Count > 0 ? p.DriverSets ?? [] : [],
        };
        await _deployer.WriteUsbPreparationManifestAsync(bootDrive, manifest, ct);

        Report("USB device prepared", null, 100);
        LogComplete(_logger, bootDrive);
        return new PreparationResult(bootDrive, cacheDrive);
    }

    private async Task<PreparationResult> RunElevatedChildProcessAsync(PreparationParams p, CancellationToken ct)
    {
        // A previous run's IPC folder is only ever left behind when this (non-elevated) parent
        // process itself was killed/crashed before its own finally block ran. These folders
        // hold nothing but small IPC files, so sweeping them up needs no elevation and is
        // always safe to do up front (mirrors BootImageGenerationService.CleanupOrphanedIpcDirs).
        CleanupOrphanedIpcDirs();

        var ipcDir = Path.Combine(Path.GetTempPath(), $"{ElevatedIpcDirPrefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(ipcDir);
        ElevationHelper.WriteOwnerMarker(ipcDir);
        var paramsFile   = Path.Combine(ipcDir, "params.json");
        var progressFile = Path.Combine(ipcDir, "progress.txt");
        var resultFile   = Path.Combine(ipcDir, "result.json");
        var cancelFile   = Path.Combine(ipcDir, "cancel.flag");

        try
        {
            await File.WriteAllTextAsync(paramsFile, JsonSerializer.Serialize(p), ct);
            File.WriteAllText(progressFile, string.Empty);

            var exePath = Process.GetCurrentProcess().MainModule?.FileName
                ?? throw new InvalidOperationException("Could not determine the current executable path.");
            var args = $"{ElevatedWorkerArg} \"{paramsFile}\" \"{progressFile}\" \"{resultFile}\" \"{cancelFile}\"";

            Report("Requesting Administrator privileges", "Partitioning and formatting the USB device need Administrator rights", 0);

            Process elevatedProcess;
            try
            {
                elevatedProcess = _startElevatedProcess(exePath, args);
            }
            catch (Win32Exception wex) when (wex.NativeErrorCode == 1223)
            {
                // ERROR_CANCELLED — the user declined the UAC prompt.
                throw new InvalidOperationException(
                    "Administrator elevation was cancelled. Preparing a USB device requires " +
                    "Administrator privileges to partition the disk and configure it as bootable.");
            }

            // Cancellation is signalled to the elevated worker via an IPC file rather than
            // killing the process outright, giving it a chance to finish (or safely abandon)
            // whatever diskpart/deploy step is in flight — mirrors
            // BootImageGenerationService.RunElevatedChildProcessAsync.
            using var ctReg = ct.Register(() =>
            {
                try { File.WriteAllText(cancelFile, string.Empty); } catch { /* best effort */ }
            });

            var linesRead = 0;
            DateTime? cancelSignalledAt = null;
            using (elevatedProcess)
            {
                // Treat the worker's result file (always written on success AND failure) as
                // the authoritative completion signal — the process handle from "runas" is
                // frequently a short-lived launcher rather than the real elevated worker (UAC's
                // consent.exe, privilege brokers, etc.), so HasExited is unreliable.
                while (!File.Exists(resultFile))
                {
                    await Task.Delay(300, CancellationToken.None);
                    linesRead = TailProgress(progressFile, linesRead);

                    if (ct.IsCancellationRequested)
                    {
                        cancelSignalledAt ??= DateTime.UtcNow;
                        // Give the worker a grace period to finish its current step and delete
                        // its own IPC/temp files before falling back to a hard kill.
                        if (DateTime.UtcNow - cancelSignalledAt > TimeSpan.FromSeconds(30))
                        {
                            try { elevatedProcess.Kill(); } catch { /* best effort */ }
                            break;
                        }
                    }
                }
                linesRead = TailProgress(progressFile, linesRead);
            }

            if (!File.Exists(resultFile))
            {
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException("USB device preparation was cancelled.", ct);
                throw new InvalidOperationException(
                    "The elevated USB preparation process exited without reporting a result.");
            }

            var resultJson = await File.ReadAllTextAsync(resultFile, CancellationToken.None);
            var result = JsonSerializer.Deserialize<ElevatedPreparationResult>(resultJson)
                ?? throw new InvalidOperationException("Could not parse the elevated process result.");

            if (!result.Success)
            {
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException(result.Error ?? "USB device preparation was cancelled.", ct);
                throw new InvalidOperationException(result.Error ?? "USB device preparation failed in the elevated process.");
            }

            return new PreparationResult(result.BootDriveLetter!, result.CacheDriveLetter);
        }
        finally
        {
            ElevationHelper.TryDeleteDirectoryRecursive(ipcDir);
        }
    }

    private int TailProgress(string progressFile, int fromLine)
    {
        string[] lines;
        try { lines = File.ReadAllLines(progressFile); }
        catch (IOException) { return fromLine; } // file briefly locked by the writer — try again next tick

        for (var i = fromLine; i < lines.Length; i++)
        {
            if (ParseProgressLine(lines[i]) is { } progress)
                ProgressChanged?.Invoke(this, progress);
        }
        return lines.Length;
    }

    /// <summary>The worker's IPC line for a progress update: "P", percent, driver bytes, step and detail, tab-separated.</summary>
    internal static string ProgressLine(UsbPreparationProgress progress)
    {
        static string OneField(string? text) => text?.ReplaceLineEndings(" ").Replace('\t', ' ') ?? string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"P\t{progress.Percent}\t{progress.DriverBytesCopied}\t{OneField(progress.Step)}\t{OneField(progress.Detail)}");
    }

    /// <summary>Reads a line written by <see cref="ProgressLine"/>; null for any other line.</summary>
    internal static UsbPreparationProgress? ParseProgressLine(string line)
    {
        var parts = line.Split('\t', 5);
        if (parts.Length != 5 || parts[0] != "P" || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent))
            return null;

        long? copied = long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) ? bytes : null;
        return new UsbPreparationProgress(parts[3], parts[4].Length > 0 ? parts[4] : null, percent, copied);
    }

    /// <summary>
    /// Entry point for the elevated worker process. Invoked from App.OnStartup when this
    /// executable is relaunched with <see cref="ElevatedWorkerArg"/> by
    /// <see cref="PrepareElevatedAsync"/>. Runs entirely non-interactively: reads preparation
    /// parameters from <paramref name="paramsFile"/>, performs the partition/deploy/manifest
    /// work (this process IS elevated), and writes progress/result to the given IPC files.
    /// </summary>
    public static async Task RunElevatedWorkerAsync(
        string paramsFile, string progressFile, string resultFile, string cancelFile, ILoggerFactory loggerFactory)
    {
        using var cts = new CancellationTokenSource();
        var cancelWatcherTask = ElevationHelper.WatchForCancelOrParentExitAsync(cancelFile, cts);

        try
        {
            var json = await File.ReadAllTextAsync(paramsFile);
            var p = JsonSerializer.Deserialize<PreparationParams>(json)
                ?? throw new InvalidOperationException("Could not parse USB preparation parameters.");

            var provisioner = new UsbPartitionProvisioningService(loggerFactory.CreateLogger<UsbPartitionProvisioningService>());
            var deployer    = new BootImageDeploymentService(loggerFactory.CreateLogger<BootImageDeploymentService>());
            var svc         = new UsbPreparationService(loggerFactory.CreateLogger<UsbPreparationService>(), provisioner, deployer);

            var ipcLock = new object();
            void Append(string typedLine)
            {
                lock (ipcLock)
                {
                    try { File.AppendAllText(progressFile, typedLine + Environment.NewLine); }
                    catch { /* best effort — parent will just miss this tick */ }
                }
            }
            svc.ProgressChanged += (_, e) => Append(ProgressLine(e));

            var result = await svc.PrepareAsync(p, cts.Token);

            await File.WriteAllTextAsync(resultFile,
                JsonSerializer.Serialize(new ElevatedPreparationResult(true, result.BootDriveLetter, result.CacheDriveLetter, null)));
        }
        catch (OperationCanceledException)
        {
            await File.WriteAllTextAsync(resultFile,
                JsonSerializer.Serialize(new ElevatedPreparationResult(false, null, null, "USB device preparation was cancelled.")));
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(resultFile,
                JsonSerializer.Serialize(new ElevatedPreparationResult(false, null, null, ex.Message)));
        }
        finally
        {
            cts.Cancel();
            try { await cancelWatcherTask; } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Sweeps up leftover <c>%TEMP%\ci-usbprep-elevated-*</c> IPC folders from a previous
    /// (non-elevated) parent process that was itself killed/crashed before
    /// <see cref="RunElevatedChildProcessAsync"/>'s own "finally" ran. Best-effort: must never
    /// block starting a new elevated run.
    /// </summary>
    private void CleanupOrphanedIpcDirs()
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(Path.GetTempPath(), $"{ElevatedIpcDirPrefix}*"))
            {
                if (ElevationHelper.IsOwnedByLiveProcess(dir))
                    continue;

                ElevationHelper.TryDeleteDirectoryRecursive(dir);
            }
        }
        catch (Exception ex)
        {
            LogOrphanedIpcDirScanFailed(_logger, ex);
        }
    }

    private void Report(string step, string? detail, int percent, long? driverBytesCopied = null) =>
        ProgressChanged?.Invoke(this, new UsbPreparationProgress(step, detail, percent, driverBytesCopied));

    [LoggerMessage(Level = LogLevel.Information, Message = "USB device preparation complete (boot partition {BootDrive}).")]
    private static partial void LogComplete(ILogger logger, string bootDrive);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to scan for orphaned elevated USB-preparation IPC directories.")]
    private static partial void LogOrphanedIpcDirScanFailed(ILogger logger, Exception ex);
}
