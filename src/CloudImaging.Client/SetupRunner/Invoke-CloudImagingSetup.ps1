<#
.SYNOPSIS
    Runs the Windows setup work Cloud Imaging staged for this device.

.DESCRIPTION
    Started once by the answer file's RunSynchronous command in the specialize pass, as SYSTEM.
    Reads the manifest the Cloud Imaging Client wrote in WinPE, verifies the SHA-256 of every file
    an item needs, and starts each item in order: driver installers first, then the setup profile's
    Specialize scripts. Every item runs with a restricted token that has no shutdown
    privileges, inside a kill-on-close job that also blocks ExitWindows, so nothing it starts can
    restart the device in the middle of Windows setup. Items that time out are stopped with their
    whole process tree. A failed item never stops the next one. With -ShowProgress a panel over the
    Windows setup screen lists every item: a running item counts its time, a finished one keeps the
    time it took. When the panel cannot start, the console shows the same progress instead.

    One ASCII line per item is written to the log, which is never deleted. Everything that was
    staged is removed afterwards, also after a failure, together with the folders a vendor
    installer extracts itself to and staging folders left empty. The script always exits 0, so
    Windows setup never treats it as a failed command.

.PARAMETER ManifestPath
    Path of the manifest the Client wrote in WinPE.

.PARAMETER LogPath
    Path of the log file. Its folder is created when missing.

.PARAMETER ShowProgress
    Shows the progress panel over the Windows setup screen. The answer file starts the runner with its
    console hidden and this switch set.

.EXAMPLE
    powershell.exe -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "C:\Windows\Setup\CloudImaging\Invoke-CloudImagingSetup.ps1" -ShowProgress

.NOTES
    FileName:    Invoke-CloudImagingSetup.ps1
    Author:      MSEndpointMgr
    Contact:     @MSEndpointMgr
    Created:     2026-10-23
    Updated:     2026-11-29

    Version history:
    1.0.0 - (2026-10-23) Initial version.
    1.1.0 - (2026-10-29) Removes staging folders left empty after cleanup, outside the Windows folder.
    1.2.0 - (2026-11-29) Shows the item position, how long the running item has run and its time limit.
    1.3.0 - (2026-11-29) Progress panel over the Windows setup screen with -ShowProgress.
