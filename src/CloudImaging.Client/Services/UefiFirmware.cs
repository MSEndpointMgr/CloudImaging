using System.Runtime.InteropServices;

namespace CloudImaging.Client.Services;

/// <summary>
/// Reads and writes variables in the UEFI global namespace. Both need SeSystemEnvironmentPrivilege,
/// which the WinPE SYSTEM account holds but has disabled, and both always fail on a device started
/// in legacy BIOS mode.
/// </summary>
internal static class UefiFirmware
{
    // EFI_GLOBAL_VARIABLE namespace defined by the UEFI specification.
    internal const string GlobalVariableGuid = "{8BE4DF61-93CA-11D2-AA0D-00E098032B8C}";

    // Non-volatile, boot service and runtime access: the attributes the UEFI specification gives BootNext.
    internal const uint NonVolatileBootServiceRuntimeAccess = 0x7;

    /// <summary>Enables SeSystemEnvironmentPrivilege for this process; the Win32 error is in GetLastWin32Error when it returns false.</summary>
    internal static bool TryEnableSystemEnvironmentPrivilege()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
        {
            return false;
        }

        try
        {
            if (!LookupPrivilegeValue(null, "SeSystemEnvironmentPrivilege", out var luid))
            {
                return false;
            }

            var privileges = new TokenPrivileges { PrivilegeCount = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            return AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero)
                && Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    /// <summary>Reads a global variable into <paramref name="buffer"/>. Returns the bytes read, or 0 with the Win32 error in <paramref name="error"/>.</summary>
    internal static uint ReadGlobal(string name, byte[] buffer, out int error)
    {
        var read = GetFirmwareEnvironmentVariableEx(name, GlobalVariableGuid, buffer, (uint)buffer.Length, out _);
        error = read == 0 ? Marshal.GetLastWin32Error() : 0;
        return read;
    }

    /// <summary>Writes a global variable. Returns false with the Win32 error in <paramref name="error"/>.</summary>
    internal static bool WriteGlobal(string name, byte[] value, uint attributes, out int error)
    {
        var written = SetFirmwareEnvironmentVariableEx(name, GlobalVariableGuid, value, (uint)value.Length, attributes);
        error = written ? 0 : Marshal.GetLastWin32Error();
        return written;
    }

    // ── Win32 interop ────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x0002;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetFirmwareEnvironmentVariableExW")]
    private static extern uint GetFirmwareEnvironmentVariableEx(string name, string guid, [Out] byte[] buffer, uint size, out uint attributes);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetFirmwareEnvironmentVariableExW")]
    private static extern bool SetFirmwareEnvironmentVariableEx(string name, string guid, byte[] value, uint size, uint attributes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        bool disableAllPrivileges,
        ref TokenPrivileges newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength);
}
