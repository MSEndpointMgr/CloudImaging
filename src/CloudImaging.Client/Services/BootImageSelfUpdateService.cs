using System.IO;
using System.Management;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using CloudImaging.Client.Logging;
using CloudImaging.Contracts.Models;
using Microsoft.Extensions.Logging;

namespace CloudImaging.Client.Services;

/// <summary>How the boot media update check ended.</summary>
public enum BootImageUpdateStatus
{
    /// <summary>Not running from prepared USB media (no BOOT volume or manifest), so there is nothing to update.</summary>
    NotUsbMedia,

    /// <summary>The media already has the latest boot image.</summary>
    UpToDate,

    /// <summary>A newer boot image is published; <see cref="BootImageSelfUpdateService.ApplyAsync"/> writes it to the media.</summary>
    UpdateAvailable,

    /// <summary>The service offered no image for this media, e.g. a pre-production test stick.</summary>
    Unavailable,

    /// <summary>The check failed; the media keeps its current boot image.</summary>
    Failed,
}

/// <summary>Outcome of <see cref="BootImageSelfUpdateService.CheckAsync"/>.</summary>
/// <param name="Status">How the check ended.</param>
/// <param name="Version">The current version, or the newer one on offer.</param>
/// <param name="CurrentVersion">The version on the media, when a newer one is on offer.</param>
public sealed record BootImageUpdateCheck(BootImageUpdateStatus Status, string? Version = null, string? CurrentVersion = null);

/// <summary>Which part of writing a new boot image to the media is running.</summary>
public enum BootImageUpdatePhase
{
    /// <summary>Downloading to the media's CACHE partition, or next to boot.wim on media without one.</summary>
    Downloading,

    /// <summary>Checking the download against the published hash.</summary>
    Verifying,

    /// <summary>Copying the new image over boot.wim and updating the preparation manifest.</summary>
    Applying,
}

/// <summary>How <see cref="BootImageSelfUpdateService.ApplyAsync"/> ended.</summary>
public enum BootImageApplyResult
{
    /// <summary>The media holds the new boot image.</summary>
    Applied,

    /// <summary>Nothing was replaced; the media keeps its current boot image.</summary>
    Kept,

    /// <summary>The media has no boot.wim: the current one was removed to make room and the new one could not be written, so the media does not start.</summary>
    MediaWithoutBootImage,

    /// <summary>Nothing was replaced: the media has no room for the new image, so it only updates once it is prepared again.</summary>
    NoRoom,

    /// <summary>Nothing was replaced: the media is write-protected.</summary>
    WriteProtected,
}

/// <summary>Progress of <see cref="BootImageSelfUpdateService.ApplyAsync"/>.</summary>
/// <param name="Phase">What is running.</param>
/// <param name="Percent">0 to 100, or null when the size is unknown.</param>
/// <param name="BytesDone">Bytes downloaded so far.</param>
/// <param name="BytesTotal">Download size, or null when the server did not send it.</param>
public sealed record BootImageUpdateProgress(BootImageUpdatePhase Phase, int? Percent, long BytesDone = 0, long? BytesTotal = null);

/// <summary>
/// Detects whether a newer boot image has been published than the one currently deployed to
/// the USB media the Cloud Imaging Client is running from, and writes it to that same media
/// in place of <c>\sources\boot.wim</c> (T071b, FR-059a).
///
/// Safe to run while WinPE is booted from that same media: WinPE loads the entire WIM into RAM
/// via the RAMDISK boot option at boot time, so the on-disk file is not locked once the Client
/// is running. The new image takes effect the next time the device boots from this USB stick.
///
/// <see cref="CheckAsync"/> and <see cref="ApplyAsync"/> never throw: every failure (no BOOT
/// volume, no manifest, network error, hash mismatch, disk write error) is logged and reported in
/// the result. The media keeps its current boot image unless it had to be removed to make room.
/// </summary>
public sealed partial class BootImageSelfUpdateService
{
    private static readonly JsonSerializerOptions ManifestWriteOptions = new() { WriteIndented = true };

    // The download has no overall limit, so a connection that stops sending must not hang startup.
    private static readonly TimeSpan DownloadStallTimeout = TimeSpan.FromSeconds(60);

    private const int DownloadBufferSize = 1024 * 1024;

    // FAT32 allocates whole clusters, so a file takes a little more than its length.
    internal const long BootVolumeMargin = 1024 * 1024;

