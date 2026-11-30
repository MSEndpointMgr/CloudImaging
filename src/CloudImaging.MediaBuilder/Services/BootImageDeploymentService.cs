using System.IO;
using System.Text;
using System.Text.Json;
using CloudImaging.Contracts.Models;
using Microsoft.Extensions.Logging;

namespace CloudImaging.MediaBuilder.Services;

/// <summary>
/// Deploys a WinPE boot image to the FAT32 boot partition of a prepared USB drive (T071, FR-055).
/// Copies boot.wim to the partition, then makes it bootable via bcdboot (BIOS + UEFI for x64,
/// UEFI only for ARM64).
/// </summary>
public sealed partial class BootImageDeploymentService
{
    private static readonly JsonSerializerOptions ManifestWriteOptions = new() { WriteIndented = true };

    // Must match a prefix MountCleanup sweeps.
    private const string WorkDirPrefix = "ci-deploy-";

    private readonly ILogger<BootImageDeploymentService> _logger;

    /// <summary>Raised as deployment progresses, with the part in progress and a 0-100 percent of the deployment.</summary>
    public event EventHandler<(string Message, int Percent)>? ProgressChanged;

    /// <summary>Builds the service over the given logger.</summary>
    public BootImageDeploymentService(ILogger<BootImageDeploymentService> logger) => _logger = logger;

    /// <summary>
    /// Deploys the WIM at <paramref name="wimPath"/> to the boot partition at
    /// <paramref name="bootDriveLetter"/> and configures it to be bootable via bcdboot.
    /// </summary>
    public async Task DeployAsync(
        string wimPath,
        string bootDriveLetter,
        MachineArchitecture architecture = MachineArchitecture.X64,
        CancellationToken ct = default)
    {
        LogStarting(_logger, wimPath, bootDriveLetter);

        ReportProgress("Copying boot.wim to the BOOT partition", 0);
        var mediaRoot = bootDriveLetter.TrimEnd('\\', '/');

        // Step 1: Copy WIM to the boot partition
        var destWim = Path.Combine(mediaRoot, "sources", "boot.wim");
        Directory.CreateDirectory(Path.GetDirectoryName(destWim)!);
        // The FAT32 boot partition is typically small (a few GB) — check it has room for the
        // WIM before copying instead of failing partway through with a disk-full I/O error.
        DiskSpaceGuard.EnsureFreeSpace(mediaRoot, new FileInfo(wimPath).Length, "copy the boot image to the USB boot partition");
        await CopyWithProgressAsync(wimPath, destWim, percent => ReportProgress("Copying boot.wim to the BOOT partition", percent * 60 / 100), ct);

        // Step 2: Make the partition bootable from the boot.wim just copied (see ConfigureBootFilesAsync).
        await ConfigureBootFilesAsync(destWim, mediaRoot, architecture, ReportProgress, ct);

        LogComplete(_logger, bootDriveLetter);
    }

    /// <summary>
    /// Writes the <see cref="UsbPreparationManifest"/> to the root of the BOOT partition
    /// (alongside <c>\sources\boot.wim</c>), so both the Cloud Imaging Client (self-update
    /// version check, T071b/FR-059a) and future diagnostics can read the currently-deployed
    /// boot image version without mounting/inspecting the WIM itself (T071a, FR-059).
    /// </summary>
    public async Task WriteUsbPreparationManifestAsync(
        string bootDriveLetter,
        UsbPreparationManifest manifest,
        CancellationToken ct = default)
    {
        var mediaRoot = bootDriveLetter.TrimEnd('\\', '/');
        var manifestPath = Path.Combine(mediaRoot, UsbPreparationManifest.FileName);
        var json = JsonSerializer.Serialize(manifest, ManifestWriteOptions);
        await File.WriteAllTextAsync(manifestPath, json, ct);
        LogManifestWritten(_logger, manifestPath, manifest.BootImageVersion);
    }

    /// <summary>
    /// Writes the location's managed Wi-Fi networks, already encrypted to the boot media
    /// certificate (<see cref="ManagedWifiEnvelope"/>), next to the manifest so a device without
    /// Ethernet can get online the first time. The Client replaces it with a fresh copy once online.
    /// </summary>
    public static async Task WriteManagedWifiAsync(string bootDriveLetter, byte[] envelope, CancellationToken ct = default)
    {
        var path = Path.Combine(bootDriveLetter.TrimEnd('\\', '/'), ManagedWifiEnvelope.FileName);
        await File.WriteAllBytesAsync(path, envelope, ct);
    }

