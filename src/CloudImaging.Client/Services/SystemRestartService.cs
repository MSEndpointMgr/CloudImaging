using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace CloudImaging.Client.Services;

/// <summary>
/// Restarts the device via the Windows PE utility, invoked by
/// <see cref="ViewModels.ResultsViewModel"/> once its post-success countdown reaches zero, and by
/// Getting ready once a boot image update is on the USB drive.
/// </summary>
public sealed partial class SystemRestartService
{
    private readonly ILogger<SystemRestartService> _logger;
    private readonly Func<bool> _enableFirmwareAccess;
    private readonly ReadFirmwareVariable _readVariable;
    private readonly WriteFirmwareVariable _writeVariable;

    /// <summary>Reads a UEFI global variable; returns the bytes read, or 0 with the Win32 error.</summary>
    internal delegate uint ReadFirmwareVariable(string name, byte[] buffer, out int error);

    /// <summary>Writes a UEFI global variable; returns false with the Win32 error.</summary>
    internal delegate bool WriteFirmwareVariable(string name, byte[] value, uint attributes, out int error);

    /// <summary>Builds the service over the given logger.</summary>
    public SystemRestartService(ILogger<SystemRestartService> logger)
        : this(logger, UefiFirmware.TryEnableSystemEnvironmentPrivilege, UefiFirmware.ReadGlobal, UefiFirmware.WriteGlobal)
    {
    }

    /// <summary>Test seam: replaces the firmware calls.</summary>
    internal SystemRestartService(ILogger<SystemRestartService> logger, Func<bool> enableFirmwareAccess, ReadFirmwareVariable readVariable, WriteFirmwareVariable writeVariable)
    {
        _logger = logger;
        _enableFirmwareAccess = enableFirmwareAccess;
        _readVariable = readVariable;
        _writeVariable = writeVariable;
    }

    /// <summary>
    /// Restarts the Windows PE session via <c>wpeutil Reboot</c>.
    ///
    /// SAFETY: In DEV_SIMULATION (Debug) builds this only logs the intent instead of actually
    /// restarting. The dev simulation navigator reaches this exact same code path on a
    /// developer's real desktop rather than WinPE on a target device, so it must never actually
    /// reboot the machine running the debugger — mirrors the DEV_SIMULATION safety guard used
    /// throughout <c>DevMode\DevSimulationLauncher.cs</c>.
    /// </summary>
    public void Restart()
    {
#if DEV_SIMULATION
        LogRestartSuppressed(_logger);
#else
        LogRestarting(_logger);
        try
        {
            Process.Start(CreateRestartProcessStartInfo());
        }
        catch (Exception ex)
        {
            LogRestartFailed(_logger, ex);
        }
#endif
    }

    /// <summary>
    /// Restarts from the boot device this session started from, so a USB drive that was chosen in
    /// the firmware's boot menu starts again without it. The boot order itself is not changed, so
    /// the restart after imaging still starts Windows. Without UEFI the device restarts in its
    /// normal boot order. DEV_SIMULATION builds never touch the firmware (see <see cref="Restart"/>).
    /// </summary>
    public void RestartFromThisBootDevice()
    {
#if DEV_SIMULATION
        LogRestartFromThisBootDeviceSuppressed(_logger);
#else
        PointNextBootAtThisBootDevice();
        Restart();
#endif
    }

    /// <summary>
    /// Copies the UEFI BootCurrent variable (the boot option this session started from) to BootNext,
    /// which the firmware uses for the next start only and then deletes. Returns the boot option, or
    /// null when the firmware could not be asked or told.
    /// </summary>
    internal ushort? PointNextBootAtThisBootDevice()
    {
        // Firmware variables need SeSystemEnvironmentPrivilege; without it the read below fails and says why.
        _enableFirmwareAccess();

        var current = new byte[2];
        if (_readVariable("BootCurrent", current, out var readError) != current.Length)
        {
            LogNoBootCurrent(_logger, new Win32Exception(readError).Message);
            return null;
        }

        var option = BitConverter.ToUInt16(current);
        var name = string.Create(CultureInfo.InvariantCulture, $"Boot{option:X4}");
        if (!_writeVariable("BootNext", current, UefiFirmware.NonVolatileBootServiceRuntimeAccess, out var writeError))
        {
            LogBootNextFailed(_logger, name, new Win32Exception(writeError).Message);
            return null;
        }

        LogBootNextSet(_logger, name);
        return option;
    }

    internal static ProcessStartInfo CreateRestartProcessStartInfo() => new()
    {
        FileName = "wpeutil.exe",
        Arguments = "Reboot",
        UseShellExecute = false,
        CreateNoWindow = true,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Restarting the system now.")]
    private static partial void LogRestarting(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "DEV SIMULATION: system restart suppressed (would run wpeutil Reboot).")]
    private static partial void LogRestartSuppressed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "DEV SIMULATION: restart from this boot device suppressed (would set the UEFI BootNext variable and run wpeutil Reboot).")]
    private static partial void LogRestartFromThisBootDeviceSuppressed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to invoke wpeutil Reboot.")]
    private static partial void LogRestartFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "The next start uses boot option {BootOption}, the one this session started from.")]
    private static partial void LogBootNextSet(ILogger logger, string bootOption);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The firmware does not say which boot option this session started from ({Reason}), so the device restarts in its normal boot order.")]
    private static partial void LogNoBootCurrent(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not point the next start at boot option {BootOption} ({Reason}), so the device restarts in its normal boot order.")]
    private static partial void LogBootNextFailed(ILogger logger, string bootOption, string reason);
}