    // HRESULTs of IOException for ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL and ERROR_WRITE_PROTECT.
    private const int ErrorDiskFull = unchecked((int)0x80070070);
    private const int ErrorHandleDiskFull = unchecked((int)0x80070027);
    private const int ErrorWriteProtect = unchecked((int)0x80070013);

    private readonly DeviceGatewayApiClient _gateway;
    private readonly HttpClient _downloadHttp;
    private readonly ILogger<BootImageSelfUpdateService> _logger;
    private readonly Func<string?> _findBootDrive;
    private readonly Func<string> _readSerialNumber;
    private readonly Func<string?> _findCacheDrive;
    private readonly Func<string, long> _freeSpace;
    private PendingUpdate? _pending;

    // Set once the media's boot.wim is gone, so a drive pulled out afterwards is still reported as not starting.
    private bool _bootImageRemoved;

    private sealed record PendingUpdate(string BootDrive, string ManifestPath, UsbPreparationManifest Manifest, LatestBootImageInfo Latest);

    /// <summary>A partition on the media cannot hold the new image, which no second try changes.</summary>
    private sealed class NoRoomException(string message) : IOException(message);

    /// <summary>Builds the service over the Device Gateway API client and a plain (non-mTLS) HTTP client for SAS downloads.</summary>
    /// <param name="gateway">Device Gateway API client.</param>
    /// <param name="downloadHttp">Plain HTTP client for the SAS download.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="findBootDrive">Test seam; defaults to the BOOT volume this Client runs from.</param>
    /// <param name="readSerialNumber">Test seam; defaults to the BIOS serial number.</param>
    /// <param name="findCacheDrive">Test seam; defaults to the CACHE volume of the same media.</param>
    /// <param name="freeSpace">Test seam; free bytes on the volume of a path.</param>
    public BootImageSelfUpdateService(
        DeviceGatewayApiClient gateway,
        HttpClient downloadHttp,
        ILogger<BootImageSelfUpdateService> logger,
        Func<string?>? findBootDrive = null,
        Func<string>? readSerialNumber = null,
        Func<string?>? findCacheDrive = null,
        Func<string, long>? freeSpace = null)
    {
        _gateway = gateway;
        _downloadHttp = downloadHttp;
        _logger = logger;
        _findBootDrive = findBootDrive ?? FindBootVolumeDriveLetter;
        _readSerialNumber = readSerialNumber ?? DeviceSerialNumber.Read;
        _findCacheDrive = findCacheDrive ?? FindCacheVolumeDriveLetter;
        _freeSpace = freeSpace ?? (path => new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace);
    }

    /// <summary>True when the last <see cref="CheckAsync"/> found a newer image that <see cref="ApplyAsync"/> has not written yet.</summary>
    internal bool HasPendingUpdate => _pending is not null;