    /// <summary>
    /// Makes the FAT32 boot partition bootable (BIOS + UEFI for x64, UEFI only for ARM64) from the
    /// boot.wim itself, so no ADK or extra published files are needed on this machine.
    /// <para/>
    /// <c>bcdboot</c> lays down the boot manager files, but the BCD it writes describes the
    /// Windows directory it was pointed at: the temporary mount on THIS machine. Booting that
    /// fails with 0xc000000e on <c>\Users\...\ci-deploy-mount-*\Windows\system32\winload.efi</c>.
    /// Both BCD stores are therefore replaced with the WinPE media templates
    /// (<c>\Windows\Boot\DVD\{EFI,PCAT}\BCD</c>), which RAM-disk boot <c>[boot]\sources\boot.wim</c>
    /// via <c>\boot\boot.sdi</c>, exactly like the ADK's MakeWinPEMedia output.
    /// </summary>
    private static async Task ConfigureBootFilesAsync(string wimPath, string mediaRoot, MachineArchitecture architecture, Action<string, int> report, CancellationToken ct)
    {
        var workDir = Path.Combine(Path.GetTempPath(), $"{WorkDirPrefix}{Guid.NewGuid():N}");
        var mountDir = Path.Combine(workDir, "Mount");
        Directory.CreateDirectory(mountDir);
        ElevationHelper.WriteOwnerMarker(workDir);
        MountCleanup.RecordWimMount(workDir, mountDir);
        try
        {
            report("Reading the boot files in the boot image", 60);
            await RunExternalAsync(
                "dism.exe",
                $"/Mount-Image /ImageFile:\"{wimPath}\" /Index:1 /MountDir:\"{mountDir}\" /ReadOnly",
                ct);

            var windowsDir = Path.Combine(mountDir, "Windows");
            if (!Directory.Exists(windowsDir))
                throw new InvalidOperationException(
                    $"The boot image does not contain a \\Windows directory at \"{windowsDir}\". Cannot configure boot files.");

            // x64: /f ALL writes BIOS (bootmgr, \Boot\BCD) and UEFI (\efi\boot\bootx64.efi,
            // \efi\microsoft\boot\BCD) files. ARM64 is UEFI-only and its WinPE has no PCAT
            // files, so requesting BIOS support there would fail.
            var firmware = architecture == MachineArchitecture.Arm64 ? "UEFI" : "ALL";
            report(architecture == MachineArchitecture.Arm64 ? "Writing UEFI boot files" : "Writing BIOS and UEFI boot files", 75);
            await RunExternalAsync("bcdboot.exe", $"\"{windowsDir}\" /s {mediaRoot} /f {firmware}", ct);

            if (architecture == MachineArchitecture.Arm64)
                EnsureUefiFallbackLoader(windowsDir, mediaRoot, architecture);

            var includeBios = architecture != MachineArchitecture.Arm64;
            InstallRamdiskBcdTemplates(windowsDir, mediaRoot, includeBios);
            report("Checking the boot configuration", 90);
            await VerifyRamdiskBcdAsync(Path.Combine(mediaRoot + "\\", "EFI", "Microsoft", "Boot", "BCD"), ct);
            if (includeBios)
                await VerifyRamdiskBcdAsync(Path.Combine(mediaRoot + "\\", "Boot", "BCD"), ct);
        }
        finally
        {
            // Discard even when mounting was interrupted part-way; a no-op when nothing is mounted.
            try
            {
                await RunExternalAsync("dism.exe", $"/Unmount-Image /MountDir:\"{mountDir}\" /Discard", CancellationToken.None);
                MountCleanup.Forget(workDir, mountDir);
            }
            catch
            {
                // Left journaled, so the next elevated operation's MountCleanup sweep discards it.
            }
            ElevationHelper.TryDeleteDirectoryRecursive(workDir);
        }
    }

