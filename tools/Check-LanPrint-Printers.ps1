param([string]$LanPrintPath = (Join-Path $PSScriptRoot 'LanPrint.exe'))

$ErrorActionPreference = 'Stop'
$report = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) (
    'LanPrint-Printers-{0}.txt' -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding
New-Item -ItemType File -Path $report -Force | Out-Null

function Write-Report([string]$Line) {
    Add-Content -LiteralPath $report -Value $Line -Encoding UTF8
    Write-Host $Line
}

function Get-PortDetails([string]$Name) {
    if (-not ('LanPrintPortDiagnostics' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class LanPrintPortDiagnostics
{
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool OpenPrinter(string name, out IntPtr handle, IntPtr defaults);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetPrinter(IntPtr handle, int level, IntPtr buffer, int size, out int needed);

    [DllImport("winspool.drv")]
    static extern bool ClosePrinter(IntPtr handle);

    public static string Read(string name)
    {
        IntPtr handle;
        if (!OpenPrinter(name, out handle, IntPtr.Zero))
            return "OpenPrinter Win32 error: " + Marshal.GetLastWin32Error();
        try {
            int size;
            GetPrinter(handle, 5, IntPtr.Zero, 0, out size);
            int firstError = Marshal.GetLastWin32Error();
            if (size < 2 * IntPtr.Size + 3 * sizeof(int))
                return "GetPrinter(5) size query returned " + size + " bytes; Win32 error: " + firstError;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try {
                if (!GetPrinter(handle, 5, buffer, size, out size))
                    return "GetPrinter(5) Win32 error: " + Marshal.GetLastWin32Error();
                return "GetPrinter(5) port: [" +
                    Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size)) + "]";
            } finally { Marshal.FreeHGlobal(buffer); }
        } finally { ClosePrinter(handle); }
    }
}
'@
    }
    [LanPrintPortDiagnostics]::Read($Name)
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
Write-Report "Report: $report"
Write-Report "Machine: $([Environment]::MachineName)"
Write-Report "Account: $($identity.Name)"
Write-Report "Administrator: $($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))"
Write-Report "Windows build: $([Environment]::OSVersion.Version.Build); PowerShell: $($PSVersionTable.PSVersion); 64-bit process: $([Environment]::Is64BitProcess)"
try { Write-Report "Print Spooler: $((Get-Service Spooler).Status)" }
catch { Write-Report "Print Spooler query failed: $($_.Exception.Message)" }

$processes = @(Get-Process LanPrint -ErrorAction SilentlyContinue)
if (!$processes.Count) { Write-Report 'No running LanPrint process is visible.' }
foreach ($process in $processes) {
    Write-Report "LanPrint PID=$($process.Id); session=$($process.SessionId); exe=$($process.Path)"
    try {
        $instance = Get-CimInstance Win32_Process -Filter "ProcessId=$($process.Id)"
        $owner = Invoke-CimMethod -InputObject $instance -MethodName GetOwner
        if ($owner.ReturnValue -eq 0) { Write-Report "  Owner: $($owner.Domain)\$($owner.User)" }
        else { Write-Report "  Owner query returned $($owner.ReturnValue)" }
    } catch { Write-Report "  Owner query failed: $($_.Exception.Message)" }
}

try {
    $exe = (Resolve-Path -LiteralPath $LanPrintPath).ProviderPath
    Write-Report "Inspected EXE: $exe"
    Write-Report "EXE SHA256: $((Get-FileHash -LiteralPath $exe).Hash)"
    $printing = [Reflection.Assembly]::LoadFrom($exe).GetType('Printing', $true)
    $eligibleMethod = $printing.GetMethod('IsQueueEligible', [Reflection.BindingFlags]'NonPublic,Static')
    if (!$eligibleMethod) { throw 'This LanPrint build does not contain the expected queue check.' }
    Add-Type -AssemblyName System.Drawing
    $names = [System.Drawing.Printing.PrinterSettings]::InstalledPrinters
    Write-Report "InstalledPrinters: $($names.Count)"
} catch {
    Write-Report "Setup or enumeration failed: $($_.Exception.GetBaseException().Message)"
    Write-Host "Report saved to $report"
    exit 1
}

$stopwatch = [Diagnostics.Stopwatch]::StartNew()
$passed = 0
foreach ($name in $names) {
    Write-Report "Queue: $name"
    try {
        $stopwatch.Restart()
        Write-Report '  Checking LanPrint port filter...'
        $eligible = $eligibleMethod.Invoke($null, @($name))
        Write-Report "  Port filter: $eligible ($($stopwatch.ElapsedMilliseconds) ms)"
        if (!$eligible) {
            try { Write-Report "  $(Get-PortDetails $name)" }
            catch { Write-Report "  Port detail query failed: $($_.Exception.GetBaseException().Message)" }
            continue
        }
        $settings = New-Object System.Drawing.Printing.PrinterSettings
        $settings.PrinterName = $name
        Write-Report '  Checking PrinterSettings.IsValid...'
        $valid = $settings.IsValid
        Write-Report "  IsValid: $valid ($($stopwatch.ElapsedMilliseconds) ms total)"
        if (!$valid) { continue }
        Write-Report '  Reading paper sizes...'
        Write-Report "  Paper sizes: $($settings.PaperSizes.Count)"
        Write-Report '  Reading duplex support...'
        Write-Report "  Duplex: $($settings.CanDuplex)"
        Write-Report '  Reading color support...'
        Write-Report "  Color: $($settings.SupportsColor)"
        $passed++
        Write-Report "  Accepted ($($stopwatch.ElapsedMilliseconds) ms total)"
    } catch { Write-Report "  Rejected: $($_.Exception.GetBaseException().Message)" }
}
Write-Report "Queues passing LanPrint checks: $passed / $($names.Count)"
Write-Host "Report saved to $report"
