using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using CloudImaging.Contracts.Enums;
using CloudImaging.Contracts.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;

namespace CloudImaging.Client.Services;

/// <summary>
/// Reads firmware mode, Secure Boot state and TPM presence in WinPE using plain Win32 calls, so it
/// works on any hardware without extra WinPE optional components. Never throws: a value it cannot
/// read is reported as Unknown and the reason is logged.
/// </summary>
public sealed partial class DevicePostureDetector
{
    private const int ErrorInvalidFunction = 1;
    private const int ErrorEnvVarNotFound = 203;

    private readonly ILogger<DevicePostureDetector> _logger;

    /// <summary>Builds the detector. Defaults to a no-op logger.</summary>
    public DevicePostureDetector(ILogger<DevicePostureDetector>? logger = null) =>
        _logger = logger ?? NullLogger<DevicePostureDetector>.Instance;

    /// <summary>Reads the device's firmware mode, Secure Boot state, TPM presence and power source.</summary>
    public DeviceSecurityPosture Detect()
    {
        var firmwareMode = DetectFirmwareMode();
        var powerSource = DetectPowerSource();
        var posture = new DeviceSecurityPosture
        {
            FirmwareMode = firmwareMode,
            SecureBoot = DetectSecureBoot(firmwareMode),
            Tpm = DetectTpm(),
            PowerSource = powerSource,
        };
        LogPosture(_logger, posture.FirmwareMode, posture.SecureBoot, posture.Tpm, powerSource);
        return posture;
    }

