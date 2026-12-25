<#
.SYNOPSIS
  Items 14/15/21: one cell of the Windows UI test matrix.
  Captures a window screenshot (with the window DPI recorded),
  dumps the UIA tree + keyboard-focusable order, and checks the
  expected accessible names exist. Optionally smoke-tests a clean
  profile (no %LocalAppData%\Mem yet).

.DESCRIPTION
  Run on Windows only: a CI windows-latest runner (profile is clean
  by construction) or the owner's PC inside a session he enabled.
  One run = one matrix cell. The matrix itself (DPI 100/125/150/200%,
  interface font 8.5-14pt, high contrast on/off, both monitors) is
  set by the human/CI image before each run and named via -Label;
  this script never changes display settings, never sends Enter,
  never approves a dialog, and only stops the process it started.
  Waits are on conditions with loud timeouts, never fixed sleeps
  (a short poll interval while waiting for a condition is fine).

.EXAMPLE
  .\ui-matrix.ps1 -ExePath .\publish\Mem.exe -Label dpi150-font12 -OutDir .\ui-evidence
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ExePath,
    [Parameter(Mandatory = $true)][string]$Label,
    [string]$OutDir = ".\ui-evidence",
    [switch]$ExpectCleanProfile,
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = "Stop"

if (-not $IsWindows -and $PSVersionTable.PSEdition -eq "Core") {
    throw "ui-matrix.ps1 runs on Windows only (WinForms + UIA)."
}
if (-not (Test-Path -LiteralPath $ExePath)) {
    throw "Mem.exe not found: $ExePath"
}
if (Get-Process -Name "Mem" -ErrorAction SilentlyContinue) {
    throw "A Mem process is already running; single-instance would " +
          "hijack this test. Exit Mem from the tray first."
}

$dataDir = Join-Path $env:LOCALAPPDATA "Mem"
if ($ExpectCleanProfile -and (Test-Path -LiteralPath $dataDir)) {
    throw "Clean-profile smoke requested but $dataDir already exists. " +
          "Run on a CI runner / fresh Windows user, or move the folder " +
          "aside yourself first - this script never deletes owner data."
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$base = Join-Path $OutDir "$Label-$stamp"

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class MemUiNative {
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    public struct RECT { public int Left, Top, Right, Bottom; }
}
"@

$proc = Start-Process -FilePath $ExePath -PassThru
try {
    # Wait on a condition: the main window exists and is titled Mem.
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $root = $null
    while ((Get-Date) -lt $deadline) {
        if ($proc.HasExited) {
            throw "Mem exited early with code $($proc.ExitCode)."
        }
        $proc.Refresh()
        if ($proc.MainWindowHandle -ne [IntPtr]::Zero) {
            $candidate = [System.Windows.Automation.AutomationElement]::FromHandle(
                $proc.MainWindowHandle)
            if ($candidate.Current.Name -like "Mem*") { $root = $candidate; break }
        }
        Start-Sleep -Milliseconds 250
    }
    if ($null -eq $root) {
        throw "Timed out after ${TimeoutSeconds}s waiting for the Mem window."
    }

    $hwnd = $proc.MainWindowHandle
    $dpi = [MemUiNative]::GetDpiForWindow($hwnd)
    $scale = [math]::Round($dpi / 96 * 100)

    # --- UIA tree + focus order (item 15) ---
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $lines = New-Object System.Collections.Generic.List[string]
    $focusable = New-Object System.Collections.Generic.List[string]
    function Walk($element, $depth) {
        $c = $element.Current
        $lines.Add(("{0}{1} name='{2}' automationId='{3}' focusable={4} enabled={5}" -f
            ("  " * $depth), $c.ControlType.ProgrammaticName, $c.Name,
            $c.AutomationId, $c.IsKeyboardFocusable, $c.IsEnabled))
        if ($c.IsKeyboardFocusable -and $c.IsEnabled) {
            $focusable.Add($c.Name)
        }
        $child = $walker.GetFirstChild($element)
        while ($null -ne $child) {
            Walk $child ($depth + 1)
            $child = $walker.GetNextSibling($child)
        }
    }
    Walk $root 0
    $lines | Set-Content -LiteralPath "$base-uia-tree.txt" -Encoding utf8
    $focusable | Set-Content -LiteralPath "$base-focus-order.txt" -Encoding utf8

    # Expected accessible names (MainForm sets these; a missing one
    # is a screen-reader regression, not a cosmetic issue).
    $expected = @("Extend +15 minutes", "Stop control now", "Reload page",
                  "Back (Alt+Left)", "Forward (Alt+Right)",
                  "Hide sidebar (F11)", "Home (Ctrl+Home)",
                  "Restart as admin")
    $treeText = $lines -join "`n"
    $missing = @($expected | Where-Object { $treeText -notmatch [regex]::Escape($_) })
    # Note: Extend/Stop exist only while a session runs; report, do
    # not fail, when control is off (the default clean state).
    $sessionOnly = @("Extend +15 minutes", "Stop control now", "Restart as admin")
    $hardMissing = @($missing | Where-Object { $sessionOnly -notcontains $_ })

    # --- Window screenshot, smallest region that proves the cell ---
    $rect = New-Object MemUiNative+RECT
    [void][MemUiNative]::GetWindowRect($hwnd, [ref]$rect)
    $width = $rect.Right - $rect.Left
    $height = $rect.Bottom - $rect.Top
    $bitmap = New-Object System.Drawing.Bitmap($width, $height)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0,
        (New-Object System.Drawing.Size($width, $height)))
    $bitmap.Save("$base.png", [System.Drawing.Imaging.ImageFormat]::Png)
    $graphics.Dispose(); $bitmap.Dispose()

    # Control must be off by default: no listener on 8765.
    $listening = Get-NetTCPConnection -LocalPort 8765 -State Listen `
        -ErrorAction SilentlyContinue

    $report = [ordered]@{
        label            = $Label
        timestamp        = (Get-Date).ToString("o")
        exe              = (Resolve-Path -LiteralPath $ExePath).Path
        exeSha256        = (Get-FileHash -LiteralPath $ExePath -Algorithm SHA256).Hash
        windowDpi        = $dpi
        scalePercent     = $scale
        windowSize       = "${width}x${height}"
        cleanProfile     = [bool]$ExpectCleanProfile
        controlPortOpen  = [bool]$listening
        missingNames     = $missing
        screenshot       = "$base.png"
        uiaTree          = "$base-uia-tree.txt"
        focusOrder       = "$base-focus-order.txt"
    }
    $report | ConvertTo-Json | Set-Content -LiteralPath "$base-report.json" -Encoding utf8
    $report | Format-List

    if ($listening) { throw "FAIL: port 8765 listening with control off." }
    if ($hardMissing.Count -gt 0) {
        throw "FAIL: missing accessible names: $($hardMissing -join ', ')"
    }
    Write-Host "PASS ui-matrix cell '$Label' at $scale% (DPI $dpi)"
}
finally {
    # Stop only the process this script started. Closing the window
    # would hide Mem to the tray, so end the test process directly.
    if (-not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    }
}