    /// <summary>
    /// Looks up the latest boot image for this media. Returns <see cref="BootImageUpdateStatus.UpdateAvailable"/>
    /// when it is newer; <see cref="ApplyAsync"/> then writes it. Never throws.
    /// </summary>
    public async Task<BootImageUpdateCheck> CheckAsync(CancellationToken ct = default)
    {
        _pending = null;
        try
        {
            var bootDrive = _findBootDrive();
            if (bootDrive is null)
            {
                LogBootVolumeNotFound(_logger);
                return new BootImageUpdateCheck(BootImageUpdateStatus.NotUsbMedia);
            }

            var manifestPath = Path.Combine(bootDrive.TrimEnd('\\') + "\\", UsbPreparationManifest.FileName);
            if (!File.Exists(manifestPath))
            {
                LogManifestNotFound(_logger, manifestPath);
                return new BootImageUpdateCheck(BootImageUpdateStatus.NotUsbMedia);
            }

            var currentManifest = JsonSerializer.Deserialize<UsbPreparationManifest>(
                await File.ReadAllTextAsync(manifestPath, ct));
            if (currentManifest is null)
            {
                LogManifestNotFound(_logger, manifestPath);
                return new BootImageUpdateCheck(BootImageUpdateStatus.NotUsbMedia);
            }

            // Only test sticks identify their image: the gateway then holds them on it while it is pre-production.
            // The base keeps a Windows RE (Wi-Fi) stick on Windows RE images.
            var latest = await _gateway.GetLatestBootImageAsync(
                currentManifest.Architecture ?? MachineArchitecture.X64,
                currentManifest.PreparedForTesting ? currentManifest.BootImageId : null,
                currentManifest.BootImageBase ?? (BootImageCapabilities.SupportsWifi() ? BootImageBase.WindowsRE : BootImageBase.WindowsPE),
                _readSerialNumber(),
                ct);
            if (latest is null)
            {
                LogNoLatestBootImageAvailable(_logger);
                return new BootImageUpdateCheck(BootImageUpdateStatus.Unavailable, currentManifest.BootImageVersion);
            }

            if (string.Equals(latest.Version, currentManifest.BootImageVersion, StringComparison.Ordinal))
            {
                LogAlreadyUpToDate(_logger, latest.Version);
                return new BootImageUpdateCheck(BootImageUpdateStatus.UpToDate, latest.Version);
            }

            // ARM64 milestone groundwork (todo/arm64-support.md #8): reject a mismatched
            // architecture before downloading anything. Absent values default to X64, the
            // only architecture that exists today, so older manifests/responses are unaffected.
            if (!ArchitecturesMatch(currentManifest.Architecture, latest.Architecture))
            {
                LogArchitectureMismatch(_logger, currentManifest.Architecture ?? MachineArchitecture.X64, latest.Architecture ?? MachineArchitecture.X64);
                return new BootImageUpdateCheck(BootImageUpdateStatus.Unavailable, currentManifest.BootImageVersion);
            }

            // Without a published hash the download could never be verified, so it is not fetched at all.
            if (string.IsNullOrWhiteSpace(latest.Sha256Hash))
            {
                LogNoPublishedHash(_logger, latest.Version);
                return new BootImageUpdateCheck(BootImageUpdateStatus.Failed);
            }

            LogNewerVersionFound(_logger, currentManifest.BootImageVersion, latest.Version);
            _pending = new PendingUpdate(bootDrive, manifestPath, currentManifest, latest);
            return new BootImageUpdateCheck(BootImageUpdateStatus.UpdateAvailable, latest.Version, currentManifest.BootImageVersion);
        }
        catch (Exception ex)
        {
            LogSelfUpdateFailed(_logger, LoggedFailure.Reason(ex), LoggedFailure.StackTrace(ex));
            return new BootImageUpdateCheck(BootImageUpdateStatus.Failed);
        }
    }