#>
[CmdletBinding()]
param (
    [Parameter(Mandatory = $false, HelpMessage = "Path of the manifest the Client wrote in WinPE.")]
    [ValidateNotNullOrEmpty()]
    [string] $ManifestPath = "$($env:WINDIR)\Setup\CloudImaging\manifest.json",
    [Parameter(Mandatory = $false, HelpMessage = "Path of the log file; its folder is created when missing.")]
    [ValidateNotNullOrEmpty()]
    [string] $LogPath = "$($env:WINDIR)\Logs\CloudImaging\SetupRunner.log",
    [Parameter(Mandatory = $false, HelpMessage = "Shows the progress panel over the Windows setup screen.")]
    [switch] $ShowProgress
)
Begin {
    $Timestamp = Get-Date -Format "yyyyMMdd-HHmmss"
    $Results = New-Object -TypeName "System.Collections.Generic.List[System.Object]"
    $CleanupPaths = New-Object -TypeName "System.Collections.Generic.List[System.Object]"
    $SucceededCount = 0
    $FailedCount = 0
    $Position = 0
    $Manifest = $null
    $ProfileLabel = "No setup profile"
    $GuardReady = $false
    $CleanedUp = $false
    $ItemStatus = ""
    $ItemPercent = 0
    $ItemLimitMinutes = 0
    $Panel = $null
    $SystemRoot = [System.IO.Path]::GetFullPath("$($env:SystemDrive)\")
    $LogFolder = [System.IO.Path]::GetFullPath((Split-Path -Path $LogPath -Parent))

    function Write-RunnerLog {
        param (
            [Parameter(Mandatory = $true, HelpMessage = "Fields of the line, joined with two spaces.")]
            [ValidateNotNullOrEmpty()]
            [string[]] $Fields
        )
        $Line = "$((Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture))  $($Fields -join '  ')"
        try {
            if (-not (Test-Path -Path $LogFolder)) {
                New-Item -Path $LogFolder -ItemType Directory -Force | Out-Null
            }

            # ASCII so the log reads the same in every tool; anything else becomes a question mark.
            Add-Content -Path $LogPath -Value $Line -Encoding Ascii
        }
        catch [System.Exception] {
            Write-Warning -Message "Could not write to $($LogPath): $($_.Exception.Message)"
        }
    }

    function Resolve-SystemPath {
        param (
            [Parameter(Mandatory = $true, HelpMessage = "Path relative to the system drive root.")]
            [ValidateNotNullOrEmpty()]
            [string] $RelativePath
        )

        # Paths come from a file on disk, so one that would leave the system drive is refused.
        if ([System.IO.Path]::IsPathRooted($RelativePath) -or ($RelativePath -split '[\\/]' -contains '..')) {
            return $null
        }
        $FullPath = [System.IO.Path]::GetFullPath((Join-Path -Path $SystemRoot -ChildPath $RelativePath))
        if (-not $FullPath.StartsWith($SystemRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $null
        }
        return $FullPath
    }

    function Get-StagedFileHash {
        param (
            [Parameter(Mandatory = $true, HelpMessage = "Full path of the file to hash.")]
            [ValidateNotNullOrEmpty()]
            [string] $Path
        )

        # .NET directly rather than Get-FileHash, so the runner depends on no module being loadable.
        $Algorithm = [System.Security.Cryptography.SHA256]::Create()
        $Stream = [System.IO.File]::OpenRead($Path)
        try {
            return ([System.BitConverter]::ToString($Algorithm.ComputeHash($Stream))).Replace("-", "")
        }
        finally {
            $Stream.Dispose()
            $Algorithm.Dispose()
        }
    }

    function Invoke-StagedCleanup {
        foreach ($CleanupPath in $CleanupPaths) {
            $FullPath = Resolve-SystemPath -RelativePath $CleanupPath
            if ($null -eq $FullPath) {
                continue
            }

            # The log folder is the only record of what ran, so it is never removed.
            if ($LogFolder.StartsWith($FullPath.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase) -or $LogFolder -ieq $FullPath.TrimEnd('\')) {
                continue
            }
            try {
                if (Test-Path -LiteralPath $FullPath) {
                    Remove-Item -LiteralPath $FullPath -Recurse -Force -ErrorAction Stop
                }

                # Staging parents such as CloudImaging\Drivers and SWSetup go once empty; folders under Windows belong to Windows and stay.
                $Parent = Split-Path -Path $FullPath -Parent
                while ($Parent.Length -gt $SystemRoot.Length -and ($Parent.Substring($SystemRoot.Length) -split '\\')[0] -ine "Windows" -and (Test-Path -LiteralPath $Parent) -and $null -eq (Get-ChildItem -LiteralPath $Parent -Force | Select-Object -First 1)) {
                    Remove-Item -LiteralPath $Parent -Force -ErrorAction Stop
                    $Parent = Split-Path -Path $Parent -Parent
                }
            }
            catch [System.Exception] {
                Write-Warning -Message "Could not remove $($FullPath): $($_.Exception.Message)"
                Write-RunnerLog -Fields @("Cleanup", "`"$($CleanupPath)`"", "Failed", $_.Exception.Message)
            }
        }
    }

    # The launcher calls this about once a second, so a vendor installer that runs for minutes does not look stuck.
    $ShowRunning = [Action[int]] {
        param ([int] $Seconds)
        $Elapsed = Format-Elapsed -Seconds $Seconds
        Write-Progress -Activity "Cloud Imaging setup" -Status $ItemStatus -CurrentOperation "Running for $($Elapsed) (time limit $($ItemLimitMinutes) min)" -PercentComplete $ItemPercent
        if ($null -ne $Panel) {
            $Panel.Update($Position - 1, [CloudImagingSetup.ItemState]::Running, $Elapsed)
        }
    }

    function Format-Elapsed {
        param (
            [Parameter(Mandatory = $true, HelpMessage = "Whole seconds an item has run.")]
            [ValidateRange(0, 2147483647)]
            [int] $Seconds
        )
        if ($Seconds -lt 60) {
            return "$($Seconds) s"
        }
        return "$([Math]::Floor($Seconds / 60)) min $($Seconds % 60) s"
    }

    $LauncherSource = @"
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace CloudImagingSetup
{
    public static class RestrictedLauncher
    {
        private static IntPtr token = IntPtr.Zero;

        public static bool PrepareToken()
        {
            IntPtr own;
            if (!OpenProcessToken(GetCurrentProcess(), 0x0002 | 0x0001 | 0x0008, out own)) return false;
            try
            {
                LUID_AND_ATTRIBUTES[] remove = new LUID_AND_ATTRIBUTES[2];
                if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out remove[0].Luid)) return false;
                if (!LookupPrivilegeValue(null, "SeRemoteShutdownPrivilege", out remove[1].Luid)) return false;
                return CreateRestrictedToken(own, 0, 0, IntPtr.Zero, 2, remove, 0, IntPtr.Zero, out token);
            }
            finally
            {
                CloseHandle(own);
            }
        }

        // Returns the exit code, -1 when the job could not be set up, or -2 after a timeout.
        // onSecond gets the seconds the item has run, about once a second.
        public static int Run(string commandLine, string workingDirectory, int timeoutSeconds, Action<int> onSecond)
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return -1;
            PROCESS_INFORMATION process = new PROCESS_INFORMATION();
            try
            {
                JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                limits.BasicLimitInformation.LimitFlags = 0x2000;
                JOBOBJECT_BASIC_UI_RESTRICTIONS ui = new JOBOBJECT_BASIC_UI_RESTRICTIONS();
                ui.UIRestrictionsClass = 0x80;
                if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)))) return -1;
                if (!SetInformationJobObject(job, 4, ref ui, (uint)Marshal.SizeOf(typeof(JOBOBJECT_BASIC_UI_RESTRICTIONS)))) return -1;

                STARTUPINFO startup = new STARTUPINFO();
                startup.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                if (!CreateProcessAsUser(token, null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false, 0x00000004 | 0x08000000, IntPtr.Zero, workingDirectory, ref startup, out process))
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }
                if (!AssignProcessToJobObject(job, process.hProcess))
                {
                    TerminateProcess(process.hProcess, 1);
                    return -1;
                }
                ResumeThread(process.hThread);
                long limit = (long)timeoutSeconds * 1000;
                System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
                while (WaitForSingleObject(process.hProcess, (uint)Math.Max(0L, Math.Min(1000L, limit - clock.ElapsedMilliseconds))) == 0x00000102)
                {
                    if (clock.ElapsedMilliseconds >= limit)
                    {
                        TerminateJobObject(job, 1);
                        WaitForSingleObject(process.hProcess, 5000);
                        return -2;
                    }

                    // Progress only: an exception escaping here would close the job and kill the item.
                    try { if (onSecond != null) onSecond((int)(clock.ElapsedMilliseconds / 1000)); } catch { }
                }
                uint exitCode;
                GetExitCodeProcess(process.hProcess, out exitCode);
                return unchecked((int)exitCode);
            }
            finally
            {
                if (process.hThread != IntPtr.Zero) CloseHandle(process.hThread);
                if (process.hProcess != IntPtr.Zero) CloseHandle(process.hProcess);
                CloseHandle(job);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID_AND_ATTRIBUTES { public LUID Luid; public uint Attributes; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
            public int dwX; public int dwY; public int dwXSize; public int dwYSize; public int dwXCountChars; public int dwYCountChars;
            public int dwFillAttribute; public int dwFlags; public short wShowWindow; public short cbReserved2; public IntPtr lpReserved2;
            public IntPtr hStdInput; public IntPtr hStdOutput; public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION { public IntPtr hProcess; public IntPtr hThread; public uint dwProcessId; public uint dwThreadId; }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit; public long PerJobUserTimeLimit; public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize; public UIntPtr MaximumWorkingSetSize; public uint ActiveProcessLimit;
            public UIntPtr Affinity; public uint PriorityClass; public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount; public ulong WriteOperationCount; public ulong OtherOperationCount;
            public ulong ReadTransferCount; public ulong WriteTransferCount; public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit; public UIntPtr JobMemoryLimit; public UIntPtr PeakProcessMemoryUsed; public UIntPtr PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_UI_RESTRICTIONS { public uint UIRestrictionsClass; }

        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValue(string system, string name, out LUID luid);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool CreateRestrictedToken(IntPtr existing, uint flags, uint disableSidCount, IntPtr sidsToDisable, uint deletePrivilegeCount, [In] LUID_AND_ATTRIBUTES[] privilegesToDelete, uint restrictedSidCount, IntPtr sidsToRestrict, out IntPtr newToken);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_BASIC_UI_RESTRICTIONS info, uint length);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateJobObject(IntPtr job, uint exitCode);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CreateProcessAsUser(IntPtr token, string applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    }

    public static class ConsoleWindow
    {
        // Brings back the console the answer file started hidden, when the progress panel cannot take its place.
        public static void Show()
        {
            IntPtr window = GetConsoleWindow();
            if (window != IntPtr.Zero) ShowWindow(window, 5);
        }

        [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    }
}
"@

    # Compiled on its own, so a problem with the panel can never stop the guard or the items.
    $PanelSource = @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace CloudImagingSetup
{
    public enum ItemState { Pending, Checking, Running, Succeeded, Failed }

    public sealed class ProgressPanel
    {
        internal const int MaxRows = 8;
        internal const string Subtitle = "Device setup in progress. This can take several minutes.";
        internal readonly string[] Names;
        internal readonly string[] Headings;
        internal readonly string LogNote;
        private readonly object gate = new object();
        private readonly ItemState[] states;
        private readonly string[] values;
        private readonly ManualResetEvent shown = new ManualResetEvent(false);
        private Thread thread;
        private PanelForm form;
        private string error;

        private ProgressPanel(string[] names, string[] headings, string logPath)
        {
            Names = names;
            Headings = headings;
            LogNote = "Details are in " + logPath;
            states = new ItemState[names.Length];
            values = new string[names.Length];
        }

        // The panel gets its own thread, so it keeps drawing while the runner waits on an item.
        public static ProgressPanel Show(string[] names, string[] headings, string logPath)
        {
            ProgressPanel panel = new ProgressPanel(names, headings, logPath);
            panel.thread = new Thread(panel.Run);
            panel.thread.IsBackground = true;
            panel.thread.SetApartmentState(ApartmentState.STA);
            panel.thread.Start();
            if (!panel.shown.WaitOne(10000) || panel.form == null)
            {
                panel.Close();
                throw new InvalidOperationException(panel.error ?? "The window did not appear within 10 seconds.");
            }
            return panel;
        }

        public void Update(int index, ItemState state, string value)
        {
            lock (gate)
            {
                states[index] = state;
                values[index] = value;
            }
        }

        public void Close()
        {
            PanelForm current = form;
            try
            {
                if (current != null && current.IsHandleCreated) current.BeginInvoke(new MethodInvoker(current.Close));
            }
            catch (InvalidOperationException)
            {
            }
            thread.Join(3000);
        }

        internal void Read(out ItemState[] stateCopy, out string[] valueCopy)
        {
            lock (gate)
            {
                stateCopy = (ItemState[])states.Clone();
                valueCopy = (string[])values.Clone();
            }
        }

        private void Run()
        {
            try
            {
                // Drawn at the display's own resolution instead of being scaled up from 96 DPI.
                SetThreadDpiAwarenessContext(new IntPtr(-4));
                try { Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); } catch (InvalidOperationException) { }
                Application.ThreadException += delegate { PanelForm broken = form; if (broken != null) broken.Close(); };
                PanelForm created = new PanelForm(this);
                created.Shown += delegate { form = created; shown.Set(); };
                Application.Run(created);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                shown.Set();
            }
        }

        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    }

    internal sealed class PanelForm : Form
    {
        private static readonly Color Card = Color.FromArgb(0x2B, 0x2B, 0x2B);
        private static readonly Color Stroke = Color.FromArgb(0x3C, 0x3C, 0x3C);
        private static readonly Color Divider = Color.FromArgb(0x3A, 0x3A, 0x3A);
        private static readonly Color Primary = Color.FromArgb(0xFF, 0xFF, 0xFF);
        private static readonly Color Secondary = Color.FromArgb(0xC5, 0xC5, 0xC5);
        private static readonly Color Tertiary = Color.FromArgb(0x8B, 0x8B, 0x8B);
        private static readonly Color Track = Color.FromArgb(0x48, 0x48, 0x48);
        private static readonly Color Accent = Color.FromArgb(0x60, 0xCD, 0xFF);
        private static readonly Color Success = Color.FromArgb(0x6C, 0xCB, 0x5F);
        private static readonly Color Critical = Color.FromArgb(0xFF, 0x99, 0xA4);
        private static readonly Color Mark = Color.FromArgb(0x1C, 0x1C, 0x1C);
        private const TextFormatFlags Line = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        private const TextFormatFlags Value = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        private readonly ProgressPanel panel;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private float scale = 1f;
        private bool roundedByWindows;
        private Font titleFont;
        private Font textFont;
        private Font smallFont;

        public PanelForm(ProgressPanel panel)
        {
            this.panel = panel;
            Text = "Cloud Imaging setup";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Card;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            timer.Interval = 33;
            timer.Tick += delegate { Arrange(); Invalidate(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ClassStyle |= 0x20000;
                return parameters;
            }
        }

        // Never takes the focus from Windows setup or from an installer's own window.
        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            uint dpi = GetDpiForWindow(Handle);
            SetScale(dpi == 0 ? 96 : (int)dpi);

            // Windows 11 rounds the corners and draws the border; elsewhere the border is painted.
            int round = 2;
            roundedByWindows = DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int)) == 0;
            if (roundedByWindows)
            {
                int border = ColorTranslator.ToWin32(Stroke);
                DwmSetWindowAttribute(Handle, 34, ref border, sizeof(int));
            }
            Arrange();
            timer.Start();
        }

        protected override void WndProc(ref Message m)
        {
            // A graphics driver that installs can change the display's scaling while the panel is up.
            if (m.Msg == 0x02E0)
            {
                SetScale((int)(m.WParam.ToInt64() & 0xFFFF));
                Arrange();
                Invalidate();
            }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                DisposeFonts();
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            ItemState[] states;
            string[] values;
            panel.Read(out states, out values);
            Graphics g = e.Graphics;
            g.Clear(Card);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (!roundedByWindows)
            {
                using (Pen pen = new Pen(Stroke))
                {
                    g.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
                }
            }

            // The heading and the visible rows follow the item in progress, else the next one to run.
            int current = Array.FindIndex(states, s => s == ItemState.Checking || s == ItemState.Running);
            if (current < 0) current = Array.IndexOf(states, ItemState.Pending);
            if (current < 0) current = states.Length - 1;
            int rows = Math.Min(states.Length, ProgressPanel.MaxRows);
            int first = Math.Max(0, Math.Min(current - 2, states.Length - rows));
            int left = S(28);
            int width = ClientSize.Width - 2 * left;
            int y = S(24);
            TextRenderer.DrawText(g, panel.Headings[current], titleFont, new Rectangle(left, y, width, S(28)), Primary, Line);
            y += S(32);
            TextRenderer.DrawText(g, ProgressPanel.Subtitle, textFont, new Rectangle(left, y, width, S(20)), Secondary, Line);
            y += S(36);
            using (SolidBrush divider = new SolidBrush(Divider))
            {
                for (int i = first; i < first + rows; i++)
                {
                    g.FillRectangle(divider, left, y, width, Math.Max(1, S(1)));
                    DrawIcon(g, states[i], new Rectangle(left, y + (S(44) - S(18)) / 2, S(18), S(18)));
                    string value = values[i] ?? string.Empty;
                    int valueWidth = value.Length == 0 ? 0 : TextRenderer.MeasureText(g, value, textFont, Size.Empty, Value).Width + S(2);
                    int nameWidth = width - S(30) - (valueWidth == 0 ? 0 : valueWidth + S(16));
                    TextRenderer.DrawText(g, panel.Names[i], textFont, new Rectangle(left + S(30), y, nameWidth, S(44)), states[i] == ItemState.Pending ? Secondary : Primary, Line);
                    if (valueWidth > 0)
                    {
                        TextRenderer.DrawText(g, value, textFont, new Rectangle(left + width - valueWidth, y, valueWidth, S(44)), states[i] == ItemState.Failed ? Critical : Secondary, Value);
                    }
                    y += S(44);
                }
            }

            int finished = 0;
            int failed = 0;
            foreach (ItemState state in states)
            {
                if (state == ItemState.Succeeded || state == ItemState.Failed) finished++;
                if (state == ItemState.Failed) failed++;
            }
            y += S(16);
            FillBar(g, Track, new RectangleF(left, y, width, S(4)));
            if (finished > 0) FillBar(g, Accent, new RectangleF(left, y, width * finished / (float)states.Length, S(4)));
            y += S(12);
            string count = finished + " of " + states.Length + " done" + (failed > 0 ? ", " + failed + " failed" : string.Empty);
            TextRenderer.DrawText(g, count, smallFont, new Rectangle(left, y, width, S(18)), Secondary, Line);
            if (failed > 0) TextRenderer.DrawText(g, panel.LogNote, smallFont, new Rectangle(left, y + S(18), width, S(18)), Secondary, Line);
        }

        private int S(int value)
        {
            return (int)Math.Round(value * scale);
        }

        private void SetScale(int dpi)
        {
            scale = dpi / 96f;
            DisposeFonts();
            titleFont = new Font("Segoe UI Semibold", 20f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            textFont = new Font("Segoe UI", 14f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            smallFont = new Font("Segoe UI", 13f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        private void DisposeFonts()
        {
            if (titleFont != null) titleFont.Dispose();
            if (textFont != null) textFont.Dispose();
            if (smallFont != null) smallFont.Dispose();
        }

        // Centred above Windows' own spinner and Getting ready, which sit in the lower quarter of the screen.
        private void Arrange()
        {
            ItemState[] states;
            string[] values;
            panel.Read(out states, out values);
            int rows = Math.Min(states.Length, ProgressPanel.MaxRows);
            int height = S(24 + 32 + 36 + 16 + 12 + 18 + 22) + rows * S(44) + (Array.IndexOf(states, ItemState.Failed) >= 0 ? S(18) : 0);
            Rectangle screen = Screen.FromPoint(Point.Empty).Bounds;
            int width = Math.Min(S(560), screen.Width - S(32));
            int top = Math.Min(screen.Top + screen.Height * 42 / 100 - height / 2, screen.Top + screen.Height * 68 / 100 - height);
            Rectangle bounds = new Rectangle(screen.Left + (screen.Width - width) / 2, Math.Max(screen.Top + S(16), top), width, height);
            if (Bounds != bounds) Bounds = bounds;
        }

        // Icons are drawn on the same 24-unit grid as the portal's.
        private void DrawIcon(Graphics g, ItemState state, Rectangle r)
        {
            float u = r.Width / 24f;
            if (state == ItemState.Succeeded || state == ItemState.Failed)
            {
                using (SolidBrush fill = new SolidBrush(state == ItemState.Succeeded ? Success : Critical))
                {
                    g.FillEllipse(fill, r.X + 2 * u, r.Y + 2 * u, 20 * u, 20 * u);
                }
                using (Pen mark = new Pen(Mark, 2 * u))
                {
                    mark.StartCap = LineCap.Round;
                    mark.EndCap = LineCap.Round;
                    mark.LineJoin = LineJoin.Round;
                    if (state == ItemState.Succeeded)
                    {
                        g.DrawLines(mark, new PointF[] { At(r, u, 7.5f, 12.3f), At(r, u, 10.5f, 15.3f), At(r, u, 16.5f, 9f) });
                    }
                    else
                    {
                        g.DrawLine(mark, At(r, u, 8.7f, 8.7f), At(r, u, 15.3f, 15.3f));
                        g.DrawLine(mark, At(r, u, 15.3f, 8.7f), At(r, u, 8.7f, 15.3f));
                    }
                }
            }
            else if (state == ItemState.Pending)
            {
                using (Pen ring = new Pen(Tertiary, 1.6f * u))
                {
                    g.DrawEllipse(ring, r.X + 2.8f * u, r.Y + 2.8f * u, 18.4f * u, 18.4f * u);
                }
            }
            else
            {
                RectangleF circle = new RectangleF(r.X + 4 * u, r.Y + 4 * u, 16 * u, 16 * u);
                using (Pen track = new Pen(Track, 2.4f * u))
                {
                    g.DrawEllipse(track, circle);
                }
                using (Pen arc = new Pen(Accent, 2.4f * u))
                {
                    arc.StartCap = LineCap.Round;
                    arc.EndCap = LineCap.Round;
                    g.DrawArc(arc, circle, (Environment.TickCount % 1000) * 0.36f - 90f, 90f);
                }
            }
        }

        private static PointF At(Rectangle r, float u, float x, float y)
        {
            return new PointF(r.X + x * u, r.Y + y * u);
        }

        private static void FillBar(Graphics g, Color color, RectangleF r)
        {
            float d = r.Height;
            float right = r.X + Math.Max(r.Width, d);
            using (GraphicsPath path = new GraphicsPath())
            using (SolidBrush brush = new SolidBrush(color))
            {
                path.AddArc(r.X, r.Y, d, d, 90, 180);
                path.AddArc(right - d, r.Y, d, d, 270, 180);
                path.CloseFigure();
                g.FillPath(brush, path);
            }
        }

        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    }
}
'@
}
Process {
    try {
        # Without a readable manifest there is nothing to run; whatever was staged is removed.
        try {
            $Manifest = Get-Content -LiteralPath $ManifestPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
        }
        catch [System.Exception] {
            Write-Warning -Message "The manifest could not be read: $($_.Exception.Message)"
            Write-RunnerLog -Fields @("Start", "No setup profile", "The manifest could not be read, so nothing ran")
            $CleanupPaths.Add([System.IO.Path]::GetFullPath((Split-Path -Path $ManifestPath -Parent)).Substring($SystemRoot.Length))
            return
        }

        if ($null -ne $Manifest.profile) {
            $ProfileLabel = "$($Manifest.profile.name), version $($Manifest.profile.version)"
        }
        $Items = @($Manifest.items | Sort-Object -Property order)
        foreach ($Item in $Items) {
            foreach ($ItemCleanupPath in @($Item.cleanupPaths)) {
                if (-not [string]::IsNullOrWhiteSpace($ItemCleanupPath)) {
                    $CleanupPaths.Add($ItemCleanupPath)
                }
            }
        }
        foreach ($ManifestCleanupPath in @($Manifest.cleanupPaths)) {
            if (-not [string]::IsNullOrWhiteSpace($ManifestCleanupPath)) {
                $CleanupPaths.Add($ManifestCleanupPath)
            }
        }
        Write-RunnerLog -Fields @("Start", $ProfileLabel, "$($Items.Count) $(if ($Items.Count -eq 1) { 'item' } else { 'items' })")

        # The guard is compiled once; without it no item may run, because a restart inside
        # specialize breaks Windows setup.
        try {
            Add-Type -TypeDefinition $LauncherSource -Language CSharp -ErrorAction Stop
            $GuardReady = [CloudImagingSetup.RestrictedLauncher]::PrepareToken()
        }
        catch [System.Exception] {
            Write-Warning -Message "The restart guard could not be set up: $($_.Exception.Message)"
            $GuardReady = $false
        }

        # During Windows setup the panel takes the place of the hidden console, which comes back when the panel cannot start.
        if ($ShowProgress -and $GuardReady -and $Items.Count -gt 0) {
            try {
                Add-Type -TypeDefinition $PanelSource -ReferencedAssemblies System.Windows.Forms, System.Drawing -Language CSharp -ErrorAction Stop
                $Panel = [CloudImagingSetup.ProgressPanel]::Show([string[]]@($Items | ForEach-Object { "$($_.name)" }), [string[]]@($Items | ForEach-Object { if ($_.kind -eq "Script") { "Running Specialize scripts" } else { "Installing drivers and apps" } }), $LogPath)
            }
            catch [System.Exception] {
                Write-Warning -Message "The progress window could not be shown: $($_.Exception.Message)"
                [CloudImagingSetup.ConsoleWindow]::Show()
            }
        }

        foreach ($Item in $Items) {
            $Position++
            $ItemStatus = "$($Item.name) ($($Position) of $($Items.Count))"
            $ItemPercent = ($Position - 1) * 100 / [Math]::Max(1, $Items.Count)
            $ItemLimitMinutes = [int][Math]::Ceiling([int]$Item.timeoutSeconds / 60)
            Write-Progress -Activity "Cloud Imaging setup" -Status $ItemStatus -PercentComplete $ItemPercent
            $ItemLabel = "$($Position)/$($Items.Count)"
            $NameField = "`"$($Item.name)`""
            $Outcome = "Failed"
            $Detail = ""

            # An item that never started still gets a duration, so every log line has the same fields.
            $Duration = "0.0 s"
            try {
                if (-not $GuardReady) {
                    $Detail = "Not run because restarts could not be blocked on this device"
                }
                else {
                    # Every file is checked before anything starts, so a changed or missing file never runs.
                    $FilesValid = $true
                    $FirstFile = $null
                    $ItemFiles = @($Item.files)
                    Write-Progress -Activity "Cloud Imaging setup" -Status $ItemStatus -CurrentOperation "Checking $($ItemFiles.Count) $(if ($ItemFiles.Count -eq 1) { 'file' } else { 'files' })" -PercentComplete $ItemPercent
                    if ($null -ne $Panel) {
                        $Panel.Update($Position - 1, [CloudImagingSetup.ItemState]::Checking, "Checking files")
                    }
                    foreach ($File in $ItemFiles) {
                        $FullPath = Resolve-SystemPath -RelativePath $File.path
                        if ($null -eq $FullPath) {
                            $FilesValid = $false
                            $Detail = "Skipped because a path leaves the system drive"
                            break
                        }
                        if ($null -eq $FirstFile) {
                            $FirstFile = $FullPath
                        }
                        if (-not (Test-Path -LiteralPath $FullPath -PathType Leaf) -or (Get-StagedFileHash -Path $FullPath) -ine $File.sha256) {
                            $FilesValid = $false
                            $Detail = "File does not match the manifest"
                            break
                        }
                    }

                    $Executable = $Item.command.executable
                    if ($FilesValid -and $Executable -match '\\') {
                        $Executable = Resolve-SystemPath -RelativePath $Executable
                    }
                    $WorkingDirectory = Resolve-SystemPath -RelativePath $Item.command.workingDirectory
                    if ($FilesValid -and ($null -eq $Executable -or $null -eq $WorkingDirectory)) {
                        $FilesValid = $false
                        $Detail = "Skipped because a path leaves the system drive"
                    }

                    if ($FilesValid) {
                        $Arguments = "$($Item.command.arguments)".Replace("{0}", "$($FirstFile)")
                        $ShowRunning.Invoke(0)
                        $Stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
                        $ExitCode = [CloudImagingSetup.RestrictedLauncher]::Run("`"$($Executable)`" $($Arguments)", $WorkingDirectory, [int]$Item.timeoutSeconds, $ShowRunning)
                        $Stopwatch.Stop()
                        $Duration = "$($Stopwatch.Elapsed.TotalSeconds.ToString('0.0', [System.Globalization.CultureInfo]::InvariantCulture)) s"
                        if ($ExitCode -eq -1) {
                            $Detail = "Not run because restarts could not be blocked on this device"
                            $Duration = "0.0 s"
                        }
                        elseif ($ExitCode -eq -2) {
                            $Detail = "Stopped after $($ItemLimitMinutes) $(if ($ItemLimitMinutes -eq 1) { 'minute' } else { 'minutes' })"
                        }
                        elseif (@($Item.successExitCodes) -contains $ExitCode) {
                            $Outcome = "Succeeded"
                            $Detail = "exit $($ExitCode)"
                        }
                        else {
                            $Detail = "exit $($ExitCode)"
                        }
                    }
                }
            }
            catch [System.Exception] {
                Write-Warning -Message "Item $($ItemLabel) $($NameField) could not run: $($_.Exception.Message)"
                $Detail = "Could not start: $($_.Exception.Message)"
            }

            if ($Outcome -eq "Succeeded") {
                $SucceededCount++
            }
            else {
                $FailedCount++
            }
            $Results.Add([PSCustomObject]@{
                Position = $Position
                Name = $Item.name
                Outcome = $Outcome
                Detail = $Detail
            })
            Write-RunnerLog -Fields @($ItemLabel, $Item.kind, $NameField, $Outcome, $Detail, $Duration)

            # A finished item keeps the time it took; why one failed is in the log.
            if ($null -ne $Panel) {
                if ($Outcome -eq "Succeeded") {
                    $Panel.Update($Position - 1, [CloudImagingSetup.ItemState]::Succeeded, (Format-Elapsed -Seconds ([int][Math]::Floor($Stopwatch.Elapsed.TotalSeconds))))
                }
                else {
                    $Panel.Update($Position - 1, [CloudImagingSetup.ItemState]::Failed, "Failed")
                }
            }
        }
        Write-Progress -Activity "Cloud Imaging setup" -Completed
        Write-RunnerLog -Fields @("End", $ProfileLabel, "$($SucceededCount) succeeded, $($FailedCount) failed")
    }
    catch [System.Exception] {
        Write-Warning -Message "The setup runner stopped: $($_.Exception.Message)"
        Write-RunnerLog -Fields @("End", $ProfileLabel, "Stopped: $($_.Exception.Message)")
        Invoke-StagedCleanup
        $CleanedUp = $true
    }
}
End {
    if (-not $CleanedUp) {
        Invoke-StagedCleanup
    }
    if ($null -ne $Panel) {
        $Panel.Close()
    }
    exit 0
}