    /// <summary>Copies a file, reporting each whole percent copied.</summary>
    private static async Task CopyWithProgressAsync(string source, string destination, Action<int> onPercent, CancellationToken ct)
    {
        const int BufferSize = 1024 * 1024;
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        var buffer = new byte[BufferSize];
        var total = input.Length;
        long copied = 0;
        var lastPercent = -1;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            copied += read;
            var percent = (int)(copied * 100 / total);
            if (percent != lastPercent)
            {
                lastPercent = percent;
                onPercent(percent);
            }
        }
    }

    /// <summary>
    /// Overwrites the BCD stores with the WinPE ramdisk templates and adds <c>\Boot\boot.sdi</c>.
    /// The image's own templates are preferred; this machine's are an equivalent fallback, since
    /// BCD hives and boot.sdi are architecture-neutral data.
    /// </summary>
    private static void InstallRamdiskBcdTemplates(string windowsDir, string mediaRoot, bool includeBios)
    {
        var root = mediaRoot + "\\";
        CopyBootFile(FindBootTemplate(windowsDir, "EFI", "BCD"), Path.Combine(root, "EFI", "Microsoft", "Boot", "BCD"));
        CopyBootFile(FindBootTemplate(windowsDir, "EFI", "boot.sdi"), Path.Combine(root, "Boot", "boot.sdi"));
        if (includeBios)
            CopyBootFile(FindBootTemplate(windowsDir, "PCAT", "BCD"), Path.Combine(root, "Boot", "BCD"));
    }

    private static string FindBootTemplate(string windowsDir, string firmware, string fileName)
    {
        string[] candidates =
        [
            Path.Combine(windowsDir, "Boot", "DVD", firmware, fileName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Boot", "DVD", firmware, fileName),
        ];
        return candidates.FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException(
                $"Could not find the WinPE boot template \\Windows\\Boot\\DVD\\{firmware}\\{fileName} in the boot image or on this computer. The USB device would not boot.");
    }

    /// <summary>Copies over files bcdboot may have left read-only/hidden/system, and leaves the copy writable for bootmgr.</summary>
    private static void CopyBootFile(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination))
            File.SetAttributes(destination, FileAttributes.Normal);
        File.Copy(source, destination, overwrite: true);
        File.SetAttributes(destination, FileAttributes.Normal);
    }

    /// <summary>Fails preparation unless the store RAM-disk boots \sources\boot.wim from the USB device itself.</summary>
    private static async Task VerifyRamdiskBcdAsync(string bcdPath, CancellationToken ct)
    {
        var output = await RunExternalAsync("bcdedit.exe", $"/store \"{bcdPath}\" /enum all", ct);
        if (!output.Contains(@"\sources\boot.wim", StringComparison.OrdinalIgnoreCase)
            || output.Contains(WorkDirPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The boot configuration at \"{bcdPath}\" does not boot \\sources\\boot.wim from the USB device. The USB device would not boot.");
    }

    /// <summary>
    /// Ensures removable-media UEFI firmware can find the architecture's fallback loader
    /// (\efi\boot\bootaa64.efi for ARM64). bcdboot running on an x64 host may name it after the
    /// host, so it is copied from the image's own bootmgfw.efi when missing, then verified.
    /// </summary>
    private static void EnsureUefiFallbackLoader(string windowsDir, string mediaRoot, MachineArchitecture architecture)
    {
        var loaderName = MachineArchitecturePlatform.UefiBootLoaderFileName(architecture);
        var loaderPath = Path.Combine(mediaRoot + "\\", "efi", "boot", loaderName);
        if (!File.Exists(loaderPath))
        {
            var bootManager = Path.Combine(windowsDir, "Boot", "EFI", "bootmgfw.efi");
            if (!File.Exists(bootManager))
                throw new InvalidOperationException($"The boot image has no UEFI boot manager at \"{bootManager}\", so {loaderName} could not be created.");

            Directory.CreateDirectory(Path.GetDirectoryName(loaderPath)!);
            File.Copy(bootManager, loaderPath, overwrite: true);
        }

        var bcdPath = Path.Combine(mediaRoot + "\\", "efi", "microsoft", "boot", "BCD");
        if (!File.Exists(bcdPath))
            throw new InvalidOperationException($"bcdboot did not create the UEFI BCD store at \"{bcdPath}\". The USB device will not boot.");
    }

    /// <summary>
    /// Runs an external process to completion, capturing combined stdout/stderr for inclusion
    /// in the thrown exception on a non-zero exit code (FR-058 clear failure diagnostics).
    /// </summary>
    private static async Task<string> RunExternalAsync(string fileName, string arguments, CancellationToken ct)
    {
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName               = fileName,
                Arguments              = arguments,
                UseShellExecute        = false,
                CreateNoWindow         = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
            },
            EnableRaisingEvents = true,
        };

        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) output.AppendLine(e.Data); };
        process.ErrorDataReceived  += (_, e) => { if (e.Data is not null) output.AppendLine(e.Data); };

        var tcs = new TaskCompletionSource<int>();
        process.Exited += (_, _) => tcs.TrySetResult(process.ExitCode);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var ctReg = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { /* best effort */ } });

        var exitCode = await tcs.Task;

        // Exited can fire before the redirected streams are drained; wait for EOF so callers see all output.
        await process.WaitForExitAsync(CancellationToken.None);
        if (exitCode != 0)
            throw new InvalidOperationException(
                $"{fileName} exited with code {exitCode}.{(output.Length > 0 ? $" Output: {output}" : string.Empty)}");
        return output.ToString();
    }

    private void ReportProgress(string message, int percent)
    {
        ProgressChanged?.Invoke(this, (message, percent));
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Deploying {WimPath} to USB {Drive}.")]
    private static partial void LogStarting(ILogger logger, string wimPath, string drive);

    [LoggerMessage(Level = LogLevel.Information, Message = "Boot image deployment complete to {Drive}.")]
    private static partial void LogComplete(ILogger logger, string drive);

    [LoggerMessage(Level = LogLevel.Information, Message = "USB preparation manifest written to {ManifestPath} (bootImageVersion={BootImageVersion}).")]
    private static partial void LogManifestWritten(ILogger logger, string manifestPath, string bootImageVersion);
}