    /// <summary>
    /// Downloads the image <see cref="CheckAsync"/> found, verifies it, and replaces the media's
    /// boot.wim and manifest. Can be called again after a failure. Never throws.
    /// </summary>
    public async Task<BootImageApplyResult> ApplyAsync(Action<BootImageUpdateProgress>? onProgress, CancellationToken ct = default)
    {
        if (_pending is not { } pending)
        {
            return BootImageApplyResult.Kept;
        }

        // The drive can be pulled out at any time; without it there is nothing to write, and it is only
        // broken if an earlier attempt had already removed its image.
        if (!File.Exists(pending.ManifestPath))
        {
            LogMediaGone(_logger, pending.BootDrive);
            return _bootImageRemoved ? BootImageApplyResult.MediaWithoutBootImage : BootImageApplyResult.Kept;
        }

        var sourcesDir = Path.Combine(pending.BootDrive.TrimEnd('\\') + "\\", "sources");
        var bootWim = Path.Combine(sourcesDir, "boot.wim");
        var copyPath = Path.Combine(sourcesDir, "boot.wim.new");

        // BOOT is too small for two boot images, so the download waits on CACHE until it is verified.
        // Never on the WinPE RAM disk: it has far less free space than a boot image.
        var cacheDrive = _findCacheDrive();
        var stagingDir = cacheDrive is null ? sourcesDir : Path.Combine(cacheDrive.TrimEnd('\\') + "\\", "CloudImagingCache", "boot-image");
        var downloadPath = Path.Combine(stagingDir, "boot.wim.download");

        // True on a second attempt after the old image was removed.
        _bootImageRemoved |= !File.Exists(bootWim);
        var verified = false;
        var keepDownload = false;
        try
        {
            // Only a power cut leaves this behind, and it would count against the room on BOOT.
            TryDelete(copyPath);
            Directory.CreateDirectory(stagingDir);

            // An image verified by an attempt that could not write it is used again rather than downloaded twice.
            if (File.Exists(downloadPath) && await MatchesPublishedHashAsync(downloadPath, pending.Latest.Sha256Hash, onProgress, ct))
            {
                LogReusingDownload(_logger, pending.Latest.Version, downloadPath);
            }
            else
            {
                LogDownloading(_logger, pending.Latest.Version, downloadPath);

                // Staged on CACHE, the image still has to fit on BOOT; known from the response headers, before anything is downloaded.
                await DownloadAsync(pending.Latest.SasTokenUrl, downloadPath, cacheDrive is null ? null : size => EnsureBootHasRoom(sourcesDir, bootWim, size), onProgress, ct);
                if (!await MatchesPublishedHashAsync(downloadPath, pending.Latest.Sha256Hash, onProgress, ct))
                {
                    throw new InvalidDataException($"The download of {pending.Latest.Version} does not match its published SHA-256 hash.");
                }
            }

            verified = true;
            onProgress?.Invoke(new BootImageUpdateProgress(BootImageUpdatePhase.Applying, null));
            if (cacheDrive is null)
            {
                // A rename on the same volume never leaves a half-written boot.wim behind.
                File.Move(downloadPath, bootWim, overwrite: true);
            }
            else
            {
                var size = new FileInfo(downloadPath).Length;
                var free = _freeSpace(sourcesDir);
                if (free < size + BootVolumeMargin)
                {
                    EnsureBootHasRoom(sourcesDir, bootWim, size);
                    if (File.Exists(bootWim))
                    {
                        LogRemovingCurrentImage(_logger, size / 1_000_000, free / 1_000_000);
                        File.Delete(bootWim);
                        _bootImageRemoved = true;
                    }
                }

                await CopyToMediaAsync(downloadPath, copyPath, onProgress, ct);
                File.Move(copyPath, bootWim, overwrite: true);
            }

            var updatedManifest = BuildUpdatedManifest(pending.Manifest, pending.Latest.Version, pending.Latest.BootImageId);
            await File.WriteAllTextAsync(pending.ManifestPath, JsonSerializer.Serialize(updatedManifest, ManifestWriteOptions), ct);

            _pending = null;
            _bootImageRemoved = false;
            LogUpdateComplete(_logger, pending.Latest.Version);
            return BootImageApplyResult.Applied;
        }
        catch (Exception ex)
        {
            // Judged by the drive while it is still there, so a second attempt on a drive whose image is already
            // gone is never reported as kept; a drive pulled out is judged by what was done to it.
            var withoutBootImage = File.Exists(pending.ManifestPath) ? !File.Exists(bootWim) : _bootImageRemoved;
            if (withoutBootImage)
            {
                // A verified image stays on CACHE, so Try again, or a copy by hand, can still put it in place.
                keepDownload = verified;
                if (verified)
                {
                    LogMediaWithoutBootImage(_logger, downloadPath, bootWim, LoggedFailure.Reason(ex), LoggedFailure.StackTrace(ex));
                }
                else
                {
                    LogMediaStillWithoutBootImage(_logger, LoggedFailure.Reason(ex), LoggedFailure.StackTrace(ex));
                }

                return BootImageApplyResult.MediaWithoutBootImage;
            }

            var result = Classify(ex);
            if (result == BootImageApplyResult.NoRoom)
            {
                LogNoRoom(_logger, pending.Latest.Version, LoggedFailure.Reason(ex));
            }
            else
            {
                LogSelfUpdateFailed(_logger, LoggedFailure.Reason(ex), LoggedFailure.StackTrace(ex));
            }

            return result;
        }
        finally
        {
            TryDelete(copyPath);
            if (!keepDownload)
            {
                TryDelete(downloadPath);
            }
        }
    }

    /// <summary>
    /// What a failure that left the current image in place means for the technician: no room and
    /// write protection need something done to the drive, anything else may pass on a second try.
    /// </summary>
    internal static BootImageApplyResult Classify(Exception ex) => ex switch
    {
        NoRoomException => BootImageApplyResult.NoRoom,
        IOException { HResult: ErrorDiskFull or ErrorHandleDiskFull } => BootImageApplyResult.NoRoom,
        IOException { HResult: ErrorWriteProtect } => BootImageApplyResult.WriteProtected,
        _ => BootImageApplyResult.Kept,
    };

