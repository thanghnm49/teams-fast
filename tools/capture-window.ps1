# Dev utility: launches TeamsFast, captures its main window to a PNG, and reports memory. Used for UI previews and benchmarks.
# Usage: powershell -File tools/capture-window.ps1 -Exe <path to TeamsFast.exe> -Out <png> [-WaitSeconds 4] [-Keep] [-Arguments '...'] [-FocusName '...']
#   -FocusName focuses the control with that AutomationProperties.Name first, so state that only appears with keyboard
#   focus (the text caret, the focus ring) is in the capture. Example (sidebar search, caret at the placeholder):
#   -Arguments '--dev-preview' -FocusName 'Find a chat or person'
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$Out,
    [int]$WaitSeconds = 4,
    [switch]$Keep,
    [string]$Arguments = '',
    [string]$FocusName = ''
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class Win32Capture {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    // Largest visible top-level window of the process (MainWindowHandle can be a tooltip or popup).
    public static IntPtr LargestWindow(int processId) {
        IntPtr best = IntPtr.Zero; long bestArea = 0;
        EnumWindows((h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pid == processId && IsWindowVisible(h)) {
                RECT r; GetWindowRect(h, out r);
                long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (area > bestArea) { bestArea = area; best = h; }
            }
            return true;
        }, IntPtr.Zero);
        return best;
    }
}
"@
[Win32Capture]::SetProcessDPIAware() | Out-Null
$p = if ($Arguments) { Start-Process -FilePath $Exe -ArgumentList $Arguments -PassThru } else { Start-Process -FilePath $Exe -PassThru }
$deadline = (Get-Date).AddSeconds(30)
while ($p.MainWindowHandle -eq [IntPtr]::Zero -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200; $p.Refresh() }
Start-Sleep -Seconds $WaitSeconds
$p.Refresh()
$h = [Win32Capture]::LargestWindow($p.Id)
if ($FocusName) {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $FocusName)
    $focused = $false
    # Retry: right after the window appears the element can exist while still unable to take focus (session starting).
    for ($i = 0; $i -lt 10 -and -not $focused; $i++) {
        $el = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
        if ($el) {
            try { $el.SetFocus(); $focused = $true } catch { Start-Sleep -Milliseconds 300 }
        } else {
            Start-Sleep -Milliseconds 300
        }
    }
    if ($focused) {
        Start-Sleep -Milliseconds 1200   # let the caret and focus visuals settle before the capture
    } else {
        Write-Warning "Could not focus '$FocusName'"
    }
}
$r = New-Object Win32Capture+RECT
[Win32Capture]::GetWindowRect($h, [ref]$r) | Out-Null
$w = $r.Right - $r.Left; $hgt = $r.Bottom - $r.Top
$bmp = New-Object System.Drawing.Bitmap $w, $hgt
$g = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $g.GetHdc()
[Win32Capture]::PrintWindow($h, $hdc, 2) | Out-Null   # PW_RENDERFULLCONTENT
$g.ReleaseHdc($hdc); $g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
$p.Refresh()
"{0} x {1} captured. WorkingSet={2:N1} MB PrivateBytes={3:N1} MB CPU={4:N2}s" -f $w, $hgt, ($p.WorkingSet64 / 1MB), ($p.PrivateMemorySize64 / 1MB), $p.TotalProcessorTime.TotalSeconds
if (-not $Keep) { Stop-Process -Id $p.Id -Force }