    /// <summary>Reads whether the AC adapter is connected. Imaging waits for it before Format disk, and a BIOS update is only staged on AC power.</summary>
    public PowerSource DetectPowerSource()
    {
        try
        {
            if (GetSystemPowerStatus(out var status))
            {
                return MapPowerSource(status.AcLineStatus, status.BatteryFlag);
            }

            LogDetectionFailed(_logger, "GetSystemPowerStatus", new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            LogDetectionFailed(_logger, "GetSystemPowerStatus", ex.Message);
        }

        return PowerSource.Unknown;
    }

    /// <summary>Reads whether the device booted UEFI or legacy BIOS.</summary>
    public FirmwareMode DetectFirmwareMode()
    {
        try
        {
            if (GetFirmwareType(out var firmwareType) && MapFirmwareType(firmwareType) is var mode && mode != FirmwareMode.Unknown)
            {
                return mode;
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            LogDetectionFailed(_logger, "GetFirmwareType", ex.Message);
        }

        // Documented WinPE fallback: HKLM\System\CurrentControlSet\Control\PEFirmwareType.
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control");
            return MapFirmwareType(key?.GetValue("PEFirmwareType") is int value ? (uint)value : 0);
        }
        catch (Exception ex)
        {
            LogDetectionFailed(_logger, "PEFirmwareType", ex.Message);
            return FirmwareMode.Unknown;
        }
    }

    private SecureBootState DetectSecureBoot(FirmwareMode firmwareMode)
    {
        if (firmwareMode == FirmwareMode.LegacyBios)
        {
            return SecureBootState.Unsupported;
        }

        try
        {
            // Reading UEFI variables needs SeSystemEnvironmentPrivilege, held but disabled by default.
            if (!UefiFirmware.TryEnableSystemEnvironmentPrivilege())
            {
                LogDetectionFailed(_logger, "SeSystemEnvironmentPrivilege", new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            var buffer = new byte[1];
            var read = UefiFirmware.ReadGlobal("SecureBoot", buffer, out var error);
            var state = MapSecureBoot(read == 0 ? null : buffer[0], error);
            if (state == SecureBootState.Unknown)
            {
                LogDetectionFailed(_logger, "SecureBoot variable", new Win32Exception(error).Message);
            }

            return state;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            LogDetectionFailed(_logger, "GetFirmwareEnvironmentVariableEx", ex.Message);
            return SecureBootState.Unknown;
        }
    }

    private TpmPresence DetectTpm()
    {
        try
        {
            var signatures = EnumerateAcpiTables();
            if (signatures is null)
            {
                LogDetectionFailed(_logger, "ACPI tables", new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            return MapTpm(signatures);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            LogDetectionFailed(_logger, "EnumSystemFirmwareTables", ex.Message);
            return TpmPresence.Unknown;
        }
    }

    // ── Pure mappings (unit-tested) ──────────────────────────────────────────

    /// <summary>Maps FIRMWARE_TYPE / PEFirmwareType: 1 = BIOS, 2 = UEFI.</summary>
    internal static FirmwareMode MapFirmwareType(uint firmwareType) => firmwareType switch
    {
        1 => FirmwareMode.LegacyBios,
        2 => FirmwareMode.Uefi,
        _ => FirmwareMode.Unknown,
    };

    /// <summary>
    /// Maps the SecureBoot variable. It is 1 only while Secure Boot is enforcing; setup mode (no
    /// platform key) reads 0. A missing variable means the firmware has no Secure Boot support.
    /// </summary>
    internal static SecureBootState MapSecureBoot(byte? value, int lastError) => value switch
    {
        1 => SecureBootState.Enabled,
        not null => SecureBootState.Disabled,
        null when lastError is ErrorEnvVarNotFound or ErrorInvalidFunction => SecureBootState.Unsupported,
        _ => SecureBootState.Unknown,
    };

    /// <summary>TPM 2.0 publishes an ACPI TPM2 table, TPM 1.2 a TCPA table. Null means the tables could not be listed.</summary>
    internal static TpmPresence MapTpm(IReadOnlyCollection<string>? acpiSignatures) => acpiSignatures switch
    {
        null => TpmPresence.Unknown,
        _ when acpiSignatures.Contains("TPM2") => TpmPresence.Tpm20,
        _ when acpiSignatures.Contains("TCPA") => TpmPresence.Tpm12,
        _ => TpmPresence.NotDetected,
    };

    /// <summary>
    /// Maps SYSTEM_POWER_STATUS: ACLineStatus 1 = online, 0 = offline, 255 = unknown. A device
    /// without a battery (BatteryFlag 128) runs on mains even when the line status is unknown.
    /// </summary>
    internal static PowerSource MapPowerSource(byte acLineStatus, byte batteryFlag) => acLineStatus switch
    {
        1 => PowerSource.Ac,
        0 => PowerSource.Battery,
        _ when batteryFlag == NoSystemBattery => PowerSource.Ac,
        _ => PowerSource.Unknown,
    };

    /// <summary>Lists the signatures of the ACPI tables the firmware exposes, or null on failure.</summary>
    private static List<string>? EnumerateAcpiTables()
    {
        const uint acpiProvider = 0x41435049; // 'ACPI'
        var size = EnumSystemFirmwareTables(acpiProvider, null, 0);
        if (size == 0)
        {
            return null;
        }

        var buffer = new byte[size];
        if (EnumSystemFirmwareTables(acpiProvider, buffer, size) == 0)
        {
            return null;
        }

        // Each table ID is its 4-character signature in memory order.
        var signatures = new List<string>();
        for (var i = 0; i + 4 <= buffer.Length; i += 4)
        {
            signatures.Add(Encoding.ASCII.GetString(buffer, i, 4));
        }

        return signatures;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Device posture: firmware mode {FirmwareMode}, Secure Boot {SecureBoot}, TPM {Tpm}, power {PowerSource}.")]
    private static partial void LogPosture(ILogger logger, FirmwareMode firmwareMode, SecureBootState secureBoot, TpmPresence tpm, PowerSource powerSource);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read {Source} for the pre-flight checks: {Reason}")]
    private static partial void LogDetectionFailed(ILogger logger, string source, string reason);

    // ── Win32 interop ────────────────────────────────────────────────────────

    private const byte NoSystemBattery = 128;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFirmwareType(out uint firmwareType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint EnumSystemFirmwareTables(uint firmwareTableProviderSignature, [Out] byte[]? buffer, uint bufferSize);
}