    /// <summary>Throws when BOOT cannot hold an image of <paramref name="size"/> bytes even once the current one is removed.</summary>
    private void EnsureBootHasRoom(string sourcesDir, string bootWim, long size)
    {
        var free = _freeSpace(sourcesDir);
        if (free >= size + BootVolumeMargin)
        {
            return;
        }

        var current = File.Exists(bootWim) ? new FileInfo(bootWim).Length : 0;
        if (free + current < size + BootVolumeMargin)
        {
            throw new NoRoomException($"The BOOT partition has room for {(free + current) / 1_000_000} MB, but the new boot image needs {size / 1_000_000} MB.");
        }
    }

    private static async Task<bool> MatchesPublishedHashAsync(string path, string expectedSha256, Action<BootImageUpdateProgress>? onProgress, CancellationToken ct)
    {
        var actual = await ImageHasher.ComputeAsync(path, percent => onProgress?.Invoke(new BootImageUpdateProgress(BootImageUpdatePhase.Verifying, percent)), ct);
        return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private async Task DownloadAsync(string sasTokenUrl, string destinationPath, Action<long>? ensureRoomFor, Action<BootImageUpdateProgress>? onProgress, CancellationToken ct)
    {
        using var response = await _downloadHttp.GetAsync(sasTokenUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        long? total = response.Content.Headers.ContentLength is > 0 and var length ? length : null;

        // Checked up front, so a full partition fails in seconds instead of after most of the download.
        TryDelete(destinationPath);
        if (total is { } needed)
        {
            var free = _freeSpace(destinationPath);
            if (free < needed)
            {
                throw new NoRoomException($"{Path.GetPathRoot(destinationPath)} has {free / 1_000_000} MB free, but the boot image needs {needed / 1_000_000} MB.");
            }

            ensureRoomFor?.Invoke(needed);
        }

        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var file = File.Create(destinationPath);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[DownloadBufferSize];
        long done = 0;
        long lastStep = -1;
        while (true)
        {
            // Reported once per percent, or once per MB when the size is unknown.
            var step = total is { } size ? done * 100 / size : done / 1_000_000;
            if (step != lastStep)
            {
                lastStep = step;
                onProgress?.Invoke(new BootImageUpdateProgress(BootImageUpdatePhase.Downloading, total is null ? null : (int)step, done, total));
            }

            stall.CancelAfter(DownloadStallTimeout);
            int read;
            try
            {
                read = await source.ReadAsync(buffer, stall.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Otherwise the log would only say the operation was canceled.
                throw new TimeoutException($"The download stopped: nothing arrived for {DownloadStallTimeout.TotalSeconds:0} seconds after {done / 1_000_000} MB.");
            }

            if (read == 0)
            {
                break;
            }

            await file.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
        }
    }

    private static async Task CopyToMediaAsync(string sourcePath, string destinationPath, Action<BootImageUpdateProgress>? onProgress, CancellationToken ct)
    {
        await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, DownloadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, DownloadBufferSize, FileOptions.Asynchronous);
        var buffer = new byte[DownloadBufferSize];
        var total = source.Length;
        long done = 0;
        var lastPercent = -1;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            var percent = (int)(done * 100 / total);
            if (percent != lastPercent)
            {
                lastPercent = percent;
                onProgress?.Invoke(new BootImageUpdateProgress(BootImageUpdatePhase.Applying, percent, done, total));
            }
        }

        // On the stick itself before the rename makes it the boot image.
        destination.Flush(flushToDisk: true);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover is replaced or deleted on the next update.
        }
    }

    /// <summary>
    /// The manifest with the new boot image. A copy made with <c>with</c>, so every other field Media
    /// Builder wrote survives, including ones added later; listing them by hand once dropped the
    /// location, and later the driver sets. Its own method so this is unit-testable without a BOOT volume.
    /// </summary>
    private static UsbPreparationManifest BuildUpdatedManifest(UsbPreparationManifest current, string newVersion, Guid? newBootImageId) =>
        current with
        {
            BootImageVersion = newVersion,
            BootImageId = newBootImageId,
            PreparedForTesting = false,
        };

    /// <summary>Null on either side means <see cref="MachineArchitecture.X64"/> (pre-architecture-tracking manifests/responses).</summary>
    private static bool ArchitecturesMatch(MachineArchitecture? currentArchitecture, MachineArchitecture? latestArchitecture) =>
        (currentArchitecture ?? MachineArchitecture.X64) == (latestArchitecture ?? MachineArchitecture.X64);

