# Runs a program on a separate, invisible Windows desktop and waits for it.
# Any window it opens (by design or by mistake) is never seen on the owner's desktop,
# never in Alt-Tab or the taskbar. Use for EVERY launch of RecBox.exe during tests or gates.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools/run-hidden.ps1 -Exe <path> [-ArgLine "<args>"] [-TimeoutSec 300]
#
# The program and every process it starts (workers, speech detector, AI tools) run in one job object:
# on timeout, or when this script ends for any reason, the whole tree is ended (only what this script
# started, never other processes). Run a long job (a full replay) with this script itself detached.
# A crash exit code (0xC0000005, 0xC000026B ...) is reported as exit=<n> (0x<hex>), never as a script error.
#
# GPU guard (one heavy GPU job at a time, never next to the owner's live use): a replay (--replay in -ArgLine)
# starts only when no speech job runs on the card: busy means ONLY another RecBox.exe running --live-worker or
# --replay, or python running live.py (the meeting kit). The RecBox window alone, browsers and local AI servers
# (nvidia-smi compute apps such as brave.exe or llama-server.exe) are not counted: the brain-gpu speech hold stops
# its servers only once a --replay runs, so counting them would block every replay. Busy: it waits up to
# -BusyWaitSec (checks every 15 s), then exits 75 without starting anything; it never stops or touches the busy
# processes. -NoGpuGuard skips the check.
# The check reads command lines through WMI. When the WMI query fails it never fails open: it falls back to a
# process-name check where any other RecBox.exe or python.exe running counts as busy, and it prints which path it
# used ("gpu guard: wmi" or "gpu guard: process-name check, wmi failed: <why>").
# Test the busy rule without starting anything: -BusyTestName <process name> -BusyTestCommandLine "<command line>"
# prints "busy: <label>" or "not busy" and exits 0. -BusyTestWmiFail runs the whole check with the WMI query failing
# (-BusyTestProcessNames "RecBox.exe,notepad.exe" stands in for the running processes) and prints the same.
param(
    [string] $Exe = "",
    [string] $ArgLine = "",
    [int] $TimeoutSec = 300,
    [switch] $NoGpuGuard,
    [int] $BusyWaitSec = 0,
    [string] $BusyTestName = "",
    [string] $BusyTestCommandLine = "",
    [switch] $BusyTestWmiFail,
    [string] $BusyTestProcessNames = ""
)
$ErrorActionPreference = "Stop"

# One process: a label when it is a speech job on the GPU (RecBox live worker or replay, the kit's live.py), else $null.
function Get-BusyLabel([string] $Name, [string] $CommandLine, [int] $ProcessId) {
    if ($Name -ieq "RecBox.exe" -and $CommandLine -imatch '(^|[\s"])--(live-worker|replay)([\s"]|$)') {
        return "RecBox.exe --$($Matches[2].ToLowerInvariant()) pid=$ProcessId"
    }
    if ($Name -ilike "python*" -and $CommandLine -imatch 'live\.py') { return "kit $Name pid=$ProcessId" }
    return $null
}