    /// <summary>
    /// Locates the BOOT-labelled FAT32 volume this Client is running from. Mirrors
    /// <c>UsbPartitionProvisioningService.FindBootVolumeDriveLetter</c> in the Media Builder,
    /// which creates and labels this same volume during USB preparation.
    /// </summary>
    internal static string? FindBootVolumeDriveLetter() => FindVolumeDriveLetter("BOOT");

    /// <summary>Locates the CACHE-labelled NTFS volume Media Builder creates next to BOOT on the same USB drive.</summary>
    internal static string? FindCacheVolumeDriveLetter() => FindVolumeDriveLetter("CACHE");

    private static string? FindVolumeDriveLetter(string label)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT DriveLetter, Label FROM Win32_Volume WHERE Label='{label}'");
            using var results = searcher.Get();
            foreach (ManagementObject volume in results)
            {
                var letter = volume["DriveLetter"]?.ToString();
                if (!string.IsNullOrWhiteSpace(letter))
                {
                    return letter;
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException)
        {
            // Treated the same as "not found" by the caller; a broken WMI in a custom image throws COMException.
        }
        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Boot image self-update: could not locate the BOOT volume.")]
    private static partial void LogBootVolumeNotFound(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Boot image self-update: no preparation manifest found at {ManifestPath}.")]
    private static partial void LogManifestNotFound(ILogger logger, string manifestPath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Boot image self-update: no latest boot image info available from Device Gateway API.")]
    private static partial void LogNoLatestBootImageAvailable(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Boot image self-update: architecture mismatch (current {CurrentArchitecture}, latest {LatestArchitecture}). Aborting and keeping the current boot.wim.")]
    private static partial void LogArchitectureMismatch(ILogger logger, MachineArchitecture currentArchitecture, MachineArchitecture latestArchitecture);

    [LoggerMessage(Level = LogLevel.Information, Message = "Boot image self-update: already running the latest version {Version}.")]
    private static partial void LogAlreadyUpToDate(ILogger logger, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Boot image self-update: newer version available ({CurrentVersion} -> {LatestVersion}).")]
    private static partial void LogNewerVersionFound(ILogger logger, string currentVersion, string latestVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "Boot image self-update: boot.wim replaced with version {Version}. A restart is needed to use it.")]
    private static partial void LogUpdateComplete(ILogger logger, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Boot image self-update: downloading {Version} to {Path}.")]
    private static partial void LogDownloading(ILogger logger, string version, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Boot image self-update: {Path} already holds the verified image {Version}, so it is written without downloading it again.")]
    private static partial void LogReusingDownload(ILogger logger, string version, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Boot image self-update: the BOOT partition cannot hold both images ({NewMb} MB needed, {FreeMb} MB free), so the current boot.wim is removed first.")]
    private static partial void LogRemovingCurrentImage(ILogger logger, long newMb, long freeMb);

    [LoggerMessage(Level = LogLevel.Error, Message = "Boot image self-update: the new boot image could not be written after the old one was removed, so the USB drive does not start. Copy {VerifiedImage} to {BootImage}, or prepare the drive again in Media Builder. {Reason}")]
    private static partial void LogMediaWithoutBootImage(ILogger logger, string verifiedImage, string bootImage, string reason, Exception? ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Boot image self-update: the USB drive still has no boot image and does not start. Prepare it again in Media Builder. {Reason}")]
    private static partial void LogMediaStillWithoutBootImage(ILogger logger, string reason, Exception? ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Boot image self-update: the USB drive has no room for {Version}, so it keeps its current boot image until it is prepared again in Media Builder. {Reason}")]
    private static partial void LogNoRoom(ILogger logger, string version, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Boot image self-update: {BootDrive} is no longer there, so nothing was written. The USB drive was probably removed.")]
    private static partial void LogMediaGone(ILogger logger, string bootDrive);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Boot image self-update: boot image {Version} is published without a SHA-256 hash, so it cannot be verified and is not downloaded.")]
    private static partial void LogNoPublishedHash(ILogger logger, string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Boot image self-update check failed, continuing with the current boot.wim: {Reason}")]
    private static partial void LogSelfUpdateFailed(ILogger logger, string reason, Exception? ex);
}