# What already runs speech on the GPU: another RecBox.exe --live-worker or --replay, the kit (python live.py). Nothing else.
# WMI failed (no command lines to read): any other RecBox.exe or python.exe counts as busy, never "not busy" by default.
function Get-GpuBusy([switch] $WmiFail, [string] $FakeNames = "") {
    $busy = New-Object System.Collections.Generic.List[string]
    $procs = $null
    $why = ""
    try {
        if ($WmiFail) { throw "simulated by -BusyTestWmiFail" }
        $procs = @(Get-CimInstance Win32_Process -ErrorAction Stop)
    } catch { $why = $_.Exception.Message; $procs = $null }
    if ($null -ne $procs) {
        Write-Host "gpu guard: wmi"
        foreach ($p in $procs) {
            if ($p.ProcessId -eq $PID) { continue }
            $label = Get-BusyLabel ([string]$p.Name) ([string]$p.CommandLine) ([int]$p.ProcessId)
            if ($label) { $busy.Add($label) }
        }
        return $busy.ToArray()
    }
    Write-Host "gpu guard: process-name check, wmi failed: $why"
    if ($FakeNames -ne "") {
        $list = @($FakeNames -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" } | ForEach-Object { [pscustomobject]@{ Name = $_; Id = 0 } })
    } else {
        $list = @(Get-Process -Name RecBox, python* -ErrorAction SilentlyContinue | ForEach-Object { [pscustomobject]@{ Name = ($_.ProcessName + ".exe"); Id = $_.Id } })
    }
    foreach ($p in $list) {
        if ($p.Id -ne 0 -and $p.Id -eq $PID) { continue }
        $n = [string]$p.Name
        if ($n -imatch '^(recbox|python[^\\/]*?)(\.exe)?$') { $busy.Add("$n pid=$($p.Id) (process-name check)") }
    }
    return $busy.ToArray()
}

if ($BusyTestWmiFail) {
    $b = @(Get-GpuBusy -WmiFail -FakeNames $BusyTestProcessNames)
    if ($b.Count -gt 0) { Write-Output ("busy: " + ($b -join "; ")) } else { Write-Output "not busy" }
    exit 0
}

if ($BusyTestName -ne "") {
    $label = Get-BusyLabel $BusyTestName $BusyTestCommandLine 0
    if ($label) { Write-Output "busy: $label" } else { Write-Output "not busy" }
    exit 0
}
if ($Exe -eq "") { throw "-Exe is required" }
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class HiddenDesktop {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    public struct BASIC_LIMIT {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit;
        public UIntPtr Affinity; public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS { public ulong a, b, c, d, e, f; }
    [StructLayout(LayoutKind.Sequential)]
    public struct EXTENDED_LIMIT {
        public BASIC_LIMIT Basic; public IO_COUNTERS Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct BASIC_ACCOUNTING {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateDesktop(string name, IntPtr dev, IntPtr mode, int flags, uint access, IntPtr sa);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool CloseDesktop(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateProcess(string app, string cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
        IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] public static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32.dll")] public static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] public static extern uint ResumeThread(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateJobObject(IntPtr sa, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetInformationJobObject(IntPtr job, int cls, ref EXTENDED_LIMIT info, uint len);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool QueryInformationJobObject(IntPtr job, int cls, out BASIC_ACCOUNTING info, uint len, IntPtr ret);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr p);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool TerminateJobObject(IntPtr job, uint code);

    /// <summary>A job that ends every process in it when its last handle closes (this script ending, even killed).</summary>
    public static IntPtr KillOnCloseJob() {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return job;
        var info = new EXTENDED_LIMIT();
        info.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!SetInformationJobObject(job, 9, ref info, (uint)Marshal.SizeOf(typeof(EXTENDED_LIMIT)))) { CloseHandle(job); return IntPtr.Zero; }
        return job;
    }
    public static uint Active(IntPtr job) {
        BASIC_ACCOUNTING a;
        return QueryInformationJobObject(job, 1, out a, (uint)Marshal.SizeOf(typeof(BASIC_ACCOUNTING)), IntPtr.Zero) ? a.ActiveProcesses : 0;
    }
    /// <summary>A process exit code as the signed value Windows exit codes carry (0xC0000005 -> -1073741819), never an overflow.</summary>
    public static int Signed(uint code) { return unchecked((int)code); }
}
"@


if (-not $NoGpuGuard -and $ArgLine -match '(^|\s)--replay(\s|$)') {
    $deadline = (Get-Date).AddSeconds([Math]::Max(0, $BusyWaitSec))
    while ($true) {
        $busy = @(Get-GpuBusy)
        if ($busy.Count -eq 0) { break }
        if ((Get-Date) -ge $deadline) {
            Write-Output ("gpu busy, not started (one heavy GPU job at a time; nothing was stopped): " + ($busy -join "; "))
            exit 75
        }
        Write-Output ("gpu busy, waiting: " + ($busy -join "; "))
        Start-Sleep -Seconds 15
    }
}

$name = "recbox-test-" + [guid]::NewGuid().ToString("N").Substring(0, 8)
$desk = [HiddenDesktop]::CreateDesktop($name, [IntPtr]::Zero, [IntPtr]::Zero, 0, 0x10000000, [IntPtr]::Zero)
if ($desk -eq [IntPtr]::Zero) {
    throw "CreateDesktop failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
}
$job = [IntPtr]::Zero
$code = 1
try {
    $job = [HiddenDesktop]::KillOnCloseJob()
    $si = New-Object HiddenDesktop+STARTUPINFO
    $si.cb = [Runtime.InteropServices.Marshal]::SizeOf($si)
    $si.lpDesktop = $name
    $pi = New-Object HiddenDesktop+PROCESS_INFORMATION
    $cmd = "`"$Exe`" $ArgLine"
    # CREATE_NO_WINDOW | CREATE_SUSPENDED: it joins the job before it can start a child.
    if (-not [HiddenDesktop]::CreateProcess([NullString]::Value, $cmd, [IntPtr]::Zero, [IntPtr]::Zero, $false, 0x08000004, [IntPtr]::Zero, [NullString]::Value, [ref]$si, [ref]$pi)) {
        throw "CreateProcess failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
    }
    $inJob = $job -ne [IntPtr]::Zero -and [HiddenDesktop]::AssignProcessToJobObject($job, $pi.hProcess)
    if (-not $inJob) { Write-Output "warning: no job object, a timeout ends only pid=$($pi.dwProcessId), not its children" }
    [void][HiddenDesktop]::ResumeThread($pi.hThread)
    Write-Output "started pid=$($pi.dwProcessId) on hidden desktop $name"
    $ms = [Math]::Min([int64]$TimeoutSec * 1000, [int64]4294967294)
    if ($ms -lt 0) { $ms = 0 }
    if ([HiddenDesktop]::WaitForSingleObject($pi.hProcess, [uint32]$ms) -ne 0) {
        if ($inJob) { [void][HiddenDesktop]::TerminateJobObject($job, 1) } else { [void][HiddenDesktop]::TerminateProcess($pi.hProcess, 1) }
        [void][HiddenDesktop]::WaitForSingleObject($pi.hProcess, 5000)
        Write-Output "timeout after ${TimeoutSec}s - terminated pid=$($pi.dwProcessId) and its child processes"
        $code = 1
    } else {
        $c = [uint32]0; [void][HiddenDesktop]::GetExitCodeProcess($pi.hProcess, [ref]$c)
        $code = [HiddenDesktop]::Signed($c)
        Write-Output ("exit={0} (0x{1:X8})" -f $code, $c)
        if ($inJob) {
            $left = [HiddenDesktop]::Active($job)
            if ($left -gt 0) {
                [void][HiddenDesktop]::TerminateJobObject($job, 1)
                Write-Output "ended $left leftover child process(es) of pid=$($pi.dwProcessId)"
            }
        }
    }
    [void][HiddenDesktop]::CloseHandle($pi.hThread); [void][HiddenDesktop]::CloseHandle($pi.hProcess)
} finally {
    if ($job -ne [IntPtr]::Zero) { [void][HiddenDesktop]::CloseHandle($job) }
    [void][HiddenDesktop]::CloseDesktop($desk)
}
exit $code
